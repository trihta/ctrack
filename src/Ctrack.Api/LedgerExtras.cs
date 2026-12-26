using Ctrack.Core;
using Npgsql;
using NpgsqlTypes;
using static Ctrack.Api.Sql;

namespace Ctrack.Api;

public sealed record CategoryBody(string Name, string? Kind, string? Group, string? Color,
    Guid? SharedAccountId, Guid? CommunityId);

/// <summary>A list entry's new values. Its kind stays: entries already use it.</summary>
public sealed record CategoryEditBody(string Name, string? Group, Guid? CommunityId, bool Archived = false);

/// <summary>What can change on an entry. Its kind and accounts can't: delete it and add a new one.</summary>
/// <param name="ChangedAt">The state the person was looking at. When the entry has changed since, nothing is saved. Null: a page from before this was asked.</param>
/// <param name="CostCentres">Null: they stay as they are. The same with Project.</param>
public sealed record EntryEditBody(DateOnly OccurredOn, long AmountMinor, string? Visibility, Guid? CategoryId, string? Payee, string? Note, long? ToAmountMinor = null, bool? Refund = null,
    DateTime? ChangedAt = null, CostPart[]? CostCentres = null, EntryProjectBody? Project = null);

/// <summary>Endpoints the web app needs besides the ledger basics: categories, recent entries, cash flow, sign-in options.</summary>
public static class LedgerExtras
{
    private static Task<IResult> Run(HttpContext ctx, Db db, Func<NpgsqlConnection, NpgsqlTransaction, Task<IResult>> work) =>
        Endpoints.Guard(() => db.AsUserAsync<IResult>(ctx.User.UserId(), work));

