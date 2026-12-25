using System.Net.Http.Json;
using System.Text.Json;
using Ctrack.Core;
using Ctrack.Plugins;
using Npgsql;
using NpgsqlTypes;
using static Ctrack.Api.Sql;

namespace Ctrack.Api;

/// <summary>The plugin doesn't answer, or gave an answer that isn't allowed.</summary>
public sealed class PluginAnswerException(string message) : Exception(message);

/// <summary>Asks a plugin's container. It learns the question and what the page needs, not who asks.</summary>
public sealed class PluginClient(HttpClient http, IConfiguration config, ILogger<PluginClient> log)
{
    public static HttpClient Way() => new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(5), PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        { Timeout = TimeSpan.FromSeconds(100), MaxResponseContentBufferSize = 8 << 20 };

    public async Task<Answer> AskAsync(Plugin p, Ask ask, CancellationToken ct)
    {
        Answer? answer;
        try
        {
            // The id is one of this release's own (Plugin.Find), never a text from a request.
            using var response = await http.PostAsJsonAsync($"{string.Format(System.Globalization.CultureInfo.InvariantCulture, config["Plugins:Address"] ?? "http://{0}:8080", p.Service)}/v1/ask", ask, Wire.Json, ct);
            if (!response.IsSuccessStatusCode) throw new HttpRequestException(null, null, response.StatusCode);
            answer = await response.Content.ReadFromJsonAsync<Answer>(Wire.Json, ct);
        }
        catch (JsonException) { log.LogWarning("{Plugin} gave an answer that can't be read", p.Service); throw new PluginAnswerException("The plugin gave an answer that can't be shown."); }
        catch (Exception e) when (e is HttpRequestException || e is OperationCanceledException && !ct.IsCancellationRequested)
        {
            log.LogWarning("{Plugin} doesn't answer: {Kind} {Status}", p.Service, e.GetType().Name, (int?)(e as HttpRequestException)?.StatusCode);
            throw new PluginAnswerException("The plugin doesn't answer now. Try again in a moment.");
        }
        var wrong = answer is null ? "nothing" : Check.Problem(p, ask, answer);
        if (wrong is null) return answer!;
        log.LogWarning("{Plugin} gave an answer that isn't allowed: {What}", p.Service, wrong);
        throw new PluginAnswerException("The plugin gave an answer that can't be shown.");
    }
}

/// <param name="Whose">Null: one's own. Otherwise the community whose data the page shows.</param>
public sealed record PluginDoBody(Dictionary<string, string>? Values, Guid? Whose);

/// <summary>Pages of plugins: cTrack asks for a description, checks it, and the app draws it. docs/plugins.md</summary>
public static class PluginPages
{
    private const int MostRecords = 10_000;

    /// <param name="Dates">Whether the person allowed dates in the calendar.</param>
    private sealed record Open(Plugin Plugin, PluginPage Page, bool MayEdit, bool Dates, string Language, DateOnly Today);

    private static async Task<IResult> Run(Func<Task<IResult>> work)
    {
        try { return await Endpoints.Guard(work); }
        catch (PluginAnswerException e) { return Results.Json(e.Message, statusCode: StatusCodes.Status502BadGateway); }
    }

    /// <summary>Null: not installed, not switched on by this person, no such page, or not a community of theirs. They all look the same.</summary>
    private static async Task<Open?> OpenAsync(NpgsqlConnection c, NpgsqlTransaction t, string id, string page, Guid? whose)
    {
        if (Plugin.Find(id) is not { } p || p.Pages.FirstOrDefault(x => x.Id == page) is not { } at || whose is not null && !at.Shared) return null;
        var row = await Cmd(c, t, """
            select m.allowed, case when @w is null then 'owner' else app.community_role(@w) end as role, case when s.language_forced then s.language else coalesce(u.language, s.language) end as language
            from app.plugin_people m join app.plugins p on p.id = m.plugin and p.state = 'on' cross join app.system_settings s left join app.user_preferences u on u.user_id = m.user_id
            where m.plugin = @id and m.user_id = app.current_user_id()
            """).P("id", id, NpgsqlDbType.Text).P("w", whose, NpgsqlDbType.Uuid).RowAsync();
        if (row?["role"] is not string role) return null;
        return new Open(p, at, role is not "viewer", ((string[])row["allowed"]!).Contains("add:dates"), row["language"] as string ?? "en", await TodayAsync(c, t));
    }

