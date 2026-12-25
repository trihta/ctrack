using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Ctrack.Tests;

/// <summary>Loans with interest and what assets are worth: design 2026-12-23. The figures were worked out apart from the app.</summary>
public class LoanTests
{
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);
    private static string Day(int by) => Today.AddDays(by).ToString("yyyy-MM-dd");
    private static string Month(int by) => Today.AddMonths(by).ToString("yyyy-MM-dd");
    private static async Task<ApiFactory> StartAsync() => new(await TestDatabase.CreateAsync());

    private static async Task<Guid> AccountAsync(HttpClient c, string name, string currency = "EUR", Guid? community = null) =>
        (await c.PostJsonAsync("/api/accounts", new { name, currency, communityId = community })).Id();
    private static async Task<long> BalanceAsync(HttpClient c, Guid account) =>
        (await c.GetJsonAsync("/api/accounts")).EnumerateArray().Single(a => a.Id() == account).GetProperty("balanceMinor").GetInt64();
    private static Task<JsonElement> LoanAsync(HttpClient c, Guid loan) => c.GetJsonAsync($"/api/loans/{loan}");
    private static List<(string Due, long Instalment, long Interest, long Left)> Plan(JsonElement loan) => [.. loan.GetProperty("plan").EnumerateArray().Select(r =>
        (r.GetProperty("dueOn").GetString()!, r.GetProperty("instalmentMinor").GetInt64(), r.GetProperty("interestMinor").GetInt64(), r.GetProperty("leftMinor").GetInt64()))];
    private static async Task RefusedAsync(string text, Task<HttpResponseMessage> request)
    {
        var r = await request;
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Contains(text, (await r.Content.ReadAsStringAsync()).Replace("\\u0027", "'"));
    }

    [Fact]
    public async Task A_loan_ends_at_zero_with_the_instalment_a_bank_would_ask()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var c = api.As(await api.UserAsync("ana"));
        async Task<List<(string Due, long Instalment, long Interest, long Left)>> New(long owed, object terms, string currency = "EUR") =>
            Plan(await LoanAsync(c, (await c.PostJsonAsync("/api/loans", new { name = "Loan", currency, owedMinor = owed, terms })).Id()));

        var known = await New(10_000_000, new { nextDue = "2027-01-31", rate = 3, months = 240 });
        Assert.Equal(240, known.Count);
        Assert.Equal([("2027-01-31", 55_460, 25_000, 9_969_540), ("2027-02-28", 55_460, 24_924, 9_939_004), ("2027-03-31", 55_460, 24_848, 9_908_392)], known.Take(3));
        Assert.Equal(("2046-12-31", 55_384, 138, 0), known[^1]);
        Assert.All(known.SkipLast(1), r => Assert.Equal(55_460, r.Instalment));
        Assert.Equal(10_000_000, known.Sum(r => r.Instalment - r.Interest));
        // From the instalment and back, no interest, one month, falling instalments.
        Assert.Equal(known, await New(10_000_000, new { nextDue = "2027-01-31", rate = 3, instalmentMinor = 55_460 }));
        Assert.Equal([33L, 33, 34], (await New(100, new { nextDue = Day(3), rate = 0, months = 3 })).Select(r => r.Instalment));
        Assert.Equal([(Day(3), 10_100, 100, 0)], await New(10_000, new { nextDue = Day(3), rate = 12, months = 1 }));
        Assert.Equal([(4_100L, 100L), (4_060, 60), (2_020, 20)], (await New(10_000, new { nextDue = Day(3), rate = 12, instalmentMinor = 4_100, kind = "principal" })).Select(r => (r.Instalment, r.Interest)));
        // Whole yen: kept in hundredths, never a part of one. Three decimals are kept as two.
        var yen = await New(100_000_00, new { nextDue = "2027-01-31", rate = 1.5, months = 12 }, "JPY");
        Assert.All(yen, r => Assert.Equal((0, 0), (r.Instalment % 100, r.Interest % 100)));
        Assert.Equal((8_401_00L, 125_00L, 0L), (yen[0].Instalment, yen[0].Interest, yen[^1].Left));
        Assert.Equal(0, (await New(123_456, new { nextDue = "2027-01-31", rate = 4.125, months = 7 }, "KWD"))[^1].Left);

        await RefusedAsync("does not cover the interest", c.PostAsJsonAsync("/api/loans", new { name = "x", owedMinor = 10_000_000, terms = new { nextDue = Day(3), rate = 3, instalmentMinor = 25_000 } }));
        await RefusedAsync("the outstanding amount", c.PostAsJsonAsync("/api/loans", new { name = "x", owedMinor = 0, terms = new { nextDue = Day(3), rate = 3, months = 3 } }));
        await RefusedAsync("0 and 100 %", c.PostAsJsonAsync("/api/loans", new { name = "x", owedMinor = 5, terms = new { nextDue = Day(3), rate = 101, months = 3 } }));
        var checking = await AccountAsync(c, "Main");
        Assert.NotEqual(HttpStatusCode.OK, (await c.PutAsJsonAsync($"/api/loans/{checking}", new { nextDue = Day(3), rate = 3, months = 3 })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync($"/api/loans/{checking}")).StatusCode);
        // What the form says beforehand is what comes out.
        var shown = await c.PostJsonAsync("/api/loans/preview", new { owedMinor = 10_000_000, currency = "EUR", terms = new { nextDue = "2027-01-31", rate = 3, instalmentMinor = 55_460 } });
        Assert.Equal((240, 55_460, "2046-12-31", known.Sum(r => r.Interest)), (shown.GetProperty("months").GetInt32(), shown.GetProperty("instalmentMinor").GetInt64(), shown.GetProperty("lastDue").GetString(), shown.GetProperty("interestMinor").GetInt64()));
    }

    [Fact]
    public async Task Getting_the_money_is_no_income_and_paying_is_shared_into_debt_and_interest()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var c = api.As(await api.UserAsync("ana"));
        var main = await AccountAsync(c, "Main");
        var category = (await c.PostJsonAsync("/api/categories", new { name = "Interest" })).Id();
        var flat = (await c.PostJsonAsync("/api/items", new { name = "Flat", purchasedOn = Day(0), purchaseMinor = 15_000_000 })).Id();
        async Task<(long Worth, long Income, long Expense)> Figures()
        {
            var month = (await c.GetJsonAsync("/api/reports/cashflow?months=1"))[0];
            return ((await c.GetJsonAsync("/api/networth")).GetProperty("netWorthMinor").GetInt64(), month.GetProperty("incomeMinor").GetInt64(), month.GetProperty("expenseMinor").GetInt64());
        }
        Assert.Equal((15_000_000, 0, 0), await Figures());

        // Into an account: what one has and what one owes grow together.
        var loan = (await c.PostJsonAsync("/api/loans", new
        {
            name = "Home loan", owedMinor = 10_000_000, arrivedInId = main,
            terms = new { nextDue = Day(0), rate = 3, months = 240, categoryId = category, itemId = flat, payAccountId = main },
        })).Id();
        Assert.Equal((15_000_000, 0, 0), await Figures());
        Assert.Equal((10_000_000, -10_000_000), (await BalanceAsync(c, main), await BalanceAsync(c, loan)));
        // Straight to the seller: only the debt.
        var car = (await c.PostJsonAsync("/api/loans", new { name = "Car loan", owedMinor = 500_000, terms = new { nextDue = Month(1), rate = 5, months = 24 } })).Id();
        Assert.Equal((14_500_000, 0, 0), await Figures());

        // Under Planned like a bill, with what each month really is; it can't be changed or planned there again.
        var bill = (await c.GetJsonAsync("/api/planned")).EnumerateArray().Single(p => p.Id() == loan);
        Assert.Equal((55_460, 25_000, 0), (bill.GetProperty("expectedMinor").GetInt64(), bill.GetProperty("interestMinor").GetInt64(), bill.GetProperty("daysLeft").GetInt32()));
        Assert.Equal((loan, main, 13), (bill.GetProperty("toAccountId").GetGuid(), bill.GetProperty("accountId").GetGuid(), bill.GetProperty("series").GetArrayLength()));
        Assert.Equal(HttpStatusCode.NotFound, (await c.PutAsJsonAsync($"/api/planned/{loan}", new { name = "x", nextDue = Day(0) })).StatusCode);
        await RefusedAsync("already planned", c.PostAsJsonAsync("/api/planned", new { name = "x", nextDue = Day(0), toAccountId = loan }));

        object Pay(long amount = 55_460) => new { dueOn = Day(0), accountId = main, paidOn = Day(0), amountMinor = amount };
        await RefusedAsync("exceeds the outstanding amount", c.PostAsJsonAsync($"/api/loans/{loan}/pay", Pay(10_100_000)));
        // Twice at the same moment: once.
        var answers = await Task.WhenAll(c.PostAsJsonAsync($"/api/loans/{loan}/pay", Pay()), c.PostAsJsonAsync($"/api/loans/{loan}/pay", Pay()));
        Assert.Equal([HttpStatusCode.NoContent, HttpStatusCode.Conflict], answers.Select(a => a.StatusCode).Order());
        Assert.Equal((14_475_000, 0, 25_000), await Figures());
        Assert.Equal((10_000_000 - 55_460, -9_969_540), (await BalanceAsync(c, main), await BalanceAsync(c, loan)));
        var after = await LoanAsync(c, loan);
        Assert.Equal((239, 55_460, 24_924), (Plan(after).Count, Plan(after)[0].Instalment, Plan(after)[0].Interest));
        Assert.Equal(25_000, after.GetProperty("payments")[0].GetProperty("interestInLoanMinor").GetInt64());

        // The interest is an expense of its category, also in a forecast; the rest is none.
        var forecast = (await c.PostJsonAsync("/api/forecasts", new { name = "F", currency = "EUR", start = Today.ToString("yyyy-MM"), months = 1, parts = 1, accountIds = new[] { main } })).Id();
        var other = Assert.Single((await c.GetJsonAsync($"/api/forecasts/{forecast}")).GetProperty("other").EnumerateArray());
        Assert.Equal(("Interest", 25_000), (other.GetProperty("name").GetString(), other.GetProperty("actual")[0].GetInt64()));

        // The asset shows what is owed and what is one's own; the interest is beside its costs, not in them.
        var item = await c.GetJsonAsync($"/api/items/{flat}");
        Assert.Equal((15_000_000 - 9_969_540, 15_000_000), (item.GetProperty("yoursMinor").GetInt64(), item.GetProperty("costs").GetProperty("totalCostMinor").GetInt64()));
        Assert.Equal((9_969_540, 25_000), (item.GetProperty("loans")[0].GetProperty("owedMinor").GetInt64(), item.GetProperty("loans")[0].GetProperty("interestPaidMinor").GetInt64()));

        // The bank counted the days: 240.00 of interest. What left the account stays.
        Assert.Equal(HttpStatusCode.NoContent, (await c.PutAsJsonAsync($"/api/loans/{loan}/payments/{Day(0)}", new { interestMinor = 24_000 })).StatusCode);
        Assert.Equal((10_000_000 - 55_460, -9_968_540), (await BalanceAsync(c, main), await BalanceAsync(c, loan)));
        await RefusedAsync("below the total instalment", c.PutAsJsonAsync($"/api/loans/{loan}/payments/{Day(0)}", new { interestMinor = 55_460 }));

        // Deleting one half deletes the other, and the instalment is due again.
        var halves = (await c.GetJsonAsync($"/api/accounts/{main}/entries")).EnumerateArray().Where(e => e.GetProperty("loanPart").GetBoolean()).ToList();
        Assert.Equal(["expense", "transfer"], halves.Select(e => e.GetProperty("kind").GetString()).Order());
        Assert.Equal(HttpStatusCode.NoContent, (await c.DeleteAsync($"/api/entries/{halves[0].Id()}")).StatusCode);
        Assert.Equal((10_000_000, -10_000_000), (await BalanceAsync(c, main), await BalanceAsync(c, loan)));
        Assert.Equal((240, Day(0)), (Plan(await LoanAsync(c, loan)).Count, Plan(await LoanAsync(c, loan))[0].Due));
        // Without terms it is a plain loan again.
        Assert.Equal(HttpStatusCode.NoContent, (await c.DeleteAsync($"/api/loans/{car}")).StatusCode);
        Assert.False((await LoanAsync(c, car)).GetProperty("loan").GetProperty("hasTerms").GetBoolean());
        Assert.Equal(-500_000, await BalanceAsync(c, car));
    }

    [Fact]
    public async Task New_rates_and_extra_repayments_change_the_plan_from_then_on()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var c = api.As(await api.UserAsync("ana"));
        var main = await AccountAsync(c, "Main");
        async Task<Guid> New() => (await c.PostJsonAsync("/api/loans", new { name = "Loan", owedMinor = 1_200_000, terms = new { nextDue = "2027-01-15", rate = 6, months = 12 } })).Id();

        // From the seventh instalment on 9 %: the same end, another instalment.
        var loan = await New();
        var before = Plan(await LoanAsync(c, loan));
        Assert.Equal(HttpStatusCode.NoContent, (await c.PutAsJsonAsync($"/api/loans/{loan}/rates", new { from = "2027-06-16", rate = 9 })).StatusCode);
        var plan = Plan(await LoanAsync(c, loan));
        Assert.Equal(before.Take(6), plan.Take(6));
        Assert.Equal((before[^1].Due, 0L), (plan[^1].Due, plan[^1].Left));
        Assert.Equal(((long)Math.Round(before[5].Left * 0.0075m, MidpointRounding.AwayFromZero), true), (plan[6].Interest, plan[6].Instalment > before[6].Instalment));
        Assert.Equal(HttpStatusCode.NoContent, (await c.DeleteAsync($"/api/loans/{loan}/rates/2027-06-16")).StatusCode);
        Assert.Equal(before, Plan(await LoanAsync(c, loan)));

        // More than the instalment: shorter, or lower.
        object Repay(bool shorter, long amount = 300_000) => new { accountId = main, paidOn = Day(0), amountMinor = amount, shorter };
        await c.PostAsJsonAsync($"/api/loans/{loan}/repay", Repay(true));
        var shorter = Plan(await LoanAsync(c, loan));
        Assert.Equal((before[0].Instalment, 9, 0L), (shorter[0].Instalment, shorter.Count, shorter[^1].Left));
        var second = await New();
        await c.PostAsJsonAsync($"/api/loans/{second}/repay", Repay(false));
        var lower = Plan(await LoanAsync(c, second));
        Assert.Equal((12, before[^1].Due, true), (lower.Count, lower[^1].Due, lower[0].Instalment < before[0].Instalment));
        await RefusedAsync("exceeds the outstanding amount", c.PostAsJsonAsync($"/api/loans/{second}/repay", Repay(false, 900_001)));
        await c.PostAsJsonAsync($"/api/loans/{second}/repay", Repay(false, 900_000));
        Assert.Empty(Plan(await LoanAsync(c, second)));
        Assert.DoesNotContain((await c.GetJsonAsync("/api/planned")).EnumerateArray(), p => p.Id() == second);

        // An older loan without terms, with its instalment planned by hand: the plan takes its place.
        var old = (await c.PostJsonAsync("/api/accounts", new { name = "Old", type = "loan", openingMinor = -60_000 })).Id();
        await c.PostJsonAsync("/api/planned", new { name = "By hand", nextDue = Day(5), expectedMinor = 5_000, intervalUnit = "month", toAccountId = old });
        var set = await c.PutAsJsonAsync($"/api/loans/{old}", new { nextDue = Day(5), rate = 0, instalmentMinor = 5_000 });
        Assert.Equal("By hand", (await set.JsonAsync()).GetProperty("replaced")[0].GetString());
        Assert.Equal(5_000, Assert.Single((await c.GetJsonAsync("/api/planned")).EnumerateArray(), p => p.GetProperty("toAccountId").ValueKind != JsonValueKind.Null && p.GetProperty("toAccountId").GetGuid() == old).GetProperty("expectedMinor").GetInt64());
    }

    [Fact]
    public async Task A_loan_in_another_currency_is_paid_with_what_left_the_account()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var c = api.As(await api.UserAsync("ana"));
        var main = await AccountAsync(c, "Main");
        var loan = (await c.PostJsonAsync("/api/loans", new { name = "Dollars", currency = "USD", owedMinor = 100_000, terms = new { nextDue = Day(0), rate = 12, months = 10 } })).Id();
        var next = Plan(await LoanAsync(c, loan))[0];
        Assert.Equal((10_558, 1_000), (next.Instalment, next.Interest));
        await RefusedAsync("the amount debited", c.PostAsJsonAsync($"/api/loans/{loan}/pay", new { dueOn = Day(0), accountId = main, paidOn = Day(0), amountMinor = 10_558 }));
        await c.PostAsJsonAsync($"/api/loans/{loan}/pay", new { dueOn = Day(0), accountId = main, paidOn = Day(0), amountMinor = 10_558, leftMinor = 9_000 });
        Assert.Equal((-9_000, -90_442), (await BalanceAsync(c, main), await BalanceAsync(c, loan)));
        Assert.Equal(852, (await c.GetJsonAsync("/api/reports/cashflow?months=1"))[0].GetProperty("expenseMinor").GetInt64()); // 9000 x 1000 / 10558
    }

    [Fact]
    public async Task Loans_follow_the_rights_of_the_account_and_name_nothing_private()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka, vid, eve) = (await api.UserAsync("ana"), await api.UserAsync("luka"), await api.UserAsync("vid"), await api.UserAsync("eve"));
        var (a, l, v, e) = (api.As(ana), api.As(luka), api.As(vid), api.As(eve));
        var super = api.Db.ConnectionString("super");
        var home = (await a.PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        await Q.Exec(super, null, $"insert into app.community_members (community_id, user_id, role) values ('{home}', '{luka}', 'member'), ('{home}', '{vid}', 'viewer')");
        // The loan is shared; the account it is paid from, the asset and the category are Ana's own.
        var own = await AccountAsync(a, "Ana's own");
        var ring = (await a.PostJsonAsync("/api/items", new { name = "Secret ring", purchaseMinor = 100_000, purchasedOn = Day(0) })).Id();
        var category = (await a.PostJsonAsync("/api/categories", new { name = "Secret category" })).Id();
        object Terms(int months = 10) => new { nextDue = Day(0), rate = 12, months, itemId = ring, categoryId = category, payAccountId = own };
        var loan = (await a.PostJsonAsync("/api/loans", new { name = "Shared loan", owedMinor = 100_000, communityId = home, terms = Terms() })).Id();
        await a.PostAsJsonAsync($"/api/loans/{loan}/pay", new { dueOn = Day(0), accountId = own, paidOn = Day(0), amountMinor = 10_558, visibility = "amount_only" });

        // A stranger: nothing, in the API and in every table.
        Assert.Equal(HttpStatusCode.NotFound, (await e.GetAsync($"/api/loans/{loan}")).StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, (await e.PutAsJsonAsync($"/api/loans/{loan}", Terms())).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await e.DeleteAsync($"/api/loans/{loan}")).StatusCode);
        foreach (var table in new[] { "loan_terms", "loan_rates", "loan_payments" })
        {
            Assert.Equal(0, await Q.Scalar<long>(api.Db.ConnectionString("ctrack_app"), eve, $"select count(*) from app.{table}"));
            Assert.Equal(1, await Q.Scalar<long>(api.Db.ConnectionString("ctrack_app"), vid, $"select count(*) from app.{table}"));
            await Assert.ThrowsAsync<Npgsql.PostgresException>(() => Q.Scalar<long>(api.Db.ConnectionString("ctrack_admin"), null, $"select count(*) from app.{table}"));
            await Assert.ThrowsAsync<Npgsql.PostgresException>(() => Q.Scalar<long>(api.Db.ConnectionString("ctrack_worker"), null, $"select count(*) from app.{table}"));
        }
        // Luka and Vid see the loan and its plan, but not the interest that left Ana's account, nor what it was for.
        foreach (var c in new[] { l, v })
        {
            var seen = await LoanAsync(c, loan);
            Assert.Equal(9, Plan(seen).Count);
            var payment = seen.GetProperty("payments")[0];
            Assert.True(payment.GetProperty("hidden").GetBoolean());
            Assert.Equal(JsonValueKind.Null, payment.GetProperty("interestMinor").ValueKind);
            var planned = (await c.GetJsonAsync("/api/planned")).EnumerateArray().Single(p => p.Id() == loan);
            foreach (var text in new[] { seen.GetRawText(), planned.GetRawText() })
                foreach (var secret in new[] { own.ToString(), ring.ToString(), category.ToString(), "Secret" }) Assert.DoesNotContain(secret, text);
        }
        // A viewer looks; a member pays and changes, and can't take away what he doesn't see.
        Assert.False((await LoanAsync(v, loan)).GetProperty("loan").GetProperty("canEdit").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await v.PutAsJsonAsync($"/api/loans/{loan}", Terms())).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await v.PutAsJsonAsync($"/api/loans/{loan}/rates", new { from = Day(0), rate = 1 })).StatusCode);
        var due = Plan(await LoanAsync(l, loan))[0].Due;
        Assert.Equal(HttpStatusCode.OK, (await l.PutAsJsonAsync($"/api/loans/{loan}", new { nextDue = due, rate = 12, months = 20 })).StatusCode);
        Assert.Equal((own, ring), ((await LoanAsync(a, loan)).GetProperty("loan").GetProperty("payAccountId").GetGuid(), (await LoanAsync(a, loan)).GetProperty("loan").GetProperty("itemId").GetGuid()));
        Assert.Equal(HttpStatusCode.Forbidden, (await l.PostAsJsonAsync($"/api/loans/{loan}/pay", new { dueOn = due, accountId = own, paidOn = Day(0), amountMinor = 100 })).StatusCode);
        await RefusedAsync("Only the person who recorded", l.PutAsJsonAsync($"/api/loans/{loan}/payments/{Day(0)}", new { interestMinor = 5 }));
        var lukas = await AccountAsync(l, "Luka's");
        Assert.Equal(HttpStatusCode.NoContent, (await l.PostAsJsonAsync($"/api/loans/{loan}/pay", new { dueOn = due, accountId = lukas, paidOn = Day(0), amountMinor = 5_000 })).StatusCode);

        // Ana's copy has it all; Luka's, once the loan is the community's, doesn't name what is Ana's.
        await a.PostJsonAsync($"/api/communities/{home}/hand-over", new { kind = "account", recordId = loan });
        var copy = await CalculationFixTests.CopyAsync(api, l);
        Assert.Contains(loan.ToString(), copy["restore/loan_terms.jsonl"]);
        foreach (var secret in new[] { own, ring }) Assert.DoesNotContain(secret.ToString(), copy["restore/loan_terms.jsonl"]);
        var interest = await Q.Scalar<Guid>(super, null, $"select interest_entry_id from app.loan_payments where due_on = '{Day(0)}'");
        Assert.DoesNotContain(interest.ToString(), copy["restore/loan_payments.jsonl"]);

        // The community goes with the loan: Ana's and Luka's own accounts keep every cent of what they paid.
        var (anas, his) = (await BalanceAsync(a, own), await BalanceAsync(l, lukas));
        Assert.Equal((-10_558, -5_000), (anas, his));
        Assert.Equal(HttpStatusCode.NoContent, (await a.DeleteAsync($"/api/communities/{home}?withEverything=true")).StatusCode);
        Assert.Equal((anas, his), (await BalanceAsync(a, own), await BalanceAsync(l, lukas)));
        Assert.Equal(0, await Q.Scalar<long>(super, null, "select (select count(*) from app.loan_terms) + (select count(*) from app.loan_payments)"));
    }

    [Fact]
    public async Task An_amount_only_payment_from_a_shared_account_does_not_say_what_it_was_for()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka) = (await api.UserAsync("ana"), await api.UserAsync("luka"));
        var (a, l) = (api.As(ana), api.As(luka));
        var home = (await a.PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        await Q.Exec(api.Db.ConnectionString("super"), null, $"insert into app.community_members (community_id, user_id, role) values ('{home}', '{luka}', 'member')");
        var joint = await AccountAsync(a, "Joint", community: home);
        var flat = (await a.PostJsonAsync("/api/items", new { name = "Flat", purchaseMinor = 100_000, purchasedOn = Day(0), communityId = home })).Id();
        var loan = (await a.PostJsonAsync("/api/loans", new { name = "Loan", owedMinor = 100_000, communityId = home, terms = new { nextDue = Day(0), rate = 12, months = 10, itemId = flat } })).Id();
        await a.PostAsJsonAsync($"/api/loans/{loan}/pay", new { dueOn = Day(0), accountId = joint, paidOn = Day(0), amountMinor = 10_558, visibility = "amount_only" });
        async Task<(bool Hidden, long Beside, int Parts, int Private)> SeenAsync(HttpClient c)
        {
            var entries = (await c.GetJsonAsync($"/api/accounts/{joint}/entries")).EnumerateArray().ToList();
            Assert.Equal([1_000L, 9_558], entries.Select(x => x.GetProperty("amountMinor").GetInt64()).Order());
            return ((await LoanAsync(c, loan)).GetProperty("payments")[0].GetProperty("hidden").GetBoolean(),
                (await c.GetJsonAsync($"/api/items/{flat}")).GetProperty("loans")[0].GetProperty("interestPaidMinor").GetInt64(),
                entries.Count(x => x.GetProperty("loanPart").GetBoolean()), entries.Count(x => x.GetProperty("details").ValueKind == JsonValueKind.Null));
        }
        // Luka sees both amounts, as the account's rules say, but nothing calls one of them interest.
        Assert.Equal((false, 1_000L, 2, 0), await SeenAsync(a));
        Assert.Equal((true, 0L, 0, 2), await SeenAsync(l));
    }

    [Fact]
    public async Task A_community_account_that_goes_leaves_a_personal_loan_as_it_is()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var a = api.As(await api.UserAsync("ana"));
        var home = (await a.PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        var joint = await AccountAsync(a, "Joint", community: home);
        await a.PostJsonAsync($"/api/communities/{home}/hand-over", new { kind = "account", recordId = joint });
        var loan = (await a.PostJsonAsync("/api/loans", new { name = "Mine", owedMinor = 100_000, terms = new { nextDue = Day(0), rate = 12, months = 10, payAccountId = joint } })).Id();
        await a.PostAsJsonAsync($"/api/loans/{loan}/pay", new { dueOn = Day(0), accountId = joint, paidOn = Day(0), amountMinor = 10_558 });
        Assert.Equal(-90_442, await BalanceAsync(a, loan));
        Assert.Equal(HttpStatusCode.NoContent, (await a.DeleteAsync($"/api/communities/{home}?withEverything=true")).StatusCode);
        Assert.Equal(-90_442, await BalanceAsync(a, loan));
    }

    [Fact]
    public async Task An_asset_is_worth_what_its_kind_of_change_says()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var c = api.As(await api.UserAsync("ana"));
        async Task<(long? Value, long Monthly, long Gained)> New(object body)
        {
            var costs = (await c.GetJsonAsync($"/api/items/{(await c.PostJsonAsync("/api/items", body)).Id()}")).GetProperty("costs");
            var value = costs.GetProperty("valueMinor");
            return (value.ValueKind == JsonValueKind.Null ? null : value.GetInt64(), costs.GetProperty("monthlyMinor").GetInt64(), costs.GetProperty("gainedMinor").GetInt64());
        }
        // A day in the middle of a month, so that whole months are whole whatever today is.
        string Ago(int months) => new DateOnly(Today.Year, Today.Month, 1).AddMonths(-months).ToString("yyyy-MM-dd");
        Assert.Equal((100_000, 0, 0), await New(new { name = "same", purchasedOn = Ago(24), purchaseMinor = 100_000 }));
        Assert.Equal((120_000, 0, 20_000), await New(new { name = "same, appraised", purchasedOn = Ago(24), purchaseMinor = 100_000, currentValueMinor = 120_000 }));
        // 1000 to 200 over 40 months: 20 a month.
        Assert.Equal((52_000, 2_000, 0), await New(new { name = "evenly", purchasedOn = Ago(24), purchaseMinor = 100_000, valuation = "linear", usefulLifeMonths = 40, residualMinor = 20_000 }));
        Assert.Equal((20_000, 0, 0), await New(new { name = "used up", purchasedOn = Ago(41), purchaseMinor = 100_000, valuation = "linear", usefulLifeMonths = 40, residualMinor = 20_000 }));
        // Appraised at 840 after 20 months: 640 over the 20 left, 4 of them gone.
        Assert.Equal((71_200, 3_200, 0), await New(new { name = "evenly, appraised", purchasedOn = Ago(24), purchaseMinor = 100_000, valuation = "linear", usefulLifeMonths = 40, residualMinor = 20_000, currentValueMinor = 84_000, valueAsOf = Ago(4) }));
        Assert.Equal((106_090, 0, 6_090), await New(new { name = "flat", purchasedOn = Ago(24), purchaseMinor = 100_000, valuation = "yearly", yearlyChange = 3 }));
        // 20 % less a year: 800 after one, 640 after two; the last year took 160, 13.33 a month.
        Assert.Equal((64_000, 1_333, 0), await New(new { name = "car", purchasedOn = Ago(24), purchaseMinor = 100_000, valuation = "yearly", yearlyChange = -20 }));
        Assert.Equal((100_000, 0, 0), await New(new { name = "not bought yet", purchasedOn = Today.AddMonths(3).ToString("yyyy-MM-dd"), purchaseMinor = 100_000, valuation = "yearly", yearlyChange = 50 }));
        Assert.Equal(((long?)null, 0, 0), await New(new { name = "no price" }));
        await RefusedAsync("annual change", c.PostAsJsonAsync("/api/items", new { name = "x", purchasedOn = Ago(1), purchaseMinor = 1, valuation = "yearly" }));
        await RefusedAsync("requires a purchase price", c.PostAsJsonAsync("/api/items", new { name = "x", valuation = "linear", usefulLifeMonths = 3 }));

        // Net worth uses the same values; what isn't bought yet is not in it.
        Assert.Equal(100_000 + 120_000 + 52_000 + 20_000 + 71_200 + 106_090 + 64_000, (await c.GetJsonAsync("/api/networth")).GetProperty("assetsMinor").GetInt64());

        // Cost per month: owned for two months, 60 paid in each.
        var main = await AccountAsync(c, "Main");
        var bike = (await c.PostJsonAsync("/api/items", new { name = "Bike", purchasedOn = Today.AddMonths(-2).ToString("yyyy-MM-dd"), purchaseMinor = 9_999 })).Id();
        foreach (var day in new[] { -20, -1 })
        {
            var id = (await c.PostJsonAsync("/api/entries", new { accountId = main, kind = "expense", occurredOn = Day(day), amountMinor = 6_000 })).Id();
            await c.PutAsJsonAsync($"/api/entries/{id}/items", new { links = new[] { new { itemId = bike } } });
        }
        Assert.Equal(6_000, (await c.GetJsonAsync($"/api/items/{bike}")).GetProperty("costs").GetProperty("monthlyMinor").GetInt64());
    }

    [Fact]
    public async Task Assets_keep_their_value_through_the_update()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var db = await TestDatabase.CreateAsync(before: "0028");
        var super = db.ConnectionString("super");
        var ana = await Q.Scalar<Guid>(db.ConnectionString("ctrack_app"), null, "select app.resolve_user('google', 'ana', 'ana@example.com', 'ana', true)");
        await Q.Exec(super, null, $"""
            insert into app.items (owner_id, name, purchase_minor, purchased_on, valuation, current_value_minor, value_as_of, useful_life_months, residual_minor) values
              ('{ana}', 'a', 100000, current_date - 500, 'manual', 70000, current_date - 9, null, 0), ('{ana}', 'b', 100000, current_date - 500, 'manual', null, null, null, 0),
              ('{ana}', 'c', 100000, current_date - 500, 'linear', 5, current_date - 9, 60, 1000), ('{ana}', 'd', 100000, current_date - 500, 'none', null, null, null, 0),
              ('{ana}', 'e', 100000, current_date - 500, 'linear', null, null, 3, 1000)
            """);
        const string values = "select string_agg(name || coalesce(app.asset_value(id), -1), ',' order by name) from app.items";
        var before = await Q.Scalar<string>(super, null, values);
        await db.UpgradeAsync();
        Assert.Equal(before, await Q.Scalar<string>(super, null, values));
    }
}
