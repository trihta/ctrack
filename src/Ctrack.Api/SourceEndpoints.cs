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
                   source_name as name, source_number as number, source_currency as currency, source_balance_minor as "balanceMinor", source_balance_at as "balanceAt"
            from app.integration_connections where user_id = app.current_user_id() and plugin is not null order by source_name, source_number, id
            """).RowsAsync())));

        api.MapPut("/{id:guid}/account", async (Guid id, SourceBindBody b, HttpContext ctx, Db db) =>
        {
            if (b.From > DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1) || b.From.Year < 2000) return Results.BadRequest("Choose a day until today");
            try
            {
                return await Run(ctx, db, async (c, t) =>
                {
                    var source = await Cmd(c, t, "select account_id, source_currency from app.integration_connections where id = @id and user_id = app.current_user_id() and plugin is not null for update").P("id", id, NpgsqlDbType.Uuid).RowAsync();
                    var here = await Cmd(c, t, "select currency::text as currency, type, app.member_role(id) as role from app.accounts where id = @id and not archived").P("id", b.AccountId, NpgsqlDbType.Uuid).RowAsync();
                    if (source is null || here is null) return Results.NotFound();
                    if (source["account_id"] is not null) return Results.Conflict("Unbind it first");
                    if (here["role"] is not ("owner" or "manager" or "contributor")) return Results.StatusCode(StatusCodes.Status403Forbidden);
                    if (here["type"] is "loan") return Results.BadRequest("A loan has its own plan and can't be bound to a bank account");
                    if (source["source_currency"] is string currency && currency != (string)here["currency"]!) return Results.BadRequest("The two accounts have different currencies");
                    await Cmd(c, t, "update app.integration_connections set account_id = @a, import_from = @from, next_sync_at = now(), match_balance = @match where id = @id")
                        .P("id", id, NpgsqlDbType.Uuid).P("a", b.AccountId, NpgsqlDbType.Uuid).P("from", b.From, NpgsqlDbType.Date).P("match", b.MatchBalance && here["role"] is "owner", NpgsqlDbType.Boolean).ExecuteNonQueryAsync();
                    await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "source.bind", b.AccountId.ToString());
                    return Results.NoContent();
                });
            }
            catch (PostgresException e) when (e.SqlState == PgErrors.UniqueViolation) { return Results.Conflict("This account gets its payments from another source already"); }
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
            if (row["status"] is "expired" or "revoked") return Results.Conflict("The bank wants you to approve the access again.");
            if (row["problem"] is "busy" || row["last"] is DateTime last && DateTime.UtcNow - last < Pause) return Results.Conflict("The bank allows only a few requests a day. Try again later.");
            await Cmd(c, t, "update app.integration_connections set next_sync_at = now(), status = 'active' where id = @id").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            return Results.NoContent();
        }));

        api.MapPost("/{id:guid}/match", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            if (await Cmd(c, t, "select app.match_source_balance(@id)").P("id", id, NpgsqlDbType.Uuid).ExecuteScalarAsync() is not true) return Results.NotFound();
            await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "account.opening", id.ToString());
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