    private static async Task<Ask> QuestionAsync(NpgsqlConnection c, NpgsqlTransaction t, Open o, Guid? whose, string? language, string? what = null, Dictionary<string, string>? values = null)
    {
        var rows = await Cmd(c, t, """
            select kind, key, value from app.plugin_records where plugin = @id and kind = any (@k) and (@w is null and owner_id = app.current_user_id() or community_id = @w) order by kind, key limit @most
            """).P("id", o.Plugin.Id, NpgsqlDbType.Text).P("k", o.Page.Kinds, NpgsqlDbType.Array | NpgsqlDbType.Text).P("w", whose, NpgsqlDbType.Uuid).P("most", MostRecords, NpgsqlDbType.Integer).RowsAsync();
        // The language the app shows, when it is one there is: "browser" is known only there.
        return new Ask(o.Page.Id, language is "en" or "sl" ? language : o.Language is "sl" ? "sl" : "en", o.Today, o.MayEdit, [.. rows.Select(r => new Record((string)r["kind"]!, (string)r["key"]!, (JsonElement)r["value"]!))], what, values);
    }

    public static void MapPluginPages(this WebApplication app)
    {
        var api = app.MapGroup("/api/plugins/{id}/pages/{page}").RequireAuthorization();

        api.MapGet("", (string id, string page, Guid? whose, string? language, HttpContext ctx, Db db, PluginClient plugins) => Run(async () =>
        {
            // No transaction is held while the plugin thinks.
            var (open, ask) = await db.AsUserAsync(ctx.User.UserId(), async (c, t) => await OpenAsync(c, t, id, page, whose) is { } o ? (o, await QuestionAsync(c, t, o, whose, language)) : ((Open?)null, (Ask?)null));
            return open is null ? Results.NotFound() : Results.Json((await plugins.AskAsync(open.Plugin, ask!, ctx.RequestAborted)).Page, Wire.Json);
        }));

        api.MapPost("/{what}", (string id, string page, string what, string? language, PluginDoBody b, HttpContext ctx, Db db, PluginClient plugins) => Run(async () =>
        {
            if (!Check.Name.IsMatch(what) || b.Values is { Count: > 60 } || b.Values?.Any(v => !Check.Name.IsMatch(v.Key) || v.Value is null or { Length: > 10_000 } || v.Value.Contains('\0')) == true) return Results.BadRequest("Something here can't be sent to the plugin");
            var me = ctx.User.UserId();
            var (open, ask) = await db.AsUserAsync(me, async (c, t) => await OpenAsync(c, t, id, page, b.Whose) is { } o ? (o, await QuestionAsync(c, t, o, b.Whose, language, what, b.Values ?? [])) : ((Open?)null, (Ask?)null));
            if (open is null) return Results.NotFound();
            if (!open.MayEdit) return Results.StatusCode(StatusCodes.Status403Forbidden);
            var answer = await plugins.AskAsync(open.Plugin, ask!, ctx.RequestAborted);
            if (answer.Problem is not null) return Results.BadRequest(answer.Problem);
            if (answer.Put is { Count: > 0 } || answer.Delete is { Count: > 0 })
            {
                var saved = await db.AsUserAsync(me, async (c, t) =>
                {
                    // Looked at again: it may have been switched off, or the person removed from the community, meanwhile.
                    if (await OpenAsync(c, t, id, page, b.Whose) is not { MayEdit: true } now) return false;
                    foreach (var r in answer.Put ?? [])
                    {
                        if (r.Kind == Record.DateKind && !now.Dates) continue; // not allowed (yet): the rest is saved
                        await Cmd(c, t, $"""
                            insert into app.plugin_records (plugin, owner_id, community_id, kind, key, value) values (@id, case when @w is null then app.current_user_id() end, @w, @kind, @key, @value)
                            on conflict ({(b.Whose is null ? "owner_id, plugin, kind, key) where owner_id" : "community_id, plugin, kind, key) where community_id")} is not null do update set value = excluded.value, changed_at = now()
                            """).P("id", id, NpgsqlDbType.Text).P("w", b.Whose, NpgsqlDbType.Uuid).P("kind", r.Kind, NpgsqlDbType.Text).P("key", r.Key, NpgsqlDbType.Text).P("value", r.Value.GetRawText(), NpgsqlDbType.Jsonb).ExecuteNonQueryAsync();
                    }
                    foreach (var r in answer.Delete ?? [])
                        await Cmd(c, t, "delete from app.plugin_records where plugin = @id and kind = @kind and key = @key and (@w is null and owner_id = app.current_user_id() or community_id = @w)")
                            .P("id", id, NpgsqlDbType.Text).P("kind", r.Kind, NpgsqlDbType.Text).P("key", r.Key, NpgsqlDbType.Text).P("w", b.Whose, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
                    var many = (long)(await Cmd(c, t, "select count(*) from app.plugin_records where plugin = @id and (@w is null and owner_id = app.current_user_id() or community_id = @w)")
                        .P("id", id, NpgsqlDbType.Text).P("w", b.Whose, NpgsqlDbType.Uuid).ExecuteScalarAsync())!;
                    if (many > MostRecords) throw new PluginAnswerException("The plugin keeps too much. Delete something there first.");
                    return true;
                });
                if (!saved) return Results.NotFound();
            }
            return Results.Ok(new { say = answer.Say, go = answer.Go });
        }));
    }
}
