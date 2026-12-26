using Ctrack.Core;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Npgsql;
using NpgsqlTypes;
using static Ctrack.Api.Sql;

namespace Ctrack.Api;

/// <param name="DemoEndsAt">On a demo server: when this account and everything in it is deleted.</param>
public sealed record MeDto(Guid Id, string Name, string Email, DateTimeOffset? DemoEndsAt = null);
/// <param name="BalanceMinor">Today.</param>
/// <param name="LaterMinor">With the entries dated ahead; null when there are none.</param>
/// <param name="Source">Its payments come by themselves, such as from a bank: "mine" through one's own connection, "other" through somebody else's; null: entered by hand.</param>
public sealed record AccountDto(Guid Id, string Name, string Kind, string Type, string Currency, Guid? ParentId,
    string Role, string DefaultVisibility, long BalanceMinor, Guid? CommunityId, bool CommunityOwned, bool Mine, string CommunityRole, long OpeningMinor,
    long? LaterMinor, string? Source, bool Archived);
public sealed record NewAccount(string Name, string? Kind, string? Type, string? Currency, Guid? ParentId,
    long OpeningMinor = 0, string? DefaultVisibility = null, Guid? CommunityId = null, string? CommunityRole = null);
public sealed record OpeningBody(long OpeningMinor);
public sealed record NewMember(string Email, string Role);
public sealed record EntryDetailsDto(Guid? CategoryId, string? Payee, string? Note, string[] Tags, Guid? CardId);
/// <summary>Details is null when the viewer may only see the amount.</summary>
/// <param name="ChangedAt">Which state of the entry this is, for the person who can edit it: an edit says it, so that it can't undo a later one.</param>
public sealed record EntryDto(Guid Id, string Kind, DateOnly OccurredOn, long? AmountMinor, string Currency,
    Guid AccountId, Guid? ToAccountId, Guid CreatedBy, string Visibility, string Source, EntryDetailsDto? Details,
    long? ToAmountMinor, bool Refund, bool LoanPart, DateTime? ChangedAt);
/// <param name="ToAmountMinor">Transfers between currencies: what arrived, in the other account's currency.</param>
/// <param name="Refund">Income only: money that came back, which lowers the spending instead of counting as income.</param>
/// <param name="CostCentres">What it was for, and Project: where it belongs. Saved with the entry or not at all.</param>
/// <param name="Id">Chosen by the app, so that sending the same entry again after a lost connection doesn't save it twice.</param>
public sealed record NewEntry(Guid AccountId, string Kind, DateOnly OccurredOn, long AmountMinor, string? Currency,
    Guid? ToAccountId, string? Visibility, Guid[]? Viewers, Guid? CategoryId, string? Payee, string? Note,
    string[]? Tags, Guid? CardId, Guid? Id = null, long? ToAmountMinor = null, bool Refund = false,
    CostPart[]? CostCentres = null, EntryProjectBody? Project = null);

