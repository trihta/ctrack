using System.Security.Cryptography;
using System.Text.Json;
using Ctrack.Core;
using Ctrack.Plugins;
using Ctrack.Versions;
using Npgsql;
using NpgsqlTypes;
using static Ctrack.Api.Sql;

namespace Ctrack.Api;

/// <param name="Allow">What the person saw and agreed to. It must be what the plugin asks for now.</param>
/// <param name="Runs">"server" or "computer", when the plugin can do both.</param>
public sealed record PluginOnBody(string[]? Allow, string? Runs = null);
public sealed record PluginComputerBody(string? Code, string? Name, string? Plugin);
public sealed record PluginComputerAnswerBody(Guid Id, string? Answer);

/// <summary>The plugins the admin has installed, switching them on for oneself, and the program for one's own computer. docs/plugins.md</summary>
public static class PluginEndpoints
{
    public const string TokenPrefix = "ctrp_";

    /// <summary>Where the plugin runs for this person. Storage on the server gets its box and the person's part of the key here.</summary>
    internal static async Task<PluginSeat?> SeatAsync(NpgsqlConnection c, NpgsqlTransaction t, Plugin p)
    {
        if (p.Storage is not null)
            await Cmd(c, t, """
                insert into app.plugin_boxes (plugin, part) select m.plugin, @part from app.plugin_people m where m.plugin = @p and m.user_id = app.current_user_id() and m.runs = 'server'
                  and not exists (select 1 from app.plugin_boxes b where b.user_id = m.user_id and b.plugin = m.plugin) on conflict (user_id, plugin) do nothing
                """).P("p", p.Id, NpgsqlDbType.Text).P("part", RandomNumberGenerator.GetBytes(32), NpgsqlDbType.Bytea).ExecuteNonQueryAsync();
        return await PluginSeat.ReadAsync(c, t, p.Id);
    }

    /// <summary>
    /// Takes the person's part of the key out of the database: from then on nobody can open their boxes. Their own computer learns that it is
    /// disconnected when it asks next, and deletes what it has itself.
    /// </summary>
    internal static async Task<List<(Plugin Plugin, PluginSeat Seat)>> TakeAsync(NpgsqlConnection c, NpgsqlTransaction t, Guid me, string? only = null)
    {
        await Cmd(c, t, "delete from app.plugin_computers where user_id = app.current_user_id() and (@p is null or plugin = @p)").P("p", only, NpgsqlDbType.Text).ExecuteNonQueryAsync();
        var rows = await Cmd(c, t, "delete from app.plugin_boxes where user_id = app.current_user_id() and (@p is null or plugin = @p) returning plugin, box, part").P("p", only, NpgsqlDbType.Text).RowsAsync();
        return [.. rows.Where(r => Plugin.Find((string)r["plugin"]!) is not null).Select(r => (Plugin.Find((string)r["plugin"]!)!, new PluginSeat(me, false, new Storage((Guid)r["box"]!, (byte[])r["part"]!))))];
    }

