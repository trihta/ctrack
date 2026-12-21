using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ctrack.Core;
using Npgsql;
using NpgsqlTypes;
using static Ctrack.Api.Sql;

namespace Ctrack.Api;

public sealed record PairingBody(string? Name);
public sealed record AgentUpdateBody(string Name, Guid? CommunityId);
public sealed record PreferencesBody(string ReceiptReader, Guid? ReceiptAgentId);
public sealed record AgentPairBody(string Code, string? Name);
public sealed record AgentErrorBody(string Message);
/// <summary>Settings the owner manages in the app; the agent pulls them with every heartbeat. Null = agent's own default.</summary>
public sealed record AgentSettings(int? PollSeconds, int? MaxImageSide, int? Threads, int? ContextSize, bool? Paused);

/// <summary>
/// Local receipt agents. Users pair an agent with a one-time code, choose it as their receipt reader,
/// and may share it with a community. The agent itself talks to /agent/* with its own bearer token:
/// it can only fetch scans routed to it and send back what it read. It never sees the ledger.
/// </summary>
public static class AgentEndpoints
{
    public const string TokenPrefix = "ctra_";
    private const string CodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // no 0/O, 1/I
    private static readonly JsonSerializerOptions Camel = new(JsonSerializerDefaults.Web);

    private static Task<IResult> Run(HttpContext ctx, Db db, Func<NpgsqlConnection, NpgsqlTransaction, Task<IResult>> work) =>
        Endpoints.Guard(() => db.AsUserAsync<IResult>(ctx.User.UserId(), work));

