using Ctrack.Core;
using Npgsql;
using NpgsqlTypes;
using static Ctrack.Api.Sql;

namespace Ctrack.Api;

/// <param name="Kind">annuity: the same instalment every month; principal: the same part of the debt, so the instalment falls.</param>
/// <param name="NextDue">When the next instalment is due.</param>
/// <param name="Months">How long the loan still runs; or InstalmentMinor, from which it follows. Neither: as it was.</param>
public sealed record LoanTermsBody(DateOnly NextDue, decimal Rate, int? Months = null, long? InstalmentMinor = null, string? Kind = null, Guid? CategoryId = null, Guid? ItemId = null, Guid? PayAccountId = null);
/// <param name="ArrivedInId">The account the money arrived in; none when it went straight to the seller, or the loan is an older one.</param>
/// <param name="ArrivedMinor">What arrived, when that account has another currency.</param>
public sealed record NewLoanBody(string Name, string? Currency, long OwedMinor, LoanTermsBody Terms, Guid? ArrivedInId = null, DateOnly? ArrivedOn = null, long? ArrivedMinor = null, Guid? CommunityId = null);
public sealed record LoanPreviewBody(long OwedMinor, string Currency, LoanTermsBody Terms);
/// <param name="AmountMinor">The whole instalment in the loan's currency.</param>
/// <param name="InterestMinor">Its interest; left out, as planned.</param>
/// <param name="LeftMinor">What left the account, when that has another currency.</param>
public sealed record LoanPayBody(DateOnly DueOn, Guid AccountId, DateOnly PaidOn, long AmountMinor, long? InterestMinor = null, long? LeftMinor = null, string? Visibility = null);
/// <param name="InterestMinor">In the currency of the account it was paid from.</param>
public sealed record LoanSplitBody(long InterestMinor);
/// <param name="Shorter">The same instalment and an earlier end; else the same end and a lower instalment.</param>
public sealed record LoanRepayBody(Guid AccountId, DateOnly PaidOn, long AmountMinor, bool Shorter, long? LeftMinor = null, string? Visibility = null);
public sealed record LoanRateBody(DateOnly From, decimal Rate);

/// <summary>
/// Loans with interest and instalments. What is owed is the account's balance; the calculation is in SQL functions (0028), so that
/// row-level security applies and there is one plan for every page.
/// </summary>
public static class LoanEndpoints
{
    private const long Largest = 100_000_000_000_000;

    private static Task<IResult> Run(HttpContext ctx, Db db, Func<NpgsqlConnection, NpgsqlTransaction, Task<IResult>> work) =>
        Endpoints.Guard(() => db.AsUserAsync<IResult>(ctx.User.UserId(), work));

    public static void MapLoanEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api/loans").RequireAuthorization();