    /// <summary>
    /// Has the plugins end what they started, such as approvals at a bank, and delete the boxes. If that doesn't work now, what is left can't be opened.
    /// Returns what the person should know about it.
    /// </summary>
    internal static async Task<string?> EndAsync(PluginClient plugins, List<(Plugin Plugin, PluginSeat Seat)> taken, string language = "en")
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        string? say = null;
        foreach (var (p, seat) in taken)
            try { say = (await plugins.AskAsync(p, seat, new Ask(p.Pages.FirstOrDefault()?.Id ?? "main", language, DateOnly.FromDateTime(DateTime.UtcNow), true, [], End: true), limit.Token)).Problem ?? say; }
            catch (Exception e) when (e is PluginAnswerException or OperationCanceledException) { say = "Your data was deleted here. The plugin could not be reached, so approvals given elsewhere may remain valid until they expire."; }
        return say;
    }

    /// <summary>The commands that delete what the programs on the person's own computers keep: nobody else can. To be asked before <see cref="TakeAsync"/>.</summary>
    internal static async Task<List<string>> OnComputersAsync(NpgsqlConnection c, NpgsqlTransaction t) =>
        [.. (await Cmd(c, t, "select plugin from app.plugin_computers where user_id = app.current_user_id() and paired_at is not null order by plugin").RowsAsync()).Select(r => $"ctrack-{r["plugin"]} forget")];

    public static void MapPluginEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api/plugins").RequireAuthorization();

        api.MapGet("", (HttpContext ctx, Db db, Compatibility rules) => Endpoints.Guard(() => db.AsUserAsync<IResult>(ctx.User.UserId(), async (c, t) =>
        {
            var rows = await Cmd(c, t, """
                select p.id, m.allowed, m.since, m.runs, exists (select 1 from app.plugin_boxes b where b.plugin = p.id and b.user_id = app.current_user_id()) as box
                from app.plugins p left join app.plugin_people m on m.plugin = p.id and m.user_id = app.current_user_id() where p.state = 'on'
                """).RowsAsync();
            var computers = await Cmd(c, t, """
                select plugin, name, version, paired_at as "pairedAt", last_seen_at as "lastSeenAt", coalesce(last_seen_at > now() - interval '90 seconds', false) as online
                from app.plugin_computers where user_id = app.current_user_id() and paired_at is not null
                """).RowsAsync();
            return Results.Ok(Plugin.All.Join(rows, p => p.Id, r => (string)r["id"]!, (p, r) =>
            {
                var allowed = r["allowed"] as string[];
                var computer = computers.Where(x => (string)x["plugin"]! == p.Id).ToList().WithFit(rules, p.Id + "-agent").FirstOrDefault();
                return new
                {
                    p.Id, p.Name, p.About, p.May, p.Hosts, storage = p.Storage?.Why, p.RunsOn, p.ToTry, pages = p.Pages.Select(x => new { x.Id, x.Title, x.Place, x.Shared }), on = allowed is not null, since = r["since"],
                    // It got more rights with an update: they don't count until the person has seen them.
                    asks = p.May.Except(allowed ?? p.May).ToArray(),
                    // kept: where one's data of it is already. It can't be moved, only removed and made anew.
                    runs = r["runs"], kept = computer is not null ? "computer" : r["box"] is true ? "server" : null, computer,
                };
            }));
        })));

        api.MapPut("/{id}", (string id, PluginOnBody b, HttpContext ctx, Db db) => Endpoints.Guard(() => db.AsUserAsync<IResult>(ctx.User.UserId(), async (c, t) =>
        {
            if (Plugin.Find(id) is not { } p || await Cmd(c, t, "select 1 from app.plugins where id = @id and state = 'on'").P("id", id, NpgsqlDbType.Text).ExecuteScalarAsync() is null) return Results.NotFound();
            if (b.Allow is null || !b.Allow.ToHashSet().SetEquals(p.May)) return Results.Conflict("The plugin has changed. Look at what it may do and switch it on again.");
            var kept = await Cmd(c, t, """
                select case when exists (select 1 from app.plugin_computers where user_id = app.current_user_id() and plugin = @id and paired_at is not null) then 'computer'
                            when exists (select 1 from app.plugin_boxes where user_id = app.current_user_id() and plugin = @id) then 'server' end
                """).P("id", id, NpgsqlDbType.Text).ExecuteScalarAsync() as string;
            var runs = b.Runs ?? kept ?? (p.RunsOn.Length == 1 ? p.RunsOn[0] : null);
            if (runs is null || !p.RunsOn.Contains(runs)) return Results.BadRequest("Choose where it runs");
            if (kept is not null && runs != kept) return Results.Conflict("Remove your data of this plugin first, then choose another place");
            await Cmd(c, t, "insert into app.plugin_people (plugin, allowed, runs) values (@id, @a, @r) on conflict (user_id, plugin) do update set allowed = excluded.allowed, runs = excluded.runs, since = now()")
                .P("id", id, NpgsqlDbType.Text).P("a", p.May, NpgsqlDbType.Array | NpgsqlDbType.Text).P("r", runs, NpgsqlDbType.Text).ExecuteNonQueryAsync();
            await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "plugin.on", id);
            return Results.NoContent();
        })));

        // A pause: nothing is asked or read any more, and nothing is lost.
        api.MapDelete("/{id}", (string id, HttpContext ctx, Db db) => Endpoints.Guard(() => db.AsUserAsync<IResult>(ctx.User.UserId(), async (c, t) =>
        {
            if (await Cmd(c, t, "delete from app.plugin_people where plugin = @id and user_id = app.current_user_id()").P("id", id, NpgsqlDbType.Text).ExecuteNonQueryAsync() == 0) return Results.NotFound();
            await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "plugin.off", id);
            return Results.NoContent();
        })));

        // All of one's own with this plugin. What it entered into accounts stays.
        api.MapDelete("/{id}/data", (string id, string? language, HttpContext ctx, Db db, PluginClient plugins) => Endpoints.Guard(async () =>
        {
            if (Plugin.Find(id) is null) return Results.NotFound();
            var me = ctx.User.UserId();
            var (taken, computer) = await db.AsUserAsync(me, async (c, t) =>
            {
                var own = await Cmd(c, t, "select 1 from app.plugin_computers where plugin = @id and user_id = app.current_user_id() and paired_at is not null").P("id", id, NpgsqlDbType.Text).ExecuteScalarAsync() is not null;
                foreach (var what in new[] { "delete from app.integration_connections where plugin = @id and user_id = app.current_user_id()", "delete from app.plugin_records where plugin = @id and owner_id = app.current_user_id()",
                    "delete from app.plugin_people where plugin = @id and user_id = app.current_user_id()" })
                    await Cmd(c, t, what).P("id", id, NpgsqlDbType.Text).ExecuteNonQueryAsync();
                await Audit.WriteAsync(c, t, "user", me.ToString(), "plugin.remove", id);
                return (await TakeAsync(c, t, me, id), own);
            });
            // The program on a computer keeps what it has until the person deletes it there: nobody else can.
            return Results.Ok(new { say = await EndAsync(plugins, taken, language is "sl" ? "sl" : "en"), command = computer ? $"ctrack-{id} forget" : null });
        }));

        // The code is for the program there, which makes what it keeps itself.
        api.MapPost("/{id}/computer", (string id, HttpContext ctx, Db db) => Endpoints.Guard(() => db.AsUserAsync<IResult>(ctx.User.UserId(), async (c, t) =>
        {
            if (await PluginSeat.ReadAsync(c, t, id) is not { Computer: true }) return Results.NotFound();
            await Cmd(c, t, "delete from app.plugin_computers where user_id = app.current_user_id() and plugin = @id and paired_at is null").P("id", id, NpgsqlDbType.Text).ExecuteNonQueryAsync();
            if (await Cmd(c, t, "select 1 from app.plugin_computers where user_id = app.current_user_id() and plugin = @id").P("id", id, NpgsqlDbType.Text).ExecuteScalarAsync() is not null) return Results.Conflict("A computer is connected already");
            var code = PairingCode.New();
            var expires = await Cmd(c, t, "insert into app.plugin_computers (plugin, code_hash, code_expires_at) values (@id, @h, now() + interval '15 minutes') returning code_expires_at")
                .P("id", id, NpgsqlDbType.Text).P("h", PairingCode.Hash(PairingCode.Normalize(code)), NpgsqlDbType.Bytea).ExecuteScalarAsync();
            return Results.Ok(new { code, expiresAt = expires });
        })));

        // ---------- for the program on a person's computer (bearer token, no user session) ----------
        var agent = app.MapGroup("/agent/plugin");

        agent.MapPost("/pair", async (PluginComputerBody b, HttpContext ctx, NpgsqlDataSource data, Compatibility rules) =>
        {
            if (Plugin.Find(b.Plugin ?? "") is not { } p || !p.RunsOn.Contains("computer")) return Results.BadRequest("There is no such plugin for a computer");
            if (VersionEndpoints.TooOld(ctx, rules, p.Id + "-agent") is { } tooOld) return tooOld; // before the code is used up
            var code = PairingCode.Normalize(b.Code ?? "");
            if (code.Length != 8) return Results.BadRequest("The pairing code has 8 characters, like ABCD-2345");
            var token = TokenPrefix + AgentEndpoints.Base64Url(RandomNumberGenerator.GetBytes(32));
            await using var cmd = data.CreateCommand("select app.plugin_computer_pair(@c, @t, @n, @p)");
            cmd.Parameters.AddWithValue("c", PairingCode.Hash(code));
            cmd.Parameters.AddWithValue("t", PairingCode.Hash(token));
            cmd.Parameters.Add(new NpgsqlParameter("n", NpgsqlDbType.Text) { Value = (object?)b.Name?.Trim() ?? DBNull.Value });
            cmd.Parameters.AddWithValue("p", p.Id);
            return await cmd.ExecuteScalarAsync() is true ? Results.Ok(new { token }) // shown once, stored hashed
                : Results.Problem("The pairing code is invalid or has expired", statusCode: StatusCodes.Status401Unauthorized);
        });

        // Held open until there is a question, or half a minute: so an answer comes at once and nothing listens at home.
        agent.MapPost("/next", async (HttpContext ctx, NpgsqlDataSource data, Compatibility rules, IConfiguration config) =>
        {
            if (TokenOf(ctx) is not { } token) return Results.Unauthorized();
            var version = ctx.Request.Headers["X-Agent-Version"].ToString();
            string plugin;
            await using (var seen = data.CreateCommand("select r_plugin, r_active from app.plugin_computer_seen(@t, @v)"))
            {
                seen.Parameters.AddWithValue("t", token);
                seen.Parameters.Add(new NpgsqlParameter("v", NpgsqlDbType.Text) { Value = version.Length is > 0 and <= 40 ? version : DBNull.Value });
                await using var r = await seen.ExecuteReaderAsync(ctx.RequestAborted);
                // Gone for good: the program deletes what it has then. What is only switched off can come back, so that is another answer.
                if (!await r.ReadAsync(ctx.RequestAborted)) return Results.Json(new { error = "disconnected" }, statusCode: StatusCodes.Status401Unauthorized);
                if (!r.GetBoolean(1)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                plugin = r.GetString(0);
            }
            VersionEndpoints.SayBuild(ctx);
            if (VersionEndpoints.TooOld(ctx, rules, plugin + "-agent") is { } tooOld) return tooOld;
            ctx.Response.Headers.CacheControl = "no-store";
            for (var until = DateTime.UtcNow.AddSeconds(config.GetValue("Plugins:HoldSeconds", 25)); ;)
            {
                await using (var next = data.CreateCommand("select r_id, r_ask from app.plugin_computer_next(@t)"))
                {
                    next.Parameters.AddWithValue("t", token);
                    await using var r = await next.ExecuteReaderAsync(ctx.RequestAborted);
                    if (await r.ReadAsync(ctx.RequestAborted)) return Results.Ok(new { id = r.GetGuid(0), ask = JsonDocument.Parse(r.GetString(1)).RootElement.Clone() });
                }
                if (DateTime.UtcNow >= until) return Results.NoContent();
                await Task.Delay(700, ctx.RequestAborted);
            }
        });

        agent.MapPost("/answer", async (PluginComputerAnswerBody b, HttpContext ctx, NpgsqlDataSource data) =>
        {
            if (TokenOf(ctx) is not { } token) return Results.Unauthorized();
            if (b.Answer?.Contains('\0') == true) return Results.BadRequest();
            await using var cmd = data.CreateCommand("select app.plugin_computer_answer(@t, @i, @a)");
            cmd.Parameters.AddWithValue("t", token);
            cmd.Parameters.AddWithValue("i", b.Id);
            cmd.Parameters.Add(new NpgsqlParameter("a", NpgsqlDbType.Text) { Value = (object?)b.Answer ?? DBNull.Value });
            await cmd.ExecuteScalarAsync(); // nobody waits any more: then it is simply not used
            return Results.NoContent();
        }).WithMetadata(new BodyLimit(20_000_000));
    }

    private static byte[]? TokenOf(HttpContext ctx) =>
        ctx.Request.Headers.Authorization.ToString() is var h && h.StartsWith("Bearer " + TokenPrefix, StringComparison.Ordinal) && h.Length < 200 ? PairingCode.Hash(h["Bearer ".Length..].Trim()) : null;
}
