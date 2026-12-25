using Ctrack.Core;
using Ctrack.Plugins;
using Npgsql;
using NpgsqlTypes;
using static Ctrack.Api.Sql;

namespace Ctrack.Api;

/// <param name="AccountId">The account here it is bound to.</param>
/// <param name="From">Nothing before that day is entered.</param>
/// <param name="MatchBalance">Set the opening balance once so that the balance here is the source's.</param>
public sealed record SourceBindBody(Guid AccountId, DateOnly From, bool MatchBalance = false);

/// <param name="Action">same (as EntryId), transfer (EntryId is its other half), new, or leave (not entered).</param>
/// <param name="AmountMinor">For a payment in another currency: what left or reached the account.</param>
public sealed record SourceLineBody(string? Action, Guid? EntryId = null, long? AmountMinor = null);

/// <summary>Real accounts that plugins can read, and binding each to one account here. The same for every plugin that may enter payments. docs/plugins.md</summary>
public static class SourceEndpoints
{
    private static readonly TimeSpan Pause = TimeSpan.FromHours(2);

    /// <summary>What a plugin can read now. A source that is bound already goes on where it stopped.</summary>
    internal static async Task FoundAsync(NpgsqlConnection c, NpgsqlTransaction t, string plugin, Guid me, List<Source> sources)
    {
        foreach (var s in sources)
            await Cmd(c, t, """
                insert into app.integration_connections (user_id, provider, plugin, status, source_ref, source_name, source_number, source_currency, consent_expires_at)
                values (app.current_user_id(), @p, @p, 'active', @ref, @name, @number, @currency, @until)
                on conflict (user_id, plugin, source_ref) where plugin is not null do update set status = 'active', last_error = null, source_name = excluded.source_name, source_number = excluded.source_number,
                  source_currency = excluded.source_currency, consent_expires_at = excluded.consent_expires_at, next_sync_at = case when app.integration_connections.account_id is not null then now() end
                """).P("p", plugin, NpgsqlDbType.Text).P("ref", s.Ref, NpgsqlDbType.Text).P("name", s.Name, NpgsqlDbType.Text).P("number", s.Number, NpgsqlDbType.Text).P("currency", s.Currency, NpgsqlDbType.Text)
                .P("until", s.ValidUntil?.ToUniversalTime(), NpgsqlDbType.TimestampTz).ExecuteNonQueryAsync();
        await Audit.WriteAsync(c, t, "user", me.ToString(), "source.found", plugin);
    }

    public static void MapSourceEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api/sources").RequireAuthorization();
        static Task<IResult> Run(HttpContext ctx, Db db, Func<NpgsqlConnection, NpgsqlTransaction, Task<IResult>> work) => Endpoints.Guard(() => db.AsUserAsync(ctx.User.UserId(), work));

        // Without asking the plugin.
        api.MapGet("", (HttpContext ctx, Db db) => Run(ctx, db, async (c, t) => Results.Ok(await Cmd(c, t, """
            select id, plugin, account_id as "accountId", status, last_error as problem, last_sync_at as "lastSyncAt", consent_expires_at as "validUntil", import_from as "from",
                   source_name as name, source_number as number, source_currency as currency, source_balance_minor as "balanceMinor", source_balance_at as "balanceAt", source_balance_on as "balanceOn",
                   app.balance_on(account_id, source_balance_on) as "hereMinor", (select count(*) from app.import_staging s where s.connection_id = c.id and s.status = 'ask') as waiting
            from app.integration_connections c where user_id = app.current_user_id() and plugin is not null order by source_name, source_number, id
            """).RowsAsync())));

