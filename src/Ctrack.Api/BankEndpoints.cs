using System.Security.Cryptography;
using Ctrack.Core;
using Ctrack.Versions;
using Npgsql;
using NpgsqlTypes;
using static Ctrack.Api.Sql;

namespace Ctrack.Api;

public sealed record BankComputerBody(string? Name);
public sealed record BankAnswerBody(Guid Id, int Status, string? Answer);
public sealed record BankApplicationBody(string? ApplicationId);
public sealed record BankStartBody(string? Bank, string? Country);
public sealed record BankFinishBody(string? Code, string? State);
/// <param name="Ref">The real account, as the plugin names it.</param>
/// <param name="AccountId">The account here it is bound to.</param>
/// <param name="MatchBalance">Set the opening balance once so that the balance here is the bank's.</param>
public sealed record BankBindBody(string? Ref, Guid AccountId, DateOnly From, bool MatchBalance = false);

/// <summary>Connecting one's bank and binding real accounts to accounts here. The keys are in the plugin (src/Ctrack.BankPlugin); docs/bank-plugin.md</summary>
public static class BankEndpoints
{
    public const string Provider = "enable-banking", Page = "/settings/bank";
    public const string TokenPrefix = "ctrk_";
    private static readonly TimeSpan Pause = TimeSpan.FromHours(2);

    private static string Said(string reason) => reason switch
    {
        "application" => "Enable Banking doesn't know this application ID with this certificate. Check that you copied the ID and uploaded the certificate from here.",
        "inactive" => "The application is not active yet. In Enable Banking, activate it by linking your accounts.",
        "return-address" => "The redirect address in Enable Banking is not the one shown here. Copy it again.",
        "state" => "This approval is too old or was not started here. Start again.",
        "no-accounts" => "The bank gave no account. In Enable Banking, link the account to the application first, then approve it here.",
        "expired" => "The bank wants you to approve the access again.",
        "busy" => "The bank allows only a few requests a day. Try again later.",
        "gone" => "The key for your bank can't be opened any more. Remove the connection and set it up again.",
        "away" => "Your computer with the key doesn't answer. Is it on, and is ctrack-bank running?",
        "missing" => "The bank plugin is not running on this server.",
        "unreachable" => "Enable Banking can't be reached now. Try again in a moment.",
        _ => "The bank didn't accept this. Try again later.",
    };

    private static async Task<IResult> Run(Func<Task<IResult>> work)
    {
        try { return await Endpoints.Guard(work); }
        catch (BankPluginException e) { return Results.Conflict(Said(e.Reason)); }
    }

    private static Task<BankBox?> BoxAsync(HttpContext ctx, Db db) => db.AsUserAsync(ctx.User.UserId(), BoxAsync);

    private static async Task<BankBox?> BoxAsync(NpgsqlConnection c, NpgsqlTransaction t) =>
        await Cmd(c, t, "select box, part from app.bank_boxes where user_id = app.current_user_id()").RowAsync() is { } row ? new BankBox((Guid)row["box"]!, (byte[])row["part"]!)
        : await Cmd(c, t, "select user_id from app.bank_agents where user_id = app.current_user_id() and paired_at is not null").ExecuteScalarAsync() is Guid person ? new BankBox(Guid.Empty, [], person) : null;

    /// <summary>With the box known, or 404: something that needs a set-up connection.</summary>
    private static Task<IResult> WithBox(HttpContext ctx, Db db, Func<BankBox, Task<IResult>> work) =>
        Run(async () => await BoxAsync(ctx, db) is { } box ? await work(box) : Results.NotFound());

    /// <summary>Takes the person's part of the key out of the database: from then on nobody can open their box. Their own computer learns that it is
    /// disconnected when it asks next; it then ends the approvals and deletes the key itself.</summary>
    internal static async Task<BankBox?> TakeBoxAsync(NpgsqlConnection c, NpgsqlTransaction t)
    {
        await Cmd(c, t, "delete from app.bank_agents where user_id = app.current_user_id()").ExecuteNonQueryAsync();
        var box = await BoxAsync(c, t);
        if (box is not null) await Cmd(c, t, "delete from app.bank_boxes where user_id = app.current_user_id()").ExecuteNonQueryAsync();
        return box;
    }

