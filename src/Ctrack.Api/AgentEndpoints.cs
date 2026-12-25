using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ctrack.Core;
using Ctrack.Versions;
using Npgsql;
using NpgsqlTypes;
using static Ctrack.Api.Sql;

namespace Ctrack.Api;

public sealed record PairingBody(string? Name);
public sealed record AgentUpdateBody(string Name, Guid? CommunityId);
/// <param name="Bar">Four of the app's pages, like /shopping, for the bottom of the screen on a phone. Null: the usual ones.</param>
public sealed record PhoneBarBody(string[]? Bar);
public sealed record PreferencesBody(string ReceiptReader, Guid? ReceiptAgentId);
/// <summary>The user's own defaults. Null follows the system setting the admin chose.</summary>
/// <param name="DefaultVisibility">by_account (as each account is set), account or amount_only.</param>
/// <param name="Locale">How numbers and dates look, like sl-SI, or "browser".</param>
public sealed record DefaultsBody(string? DefaultCurrency, string? DefaultVisibility, Guid? DefaultAccountId, Guid? DefaultCommunityId,
    bool? LedgerShowsAll, string? Locale, bool KeepReceipts = false, string? Language = null);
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
    private static readonly JsonSerializerOptions Camel = new(JsonSerializerDefaults.Web);

    private static Task<IResult> Run(HttpContext ctx, Db db, Func<NpgsqlConnection, NpgsqlTransaction, Task<IResult>> work) =>
        Endpoints.Guard(() => db.AsUserAsync<IResult>(ctx.User.UserId(), work));

    public static byte[] Hash(string value) => PairingCode.Hash(value);
    public static string NormalizeCode(string code) => PairingCode.Normalize(code);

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
        if (await cmd.ExecuteScalarAsync() is not Guid agent) return null;
        VersionEndpoints.SayBuild(ctx);
        return agent;
    }

    public static void MapAgentEndpoints(this WebApplication app)
    {
        // ---------- for users ----------
        var api = app.MapGroup("/api").RequireAuthorization();

        api.MapGet("/agents", (HttpContext ctx, Db db, Compatibility rules) => Run(ctx, db, async (c, t) =>
            Results.Ok((await Cmd(c, t, """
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
                """).RowsAsync()).WithFit(rules, Compatibility.OcrAgent))));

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
            var code = PairingCode.New();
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

        // A revoked one goes from the list, with its statistics. What it read stays: receipts only forget who read them.
        api.MapDelete("/agents/{id:guid}", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var n = await Cmd(c, t, "delete from app.ocr_agents where id = @id and revoked_at is not null").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            if (n > 0) await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "agent.delete", id.ToString());
            return n == 0 ? Results.NotFound() : Results.NoContent();
        }));

        // What applies (the user's own choice, else the system's), and both levels apart for the settings page.
        api.MapGet("/preferences", (HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var system = (await Cmd(c, t, """
                select default_currency::text as "defaultCurrency", default_visibility as "defaultVisibility", ledger_shows_all as "ledgerShowsAll", locale,
                       language, language_forced as "languageForced"
                from app.system_settings
                """).RowAsync())!;
            var own = (await Cmd(c, t, """
                select p.default_currency::text as "defaultCurrency", p.default_visibility as "defaultVisibility", p.ledger_shows_all as "ledgerShowsAll", p.locale, p.language,
                       coalesce(p.receipt_reader, 'server') as reader, p.receipt_agent_id as agent, coalesce(p.keep_receipts, false) as keep, p.phone_bar as bar,
                       case when app.member_role(p.default_account_id) is not null then p.default_account_id end as account,
                       case when app.community_role(p.default_community_id) in ('owner', 'admin', 'member') then p.default_community_id end as community
                from (select 1) one left join app.user_preferences p on p.user_id = app.current_user_id()
                """).RowAsync())!;
            object? Applies(string key) => own[key] ?? system[key];
            return Results.Ok(new
            {
                receiptReader = own["reader"], receiptAgentId = own["agent"], keepReceipts = own["keep"], phoneBar = own["bar"],
                defaultAccountId = own["account"], defaultCommunityId = own["community"],
                defaultCurrency = Applies("defaultCurrency"),
                defaultVisibility = Applies("defaultVisibility") is "by_account" ? null : Applies("defaultVisibility"),
                ledgerShowsAll = Applies("ledgerShowsAll"),
                locale = Applies("locale") is "browser" ? null : Applies("locale"),
                language = system["languageForced"] is true ? system["language"] : Applies("language"),
                own = new { defaultCurrency = own["defaultCurrency"], defaultVisibility = own["defaultVisibility"], ledgerShowsAll = own["ledgerShowsAll"], locale = own["locale"], language = own["language"] },
                system,
            });
        }));

        api.MapGet("/currencies", (HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, "select code::text as code, name, type, decimals from app.currencies where active order by code").RowsAsync())));

        api.MapPut("/preferences", (PreferencesBody b, HttpContext ctx, Db db) =>
        {
            if (b.ReceiptReader is not ("server" or "agent")) return Task.FromResult(Results.BadRequest("receiptReader must be server or agent"));
            if (b.ReceiptReader == "agent" && b.ReceiptAgentId is null) return Task.FromResult(Results.BadRequest("Select an agent"));
            return Run(ctx, db, async (c, t) =>
            {
                await Cmd(c, t, """
                    insert into app.user_preferences (user_id, receipt_reader, receipt_agent_id) values (app.current_user_id(), @r, @a)
                    on conflict (user_id) do update set receipt_reader = excluded.receipt_reader, receipt_agent_id = excluded.receipt_agent_id
                    """).P("r", b.ReceiptReader, NpgsqlDbType.Text).P("a", b.ReceiptAgentId, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
                return Results.NoContent();
            });
        });

        api.MapPut("/preferences/phone-bar", (PhoneBarBody b, HttpContext ctx, Db db) =>
        {
            if (b.Bar is { } bar && (bar.Length != 4 || bar.Distinct().Count() != 4 || bar.Any(p => p is null || p.Length > 40 || !p.StartsWith('/') || !p.All(ch => ch is '/' or '-' || char.IsAsciiLetterLower(ch)))))
                return Task.FromResult(Results.BadRequest("Select four different pages"));
            return Run(ctx, db, async (c, t) =>
            {
                await Cmd(c, t, """
                    insert into app.user_preferences (user_id, phone_bar) values (app.current_user_id(), @bar)
                    on conflict (user_id) do update set phone_bar = excluded.phone_bar
                    """).P("bar", b.Bar, NpgsqlDbType.Array | NpgsqlDbType.Text).ExecuteNonQueryAsync();
                return Results.NoContent();
            });
        });

        api.MapPut("/preferences/defaults", (DefaultsBody b, HttpContext ctx, Db db) =>
        {
            var currency = b.DefaultCurrency?.Trim().ToUpperInvariant();
            if (b.DefaultVisibility is not (null or "by_account" or "account" or "amount_only")) return Task.FromResult(Results.BadRequest("Unknown visibility"));
            if (b.Locale is { } l && l != "browser" && (l.Length != 5 || l[2] != '-' || !l[..2].All(char.IsAsciiLetterLower) || !l[3..].All(char.IsAsciiLetterUpper)))
                return Task.FromResult(Results.BadRequest("Format must look like sl-SI"));
            if (b.Language is { } lang && lang != "browser" && (lang.Length != 2 || !lang.All(char.IsAsciiLetterLower)))
                return Task.FromResult(Results.BadRequest("The language must be a two-letter code, e.g. sl"));
            return Run(ctx, db, async (c, t) =>
            {
                // Only accounts the user belongs to, and communities they may add something to.
                var known = await Cmd(c, t, """
                    select (@account is null or app.member_role(@account) is not null) and (@community is null or coalesce(app.community_role(@community) in ('owner', 'admin', 'member'), false))
                    """).P("account", b.DefaultAccountId, NpgsqlDbType.Uuid).P("community", b.DefaultCommunityId, NpgsqlDbType.Uuid).ExecuteScalarAsync();
                if (known is not true) return Results.BadRequest("Select one of your own accounts and communities");
                if (currency is not null && await Cmd(c, t, "select 1 from app.currencies where code = @code and active").P("code", currency, NpgsqlDbType.Text).ExecuteScalarAsync() is null)
                    return Results.BadRequest("Select a currency from the list");
                await Cmd(c, t, """
                    insert into app.user_preferences (user_id, default_currency, default_visibility, default_account_id, default_community_id, ledger_shows_all, locale, keep_receipts, language)
                    values (app.current_user_id(), @currency, @vis, @account, @community, @all, @locale, @keep, @language)
                    on conflict (user_id) do update set default_currency = excluded.default_currency, default_visibility = excluded.default_visibility,
                      default_account_id = excluded.default_account_id, default_community_id = excluded.default_community_id,
                      ledger_shows_all = excluded.ledger_shows_all, locale = excluded.locale, keep_receipts = excluded.keep_receipts, language = excluded.language
                    """)
                    .P("currency", currency, NpgsqlDbType.Text).P("vis", b.DefaultVisibility, NpgsqlDbType.Text)
                    .P("account", b.DefaultAccountId, NpgsqlDbType.Uuid).P("community", b.DefaultCommunityId, NpgsqlDbType.Uuid)
                    .P("all", b.LedgerShowsAll, NpgsqlDbType.Boolean).P("locale", b.Locale, NpgsqlDbType.Text).P("keep", b.KeepReceipts, NpgsqlDbType.Boolean).P("language", b.Language, NpgsqlDbType.Text).ExecuteNonQueryAsync();
                return Results.NoContent();
            });
        });

        // ---------- for the agent (bearer token, no user session, no CSRF: not a browser) ----------
        var agent = app.MapGroup("/agent");

        agent.MapPost("/pair", async (AgentPairBody b, HttpContext ctx, NpgsqlDataSource data, Compatibility rules) =>
        {
            if (VersionEndpoints.TooOld(ctx, rules, Compatibility.OcrAgent) is { } tooOld) return tooOld; // before the code is used up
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
        agent.MapPost("/heartbeat", async (JsonElement status, HttpContext ctx, NpgsqlDataSource data, Compatibility rules) =>
        {
            if (await AuthenticateAgentAsync(ctx, data) is not { } agentId) return Results.Unauthorized();
            var raw = status.GetRawText();
            if (status.ValueKind != JsonValueKind.Object || raw.Length > 8192) return Results.BadRequest("Status must be a small JSON object");
            await using var cmd = data.CreateCommand("select r_settings::text, r_settings_version from app.agent_heartbeat(@a, @s::jsonb)");
            cmd.Parameters.AddWithValue("a", agentId);
            cmd.Parameters.Add(new NpgsqlParameter("s", NpgsqlDbType.Text) { Value = raw });
            await using var r = await cmd.ExecuteReaderAsync();
            if (!await r.ReadAsync()) return Results.Unauthorized();
            // Written down first, so that its owner sees in the app that it is there and too old.
            if (VersionEndpoints.TooOld(ctx, rules, Compatibility.OcrAgent) is { } tooOld) return tooOld;
            return Results.Ok(new { settingsVersion = r.GetInt32(1), settings = JsonDocument.Parse(r.GetString(0)).RootElement.Clone() });
        });

        agent.MapGet("/jobs/next", async (HttpContext ctx, NpgsqlDataSource data, Compatibility rules) =>
        {
            if (await AuthenticateAgentAsync(ctx, data) is not { } agentId) return Results.Unauthorized();
            if (VersionEndpoints.TooOld(ctx, rules, Compatibility.OcrAgent) is { } tooOld) return tooOld; // the receipts go on waiting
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

        // From a program of any age, here and below: a receipt that was read before the server was updated still counts.
        agent.MapPost("/jobs/{scanId:guid}/result", async (Guid scanId, ScanResult b, HttpContext ctx, NpgsqlDataSource data) =>
        {
            if (await AuthenticateAgentAsync(ctx, data) is not { } agentId) return Results.Unauthorized();
            if (b.Lines is null || b.Lines.Length > 500) return Results.BadRequest("The number of lines is not valid");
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

    internal static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