        api.MapPut("/{id:guid}/account", async (Guid id, SourceBindBody b, HttpContext ctx, Db db) =>
        {
            if (b.From > DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1) || b.From.Year < 2000) return Results.BadRequest("Select a date no later than today");
            try
            {
                return await Run(ctx, db, async (c, t) =>
                {
                    var source = await Cmd(c, t, "select account_id, source_currency from app.integration_connections where id = @id and user_id = app.current_user_id() and plugin is not null for update").P("id", id, NpgsqlDbType.Uuid).RowAsync();
                    var here = await Cmd(c, t, "select currency::text as currency, type, app.member_role(id) as role from app.accounts where id = @id and not archived").P("id", b.AccountId, NpgsqlDbType.Uuid).RowAsync();
                    if (source is null || here is null) return Results.NotFound();
                    if (source["account_id"] is not null) return Results.Conflict("Disconnect it first");
                    if (here["role"] is not ("owner" or "manager" or "contributor")) return Results.StatusCode(StatusCodes.Status403Forbidden);
                    if (here["type"] is "loan") return Results.BadRequest("A loan has its own repayment plan and cannot be connected to a bank account");
                    if (source["source_currency"] is string currency && currency != (string)here["currency"]!) return Results.BadRequest("The two accounts have different currencies");
                    await Cmd(c, t, "update app.integration_connections set account_id = @a, import_from = @from, next_sync_at = now(), match_balance = @match where id = @id")
                        .P("id", id, NpgsqlDbType.Uuid).P("a", b.AccountId, NpgsqlDbType.Uuid).P("from", b.From, NpgsqlDbType.Date).P("match", b.MatchBalance && here["role"] is "owner", NpgsqlDbType.Boolean).ExecuteNonQueryAsync();
                    await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "source.bind", b.AccountId.ToString());
                    return Results.NoContent();
                });
            }
            catch (PostgresException e) when (e.SqlState == PgErrors.UniqueViolation) { return Results.Conflict("This account already receives payments from another source"); }
        });

        // The entries stay. A new row, so that nothing of the old binding is left; what is in an account already is known there by its reference.
        api.MapDelete("/{id:guid}/account", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var n = await Cmd(c, t, """
                with old as (delete from app.integration_connections where id = @id and user_id = app.current_user_id() and plugin is not null and account_id is not null returning *)
                select provider, plugin, status, source_ref, source_name, source_number, source_currency, consent_expires_at from old
                """).P("id", id, NpgsqlDbType.Uuid).RowAsync();
            if (n is null) return Results.NotFound();
            await Cmd(c, t, """
                insert into app.integration_connections (user_id, provider, plugin, status, source_ref, source_name, source_number, source_currency, consent_expires_at)
                values (app.current_user_id(), @p, @p, @s, @ref, @name, @number, @currency, @until)
                """).P("p", n["plugin"], NpgsqlDbType.Text).P("s", n["status"], NpgsqlDbType.Text).P("ref", n["source_ref"], NpgsqlDbType.Text).P("name", n["source_name"], NpgsqlDbType.Text)
                .P("number", n["source_number"], NpgsqlDbType.Text).P("currency", n["source_currency"], NpgsqlDbType.Text).P("until", n["consent_expires_at"], NpgsqlDbType.TimestampTz).ExecuteNonQueryAsync();
            await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "source.unbind", id.ToString());
            return Results.NoContent();
        }));

        api.MapPost("/{id:guid}/read", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var row = await Cmd(c, t, "select last_sync_at as last, last_error as problem, status from app.integration_connections where id = @id and user_id = app.current_user_id() and plugin is not null and account_id is not null for update").P("id", id, NpgsqlDbType.Uuid).RowAsync();
            if (row is null) return Results.NotFound();
            if (row["status"] is "expired" or "revoked") return Results.Conflict("The bank requires you to approve access again.");
            if (row["problem"] is "busy" || row["last"] is DateTime last && DateTime.UtcNow - last < Pause) return Results.Conflict("The bank permits only a few requests per day. Try again later.");
            await Cmd(c, t, "update app.integration_connections set next_sync_at = now(), status = 'active' where id = @id").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            return Results.NoContent();
        }));

        api.MapPost("/{id:guid}/match", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            if (await Cmd(c, t, "select app.match_source_balance(@id)").P("id", id, NpgsqlDbType.Uuid).ExecuteScalarAsync() is not true)
                return await Cmd(c, t, "select 1 from app.import_staging s join app.integration_connections c on c.id = s.connection_id where c.id = @id and c.user_id = app.current_user_id() and s.status = 'ask' limit 1").P("id", id, NpgsqlDbType.Uuid).ExecuteScalarAsync() is null
                    ? Results.NotFound() : Results.Conflict("Review the waiting payments first");
            await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "account.opening", id.ToString());
            return Results.NoContent();
        }));

        // Payments that wait for the person: what the bank said, why it isn't clear, and the entry it could be about.
        api.MapGet("/lines", (HttpContext ctx, Db db) => Run(ctx, db, async (c, t) => Results.Ok(await Cmd(c, t, """
            select s.id, c.id as "sourceId", s.account_id as "accountId", a.name as account, a.currency::text as "accountCurrency", s.reason, (s.payload ->> 'OccurredOn')::date as "occurredOn", s.payload ->> 'Kind' as kind,
                   (s.payload ->> 'AmountMinor')::bigint as "amountMinor", s.payload ->> 'Currency' as currency, s.payload ->> 'Payee' as payee, s.payload ->> 'Note' as note,
                   e.id as "entryId", e.occurred_on as "entryOn", d.payee_text as "entryPayee", o.name as "entryAccount"
            from app.import_staging s join app.integration_connections c on c.id = s.connection_id join app.accounts a on a.id = s.account_id
            left join app.entries e on e.id = s.suggested left join app.entry_details d on d.entry_id = e.id left join app.accounts o on o.id = e.account_id
            where s.status = 'ask' and c.user_id = app.current_user_id() order by "occurredOn" desc, s.id limit 500
            """).RowsAsync())));

        api.MapPost("/lines/{id:long}", (long id, SourceLineBody b, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var s = await Cmd(c, t, """
                select s.account_id, s.external_id, s.reason, s.payload::text as payload, a.currency::text as currency from app.import_staging s join app.accounts a on a.id = s.account_id
                where s.id = @id and s.status = 'ask' for update of s
                """).P("id", id, NpgsqlDbType.Bigint).RowAsync();
            if (s is null) return Results.NotFound();
            var line = System.Text.Json.JsonDocument.Parse((string)s["payload"]!).RootElement;
            string? Text(string name) => line.TryGetProperty(name, out var v) ? v.GetString() : null;
            Guid? entry = null;
            if (b.Action != "leave")
            {
                var foreign = (string)s["reason"]! == "currency";
                if (b.Action is not ("same" or "transfer" or "new") || (b.Action != "new") != (b.EntryId is not null) || foreign && b.Action != "new") return Results.BadRequest("Select what to do with this payment");
                if (foreign && b.AmountMinor is not > 0) return Results.BadRequest("Enter the amount in the currency of the account");
                var minor = foreign ? b.AmountMinor!.Value : line.GetProperty("AmountMinor").GetInt64();
                var row = new ImportRow(1, (Guid)s["account_id"]!, (string)s["external_id"]!, DateOnly.Parse(Text("OccurredOn")!, System.Globalization.CultureInfo.InvariantCulture), Text("Kind") == "expense" ? -minor : minor,
                    b.Action switch { "same" => "link", "transfer" => "join", _ => "new" }, b.EntryId, Payee: Text("Payee") is { Length: > 300 } p ? p[..300] : Text("Payee"),
                    Note: foreign ? $"{(line.GetProperty("AmountMinor").GetInt64() / 100m).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)} {Text("Currency")}. {Text("Note")}".Trim() : Text("Note"));
                await LedgerImport.SaveAsync(c, t, [row], "Bank connection", null, row.Account);
                entry = await Cmd(c, t, "select r_entry from app.bank_refs_known(array[@a], array[@r], 'infinity', '-infinity')").P("a", row.Account, NpgsqlDbType.Uuid).P("r", row.Ref, NpgsqlDbType.Text).ExecuteScalarAsync() as Guid?;
            }
            await Cmd(c, t, "update app.import_staging set status = @s, payload = null, reason = null, suggested = null, entry_id = @e where id = @id")
                .P("s", b.Action switch { "leave" => "ignored", "same" => "duplicate", _ => "posted" }, NpgsqlDbType.Text).P("e", entry, NpgsqlDbType.Uuid).P("id", id, NpgsqlDbType.Bigint).ExecuteNonQueryAsync();
            return Results.NoContent();
        }));

        // The plugin forgets it too; an approval at a bank ends when no other account needs it.
        api.MapDelete("/{id:guid}", (Guid id, HttpContext ctx, Db db, PluginClient plugins) => Endpoints.Guard(async () =>
        {
            var gone = await db.AsUserAsync(ctx.User.UserId(), async (c, t) =>
            {
                var row = await Cmd(c, t, "delete from app.integration_connections where id = @id and user_id = app.current_user_id() and plugin is not null returning plugin, source_ref").P("id", id, NpgsqlDbType.Uuid).RowAsync();
                if (row is null) return ((string Ref, string Plugin, PluginSeat? Seat)?)null;
                await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "source.remove", id.ToString());
                return ((string)row["source_ref"]!, (string)row["plugin"]!, await PluginSeat.ReadAsync(c, t, (string)row["plugin"]!));
            });
            if (gone is not { } g) return Results.NotFound();
            if (g.Seat is not null && Plugin.Find(g.Plugin) is { } p)
                try { await plugins.AskAsync(p, g.Seat, new Ask(p.Pages[0].Id, "en", DateOnly.FromDateTime(DateTime.UtcNow), true, [], Forget: g.Ref), ctx.RequestAborted); }
                catch (PluginAnswerException) { /* nothing reads it any more, and the approval runs out */ }
            return Results.NoContent();
        }));
    }
}