public static class Endpoints
{
    public static void MapCtrackEndpoints(this WebApplication app)
    {
        app.MapInventoryEndpoints();
        app.MapPlannedEndpoints();
        app.MapCalendarEndpoints();
        app.MapPluginEndpoints();
        app.MapSourceEndpoints();
        app.MapPluginPages();
        app.MapReceiptScanEndpoints();
        app.MapCommunityEndpoints();
        app.MapAgentEndpoints();
        app.MapSignInEndpoints();
        app.MapDemoEndpoints();
        app.MapVersionEndpoints();
        app.MapLedgerExtras();
        app.MapExportEndpoints();
        app.MapImportExportEndpoints();
        app.MapBackupEndpoints();
        app.MapShoppingEndpoints();
        app.MapProjectEndpoints();
        app.MapDocumentEndpoints();
        app.MapForecastEndpoints();
        app.MapCostCentreEndpoints();
        app.MapAnalyticsEndpoints();
        app.MapLoanEndpoints();

        app.MapGet("/health", async (NpgsqlDataSource data) =>
        {
            await using var cmd = data.CreateCommand("select 1");
            await cmd.ExecuteScalarAsync();
            return Results.Ok(new { status = "ok" });
        });

        var api = app.MapGroup("/api").RequireAuthorization();

        api.MapPost("/logout", async (HttpContext ctx, Sessions sessions) =>
        {
            if (Sessions.HashOf(ctx.User) is { } session) await sessions.EndAsync(session, ctx.User); // whoever has a copy of the cookie is out too
            await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.NoContent();
        });

        api.MapGet("/me", async (HttpContext ctx, Db db, IConfiguration config) =>
            Results.Ok(new MeDto(ctx.User.UserId(), ctx.User.FindFirst("name")?.Value ?? "", ctx.User.FindFirst("email")?.Value ?? "", await Demo.EndsAsync(db, config, ctx.User.UserId()))));

        // The ones in use; ?archived=true gives the inactive ones instead, which forms must not offer.
        api.MapGet("/accounts", (bool? archived, HttpContext ctx, Db db) => Guard(() => db.AsUserAsync<IResult>(ctx.User.UserId(), async (conn, tx) =>
        {
            const string sql = """
                select a.id, a.name, a.kind, a.type, a.currency, a.parent_id, app.member_role(a.id), a.default_visibility,
                       a.opening_minor + b.today,
                       a.community_id, a.owner_id is null, (a.owner_id = app.current_user_id()) is true, a.community_role, a.opening_minor,
                       case when b.ahead then a.opening_minor + b.every end,
                       (select case when k.r_mine then 'mine' else 'other' end from app.source_bound() k where k.r_account = a.id)
                from app.accounts a cross join lateral (
                    select coalesce(sum(x.minor) filter (where x.occurred_on <= current_date), 0) as today, coalesce(sum(x.minor), 0) as every,
                           coalesce(bool_or(x.occurred_on > current_date), false) as ahead
                    from (select e.occurred_on, case e.kind when 'income' then e.amount_minor else -e.amount_minor end as minor from app.entries e where e.account_id = a.id
                          union all
                          select e.occurred_on, coalesce(e.to_amount_minor, e.amount_minor) from app.entries e where e.to_account_id = a.id) x) b
                where a.archived = @archived
                order by a.kind, a.name
                """;
            await using var cmd = new NpgsqlCommand(sql, conn, tx);
            cmd.Parameters.AddWithValue("archived", archived ?? false);
            await using var r = await cmd.ExecuteReaderAsync();
            var list = new List<AccountDto>();
            while (await r.ReadAsync())
                list.Add(new AccountDto(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
                    r.IsDBNull(5) ? null : r.GetGuid(5), r.IsDBNull(6) ? "owner" : r.GetString(6), r.GetString(7), r.GetInt64(8), r.IsDBNull(9) ? null : r.GetGuid(9), r.GetBoolean(10), r.GetBoolean(11), r.GetString(12), r.GetInt64(13), r.IsDBNull(14) ? null : r.GetInt64(14), r.IsDBNull(15) ? null : r.GetString(15), archived ?? false));
            return Results.Ok(list);
        })));

        api.MapPost("/accounts", (HttpContext ctx, Db db, NewAccount body) =>
        {
            if (string.IsNullOrWhiteSpace(body.Name)) return Task.FromResult(Results.BadRequest("Name is required"));
            var me = ctx.User.UserId();
            return Guard(() => db.AsUserAsync<IResult>(me, async (conn, tx) =>
            {
                var currency = (body.Currency ?? "EUR").Trim().ToUpperInvariant();
                await using (var known = new NpgsqlCommand("select 1 from app.currencies where code = @c and active", conn, tx))
                {
                    known.Parameters.AddWithValue("c", currency);
                    if (await known.ExecuteScalarAsync() is null) return Results.BadRequest("Select a currency from the list");
                }
                await using var cmd = new NpgsqlCommand("""
                    insert into app.accounts (owner_id, name, kind, type, currency, parent_id, opening_minor, default_visibility,
                                              community_id, community_role)
                    values (@me, @name, @kind, @type, @cur, @parent, @opening, @vis, @community, @communityRole)
                    returning id
                    """, conn, tx);
                cmd.Parameters.AddWithValue("me", me);
                cmd.Parameters.AddWithValue("name", body.Name.Trim());
                cmd.Parameters.AddWithValue("kind", body.Kind ?? "real");
                cmd.Parameters.AddWithValue("type", body.Type ?? "checking");
                cmd.Parameters.AddWithValue("cur", currency);
                cmd.Parameters.Add(new NpgsqlParameter("parent", NpgsqlDbType.Uuid) { Value = (object?)body.ParentId ?? DBNull.Value });
                cmd.Parameters.AddWithValue("opening", body.OpeningMinor);
                cmd.Parameters.AddWithValue("vis", body.DefaultVisibility ?? Visibility.Account);
                cmd.Parameters.Add(new NpgsqlParameter("community", NpgsqlDbType.Uuid) { Value = (object?)body.CommunityId ?? DBNull.Value });
                cmd.Parameters.AddWithValue("communityRole", body.CommunityRole ?? "contributor");
                var id = (Guid)(await cmd.ExecuteScalarAsync())!;
                await Audit.WriteAsync(conn, tx, "user", me.ToString(), "account.create", id.ToString());
                return Results.Created($"/api/accounts/{id}", new { id });
            }));
        });

        // A mistake when the account was made: every balance of it moves with the opening one, so only its owner.
        api.MapPut("/accounts/{id:guid}/opening", (Guid id, OpeningBody body, HttpContext ctx, Db db) =>
        {
            var me = ctx.User.UserId();
            return Guard(() => db.AsUserAsync<IResult>(me, async (conn, tx) =>
            {
                await using var cmd = new NpgsqlCommand("update app.accounts set opening_minor = @opening where id = @id and app.member_role(id) = 'owner'", conn, tx);
                cmd.Parameters.AddWithValue("opening", body.OpeningMinor);
                cmd.Parameters.AddWithValue("id", id);
                if (await cmd.ExecuteNonQueryAsync() == 0) return Results.NotFound();
                await Audit.WriteAsync(conn, tx, "user", me.ToString(), "account.opening", id.ToString());
                return Results.NoContent();
            }));
        });

        // Out of use, with everything on it kept. Only its owner, and not while something still pays into it or is owed on it.
        api.MapPut("/accounts/{id:guid}/archived", (Guid id, ArchivedBody body, HttpContext ctx, Db db) => Guard(() => db.AsUserAsync<IResult>(ctx.User.UserId(), async (conn, tx) =>
        {
            var state = await Cmd(conn, tx, """
                select a.type, app.balance_before(a.id, current_date + 1)::bigint as balance, exists (select 1 from app.source_bound() k where k.r_account = a.id) as fed
                from app.accounts a where a.id = @id and app.member_role(a.id) = 'owner' for update
                """).P("id", id, NpgsqlDbType.Uuid).RowAsync();
            if (state is null) return Results.NotFound();
            if (body.Archived && state["fed"] is true) return Results.BadRequest("Payments still arrive in this account automatically. Disconnect it first.");
            if (body.Archived && state["type"] is "loan" && state["balance"] is not 0L) return Results.BadRequest("This loan still has an outstanding amount.");
            await Cmd(conn, tx, "update app.accounts set archived = @archived where id = @id").P("archived", body.Archived, NpgsqlDbType.Boolean).P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            await Audit.WriteAsync(conn, tx, "user", ctx.User.UserId().ToString(), body.Archived ? "account.deactivate" : "account.reactivate", id.ToString());
            return Results.NoContent();
        })));

        // Only one that was never used: entries are other accounts' and other people's history too.
        api.MapDelete("/accounts/{id:guid}", (Guid id, HttpContext ctx, Db db) => Guard(() => db.AsUserAsync<IResult>(ctx.User.UserId(), async (conn, tx) =>
        {
            var state = await Cmd(conn, tx, """
                select exists (select 1 from app.entries e where e.account_id = a.id or e.to_account_id = a.id) as used,
                       exists (select 1 from app.source_bound() k where k.r_account = a.id) as fed,
                       exists (select 1 from app.accounts x where x.parent_id = a.id) or exists (select 1 from app.categories x where x.shared_account_id = a.id) or exists (select 1 from app.payees x where x.shared_account_id = a.id)
                         or exists (select 1 from app.locations x where x.shared_account_id = a.id) or exists (select 1 from app.location_types x where x.shared_account_id = a.id) or exists (select 1 from app.items x where x.shared_account_id = a.id)
                         or exists (select 1 from app.products x where x.shared_account_id = a.id) or exists (select 1 from app.recurring_costs x where x.shared_account_id = a.id) or exists (select 1 from app.projects x where x.shared_account_id = a.id)
                         or exists (select 1 from app.shopping_items x where x.shared_account_id = a.id) or exists (select 1 from app.shopping_lists x where x.shared_account_id = a.id) as holds
                from app.accounts a where a.id = @id and app.member_role(a.id) = 'owner' for update
                """).P("id", id, NpgsqlDbType.Uuid).RowAsync();
            if (state is null) return Results.NotFound();
            if (state["fed"] is true) return Results.BadRequest("Payments still arrive in this account automatically. Disconnect it first.");
            if (state["used"] is true) return Results.BadRequest("This account has entries and cannot be deleted. Deactivate it to keep its history, or delete the entries first.");
            if (state["holds"] is true) return Results.BadRequest("Other records are shared through this account. Deactivate it instead.");
            await Cmd(conn, tx, "delete from app.accounts where id = @id").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            await Audit.WriteAsync(conn, tx, "user", ctx.User.UserId().ToString(), "account.delete", id.ToString());
            return Results.NoContent();
        })));

        api.MapPost("/accounts/{id:guid}/members", (Guid id, HttpContext ctx, Db db, NewMember body) =>
        {
            if (!AccountRoles.Assignable.Contains(body.Role)) return Task.FromResult(Results.BadRequest("Unknown role"));
            var me = ctx.User.UserId();
            return Guard(() => db.AsUserAsync<IResult>(me, async (conn, tx) =>
            {
                await using var find = new NpgsqlCommand("select app.find_user_by_email(@e)", conn, tx);
                find.Parameters.AddWithValue("e", body.Email.Trim());
                if (await find.ExecuteScalarAsync() is not Guid userId)
                    return Results.NotFound("No user has this email address. The person must sign in once before you can add them.");

                await using var cmd = new NpgsqlCommand("""
                    insert into app.account_members (account_id, user_id, role) values (@a, @u, @r)
                    on conflict (account_id, user_id) do update set role = excluded.role
                    """, conn, tx);
                cmd.Parameters.AddWithValue("a", id);
                cmd.Parameters.AddWithValue("u", userId);
                cmd.Parameters.AddWithValue("r", body.Role);
                await cmd.ExecuteNonQueryAsync();
                await Audit.WriteAsync(conn, tx, "user", me.ToString(), "account.member.set", id.ToString(), new { userId, body.Role });
                return Results.NoContent();
            }));
        });

        api.MapGet("/accounts/{id:guid}/entries", (Guid id, string? month, HttpContext ctx, Db db) =>
        {
            return Guard(() => db.AsUserAsync<IResult>(ctx.User.UserId(), async (conn, tx) =>
            {
                var from = month is { Length: 7 } && DateOnly.TryParseExact(month + "-01", "yyyy-MM-dd", out var m) ? m : await Sql.TodayAsync(conn, tx);
                from = from.AddDays(1 - from.Day);
                // entry_details rows the viewer may not see are filtered out by row-level security,
                // so the left join yields nulls and the entry shows as "amount only".
                await using var cmd = new NpgsqlCommand("""
                    select e.id, e.kind, e.occurred_on, e.amount_minor, e.currency, e.account_id, e.to_account_id,
                           e.created_by, e.visibility, e.source,
                           d.entry_id is not null, d.category_id, d.payee_text, d.note, d.tags, d.card_id, e.to_amount_minor, e.refund,
                           -- Half of a loan's instalment: the other half goes with it. Said only to who sees the details.
                           d.entry_id is not null and exists (select 1 from app.loan_payments p where p.principal_entry_id = e.id or p.interest_entry_id = e.id),
                           case when e.created_by = app.current_user_id() then e.updated_at end
                    from app.entries e
                    left join app.entry_details d on d.entry_id = e.id
                    where (e.account_id = @a or e.to_account_id = @a)
                      and e.occurred_on >= @from and e.occurred_on < @to
                    order by e.occurred_on desc, e.created_at desc
                    """, conn, tx);
                cmd.Parameters.AddWithValue("a", id);
                cmd.Parameters.AddWithValue("from", from);
                cmd.Parameters.AddWithValue("to", from.AddMonths(1));
                await using var r = await cmd.ExecuteReaderAsync();
                var list = new List<EntryDto>();
                while (await r.ReadAsync())
                {
                    EntryDetailsDto? details = r.GetBoolean(10)
                        ? new EntryDetailsDto(
                            r.IsDBNull(11) ? null : r.GetGuid(11),
                            r.IsDBNull(12) ? null : r.GetString(12),
                            r.IsDBNull(13) ? null : r.GetString(13),
                            r.GetFieldValue<string[]>(14),
                            r.IsDBNull(15) ? null : r.GetGuid(15))
                        : null;
                    list.Add(new EntryDto(r.GetGuid(0), r.GetString(1), r.GetFieldValue<DateOnly>(2),
                        r.IsDBNull(3) ? null : r.GetInt64(3), r.GetString(4), r.GetGuid(5),
                        r.IsDBNull(6) ? null : r.GetGuid(6), r.GetGuid(7), r.GetString(8), r.GetString(9), details,
                        r.IsDBNull(16) ? null : r.GetInt64(16), r.GetBoolean(17), r.GetBoolean(18), r.IsDBNull(19) ? null : r.GetDateTime(19)));
                }
                return Results.Ok(list);
            }));
        });

        api.MapPost("/entries", (HttpContext ctx, Db db, NewEntry body) =>
        {
            if (!EntryKinds.All.Contains(body.Kind)) return Task.FromResult(Results.BadRequest("Unknown kind"));
            if (body.AmountMinor <= 0) return Task.FromResult(Results.BadRequest("Amount must be greater than zero"));
            if ((body.Kind == EntryKinds.Transfer) != body.ToAccountId.HasValue)
                return Task.FromResult(Results.BadRequest("Transfers need toAccountId; other entries must not have it"));
            if (body.Visibility is not null && !Visibility.All.Contains(body.Visibility))
                return Task.FromResult(Results.BadRequest("Unknown visibility"));
            if (body.Refund && body.Kind != EntryKinds.Income) return Task.FromResult(Results.BadRequest("Only income can be a refund"));
            if (body.CostCentres is not null && CostCentreEndpoints.Wrong(body.CostCentres) is { } wrong) return Task.FromResult(Results.BadRequest(wrong));

            var me = ctx.User.UserId();
            return Guard(() => db.AsUserAsync<IResult>(me, async (conn, tx) =>
            {
                await using var cmd = new NpgsqlCommand("""
                    insert into app.entries (id, account_id, to_account_id, created_by, kind, occurred_on, amount_minor, to_amount_minor, currency, visibility, refund)
                    select coalesce(@id, gen_random_uuid()), @a, @to, @me, @kind, @on, @amount, @arrived, coalesce(@cur, a.currency), coalesce(@vis, a.default_visibility), @refund
                    from app.accounts a where a.id = @a
                    on conflict (id) do nothing
                    returning id
                    """, conn, tx);
                cmd.Parameters.Add(new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = (object?)body.Id ?? DBNull.Value });
                cmd.Parameters.AddWithValue("a", body.AccountId);
                cmd.Parameters.Add(new NpgsqlParameter("to", NpgsqlDbType.Uuid) { Value = (object?)body.ToAccountId ?? DBNull.Value });
                cmd.Parameters.AddWithValue("me", me);
                cmd.Parameters.AddWithValue("kind", body.Kind);
                cmd.Parameters.AddWithValue("on", body.OccurredOn);
                cmd.Parameters.AddWithValue("amount", body.AmountMinor);
                cmd.Parameters.AddWithValue("refund", body.Refund);
                cmd.Parameters.Add(new NpgsqlParameter("arrived", NpgsqlDbType.Bigint) { Value = (object?)body.ToAmountMinor ?? DBNull.Value });
                cmd.Parameters.Add(new NpgsqlParameter("cur", NpgsqlDbType.Text) { Value = (object?)body.Currency?.ToUpperInvariant() ?? DBNull.Value });
                cmd.Parameters.Add(new NpgsqlParameter("vis", NpgsqlDbType.Text) { Value = (object?)body.Visibility ?? DBNull.Value });
                if (await cmd.ExecuteScalarAsync() is not Guid entryId)
                {
                    // Saved already, by the same person: the answer got lost, so give it again. Another entry under the same id is
                    // a mistake that must be heard of, or it would be lost.
                    await using var saved = new NpgsqlCommand("""
                        select account_id = @a and kind = @kind and refund = @refund and occurred_on = @on and amount_minor = @amount and to_account_id is not distinct from @to
                               and coalesce(to_amount_minor, amount_minor) = coalesce(@arrived, amount_minor)
                               and visibility = coalesce(@vis, visibility)
                               and d.category_id is not distinct from @cat and d.card_id is not distinct from @card
                               and d.payee_text is not distinct from @payee and d.note is not distinct from @note and d.tags is not distinct from @tags
                        from app.entries e join app.entry_details d on d.entry_id = e.id where e.id = @id and e.created_by = @me
                        """, conn, tx);
                    saved.Parameters.AddWithValue("a", body.AccountId);
                    saved.Parameters.AddWithValue("kind", body.Kind);
                    saved.Parameters.AddWithValue("refund", body.Refund);
                    saved.Parameters.AddWithValue("on", body.OccurredOn);
                    saved.Parameters.AddWithValue("amount", body.AmountMinor);
                    saved.Parameters.Add(new NpgsqlParameter("arrived", NpgsqlDbType.Bigint) { Value = (object?)body.ToAmountMinor ?? DBNull.Value });
                    saved.Parameters.Add(new NpgsqlParameter("to", NpgsqlDbType.Uuid) { Value = (object?)body.ToAccountId ?? DBNull.Value });
                    saved.Parameters.Add(new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = (object?)body.Id ?? DBNull.Value });
                    saved.Parameters.AddWithValue("me", me);
                    saved.Parameters.Add(new NpgsqlParameter("vis", NpgsqlDbType.Text) { Value = (object?)body.Visibility ?? DBNull.Value });
                    saved.Parameters.Add(new NpgsqlParameter("cat", NpgsqlDbType.Uuid) { Value = (object?)body.CategoryId ?? DBNull.Value });
                    saved.Parameters.Add(new NpgsqlParameter("card", NpgsqlDbType.Uuid) { Value = (object?)body.CardId ?? DBNull.Value });
                    saved.Parameters.Add(new NpgsqlParameter("payee", NpgsqlDbType.Text) { Value = (object?)body.Payee?.Trim() ?? DBNull.Value });
                    saved.Parameters.Add(new NpgsqlParameter("note", NpgsqlDbType.Text) { Value = (object?)body.Note?.Trim() ?? DBNull.Value });
                    saved.Parameters.Add(new NpgsqlParameter("tags", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = body.Tags ?? [] });
                    var same = await saved.ExecuteScalarAsync();
                    if (same is true) await BelongsAsync(conn, tx, body.Id!.Value, body.CostCentres, body.Project);
                    return same switch
                    {
                        true => Results.Ok(new { id = body.Id }),
                        false => Results.Conflict("This entry has already been saved with different values. Reload the page and edit the saved entry."),
                        _ => Results.NotFound("Account not found"),
                    };
                }

                await using (var d = new NpgsqlCommand("""
                    insert into app.entry_details (entry_id, card_id, category_id, payee_text, note, tags, classified_by)
                    values (@id, @card, @cat, @payee, @note, @tags, case when @cat is null then null else 'user' end)
                    """, conn, tx))
                {
                    d.Parameters.AddWithValue("id", entryId);
                    d.Parameters.Add(new NpgsqlParameter("card", NpgsqlDbType.Uuid) { Value = (object?)body.CardId ?? DBNull.Value });
                    d.Parameters.Add(new NpgsqlParameter("cat", NpgsqlDbType.Uuid) { Value = (object?)body.CategoryId ?? DBNull.Value });
                    d.Parameters.Add(new NpgsqlParameter("payee", NpgsqlDbType.Text) { Value = (object?)body.Payee?.Trim() ?? DBNull.Value });
                    d.Parameters.Add(new NpgsqlParameter("note", NpgsqlDbType.Text) { Value = (object?)body.Note?.Trim() ?? DBNull.Value });
                    d.Parameters.AddWithValue("tags", body.Tags ?? []);
                    await d.ExecuteNonQueryAsync();
                }

                // Attach to an item when the payee has a default one (e.g. electricity -> Apartment).
                await using (var link = new NpgsqlCommand("select app.auto_link_entry(@id)", conn, tx))
                {
                    link.Parameters.AddWithValue("id", entryId);
                    await link.ExecuteScalarAsync();
                }

                foreach (var viewer in body.Viewers ?? [])
                {
                    await using var v = new NpgsqlCommand("insert into app.entry_viewers (entry_id, user_id) values (@e, @u)", conn, tx);
                    v.Parameters.AddWithValue("e", entryId);
                    v.Parameters.AddWithValue("u", viewer);
                    await v.ExecuteNonQueryAsync();
                }

                await BelongsAsync(conn, tx, entryId, body.CostCentres, body.Project);
                await Audit.WriteAsync(conn, tx, "user", me.ToString(), "entry.create", entryId.ToString());
                return Results.Created($"/api/entries/{entryId}", new { id = entryId });
            }));
        });
    }

    /// <summary>What an entry was for and the project it belongs to, in the transaction that saves the entry. Null: not said, so it stays as it is.</summary>
    internal static async Task BelongsAsync(NpgsqlConnection c, NpgsqlTransaction t, Guid entry, CostPart[]? parts, EntryProjectBody? project)
    {
        if (parts is not null) await CostCentreEndpoints.SetPartsAsync(c, t, entry, parts);
        if (project is not null) await ProjectEndpoints.AssignAsync(c, t, entry, project);
    }

    /// <summary>Turns database refusals into HTTP answers. Row-level security refusals become 403.</summary>
    internal static async Task<IResult> Guard(Func<Task<IResult>> work)
    {
        try
        {
            return await work();
        }
        catch (PostgresException e) when (e.SqlState == PgErrors.InsufficientPrivilege)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        catch (PostgresException e) when (e.SqlState == PgErrors.CheckViolation && e.ConstraintName?.EndsWith("_minor_limit", StringComparison.Ordinal) == true)
        {
            return Results.BadRequest("The amount is too large");
        }
        catch (PostgresException e) when (e.SqlState == PgErrors.CheckViolation && e.ConstraintName?.EndsWith("_length", StringComparison.Ordinal) == true)
        {
            return Results.BadRequest("The text is too long");
        }
        catch (PostgresException e) when (e.SqlState is PgErrors.ForeignKeyViolation or PgErrors.CheckViolation or PgErrors.UniqueViolation or PgErrors.InvalidParameter)
        {
            return Results.BadRequest(e.MessageText);
        }
        catch (PostgresException e) when (e.SqlState.StartsWith(PgErrors.DataExceptionClass, StringComparison.Ordinal))
        {
            // Class 22: a value PostgreSQL can't store (NUL characters in text, numbers or dates out of range).
            // The client sent it, so it is a bad request, not a server error. The message carries no user data.
            return Results.BadRequest("A value cannot be stored: text must not contain NUL characters, and numbers and dates must be in range");
        }
    }
}
