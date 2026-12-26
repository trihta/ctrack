using Ctrack.Core;
using Npgsql;
using NpgsqlTypes;
using static Ctrack.Api.Sql;

namespace Ctrack.Api;

/// <param name="IntervalUnit">day, week, month or year; null for a one-off.</param>
/// <param name="ToAccountId">A loan account: paying is then a transfer to it.</param>
/// <param name="Currency">Of the amount; a loan's instalment is always in the loan's.</param>
/// <param name="SeenDue">When changing: the due date the form was opened with. Refused when someone has paid it since, or the old date would come back.</param>
/// <param name="AllowDuplicate">Save even if the same bill (IBAN, reference, amount) is already there.</param>
public sealed record PlannedBody(string Name, DateOnly NextDue, long? ExpectedMinor, string? IntervalUnit, int? IntervalCount,
    Guid? CategoryId, Guid? AccountId, Guid? ToAccountId, string? Note, string? Iban, string? Reference, Guid? CommunityId,
    bool AllowDuplicate = false, string? Currency = null, DateOnly? SeenDue = null);

/// <param name="ToAmountMinor">What arrived at a loan in another currency.</param>
/// <param name="DueOn">The due date the person saw: stops the same instalment being paid twice.</param>
public sealed record PayBody(DateOnly DueOn, Guid AccountId, DateOnly PaidOn, long AmountMinor, string? Visibility, Guid? CategoryId, long? ToAmountMinor = null);

/// <summary>Planned costs, bills and loan instalments: what is due, and paying it (which writes the entry).</summary>
public static class PlannedEndpoints
{
    private static readonly string[] Units = ["day", "week", "month", "year"];

    private static Task<IResult> Run(HttpContext ctx, Db db, Func<NpgsqlConnection, NpgsqlTransaction, Task<IResult>> work) =>
        Endpoints.Guard(() => db.AsUserAsync<IResult>(ctx.User.UserId(), work));

    public static void MapPlannedEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api/planned").RequireAuthorization();