        // Everything the account's page shows. The interest of a payment only to who may see that entry's details: it can be on somebody's
        // own account, and where only its amount is shown, this would say what it was for.
        api.MapGet("/{id:guid}", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var loan = await Cmd(c, t, """
                select a.id, a.name, a.currency::text as currency, app.balance_before(a.id, current_date + 1) * -1 as "owedMinor",
                       app.member_role(a.id) in ('owner', 'manager', 'contributor') as "canEdit", t.kind, t.account_id is not null as "hasTerms",
                       case when app.member_role(t.pay_account_id) is not null then t.pay_account_id end as "payAccountId",
                       k.id as "categoryId", i.id as "itemId", i.name as "itemName"
                from app.accounts a left join app.loan_terms t on t.account_id = a.id
                left join app.items i on i.id = t.item_id left join app.categories k on k.id = t.interest_category_id
                where a.id = @id and a.type = 'loan'
                """).P("id", id, NpgsqlDbType.Uuid).RowAsync();
            if (loan is null) return Results.NotFound();
            if (loan["hasTerms"] is false) return Results.Ok(new { loan, plan = Array.Empty<object>(), rates = Array.Empty<object>(), payments = Array.Empty<object>() });
            var plan = await Cmd(c, t, """
                select r_due as "dueOn", r_rate as rate, r_interest as "interestMinor", r_principal as "principalMinor", r_instalment as "instalmentMinor", r_left as "leftMinor" from app.loan_plan(@id) order by r_due
                """).P("id", id, NpgsqlDbType.Uuid).RowsAsync();
            var rates = await Cmd(c, t, "select valid_from as \"from\", rate from app.loan_rates where account_id = @id order by valid_from").P("id", id, NpgsqlDbType.Uuid).RowsAsync();
            var payments = await Cmd(c, t, """
                select p.due_on as "dueOn", coalesce(e.occurred_on, x.occurred_on) as "paidOn", coalesce(e.to_amount_minor, e.amount_minor) as "principalMinor",
                       coalesce(e.currency, x.currency)::text as "paidCurrency", coalesce(e.amount_minor, 0) + coalesce(x.amount_minor, 0) as "paidMinor", x.amount_minor as "interestMinor",
                       (p.interest_entry_id is not null and x.id is null or p.principal_entry_id is not null and e.id is null) as "hidden",
                       coalesce(e.created_by = app.current_user_id(), false) as mine,
                       round(coalesce(x.amount_minor, 0) * coalesce(e.to_amount_minor::numeric / e.amount_minor, app.convert(1, x.currency::text, a.currency::text, x.occurred_on), 1))::bigint as "interestInLoanMinor"
                from app.loan_payments p join app.accounts a on a.id = p.account_id
                left join app.entries e on e.id = p.principal_entry_id left join app.entries x on x.id = p.interest_entry_id and app.can_see_details(x.id)
                where p.account_id = @id order by p.due_on desc
                """).P("id", id, NpgsqlDbType.Uuid).RowsAsync();
            return Results.Ok(new { loan, plan, rates, payments });
        }));

        // A new loan with its account, in one step: half of it would be a wrong net worth.
        api.MapPost("", (NewLoanBody b, HttpContext ctx, Db db) =>
        {
            if (string.IsNullOrWhiteSpace(b.Name)) return Task.FromResult(Results.BadRequest("Name is required"));
            if (b.OwedMinor is <= 0 or > Largest) return Task.FromResult(Results.BadRequest("Enter the outstanding amount, greater than zero"));
            if (b.ArrivedMinor is <= 0) return Task.FromResult(Results.BadRequest("Amount must be greater than zero"));
            if (Problem(b.Terms, true) is { } problem) return Task.FromResult(Results.BadRequest(problem));
            return Run(ctx, db, async (c, t) =>
            {
                var currency = b.Currency?.Trim().ToUpperInvariant() ?? (string)(await Cmd(c, t, "select app.my_currency()").ExecuteScalarAsync())!;
                if (!await ProjectEndpoints.KnownCurrencyAsync(c, t, currency)) return Results.BadRequest("Select a currency from the list");
                var id = (Guid)(await Cmd(c, t, """
                    insert into app.accounts (owner_id, name, type, currency, opening_minor, community_id) values (app.current_user_id(), @name, 'loan', @currency, @opening, @community) returning id
                    """).P("name", b.Name.Trim(), NpgsqlDbType.Text).P("currency", currency, NpgsqlDbType.Text).P("opening", b.ArrivedInId is null ? -b.OwedMinor : 0L, NpgsqlDbType.Bigint)
                    .P("community", b.CommunityId, NpgsqlDbType.Uuid).ExecuteScalarAsync())!;
                if (b.ArrivedInId is { } into)
                {
                    // Getting the money is no income: it moves from the loan to the account.
                    var entry = await Cmd(c, t, """
                        insert into app.entries (account_id, to_account_id, created_by, kind, occurred_on, amount_minor, to_amount_minor, currency, visibility)
                        select @loan, a.id, app.current_user_id(), 'transfer', coalesce(@on, current_date), @amount, @arrived, @currency, a.default_visibility from app.accounts a where a.id = @into returning id
                        """).P("loan", id, NpgsqlDbType.Uuid).P("on", b.ArrivedOn, NpgsqlDbType.Date).P("amount", b.OwedMinor, NpgsqlDbType.Bigint).P("arrived", b.ArrivedMinor, NpgsqlDbType.Bigint)
                        .P("currency", currency, NpgsqlDbType.Text).P("into", into, NpgsqlDbType.Uuid).ExecuteScalarAsync();
                    if (entry is not Guid entryId) return Results.NotFound("Account not found");
                    await Cmd(c, t, "insert into app.entry_details (entry_id, payee_text) values (@e, @name)").P("e", entryId, NpgsqlDbType.Uuid).P("name", b.Name.Trim(), NpgsqlDbType.Text).ExecuteNonQueryAsync();
                }
                await SetTermsAsync(c, t, id, b.Terms);
                await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "loan.create", id.ToString());
                return Results.Created($"/api/accounts/{id}", new { id });
            });
        });

        // What a form would give, before it is saved.
        api.MapPost("/preview", (LoanPreviewBody b, HttpContext ctx, Db db) =>
        {
            if (b.OwedMinor is <= 0 or > Largest) return Task.FromResult(Results.BadRequest("Enter the outstanding amount, greater than zero"));
            if (Problem(b.Terms, true) is { } problem) return Task.FromResult(Results.BadRequest(problem));
            return Run(ctx, db, async (c, t) =>
            {
                var kind = b.Terms.Kind ?? "annuity";
                var months = b.Terms.Months ?? await Cmd(c, t, "select app.loan_months(@owed, @kind, @rate, app.smallest_amount(@currency), @instalment)")
                    .P("owed", b.OwedMinor, NpgsqlDbType.Bigint).P("kind", kind, NpgsqlDbType.Text).P("rate", b.Terms.Rate, NpgsqlDbType.Numeric).P("currency", b.Currency, NpgsqlDbType.Text)
                    .P("instalment", b.Terms.InstalmentMinor, NpgsqlDbType.Bigint).ExecuteScalarAsync() as int?;
                if (months is null) return Results.Ok(new { months, note = "The instalment is too low. It must cover the interest and repay the loan within 100 years." });
                return Results.Ok(await Cmd(c, t, """
                    select @months as months, (array_agg(r_instalment order by r_due))[1] as "instalmentMinor", max(r_due) as "lastDue", sum(r_interest)::bigint as "interestMinor", null::text as note
                    from app.loan_schedule(@owed, @kind, (select array_agg(app.day_in_month((date_trunc('month', @first::timestamp) + make_interval(months => k))::date, extract(day from @first)::int) order by k) from generate_series(0, @months - 1) k),
                      array[@first], array[@rate], app.smallest_amount(@currency),
                      -- With a typed instalment that one; with equal parts of the debt, what is left of it after the first interest.
                      case when @instalment is not null then @instalment - case when @kind = 'principal' then (select r_interest from app.loan_schedule(@owed, 'principal', array[@first], array[@first], array[@rate], app.smallest_amount(@currency))) else 0 end end, @first)
                    """).P("months", months, NpgsqlDbType.Integer).P("owed", b.OwedMinor, NpgsqlDbType.Bigint).P("kind", kind, NpgsqlDbType.Text).P("first", b.Terms.NextDue, NpgsqlDbType.Date)
                    .P("rate", b.Terms.Rate, NpgsqlDbType.Numeric).P("currency", b.Currency, NpgsqlDbType.Text).P("instalment", b.Terms.InstalmentMinor, NpgsqlDbType.Bigint).RowAsync());
            });
        });

        api.MapPut("/{id:guid}", (Guid id, LoanTermsBody b, HttpContext ctx, Db db) =>
        {
            if (Problem(b, false) is { } problem) return Task.FromResult(Results.BadRequest(problem));
            return Run(ctx, db, async (c, t) =>
            {
                // The plan takes the place of a cost that was planned by hand for the same loan, or the instalment would be there twice.
                var replaced = await Cmd(c, t, """
                    update app.recurring_costs r set active = false
                    where r.to_account_id = @id and r.active and app.can_edit_shared(r.owner_id, r.shared_account_id, r.community_id)
                      and not exists (select 1 from app.loan_terms where account_id = @id) returning name
                    """).P("id", id, NpgsqlDbType.Uuid).RowsAsync();
                await SetTermsAsync(c, t, id, b);
                await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "loan.terms", id.ToString());
                return Results.Ok(new { replaced = replaced.Select(r => r["name"]) });
            });
        });

        // Back to a loan without instalments. What was paid stays in the ledger.
        api.MapDelete("/{id:guid}", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            await Cmd(c, t, "delete from app.loan_terms where account_id = @id").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync() == 0 ? Results.NotFound() : Results.NoContent()));

        api.MapPost("/{id:guid}/pay", (Guid id, LoanPayBody b, HttpContext ctx, Db db) =>
        {
            if (Paid(b.AmountMinor, b.LeftMinor, b.PaidOn, b.Visibility) is { } problem) return Task.FromResult(Results.BadRequest(problem));
            return Run(ctx, db, async (c, t) =>
            {
                var done = await Cmd(c, t, "select app.loan_pay(@id, @due, @account, @on, @amount, @interest, @left, @vis)").P("id", id, NpgsqlDbType.Uuid).P("due", b.DueOn, NpgsqlDbType.Date)
                    .P("account", b.AccountId, NpgsqlDbType.Uuid).P("on", b.PaidOn, NpgsqlDbType.Date).P("amount", b.AmountMinor, NpgsqlDbType.Bigint).P("interest", b.InterestMinor, NpgsqlDbType.Bigint)
                    .P("left", b.LeftMinor, NpgsqlDbType.Bigint).P("vis", b.Visibility, NpgsqlDbType.Text).ExecuteScalarAsync();
                if (done is not true) return Results.Conflict("This instalment has already been paid, or the plan has changed. Reload the page.");
                await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "loan.pay", id.ToString());
                return Results.NoContent();
            });
        });

        // The bank counts days differently: its interest instead of ours. What left the account stays.
        api.MapPut("/{id:guid}/payments/{due}", (Guid id, DateOnly due, LoanSplitBody b, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            await Cmd(c, t, "select app.loan_split(@id, @due, @interest)").P("id", id, NpgsqlDbType.Uuid).P("due", due, NpgsqlDbType.Date).P("interest", b.InterestMinor, NpgsqlDbType.Bigint).ExecuteNonQueryAsync();
            await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "loan.split", id.ToString());
            return Results.NoContent();
        }));

        api.MapPost("/{id:guid}/repay", (Guid id, LoanRepayBody b, HttpContext ctx, Db db) =>
        {
            if (Paid(b.AmountMinor, b.LeftMinor, b.PaidOn, b.Visibility) is { } problem) return Task.FromResult(Results.BadRequest(problem));
            return Run(ctx, db, async (c, t) =>
            {
                var entry = await Cmd(c, t, "select app.loan_repay(@id, @account, @on, @amount, @left, @shorter, @vis)").P("id", id, NpgsqlDbType.Uuid).P("account", b.AccountId, NpgsqlDbType.Uuid)
                    .P("on", b.PaidOn, NpgsqlDbType.Date).P("amount", b.AmountMinor, NpgsqlDbType.Bigint).P("left", b.LeftMinor, NpgsqlDbType.Bigint).P("shorter", b.Shorter, NpgsqlDbType.Boolean)
                    .P("vis", b.Visibility, NpgsqlDbType.Text).ExecuteScalarAsync();
                await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "loan.repay", entry?.ToString());
                return Results.NoContent();
            });
        });

        api.MapPut("/{id:guid}/rates", (Guid id, LoanRateBody b, HttpContext ctx, Db db) =>
            b.Rate is < 0 or > 100 || b.From.Year < 1970 ? Task.FromResult(Results.BadRequest("The rate must be between 0 and 100 % per year")) : Run(ctx, db, async (c, t) => await SetRateAsync(c, t, id, b.From, b.Rate)));
        api.MapDelete("/{id:guid}/rates/{from}", (Guid id, DateOnly from, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) => await SetRateAsync(c, t, id, from, null)));
    }

    private static async Task<IResult> SetRateAsync(NpgsqlConnection c, NpgsqlTransaction t, Guid id, DateOnly from, decimal? rate)
    {
        await Cmd(c, t, "select app.loan_set_rate(@id, @from, @rate)").P("id", id, NpgsqlDbType.Uuid).P("from", from, NpgsqlDbType.Date).P("rate", rate, NpgsqlDbType.Numeric).ExecuteNonQueryAsync();
        return Results.NoContent();
    }

    private static Task<int> SetTermsAsync(NpgsqlConnection c, NpgsqlTransaction t, Guid id, LoanTermsBody b) =>
        Cmd(c, t, "select app.loan_set_terms(@id, @kind, @first, @rate, @months, @instalment, @category, @item, @pay)").P("id", id, NpgsqlDbType.Uuid).P("kind", b.Kind ?? "annuity", NpgsqlDbType.Text)
            .P("first", b.NextDue, NpgsqlDbType.Date).P("rate", b.Rate, NpgsqlDbType.Numeric).P("months", b.Months, NpgsqlDbType.Integer).P("instalment", b.InstalmentMinor, NpgsqlDbType.Bigint)
            .P("category", b.CategoryId, NpgsqlDbType.Uuid).P("item", b.ItemId, NpgsqlDbType.Uuid).P("pay", b.PayAccountId, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();

    private static string? Problem(LoanTermsBody b, bool isNew) =>
        b.NextDue.Year is < 1970 or > 2200 ? "Enter the due date of the next instalment"
        : b.Rate is < 0 or > 100 ? "The rate must be between 0 and 100 % per year"
        : b.Kind is not (null or "annuity" or "principal") ? "Unknown kind of instalment"
        : b.Months is not null && b.InstalmentMinor is not null || isNew && b.Months is null && b.InstalmentMinor is null ? "Enter the remaining term or the instalment"
        : b.Months is < 1 or > 1200 ? "A loan runs for 1 month to 100 years"
        : b.InstalmentMinor is <= 0 or > Largest ? "Enter an instalment greater than zero" : null;

    private static string? Paid(long amount, long? left, DateOnly on, string? visibility) =>
        amount <= 0 || left <= 0 ? "Amount must be greater than zero"
        : amount > Largest || left > Largest ? "The amount is too large"
        : on.Year < 1970 ? "Date is required"
        : visibility is not null && !Visibility.All.Contains(visibility) ? "Unknown visibility" : null;
}