    /// <summary>Ends the approvals at the bank and deletes the file. If that doesn't work now, what is left can't be opened and the approvals run out.</summary>
    internal static async Task DestroyAsync(BankPlugin plugin, BankBox? box)
    {
        if (box is null) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await plugin.DeleteAsync(box, limit.Token); }
        catch (Exception e) when (e is BankPluginException or OperationCanceledException) { /* see above */ }
    }

    private static Task<List<Dictionary<string, object?>>> BoundAsync(NpgsqlConnection c, NpgsqlTransaction t) => Cmd(c, t, """
        select id, account_id as "accountId", status, last_error as problem, last_sync_at as "lastSyncAt", next_sync_at as "nextSyncAt", consent_expires_at as "validUntil", import_from as "from",
               bank_ref as ref, bank_name as bank, bank_account as number, bank_balance_minor as "balanceMinor", bank_balance_at as "balanceAt"
        from app.integration_connections where user_id = app.current_user_id() and bank_ref is not null order by bank_name, bank_account, id
        """).RowsAsync();

    private static string ReturnTo(HttpContext ctx, IConfiguration config) =>
        config["Auth:Domain"] is { Length: > 0 } domain ? $"https://{domain}{Page}" : $"{ctx.Request.Scheme}://{ctx.Request.Host}{Page}";

    public static void MapBankEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api/bank").RequireAuthorization();

        api.MapGet("", (HttpContext ctx, Db db, BankPlugin plugin, IConfiguration config, Compatibility rules) => Run(async () =>
        {
            var there = await plugin.IsThereAsync(ctx.RequestAborted);
            var (box, bound, computer) = await db.AsUserAsync(ctx.User.UserId(), async (c, t) => (await BoxAsync(c, t), await BoundAsync(c, t), await Cmd(c, t, """
                select name, version, ready, paired_at as "pairedAt", last_seen_at as "lastSeenAt", coalesce(last_seen_at > now() - interval '90 seconds', false) as online
                from app.bank_agents where user_id = app.current_user_id() and paired_at is not null
                """).RowsAsync()));
            var own = computer.WithFit(rules, Compatibility.BankAgent).FirstOrDefault();
            BankStatus? status = null;
            string? problem = null;
            if (box is not null && (own is null ? there : own["online"] is true))
                try { status = await plugin.StatusAsync(box, ctx.RequestAborted); }
                catch (BankPluginException e) { problem = Said(e.Reason); }
            return Results.Ok(new { there, started = box is not null, ready = status?.ApplicationId is not null || own?["ready"] is true, computer = own, applicationId = status?.ApplicationId, returnTo = ReturnTo(ctx, config), problem,
                found = status?.Accounts ?? [], bound });
        }));

        // For the page of accounts: without asking the plugin.
        api.MapGet("/bindings", (HttpContext ctx, Db db) => Run(async () => Results.Ok(await db.AsUserAsync(ctx.User.UserId(), BoundAsync))));

        // The key pair is made in the plugin; what comes back is the certificate, which is no secret.
        api.MapPost("/key", (HttpContext ctx, Db db, BankPlugin plugin) => Run(async () =>
        {
            if (await BoxAsync(ctx, db) is not null) return Results.NoContent();
            await db.AsUserAsync(ctx.User.UserId(), (c, t) => Cmd(c, t, "delete from app.bank_agents where user_id = app.current_user_id() and paired_at is null").ExecuteNonQueryAsync()); // a code that wasn't used
            var part = RandomNumberGenerator.GetBytes(32);
            var box = new BankBox(await plugin.CreateAsync(part, ctx.RequestAborted), part);
            var me = ctx.User.UserId();
            var saved = await db.AsUserAsync(me, async (c, t) =>
            {
                var n = await Cmd(c, t, "insert into app.bank_boxes (box, part) values (@box, @part) on conflict (user_id) do nothing").P("box", box.Id, NpgsqlDbType.Uuid).P("part", part, NpgsqlDbType.Bytea).ExecuteNonQueryAsync();
                if (n == 1) await Audit.WriteAsync(c, t, "user", me.ToString(), "bank.key", me.ToString());
                return n == 1;
            });
            if (!saved) await DestroyAsync(plugin, box); // pressed twice
            return Results.NoContent();
        }));

        // The other place for the key: one's own computer. The code is for the program there, which makes the key itself.
        api.MapPost("/computer", (BankComputerBody b, HttpContext ctx, Db db) => Run(() => db.AsUserAsync<IResult>(ctx.User.UserId(), async (c, t) =>
        {
            if (await BoxAsync(c, t) is not null) return Results.Conflict("There is a bank connection already. Remove it first.");
            await Cmd(c, t, "delete from app.bank_agents where user_id = app.current_user_id()").ExecuteNonQueryAsync();
            var code = PairingCode.New();
            var expires = await Cmd(c, t, "insert into app.bank_agents (code_hash, code_expires_at, name) values (@h, now() + interval '15 minutes', @n) returning code_expires_at")
                .P("h", PairingCode.Hash(PairingCode.Normalize(code)), NpgsqlDbType.Bytea).P("n", b.Name?.Trim(), NpgsqlDbType.Text).ExecuteScalarAsync();
            return Results.Ok(new { code, expiresAt = expires });
        })));

        api.MapGet("/certificate", (HttpContext ctx, Db db, BankPlugin plugin) => WithBox(ctx, db, async box =>
            Results.File(System.Text.Encoding.ASCII.GetBytes((await plugin.StatusAsync(box, ctx.RequestAborted)).Certificate), "application/x-pem-file", "ctrack-bank-certificate.pem")));

        api.MapPost("/application", (BankApplicationBody b, HttpContext ctx, Db db, BankPlugin plugin, IConfiguration config) => WithBox(ctx, db, async box =>
        {
            if (!Guid.TryParse(b.ApplicationId?.Trim(), out var id)) return Results.BadRequest("This is not an application ID. It looks like 12345678-1234-1234-1234-123456789abc.");
            await plugin.ApplicationAsync(box, id.ToString(), ReturnTo(ctx, config), ctx.RequestAborted);
            if (box.Computer is { } person) await db.AsUserAsync(person, (c, t) => Cmd(c, t, "update app.bank_agents set ready = true where user_id = app.current_user_id()").ExecuteNonQueryAsync());
            return Results.NoContent();
        }));

        api.MapGet("/banks", (string country, HttpContext ctx, Db db, BankPlugin plugin) => WithBox(ctx, db, async box =>
            country.Length == 2 && country.All(char.IsAsciiLetterUpper) ? Results.Ok(await plugin.BanksAsync(box, country, ctx.RequestAborted)) : Results.BadRequest("Choose a country")));

        api.MapPost("/start", (BankStartBody b, HttpContext ctx, Db db, BankPlugin plugin, IConfiguration config) => WithBox(ctx, db, async box =>
        {
            if (b.Bank is not { Length: > 0 and <= 200 } || b.Country is not { Length: 2 }) return Results.BadRequest("Choose a bank");
            var language = await db.AsUserAsync(ctx.User.UserId(), async (c, t) => await Cmd(c, t, "select coalesce((select p.language from app.user_preferences p where p.user_id = app.current_user_id()), s.language) from app.system_settings s").ExecuteScalarAsync() as string);
            return Results.Ok(new { url = await plugin.StartAsync(box, b.Bank, b.Country, ReturnTo(ctx, config), language ?? "en", ctx.RequestAborted) });
        }));

        // Back from the bank. Accounts that are bound already go on where they stopped.
        api.MapPost("/finish", (BankFinishBody b, HttpContext ctx, Db db, BankPlugin plugin) => WithBox(ctx, db, async box =>
        {
            var got = await plugin.FinishAsync(box, b.Code ?? "", b.State ?? "", ctx.RequestAborted);
            var me = ctx.User.UserId();
            var renewed = await db.AsUserAsync(me, async (c, t) =>
            {
                var n = 0;
                foreach (var a in got)
                    n += await Cmd(c, t, "update app.integration_connections set status = 'active', last_error = null, next_sync_at = now(), consent_expires_at = @until where user_id = app.current_user_id() and provider = @p and bank_ref = @ref and account_id is not null")
                        .P("until", a.ValidUntil.ToUniversalTime(), NpgsqlDbType.TimestampTz).P("p", Provider, NpgsqlDbType.Text).P("ref", a.Ref, NpgsqlDbType.Text).ExecuteNonQueryAsync();
                await Audit.WriteAsync(c, t, "user", me.ToString(), "bank.approve", me.ToString());
                return n;
            });
            return Results.Ok(new { found = got.Count, renewed });
        }));

        // The binding: one real account, one account here.
        api.MapPost("/bindings", (BankBindBody b, HttpContext ctx, Db db, BankPlugin plugin) => WithBox(ctx, db, async box =>
        {
            if (b.From > DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1) || b.From.Year < 2000) return Results.BadRequest("Choose a day until today");
            if ((await plugin.StatusAsync(box, ctx.RequestAborted)).Accounts.Find(a => a.Ref == b.Ref) is not { } real) return Results.NotFound();
            var me = ctx.User.UserId();
            try
            {
                return await db.AsUserAsync<IResult>(me, async (c, t) =>
                {
                    var here = await Cmd(c, t, "select currency::text as currency, type, app.member_role(id) as role from app.accounts where id = @id and not archived").P("id", b.AccountId, NpgsqlDbType.Uuid).RowAsync();
                    if (here is null) return Results.NotFound();
                    if (here["role"] is not ("owner" or "manager" or "contributor")) return Results.StatusCode(StatusCodes.Status403Forbidden);
                    if (here["type"] is "loan") return Results.BadRequest("A loan has its own plan and can't be bound to a bank account");
                    if (real.Currency.Length == 3 && real.Currency != (string)here["currency"]!) return Results.BadRequest("The two accounts have different currencies");
                    // Bound to another account before: the same connection, from the start.
                    await Cmd(c, t, "delete from app.integration_connections where user_id = app.current_user_id() and provider = @p and bank_ref = @ref").P("p", Provider, NpgsqlDbType.Text).P("ref", real.Ref, NpgsqlDbType.Text).ExecuteNonQueryAsync();
                    var id = await Cmd(c, t, """
                        insert into app.integration_connections (user_id, account_id, provider, status, bank_ref, bank_name, bank_account, import_from, next_sync_at, consent_expires_at, match_balance)
                        values (app.current_user_id(), @account, @p, 'active', @ref, @bank, @number, @from, now(), @until, @match) returning id
                        """).P("account", b.AccountId, NpgsqlDbType.Uuid).P("p", Provider, NpgsqlDbType.Text).P("ref", real.Ref, NpgsqlDbType.Text).P("bank", real.Bank, NpgsqlDbType.Text)
                        .P("number", real.Iban, NpgsqlDbType.Text).P("from", b.From, NpgsqlDbType.Date).P("until", real.ValidUntil.ToUniversalTime(), NpgsqlDbType.TimestampTz)
                        .P("match", b.MatchBalance && here["role"] is "owner", NpgsqlDbType.Boolean).ExecuteScalarAsync();
                    await Audit.WriteAsync(c, t, "user", me.ToString(), "bank.bind", b.AccountId.ToString());
                    return Results.Ok(new { id });
                });
            }
            catch (PostgresException e) when (e.SqlState == PgErrors.UniqueViolation) { return Results.Conflict("This account is bound to a bank account already"); }
        }));

        api.MapPost("/bindings/{id:guid}/update", (Guid id, HttpContext ctx, Db db) => Run(() => db.AsUserAsync<IResult>(ctx.User.UserId(), async (c, t) =>
        {
            var row = await Cmd(c, t, "select last_sync_at as last, last_error as problem, status from app.integration_connections where id = @id and bank_ref is not null for update").P("id", id, NpgsqlDbType.Uuid).RowAsync();
            if (row is null) return Results.NotFound();
            if (row["status"] is not ("active" or "pending")) return Results.Conflict(Said("expired"));
            if (row["problem"] is "busy" || row["last"] is DateTime last && DateTime.UtcNow - last < Pause) return Results.Conflict(Said("busy"));
            await Cmd(c, t, "update app.integration_connections set next_sync_at = now() where id = @id").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            return Results.NoContent();
        })));

        api.MapPost("/bindings/{id:guid}/match", (Guid id, HttpContext ctx, Db db) => Run(() => db.AsUserAsync<IResult>(ctx.User.UserId(), async (c, t) =>
        {
            if (await Cmd(c, t, "select app.match_bank_balance(@id)").P("id", id, NpgsqlDbType.Uuid).ExecuteScalarAsync() is not true) return Results.NotFound();
            await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "account.opening", id.ToString());
            return Results.NoContent();
        })));

        // The entries stay. The approval at the bank ends when no other account needs it.
        api.MapDelete("/bindings/{id:guid}", (Guid id, HttpContext ctx, Db db, BankPlugin plugin) => Run(async () =>
        {
            var gone = await db.AsUserAsync(ctx.User.UserId(), async (c, t) =>
            {
                var bank = await Cmd(c, t, "delete from app.integration_connections where id = @id and bank_ref is not null returning bank_ref").P("id", id, NpgsqlDbType.Uuid).ExecuteScalarAsync() as string;
                if (bank is not null) await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "bank.unbind", id.ToString());
                return (Ref: bank, Box: bank is null ? null : await BoxAsync(c, t));
            });
            if (gone.Ref is null) return Results.NotFound();
            if (gone.Box is not null) try { await plugin.ForgetAsync(gone.Box, gone.Ref, ctx.RequestAborted); } catch (BankPluginException) { /* nothing reads it any more, and the approval runs out */ }
            return Results.NoContent();
        }));

        // All of it, with the key.
        api.MapDelete("", (HttpContext ctx, Db db, BankPlugin plugin) => Run(async () =>
        {
            var me = ctx.User.UserId();
            var box = await db.AsUserAsync(me, async (c, t) =>
            {
                await Cmd(c, t, "delete from app.integration_connections where user_id = app.current_user_id() and provider = @p").P("p", Provider, NpgsqlDbType.Text).ExecuteNonQueryAsync();
                await Audit.WriteAsync(c, t, "user", me.ToString(), "bank.remove", me.ToString());
                return await TakeBoxAsync(c, t);
            });
            await DestroyAsync(plugin, box);
            return Results.NoContent();
        }));

        // ---------- for the program on a person's computer (bearer token, no user session) ----------
        var agent = app.MapGroup("/agent/bank");

        agent.MapPost("/pair", async (AgentPairBody b, HttpContext ctx, NpgsqlDataSource data, Compatibility rules) =>
        {
            if (VersionEndpoints.TooOld(ctx, rules, Compatibility.BankAgent) is { } tooOld) return tooOld; // before the code is used up
            var code = PairingCode.Normalize(b.Code ?? "");
            if (code.Length != 8) return Results.BadRequest("The pairing code has 8 characters, like ABCD-2345");
            var token = TokenPrefix + AgentEndpoints.Base64Url(RandomNumberGenerator.GetBytes(32));
            await using var cmd = data.CreateCommand("select app.bank_agent_pair(@c, @t, @n)");
            cmd.Parameters.AddWithValue("c", PairingCode.Hash(code));
            cmd.Parameters.AddWithValue("t", PairingCode.Hash(token));
            cmd.Parameters.Add(new NpgsqlParameter("n", NpgsqlDbType.Text) { Value = (object?)b.Name?.Trim() ?? DBNull.Value });
            return await cmd.ExecuteScalarAsync() is true ? Results.Ok(new { token }) // shown once, stored hashed
                : Results.Problem("The pairing code is invalid or has expired", statusCode: StatusCodes.Status401Unauthorized);
        });

        // Held open until there is a question, or half a minute: so an answer comes at once and nothing listens at home.
        agent.MapPost("/next", async (HttpContext ctx, NpgsqlDataSource data, Compatibility rules, IConfiguration config) =>
        {
            if (TokenOf(ctx) is not { } token) return Results.Unauthorized();
            var version = ctx.Request.Headers["X-Agent-Version"].ToString();
            await using (var seen = data.CreateCommand("select r_active from app.bank_agent_seen(@t, @v)"))
            {
                seen.Parameters.AddWithValue("t", token);
                seen.Parameters.Add(new NpgsqlParameter("v", NpgsqlDbType.Text) { Value = version.Length is > 0 and <= 40 ? version : DBNull.Value });
                // Gone for good: the program deletes its key then. An account that is switched off can come back, so that is another answer.
                if (await seen.ExecuteScalarAsync(ctx.RequestAborted) is not bool active) return Results.Json(new { error = "disconnected" }, statusCode: StatusCodes.Status401Unauthorized);
                if (!active) return Results.StatusCode(StatusCodes.Status403Forbidden);
            }
            VersionEndpoints.SayBuild(ctx);
            if (VersionEndpoints.TooOld(ctx, rules, Compatibility.BankAgent) is { } tooOld) return tooOld;
            ctx.Response.Headers.CacheControl = "no-store";
            for (var until = DateTime.UtcNow.AddSeconds(config.GetValue("Bank:HoldSeconds", 25)); ;)
            {
                await using (var next = data.CreateCommand("select r_id, r_what, r_body from app.bank_agent_next(@t)"))
                {
                    next.Parameters.AddWithValue("t", token);
                    await using var r = await next.ExecuteReaderAsync(ctx.RequestAborted);
                    if (await r.ReadAsync(ctx.RequestAborted)) return Results.Ok(new { id = r.GetGuid(0), what = r.GetString(1), body = System.Text.Json.JsonDocument.Parse(r.GetString(2)).RootElement.Clone() });
                }
                if (DateTime.UtcNow >= until) return Results.NoContent();
                await Task.Delay(700, ctx.RequestAborted);
            }
        });

        agent.MapPost("/answer", async (BankAnswerBody b, HttpContext ctx, NpgsqlDataSource data) =>
        {
            if (TokenOf(ctx) is not { } token) return Results.Unauthorized();
            if (b.Status is < 200 or > 599 || b.Answer?.Contains('\0') == true) return Results.BadRequest();
            await using var cmd = data.CreateCommand("select app.bank_agent_answer(@t, @i, @s, @a)");
            cmd.Parameters.AddWithValue("t", token);
            cmd.Parameters.AddWithValue("i", b.Id);
            cmd.Parameters.AddWithValue("s", b.Status);
            cmd.Parameters.Add(new NpgsqlParameter("a", NpgsqlDbType.Text) { Value = (object?)b.Answer ?? DBNull.Value });
            await cmd.ExecuteScalarAsync(); // nobody waits any more: then it is simply not used
            return Results.NoContent();
        }).WithMetadata(new BodyLimit(20_000_000));
    }

    private static byte[]? TokenOf(HttpContext ctx) =>
        ctx.Request.Headers.Authorization.ToString() is var h && h.StartsWith("Bearer " + TokenPrefix, StringComparison.Ordinal) && h.Length < 200 ? PairingCode.Hash(h["Bearer ".Length..].Trim()) : null;
}