        api.MapGet("", (HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var plans = await Cmd(c, t, """
                select r.id, r.name, r.next_due as "nextDue", (r.next_due - current_date) as "daysLeft", r.expected_minor as "expectedMinor",
                       r.currency, (r.project_line_id is not null) as "forProject", r.interval_unit as "intervalUnit", r.interval_count as "intervalCount", r.due_day as "dueDay",
                       round(app.convert(1, r.currency::text, app.my_currency(), current_date), 12) as rate, app.rate_is_old(r.currency::text, app.my_currency(), current_date) as "oldRate", r.category_id as "categoryId",
                       r.account_id as "accountId", r.to_account_id as "toAccountId", r.note, r.iban, r.reference,
                       r.item_id as "itemId", i.name as "itemName", r.community_id as "communityId", (r.owner_id is null) as "communityOwned", (r.owner_id = app.current_user_id()) is true as mine,
                       app.can_edit_shared(r.owner_id, r.shared_account_id, r.community_id) as "canEdit"
                from app.recurring_costs r
                left join app.items i on i.id = r.item_id
                where r.active and r.kind = 'cost'
                order by r.next_due, r.name
                """).RowsAsync();
            // The instalments of loans, made from their plan: paid on this page too, but changed only with the loan. "series" has the amounts
            // of the next year, because they are not all the same.
            plans.AddRange(await Cmd(c, t, """
                select a.id, a.name, s.due as "nextDue", (s.due - current_date) as "daysLeft", s.minor as "expectedMinor", s.interest as "interestMinor",
                       a.currency, false as "forProject", 'month' as "intervalUnit", 1 as "intervalCount", t.due_day as "dueDay",
                       round(app.convert(1, a.currency::text, app.my_currency(), current_date), 12) as rate, app.rate_is_old(a.currency::text, app.my_currency(), current_date) as "oldRate", null::uuid as "categoryId",
                       case when app.member_role(t.pay_account_id) is not null then t.pay_account_id end as "accountId", a.id as "toAccountId", null::text as note, null::text as iban, null::text as reference,
                       i.id as "itemId", i.name as "itemName", a.community_id as "communityId", (a.owner_id is null) as "communityOwned", (a.owner_id = app.current_user_id()) is true as mine,
                       app.member_role(a.id) in ('owner', 'manager', 'contributor') as "canEdit", s.series
                from app.loan_terms t join app.accounts a on a.id = t.account_id left join app.items i on i.id = t.item_id
                cross join lateral (select min(r_due) as due, (array_agg(r_instalment order by r_due))[1] as minor, (array_agg(r_interest order by r_due))[1] as interest,
                                           json_agg(json_build_object('on', r_due, 'minor', r_instalment) order by r_due) filter (where r_due < current_date + interval '13 months') as series
                                    from app.loan_plan(a.id)) s
                where not a.archived and s.due is not null
                """).RowsAsync());
            return Results.Ok(plans.OrderBy(p => (DateOnly)p["nextDue"]!).ThenBy(p => (string)p["name"]!, StringComparer.OrdinalIgnoreCase));
        }));

        api.MapPost("", (PlannedBody b, HttpContext ctx, Db db) =>
        {
            if (Problem(b) is { } problem) return Task.FromResult(Results.BadRequest(problem));
            return Run(ctx, db, async (c, t) =>
            {
                if (b.Currency is not null && !await ProjectEndpoints.KnownCurrencyAsync(c, t, b.Currency)) return Results.BadRequest("Select a currency from the list");
                if (b.Iban is not null && !b.AllowDuplicate)
                {
                    // Bills without a real reference (SI99) are told apart by amount and due date.
                    var same = await Cmd(c, t, """
                        select paid_on from app.recurring_costs
                        where iban = @iban and coalesce(reference, '') = coalesce(@ref, '') and expected_minor is not distinct from @amount
                          and (next_due = @due or coalesce(reference, '') not in ('', 'SI99'))
                        limit 1
                        """)
                        .P("iban", Compact(b.Iban), NpgsqlDbType.Text).P("ref", Compact(b.Reference), NpgsqlDbType.Text)
                        .P("amount", b.ExpectedMinor, NpgsqlDbType.Bigint).P("due", b.NextDue, NpgsqlDbType.Date).RowAsync();
                    if (same is not null)
                        return Results.Conflict(same["paid_on"] is null
                            ? "This bill is already in Planned." : "This bill has already been paid.");
                }
                if (b.ToAccountId is not null && await Cmd(c, t, "select 1 from app.loan_terms where account_id = @id").P("id", b.ToAccountId, NpgsqlDbType.Uuid).ExecuteScalarAsync() is not null)
                    return Results.BadRequest("The instalments of this loan are already planned");
                var id = await Values(Cmd(c, t, """
                    insert into app.recurring_costs (owner_id, community_id, name, kind, interval_unit, interval_count, next_due, expected_minor,
                        category_id, account_id, to_account_id, note, iban, reference, currency)
                    values (@me, @community, @name, 'cost', @unit, @count, @due, @expected, @category, @account, @to, @note, @iban, @ref,
                        coalesce((select currency from app.accounts where id = @to), @currency, app.my_currency()))
                    returning id
                    """), b).P("me", ctx.User.UserId(), NpgsqlDbType.Uuid).ExecuteScalarAsync();
                return Results.Created($"/api/planned/{id}", new { id });
            });
        });

        api.MapPut("/{id:guid}", (Guid id, PlannedBody b, HttpContext ctx, Db db) =>
        {
            if (Problem(b) is { } problem) return Task.FromResult(Results.BadRequest(problem));
            return Run(ctx, db, async (c, t) =>
            {
                if (b.Currency is not null && !await ProjectEndpoints.KnownCurrencyAsync(c, t, b.Currency)) return Results.BadRequest("Select a currency from the list");
                var n = await Values(Cmd(c, t, """
                    update app.recurring_costs set community_id = @community, name = @name, interval_unit = @unit, interval_count = @count,
                        next_due = @due, expected_minor = @expected, category_id = @category, account_id = @account, to_account_id = @to,
                        note = @note, iban = @iban, reference = @ref, currency = coalesce((select a.currency from app.accounts a where a.id = @to), @currency, currency)
                    where id = @id and active and kind = 'cost' and (@seen is null or next_due = @seen)
                    """), b).P("id", id, NpgsqlDbType.Uuid).P("seen", b.SeenDue, NpgsqlDbType.Date).ExecuteNonQueryAsync();
                if (n == 0 && await Cmd(c, t, "select 1 from app.recurring_costs where id = @id and kind = 'cost'").P("id", id, NpgsqlDbType.Uuid).ExecuteScalarAsync() is not null)
                    return Results.Conflict("This record has been paid or changed since you opened it. Reload the page before editing.");
                return n == 0 ? Results.NotFound() : Results.NoContent();
            });
        });

        // Entries already paid from it stay.
        api.MapDelete("/{id:guid}", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var n = await Cmd(c, t, "delete from app.recurring_costs where id = @id and kind = 'cost'").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            return n == 0 ? Results.NotFound() : Results.NoContent();
        }));

        // Writes the entry (a transfer when it pays off a loan) and moves on to the next due date; a one-off is closed.
        api.MapPost("/{id:guid}/pay", (Guid id, PayBody b, HttpContext ctx, Db db) =>
        {
            if (b.AmountMinor <= 0 || b.ToAmountMinor <= 0) return Task.FromResult(Results.BadRequest("Amount must be greater than zero"));
            if (b.PaidOn.Year < 1970) return Task.FromResult(Results.BadRequest("Date is required"));
            if (b.Visibility is not null && !Visibility.All.Contains(b.Visibility)) return Task.FromResult(Results.BadRequest("Unknown visibility"));
            return Run(ctx, db, async (c, t) =>
            {
                // The row lock makes two people paying at the same moment take turns; the second sees the new due date.
                // It also needs write access: for someone who may only look, the row isn't found.
                var plan = await Cmd(c, t, """
                    select name, note, next_due, to_account_id, item_id, interval_unit, active, project_line_id, payee_text from app.recurring_costs
                    where id = @id and kind = 'cost' for update
                    """).P("id", id, NpgsqlDbType.Uuid).RowAsync();
                if (plan is null) return Results.NotFound();
                if (plan["active"] is false || (DateOnly)plan["next_due"]! != b.DueOn)
                    return Results.Conflict("This record has already been paid or changed. Reload the page.");

                var entry = await Cmd(c, t, """
                    insert into app.entries (account_id, to_account_id, created_by, kind, occurred_on, amount_minor, to_amount_minor, currency, visibility)
                    select a.id, @to, @me, case when @to is null then 'expense' else 'transfer' end, @on, @amount, @arrived, a.currency,
                           coalesce(@vis, a.default_visibility)
                    from app.accounts a where a.id = @account
                    returning id
                    """)
                    .P("to", plan["to_account_id"], NpgsqlDbType.Uuid).P("me", ctx.User.UserId(), NpgsqlDbType.Uuid)
                    .P("on", b.PaidOn, NpgsqlDbType.Date).P("amount", b.AmountMinor, NpgsqlDbType.Bigint)
                    .P("arrived", b.ToAmountMinor, NpgsqlDbType.Bigint).P("vis", b.Visibility, NpgsqlDbType.Text).P("account", b.AccountId, NpgsqlDbType.Uuid).ExecuteScalarAsync();
                if (entry is not Guid entryId) return Results.NotFound("Account not found");

                await Cmd(c, t, """
                    insert into app.entry_details (entry_id, category_id, payee_text, note, classified_by)
                    values (@id, @cat, @payee, @note, case when @cat is null then null else 'user' end)
                    """)
                    .P("id", entryId, NpgsqlDbType.Uuid).P("cat", plan["to_account_id"] is null ? b.CategoryId : null, NpgsqlDbType.Uuid)
                    .P("payee", plan["payee_text"] ?? plan["name"], NpgsqlDbType.Text).P("note", plan["note"], NpgsqlDbType.Text).ExecuteNonQueryAsync();
                if (plan["item_id"] is Guid item)
                    await Cmd(c, t, "insert into app.entry_item_links (entry_id, item_id) values (@e, @i) on conflict do nothing")
                        .P("e", entryId, NpgsqlDbType.Uuid).P("i", item, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
                else
                    await Cmd(c, t, "select app.auto_link_entry(@id)").P("id", entryId, NpgsqlDbType.Uuid).ExecuteScalarAsync();

                // Planned from a project: the payment counts as its spending, unless the project is finished or no longer the payer's to edit.
                if (plan["project_line_id"] is Guid projectLine && plan["to_account_id"] is null)
                    await Cmd(c, t, """
                        insert into app.project_entries (entry_id, project_id, line_id)
                        select e.id, l.project_id, l.id from app.project_lines l, app.entries e
                        where l.id = @line and e.id = @entry and app.can_edit_project(l.project_id)
                        """).P("line", projectLine, NpgsqlDbType.Uuid).P("entry", entryId, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();

                var next = await Cmd(c, t, "select app.advance_recurring(@id)").P("id", id, NpgsqlDbType.Uuid).ExecuteScalarAsync();
                var once = plan["interval_unit"] is null;
                if (once)
                    await Cmd(c, t, "update app.recurring_costs set paid_on = @on, paid_entry_id = @entry where id = @id")
                        .P("on", b.PaidOn, NpgsqlDbType.Date).P("entry", entryId, NpgsqlDbType.Uuid).P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
                await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "planned.pay", entryId.ToString());
                return Results.Ok(new { entryId, nextDue = once ? null : next });
            });
        });
    }

    private static string? Problem(PlannedBody b) =>
        string.IsNullOrWhiteSpace(b.Name) ? "Name is required"
        : b.NextDue.Year < 1970 ? "Due date is required"
        : b.ExpectedMinor <= 0 ? "Amount must be greater than zero"
        : b.IntervalUnit is not null && !Units.Contains(b.IntervalUnit) ? "Repeats must be day, week, month or year"
        : b.IntervalCount is < 1 or > 1000 ? "Repeat count must be between 1 and 1000"
        : b.ToAccountId is not null && b.ToAccountId == b.AccountId ? "Select a different account for paying this loan"
        : null;

    private static string? Compact(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Replace(" ", "").ToUpperInvariant();

    private static NpgsqlCommand Values(NpgsqlCommand cmd, PlannedBody b) => cmd
        .P("community", b.CommunityId, NpgsqlDbType.Uuid).P("name", b.Name.Trim(), NpgsqlDbType.Text)
        .P("unit", b.IntervalUnit, NpgsqlDbType.Text).P("count", b.IntervalCount ?? 1, NpgsqlDbType.Integer)
        .P("due", b.NextDue, NpgsqlDbType.Date).P("expected", b.ExpectedMinor, NpgsqlDbType.Bigint)
        .P("category", b.CategoryId, NpgsqlDbType.Uuid).P("account", b.AccountId, NpgsqlDbType.Uuid).P("to", b.ToAccountId, NpgsqlDbType.Uuid)
        .P("note", string.IsNullOrWhiteSpace(b.Note) ? null : b.Note.Trim(), NpgsqlDbType.Text)
        .P("iban", Compact(b.Iban), NpgsqlDbType.Text).P("ref", Compact(b.Reference), NpgsqlDbType.Text)
        .P("currency", b.Currency?.Trim().ToUpperInvariant(), NpgsqlDbType.Text);
}
