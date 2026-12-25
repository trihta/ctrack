using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Ctrack.Plugins;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace Ctrack.Core;

/// <summary>The plugin doesn't answer, or gave an answer that isn't allowed. The message is for the person, the reason (away, gone, missing, wrong) for the worker.</summary>
public sealed class PluginAnswerException(string reason, string message) : Exception(message)
{
    public string Reason => reason;
}

/// <summary>Where a person's plugin runs, and what opens its storage there. Read in a transaction of that person.</summary>
public sealed record PluginSeat(Guid Person, bool Computer, Storage? Storage)
{
    /// <summary>Null: the person doesn't use it.</summary>
    public static async Task<PluginSeat?> ReadAsync(NpgsqlConnection c, NpgsqlTransaction t, string plugin, CancellationToken ct = default)
    {
        await using var cmd = new NpgsqlCommand("""
            select m.user_id, m.runs, b.box, b.part from app.plugin_people m left join app.plugin_boxes b on b.user_id = m.user_id and b.plugin = m.plugin
            where m.plugin = @p and m.user_id = app.current_user_id()
            """, c, t);
        cmd.Parameters.AddWithValue("p", plugin);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? new(r.GetGuid(0), r.GetString(1) == "computer", r.IsDBNull(2) ? null : new Storage(r.GetGuid(2), r.GetFieldValue<byte[]>(3))) : null;
    }
}

/// <summary>
/// Asks a plugin: its container, or the program on the person's own computer. A container learns the question and what it needs for it, not who asks.
/// What comes back is checked before anybody uses it. docs/plugins.md
/// </summary>
/// <param name="address">With {0} for the service.</param>
public sealed class PluginClient(HttpClient http, string? address, PluginRelay relay, ILogger<PluginClient> log)
{
    private readonly string _address = string.IsNullOrWhiteSpace(address) ? "http://{0}:8080" : address;

    public static HttpClient Way() => new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(5), PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 32 << 20 };

    /// <summary>A bank can take a while to give a year of payments; anything else is quick, and somebody looks at a page.</summary>
    internal static TimeSpan Patience(Ask ask) => ask.Read is null ? TimeSpan.FromSeconds(100) : TimeSpan.FromMinutes(8);

    public async Task<Answer> AskAsync(Plugin p, PluginSeat seat, Ask ask, CancellationToken ct)
    {
        Answer? answer;
        try
        {
            answer = seat.Computer
                ? JsonSerializer.Deserialize<Answer>(await relay.AskAsync(seat.Person, p.Id, JsonSerializer.Serialize(ask with { Storage = null }, Wire.Json), Patience(ask), ct), Wire.Json)
                : await PostAsync(p, ask with { Storage = p.Storage is null ? null : seat.Storage }, ct);
        }
        catch (JsonException) { log.LogWarning("{Plugin} gave an answer that cannot be read", p.Service); throw Wrong(); }
        var wrong = answer is null ? "nothing" : Check.Problem(p, ask, answer);
        if (wrong is null) return answer!;
        log.LogWarning("{Plugin} gave an answer that is not allowed: {What}", p.Service, wrong);
        throw Wrong();
    }

    private static PluginAnswerException Wrong() => new("wrong", "The response of the plugin could not be displayed.");

    private async Task<Answer?> PostAsync(Plugin p, Ask ask, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Patience(ask));
        try
        {
            // The id is one of this release's own (Plugin.Find), never a text from a request.
            using var response = await http.PostAsJsonAsync($"{string.Format(CultureInfo.InvariantCulture, _address, p.Service)}/v1/ask", ask, Wire.Json, limit.Token);
            if (!response.IsSuccessStatusCode) throw new HttpRequestException(null, null, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<Answer>(Wire.Json, limit.Token);
        }
        catch (Exception e) when (e is HttpRequestException or IOException || e is OperationCanceledException && !ct.IsCancellationRequested)
        {
            log.LogWarning("{Plugin} does not answer: {Kind} {Status}", p.Service, e.GetType().Name, (int?)(e as HttpRequestException)?.StatusCode);
            throw new PluginAnswerException("missing", "The plugin is currently unavailable. Try again shortly.");
        }
    }
}

/// <summary>
/// Asks the program on a person's own computer. It fetches questions, because nothing listens at home; so a question is a row that waits here for
/// its answer.
/// </summary>
public sealed class PluginRelay(Db db)
{
    /// <summary>The program asks at least every half minute.</summary>
    public static readonly TimeSpan Silence = TimeSpan.FromSeconds(90);
    public TimeSpan Look { get; init; } = TimeSpan.FromMilliseconds(400);

    private static PluginAnswerException Away() => new("away", "Your computer is not responding. Check that it is switched on and that the program is running.");

    public async Task<string> AskAsync(Guid person, string plugin, string ask, TimeSpan patience, CancellationToken ct)
    {
        var id = await db.AsUserAsync(person, async (c, t) =>
        {
            await using var there = new NpgsqlCommand("select last_seen_at > now() - @s from app.plugin_computers where user_id = app.current_user_id() and plugin = @p and paired_at is not null", c, t);
            there.Parameters.AddWithValue("s", Silence);
            there.Parameters.AddWithValue("p", plugin);
            if (await there.ExecuteScalarAsync(ct) is not { } seen) throw new PluginAnswerException("gone", "Connect your computer first.");
            if (seen is not true) throw Away();
            await using var put = new NpgsqlCommand("insert into app.plugin_questions (plugin, ask) values (@p, @a) returning id", c, t);
            put.Parameters.AddWithValue("p", plugin);
            put.Parameters.Add(new NpgsqlParameter("a", NpgsqlDbType.Jsonb) { Value = ask });
            return (Guid)(await put.ExecuteScalarAsync(ct))!;
        }, ct);
        var until = DateTime.UtcNow + patience;
        try
        {
            while (DateTime.UtcNow < until)
            {
                await Task.Delay(Look, ct);
                if (await db.AsUserAsync(person, async (c, t) =>
                {
                    await using var look = new NpgsqlCommand("select coalesce(answer, 'null') from app.plugin_questions where id = @id and answered", c, t);
                    look.Parameters.AddWithValue("id", id);
                    return await look.ExecuteScalarAsync(ct) as string;
                }, ct) is { } answer) return answer;
            }
            throw Away();
        }
        finally
        {
            // The answer holds what the plugin read: not a moment longer than needed, also when nobody waits any more.
            await db.AsUserAsync(person, async (c, t) =>
            {
                await using var gone = new NpgsqlCommand("delete from app.plugin_questions where id = @id", c, t);
                gone.Parameters.AddWithValue("id", id);
                return await gone.ExecuteNonQueryAsync();
            }, CancellationToken.None);
        }
    }
}