    public static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));

    public static string NormalizeCode(string code) =>
        new(code.ToUpperInvariant().Where(ch => CodeAlphabet.Contains(ch)).ToArray());

    private static string NewCode()
    {
        var chars = Enumerable.Range(0, 8).Select(_ => CodeAlphabet[RandomNumberGenerator.GetInt32(CodeAlphabet.Length)]).ToArray();
        return new string(chars, 0, 4) + "-" + new string(chars, 4, 4);
    }

    /// <summary>The agent id for a valid bearer token, or null.</summary>
    private static async Task<Guid?> AuthenticateAgentAsync(HttpContext ctx, NpgsqlDataSource data)
    {
        var header = ctx.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer " + TokenPrefix, StringComparison.Ordinal)) return null;
        var token = header["Bearer ".Length..].Trim();
        await using var cmd = data.CreateCommand("select app.agent_authenticate(@h, @v)");
        cmd.Parameters.Add(new NpgsqlParameter("h", NpgsqlDbType.Bytea) { Value = Hash(token) });
        var version = ctx.Request.Headers["X-Agent-Version"].ToString();
        cmd.Parameters.Add(new NpgsqlParameter("v", NpgsqlDbType.Text) { Value = version.Length is > 0 and <= 40 ? (object)version : DBNull.Value });
        return await cmd.ExecuteScalarAsync() as Guid?;
    }

    public static void MapAgentEndpoints(this WebApplication app)
    {
        // ---------- for users ----------
        var api = app.MapGroup("/api").RequireAuthorization();

        api.MapGet("/agents", (HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, """
                select a.id, a.name, (a.owner_id = app.current_user_id()) as mine, u.display_name as owner,
                       a.community_id as "communityId", a.created_at as "createdAt", a.last_seen_at as "lastSeenAt",
                       a.version, a.revoked_at as "revokedAt", a.settings, a.settings_version as "settingsVersion",
                       a.status, a.last_heartbeat_at as "lastHeartbeatAt",
                       (a.revoked_at is null and a.last_heartbeat_at > now() - interval '3 minutes') as online,
                       json_build_object('pending', st.pending, 'reading', st.reading, 'read24h', st.read_24h,
                                         'failed24h', st.failed_24h, 'read7d', st.read_7d, 'failed7d', st.failed_7d,
                                         'avgSeconds7d', st.avg_seconds_7d, 'lastReadAt', st.last_read_at) as stats
                from app.ocr_agents a
                join app.users u on u.id = a.owner_id
                cross join lateral app.agent_stats(a.id) st
                order by a.revoked_at nulls first, a.name
                """).RowsAsync())));

        api.MapPut("/agents/{id:guid}/settings", (Guid id, AgentSettings b, HttpContext ctx, Db db) =>
        {
            if (ValidateSettings(b) is { } problem) return Task.FromResult(Results.BadRequest(problem));
            return Run(ctx, db, async (c, t) =>
            {
                var json = JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["pollSeconds"] = b.PollSeconds, ["maxImageSide"] = b.MaxImageSide, ["threads"] = b.Threads,
                    ["contextSize"] = b.ContextSize, ["paused"] = b.Paused,
                }.Where(kv => kv.Value is not null).ToDictionary(), Camel);
                var n = await Cmd(c, t, """
                    update app.ocr_agents set settings = @s::jsonb, settings_version = settings_version + 1
                    where id = @id and revoked_at is null and owner_id = app.current_user_id()
                    """).P("s", json, NpgsqlDbType.Text).P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
                if (n > 0) await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "agent.settings", id.ToString(), b);
                return n == 0 ? Results.NotFound() : Results.NoContent();
            });
        });

        // Shows a code to type into the agent (valid 15 minutes).
        api.MapPost("/agents/pairing", (PairingBody b, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var code = NewCode();
            var expires = await Cmd(c, t, "insert into app.ocr_agent_pairings (code_hash, name) values (@h, @n) returning expires_at")
                .P("h", Hash(NormalizeCode(code)), NpgsqlDbType.Bytea).P("n", b.Name?.Trim(), NpgsqlDbType.Text).ExecuteScalarAsync();
            return Results.Ok(new { code, expiresAt = expires });
        }));

        api.MapPut("/agents/{id:guid}", (Guid id, AgentUpdateBody b, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var n = await Cmd(c, t, "update app.ocr_agents set name = @n, community_id = @c where id = @id and revoked_at is null")
                .P("n", b.Name.Trim(), NpgsqlDbType.Text).P("c", b.CommunityId, NpgsqlDbType.Uuid).P("id", id, NpgsqlDbType.Uuid)
                .ExecuteNonQueryAsync();
            if (n > 0) await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "agent.update", id.ToString(), new { b.CommunityId });
            return n == 0 ? Results.NotFound() : Results.NoContent();
        }));

        api.MapPost("/agents/{id:guid}/revoke", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var n = await Cmd(c, t, "update app.ocr_agents set revoked_at = now() where id = @id and revoked_at is null")
                .P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            if (n > 0) await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "agent.revoke", id.ToString());
            return n == 0 ? Results.NotFound() : Results.NoContent();
        }));

        api.MapGet("/preferences", (HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, """
                select coalesce(p.receipt_reader, 'server') as "receiptReader", p.receipt_agent_id as "receiptAgentId"
                from (select 1) one left join app.user_preferences p on p.user_id = app.current_user_id()
                """).RowAsync())));

        api.MapPut("/preferences", (PreferencesBody b, HttpContext ctx, Db db) =>
        {
            if (b.ReceiptReader is not ("server" or "agent")) return Task.FromResult(Results.BadRequest("receiptReader must be server or agent"));
            if (b.ReceiptReader == "agent" && b.ReceiptAgentId is null) return Task.FromResult(Results.BadRequest("Choose an agent"));
            return Run(ctx, db, async (c, t) =>
            {
                await Cmd(c, t, """
                    insert into app.user_preferences (user_id, receipt_reader, receipt_agent_id) values (app.current_user_id(), @r, @a)
                    on conflict (user_id) do update set receipt_reader = excluded.receipt_reader, receipt_agent_id = excluded.receipt_agent_id
                    """).P("r", b.ReceiptReader, NpgsqlDbType.Text).P("a", b.ReceiptAgentId, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
                return Results.NoContent();
            });
        });

        // ---------- for the agent (bearer token, no user session, no CSRF: not a browser) ----------
        var agent = app.MapGroup("/agent");

        agent.MapPost("/pair", async (AgentPairBody b, NpgsqlDataSource data) =>
        {
            var code = NormalizeCode(b.Code ?? "");
            if (code.Length != 8) return Results.BadRequest("The pairing code has 8 characters, like ABCD-2345");
            var token = TokenPrefix + Base64Url(RandomNumberGenerator.GetBytes(32));
            try
            {
                await using var cmd = data.CreateCommand("select app.agent_pair(@c, @n, @t)");
                cmd.Parameters.Add(new NpgsqlParameter("c", NpgsqlDbType.Bytea) { Value = Hash(code) });
                cmd.Parameters.Add(new NpgsqlParameter("n", NpgsqlDbType.Text) { Value = (object?)b.Name?.Trim() ?? DBNull.Value });
                cmd.Parameters.Add(new NpgsqlParameter("t", NpgsqlDbType.Bytea) { Value = Hash(token) });
                var agentId = (Guid)(await cmd.ExecuteScalarAsync())!;
                return Results.Ok(new { agentId, token });   // the token is shown once and only stored hashed
            }
            catch (PostgresException e) when (e.SqlState == PgErrors.InvalidAuthorization)
            {
                return Results.Problem("The pairing code is invalid or has expired", statusCode: StatusCodes.Status401Unauthorized);
            }
        });

        // Every minute and on state changes: the agent reports its status and gets its current settings.
        agent.MapPost("/heartbeat", async (JsonElement status, HttpContext ctx, NpgsqlDataSource data) =>
        {
            if (await AuthenticateAgentAsync(ctx, data) is not { } agentId) return Results.Unauthorized();
            var raw = status.GetRawText();
            if (status.ValueKind != JsonValueKind.Object || raw.Length > 8192) return Results.BadRequest("Status must be a small JSON object");
            await using var cmd = data.CreateCommand("select r_settings::text, r_settings_version from app.agent_heartbeat(@a, @s::jsonb)");
            cmd.Parameters.AddWithValue("a", agentId);
            cmd.Parameters.Add(new NpgsqlParameter("s", NpgsqlDbType.Text) { Value = raw });
            await using var r = await cmd.ExecuteReaderAsync();
            if (!await r.ReadAsync()) return Results.Unauthorized();
            return Results.Ok(new { settingsVersion = r.GetInt32(1), settings = JsonDocument.Parse(r.GetString(0)).RootElement.Clone() });
        });

        agent.MapGet("/jobs/next", async (HttpContext ctx, NpgsqlDataSource data) =>
        {
            if (await AuthenticateAgentAsync(ctx, data) is not { } agentId) return Results.Unauthorized();
            await using var cmd = data.CreateCommand("select r_scan_id, r_content_type, r_image from app.agent_claim(@a)");
            cmd.Parameters.AddWithValue("a", agentId);
            await using var r = await cmd.ExecuteReaderAsync();
            if (!await r.ReadAsync()) return Results.NoContent();
            return Results.Ok(new
            {
                scanId = r.GetGuid(0),
                contentType = r.GetString(1),
                image = Convert.ToBase64String(r.GetFieldValue<byte[]>(2)),
            });
        });

        agent.MapPost("/jobs/{scanId:guid}/result", async (Guid scanId, ScanResult b, HttpContext ctx, NpgsqlDataSource data) =>
        {
            if (await AuthenticateAgentAsync(ctx, data) is not { } agentId) return Results.Unauthorized();
            if (b.Lines is null || b.Lines.Length > 500) return Results.BadRequest("Lines are missing or too many");
            var json = JsonSerializer.Serialize(new
            {
                store = Trim(b.Store, 200),
                purchasedOn = b.PurchasedOn,
                totalMinor = b.TotalMinor is >= 0 ? b.TotalMinor : null,
                currency = b.Currency is { Length: 3 } cur ? cur.ToUpperInvariant() : null,
                lines = b.Lines.Where(l => !string.IsNullOrWhiteSpace(l.Text))
                    .Select(l => new { text = Trim(l.Text, 200), qty = l.Qty is > 0 ? l.Qty : 1, totalMinor = l.TotalMinor }),
            }, Camel);
            return await SubmitAsync(data, agentId, scanId, json, null);
        });

        agent.MapPost("/jobs/{scanId:guid}/error", async (Guid scanId, AgentErrorBody b, HttpContext ctx, NpgsqlDataSource data) =>
        {
            if (await AuthenticateAgentAsync(ctx, data) is not { } agentId) return Results.Unauthorized();
            return await SubmitAsync(data, agentId, scanId, null, "Local agent: " + (Trim(b.Message, 500) ?? "unknown error"));
        });
    }

    private static async Task<IResult> SubmitAsync(NpgsqlDataSource data, Guid agentId, Guid scanId, string? resultJson, string? error)
    {
        await using var cmd = data.CreateCommand("select app.agent_submit(@a, @s, @r::jsonb, @e)");
        cmd.Parameters.AddWithValue("a", agentId);
        cmd.Parameters.AddWithValue("s", scanId);
        cmd.Parameters.Add(new NpgsqlParameter("r", NpgsqlDbType.Text) { Value = (object?)resultJson ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("e", NpgsqlDbType.Text) { Value = (object?)error ?? DBNull.Value });
        return (bool)(await cmd.ExecuteScalarAsync())! ? Results.NoContent() : Results.Conflict("This scan is not leased to this agent");
    }

    public static string? ValidateSettings(AgentSettings b) => b switch
    {
        { PollSeconds: < 2 or > 300 } => "pollSeconds must be between 2 and 300",
        { MaxImageSide: < 640 or > 4000 } => "maxImageSide must be between 640 and 4000",
        { Threads: < 0 or > 128 } => "threads must be between 0 (automatic) and 128",
        { ContextSize: < 2048 or > 65536 } => "contextSize must be between 2048 and 65536",
        _ => null,
    };

    private static string? Trim(string? s, int max) =>
        string.IsNullOrWhiteSpace(s) ? null : s.Trim() is var t && t.Length > max ? t[..max] : s.Trim();

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