    public static void MapLedgerExtras(this WebApplication app)
    {
        // For pages from before /auth/methods that are still open somewhere.
        app.MapGet("/auth/providers", (SignInMethods methods, IConfiguration config, IHostEnvironment env) =>
        {
            var list = methods.Now.Select(m => m.Scheme).Where(s => s is "google" or "entra").ToList();
            if (DevSignInEnabled(config, env)) list.Add("dev");
            return Results.Ok(list);
        });

        // Development only: sign in as any email without Google/Entra (local work and end-to-end tests).
        // Requires ASPNETCORE_ENVIRONMENT=Development AND Auth:DevSignIn=true; never on in production.
        app.MapGet("/auth/dev", async (string email, string? returnUrl, HttpContext ctx, NpgsqlDataSource data, Sessions sessions, IConfiguration config, IHostEnvironment env) =>
        {
            if (!DevSignInEnabled(config, env) || !email.Contains('@')) return Results.NotFound();
            // Development only: the typed email counts as verified, so test users can accept invitations.
            await using var cmd = data.CreateCommand("select app.resolve_user('dev', @e, @e, @n, true)");
            cmd.Parameters.AddWithValue("e", email.Trim().ToLowerInvariant());
            cmd.Parameters.AddWithValue("n", email.Split('@')[0]);
            var uid = (Guid)(await cmd.ExecuteScalarAsync())!;
            await sessions.StartAsync(ctx, uid, "Development");
            return Results.Redirect(SignIn.LocalAddress(returnUrl));
        });

        var api = app.MapGroup("/api").RequireAuthorization();

        // Archived categories are left out unless asked for: old entries still show their names.
        api.MapGet("/categories", (bool? archived, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, """
                select id, name, kind, grp as "group", monthly_budget_minor as "monthlyBudgetMinor", color,
                       shared_account_id as "sharedAccountId", community_id as "communityId", archived,
                       (owner_id is null) as "communityOwned", (owner_id = app.current_user_id()) is true as mine
                from app.categories where not archived or @all order by kind, grp, name
                """).P("all", archived ?? false, NpgsqlDbType.Boolean).RowsAsync())));

        api.MapPost("/categories", (CategoryBody b, HttpContext ctx, Db db) =>
        {
            if (string.IsNullOrWhiteSpace(b.Name)) return Task.FromResult(Results.BadRequest("Name is required"));
            if (b.Kind is not (null or "expense" or "income")) return Task.FromResult(Results.BadRequest("Kind must be expense or income"));
            return Run(ctx, db, async (c, t) =>
            {
                var id = await Cmd(c, t, """
                    insert into app.categories (owner_id, shared_account_id, community_id, name, kind, grp, color)
                    values (@me, @shared, @community, @name, @kind, @grp, @color) returning id
                    """)
                    .P("me", ctx.User.UserId(), NpgsqlDbType.Uuid).P("shared", b.SharedAccountId, NpgsqlDbType.Uuid)
                    .P("community", b.CommunityId, NpgsqlDbType.Uuid).P("name", b.Name.Trim(), NpgsqlDbType.Text)
                    .P("kind", b.Kind ?? "expense", NpgsqlDbType.Text).P("grp", b.Group ?? "", NpgsqlDbType.Text)
                    .P("color", b.Color, NpgsqlDbType.Text)
                    .ExecuteScalarAsync();
                return Results.Created($"/api/categories/{id}", new { id });
            });
        });

        // Row-level security decides who: only the author edits an entry; the author and the account's owner or
        // managers delete one. For everyone else no row matches, so they get 404 like for an unknown id.
        api.MapPut("/entries/{id:guid}", (Guid id, EntryEditBody b, HttpContext ctx, Db db) =>
        {
            if (b.AmountMinor <= 0) return Task.FromResult(Results.BadRequest("Amount must be greater than zero"));
            if (b.OccurredOn.Year < 1970) return Task.FromResult(Results.BadRequest("Date is required"));
            if (b.Visibility is not null && !Visibility.All.Contains(b.Visibility)) return Task.FromResult(Results.BadRequest("Unknown visibility"));
            if (b.CostCentres is not null && CostCentreEndpoints.Wrong(b.CostCentres) is { } wrong) return Task.FromResult(Results.BadRequest(wrong));
            return Run(ctx, db, async (c, t) =>
            {
                var n = await Cmd(c, t, """
                    update app.entries set occurred_on = @on, amount_minor = @amount, to_amount_minor = @arrived, visibility = coalesce(@vis, visibility), refund = coalesce(@refund, refund and kind = 'income')
                    where id = @id and (@seen::timestamptz is null or updated_at = @seen)
                    """)
                    .P("on", b.OccurredOn, NpgsqlDbType.Date).P("amount", b.AmountMinor, NpgsqlDbType.Bigint).P("arrived", b.ToAmountMinor, NpgsqlDbType.Bigint)
                    .P("vis", b.Visibility, NpgsqlDbType.Text).P("refund", b.Refund, NpgsqlDbType.Boolean).P("id", id, NpgsqlDbType.Uuid)
                    .P("seen", b.ChangedAt?.ToUniversalTime(), NpgsqlDbType.TimestampTz).ExecuteNonQueryAsync();
                if (n == 0)
                    return b.ChangedAt is not null && await Cmd(c, t, "select 1 from app.entries where id = @id and created_by = app.current_user_id()").P("id", id, NpgsqlDbType.Uuid).ExecuteScalarAsync() is not null
                        ? Results.Conflict("This entry has been changed in the meantime, for example on another device. Your changes were not saved. Close the entry and open it again to see its current values.") : Results.NotFound();
                await Cmd(c, t, """
                    update app.entry_details set
                      note = @note,
                      payee_id = case when payee_text is distinct from @payee then null else payee_id end,
                      payee_text = @payee,
                      classified_by = case when category_id is distinct from @cat then case when @cat is null then null else 'user' end else classified_by end,
                      category_id = @cat
                    where entry_id = @id
                    """)
                    .P("note", b.Note?.Trim(), NpgsqlDbType.Text).P("payee", b.Payee?.Trim(), NpgsqlDbType.Text)
                    .P("cat", b.CategoryId, NpgsqlDbType.Uuid).P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
                // A receipt behind the entry follows its date, so price history gets the right day too.
                await Cmd(c, t, "update app.receipts set purchased_on = @on where entry_id = @id")
                    .P("on", b.OccurredOn, NpgsqlDbType.Date).P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
                await Endpoints.BelongsAsync(c, t, id, b.CostCentres, b.Project);
                await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "entry.update", id.ToString());
                return Results.NoContent();
            });
        });

        api.MapDelete("/entries/{id:guid}", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var n = await Cmd(c, t, "delete from app.entries where id = @id").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            if (n == 0) return Results.NotFound();
            await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "entry.delete", id.ToString());
            return Results.NoContent();
        }));

        api.MapPut("/categories/{id:guid}", (Guid id, CategoryEditBody b, HttpContext ctx, Db db) =>
        {
            if (string.IsNullOrWhiteSpace(b.Name)) return Task.FromResult(Results.BadRequest("Name is required"));
            return Run(ctx, db, async (c, t) =>
            {
                if (!await CanShareWithAsync(c, t, b.CommunityId)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                var n = await Cmd(c, t, """
                    update app.categories set name = @name, grp = @grp, community_id = @community, archived = @archived
                    where id = @id
                    """)
                    .P("name", b.Name.Trim(), NpgsqlDbType.Text).P("grp", b.Group?.Trim() ?? "", NpgsqlDbType.Text)
                    .P("community", b.CommunityId, NpgsqlDbType.Uuid)
                    .P("archived", b.Archived, NpgsqlDbType.Boolean).P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
                return n == 0 ? Results.NotFound() : Results.NoContent();
            });
        });

        // Latest entries across every account the user can see (details hidden where they may not see them).
        api.MapGet("/entries/recent", (int? limit, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, """
                select e.id, e.kind, e.occurred_on as "occurredOn",
                       -- A transfer from an account the person cannot see shows what arrived in theirs.
                       case when a.id is null then coalesce(e.to_amount_minor, e.amount_minor) else e.amount_minor end as "amountMinor", case when a.id is null then t.currency else e.currency end as currency,
                       e.account_id as "accountId", coalesce(a.name, t.name) as "accountName", e.visibility, e.source,
                       e.created_by as "createdBy", u.display_name as "createdByName",
                       (d.entry_id is not null) as "hasDetails", d.payee_text as payee, cat.name as category
                -- The newest ones first, then what belongs to them: the details' rules are looked at for these only.
                from (select * from app.entries x order by x.occurred_on desc, x.created_at desc limit @n) e
                left join app.accounts a on a.id = e.account_id
                left join app.accounts t on t.id = e.to_account_id
                left join app.users u on u.id = e.created_by
                left join app.entry_details d on d.entry_id = e.id
                left join app.categories cat on cat.id = d.category_id
                order by e.occurred_on desc, e.created_at desc
                limit @n
                """).P("n", Math.Clamp(limit ?? 10, 1, 100), NpgsqlDbType.Integer).RowsAsync())));

        // Months in which an account has entries, newest first: the ledger shows one month at a time, so it uses
        // this to say when entries (a receipt with an older date, say) are in another month.
        api.MapGet("/accounts/{id:guid}/months", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, """
                select to_char(occurred_on, 'YYYY-MM') as month, count(*)::int as count
                from app.entries where account_id = @id or to_account_id = @id
                group by 1 order by 1 desc
                """).P("id", id, NpgsqlDbType.Uuid).RowsAsync())));

        // The account's balance at the end of a month: the ledger counts back from it to show a balance on every row.
        api.MapGet("/accounts/{id:guid}/balance", (Guid id, string? month, HttpContext ctx, Db db) =>
        {
            if (!DateOnly.TryParseExact(month + "-01", "yyyy-MM-dd", out var from) || from.Year is < 1970 or > 9000)
                return Task.FromResult(Results.BadRequest("Month must look like 2026-12"));
            return Run(ctx, db, async (c, t) =>
            {
                var rows = await Cmd(c, t, """
                    select (a.opening_minor
                       + coalesce((select sum(case e.kind when 'income' then e.amount_minor else -e.amount_minor end)
                                   from app.entries e where e.account_id = a.id and e.occurred_on < @to), 0)
                       + coalesce((select sum(coalesce(e.to_amount_minor, e.amount_minor)) from app.entries e where e.to_account_id = a.id and e.occurred_on < @to), 0))::bigint as "closingMinor"
                    from app.accounts a where a.id = @id
                    """).P("to", from.AddMonths(1), NpgsqlDbType.Date).P("id", id, NpgsqlDbType.Uuid).RowsAsync();
                return rows.Count == 0 ? Results.NotFound() : Results.Ok(rows[0]);
            });
        });

        // Income and spending per month over the accounts the user can see (transfers excluded), in the default currency, each entry at
        // the rate of its day, up to today. A refund lowers the spending. "leftOut" names the currencies without a rate, so a missing amount is never silent.
        api.MapGet("/reports/cashflow", (int? months, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var currency = (string)(await Cmd(c, t, InventoryEndpoints.DefaultCurrencySql).ExecuteScalarAsync())!;
            return Results.Ok(await Cmd(c, t, """
                with m as (
                  select generate_series(date_trunc('month', current_date) - make_interval(months => @n - 1),
                                         date_trunc('month', current_date), interval '1 month')::date as month)
                select to_char(m.month, 'YYYY-MM') as month,
                       round(coalesce(sum(e.minor) filter (where e.kind = 'income'), 0))::bigint as "incomeMinor",
                       round(coalesce(sum(e.minor) filter (where e.kind = 'expense'), 0))::bigint as "expenseMinor",
                       coalesce(bool_or(e.currency <> @currency and e.minor is not null), false) as converted,
                       coalesce(array_agg(distinct e.currency) filter (where e.minor is null and e.kind is not null), '{}') as "leftOut",
                       coalesce(array_agg(distinct e.currency) filter (where e.minor is not null and e.old), '{}') as "oldRates"
                from m left join (
                  -- One conversion per day and currency, not per entry.
                  select date_trunc('month', occurred_on)::date as month, case when refund then 'expense' else kind end as kind, currency::text as currency,
                         app.convert(sum(case when refund then -amount_minor else amount_minor end), currency::text, @currency, occurred_on) as minor,
                         app.rate_is_old(currency::text, @currency, occurred_on) as old
                  from app.entries where kind in ('income', 'expense') and amount_minor is not null
                    and occurred_on >= date_trunc('month', current_date) - make_interval(months => @n - 1)
                    and occurred_on <= current_date
                  group by occurred_on, kind, refund, currency) e on e.month = m.month
                group by m.month order by m.month
                """).P("n", Math.Clamp(months ?? 6, 1, 24), NpgsqlDbType.Integer).P("currency", currency, NpgsqlDbType.Text).RowsAsync());
        }));

        // The rate between two currencies on a day, to suggest what arrives in a transfer. "on" is the day the rate is from.
        api.MapGet("/rates", (string from, string to, DateOnly on, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            await Cmd(c, t, """
                select app.convert(1, @from, @to, @on) as rate, least(app.rate_day(@from, @on), app.rate_day(@to, @on)) as on, app.rate_is_old(@from, @to, @on) as old
                """).P("from", from.ToUpperInvariant(), NpgsqlDbType.Text).P("to", to.ToUpperInvariant(), NpgsqlDbType.Text).P("on", on, NpgsqlDbType.Date).RowAsync()
                is { } r && r["rate"] is not null ? Results.Ok(r) : Results.NotFound("No exchange rate is available for this date")));

        // Names to choose from when recording an entry: the contact list, then whoever appears in entries the user can read.
        api.MapGet("/contacts/names", (HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, """
                select distinct on (lower(name)) name, "defaultCategoryId", listed from (
                  select trim(name) as name, default_category_id as "defaultCategoryId", true as listed, 1 as n from app.payees
                  union all
                  select k, null, false, 2 from app.contact_names() k) x
                order by lower(name), n, "defaultCategoryId" nulls last
                limit 2000
                """).RowsAsync())));
    }

    internal static bool DevSignInEnabled(IConfiguration config, IHostEnvironment env) =>
        env.IsDevelopment() && config.GetValue<bool>("Auth:DevSignIn");
}
