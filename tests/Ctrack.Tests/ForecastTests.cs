using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;

namespace Ctrack.Tests;

/// <summary>Forecasts: what counts where, what a table starts with, and who sees and changes it.</summary>
public class ForecastTests
{
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);
    private static readonly DateOnly ThisMonth = new(Today.Year, Today.Month, 1);
    private static string Month(int by) => ThisMonth.AddMonths(by).ToString("yyyy-MM");
    private static string Day(int by) => ThisMonth.AddMonths(by).ToString("yyyy-MM-dd");
    private static long[] Longs(JsonElement e) => [.. e.EnumerateArray().Select(x => (long)Math.Round(x.GetDecimal(), MidpointRounding.AwayFromZero))];

    private static async Task<Guid> CategoryAsync(HttpClient c, string name, string kind = "expense", string group = "", Guid? community = null) =>
        (await c.PostJsonAsync("/api/categories", new { name, kind, group, communityId = community })).Id();
    private static async Task SpendAsync(HttpClient c, Guid account, int month, long amount, Guid? category, string kind = "expense", string? visibility = null) =>
        await c.PostJsonAsync("/api/entries", new { accountId = account, kind, occurredOn = Day(month), amountMinor = amount, categoryId = category, visibility });

    [Fact]
    public async Task Every_entry_is_counted_once_in_its_row_its_group_or_the_rest()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var c = api.As(await api.UserAsync("ana"));
        await Q.Exec(api.Db.ConnectionString("super"), null, $"insert into app.exchange_rates (currency, on_date, per_euro) values ('USD', '{Day(-4)}', 2), ('USD', '{Day(-1)}', 4)");
        var euros = (await c.PostJsonAsync("/api/accounts", new { name = "Euros", currency = "EUR" })).Id();
        var dollars = (await c.PostJsonAsync("/api/accounts", new { name = "Dollars", currency = "USD" })).Id();
        var baht = (await c.PostJsonAsync("/api/accounts", new { name = "Lek", currency = "ALL" })).Id();
        var uncounted = (await c.PostJsonAsync("/api/accounts", new { name = "Not chosen" })).Id();
        var savings = (await c.PostJsonAsync("/api/accounts", new { name = "Savings", type = "savings", openingMinor = 10_000 })).Id();
        var (food, fuel, bus, gifts, pay) = (await CategoryAsync(c, "Food", group: "Home"), await CategoryAsync(c, "Fuel", group: "Transport"), await CategoryAsync(c, "Bus", group: "Transport"),
            await CategoryAsync(c, "Gifts"), await CategoryAsync(c, "Salary", "income"));

        // Four months, two parts: the two before this one, this one and the next.
        var id = (await c.PostJsonAsync("/api/forecasts", new { name = "Test", currency = "EUR", start = Month(-2), months = 4, parts = 2, accountIds = new[] { euros, dollars, baht } })).Id();
        async Task RowAsync(object row) => await c.PostJsonAsync($"/api/forecasts/{id}/rows", row);
        await RowAsync(new { kind = "expense", categoryId = food, amounts = new[] { 1000, 2000 } });
        await RowAsync(new { kind = "expense", group = "Transport", amounts = new[] { 500, 500 } });
        await RowAsync(new { kind = "expense", categoryId = fuel, amounts = new[] { 300, 300 } });
        await RowAsync(new { kind = "saving", accountId = savings, amounts = new[] { 4000, -1000 } });
        Assert.Equal(HttpStatusCode.Conflict, (await c.PostAsJsonAsync($"/api/forecasts/{id}/rows", new { kind = "expense", categoryId = food, amounts = new[] { 1, 1 } })).StatusCode);
        foreach (var bad in new object[]
        {
            new { kind = "expense", categoryId = gifts, amounts = new[] { 1 } }, new { kind = "expense", categoryId = gifts, amounts = new[] { 1, -1 } }, new { kind = "income", categoryId = gifts, amounts = new[] { 1, 1 } },
            new { kind = "saving", accountId = dollars, amounts = new[] { 1, 1 } }, new { kind = "expense", accountId = euros, amounts = new[] { 1, 1 } }, new { kind = "expense", amounts = new[] { 1, 1 } },
        })
            Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync($"/api/forecasts/{id}/rows", bad)).StatusCode);

        await SpendAsync(c, euros, -2, 100, food);
        await SpendAsync(c, dollars, -2, 100, food);  // at 2 dollars for a euro
        await SpendAsync(c, dollars, -1, 100, food);  // at 4
        await SpendAsync(c, euros, -1, 70, fuel);     // its own row, not the group's
        await SpendAsync(c, euros, -1, 30, bus);      // the group
        await SpendAsync(c, euros, 0, 5, gifts);
        await SpendAsync(c, euros, 0, 7, null);
        await SpendAsync(c, euros, 0, 90, pay, "income");
        await SpendAsync(c, euros, -3, 9999, food);   // before the period
        await SpendAsync(c, euros, 1, 9999, food);    // still to come
        await SpendAsync(c, uncounted, 0, 9999, food);
        await SpendAsync(c, baht, 0, 9999, food);     // no rate: said, not counted
        await c.PostJsonAsync("/api/entries", new { accountId = euros, toAccountId = savings, kind = "transfer", occurredOn = Day(-1), amountMinor = 2500 });

        var d = await c.GetJsonAsync($"/api/forecasts/{id}");
        JsonElement Row(string name) => d.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("name").GetString() == name);
        Assert.Equal([150, 25, 0, 0], Longs(Row("Food").GetProperty("actual")));
        Assert.Equal([0, 70, 0, 0], Longs(Row("Fuel").GetProperty("actual")));
        Assert.Equal([0, 30, 0, 0], Longs(Row("Transport").GetProperty("actual")));
        Assert.Equal([10_000, 10_000, 12_500, 12_500], Longs(Row("Savings").GetProperty("balances"))); // the next month hasn't begun
        var other = d.GetProperty("other").EnumerateArray().Select(o => (o.GetProperty("kind").GetString(), o.GetProperty("name").GetString(), Longs(o.GetProperty("actual"))[2])).ToHashSet();
        Assert.Equal(new HashSet<(string?, string?, long)> { ("income", "Salary", 90), ("expense", null, 7), ("expense", "Gifts", 5) }, other);
        Assert.Equal("ALL", Assert.Single(d.GetProperty("leftOut").EnumerateArray()).GetString());

        // Totals on the list.
        var f = Assert.Single((await c.GetJsonAsync("/api/forecasts")).EnumerateArray());
        Assert.Equal((0, 4600, 3000), (f.GetProperty("incomeMinor").GetInt64(), f.GetProperty("expenseMinor").GetInt64(), f.GetProperty("savingMinor").GetInt64()));

        var row = Row("Food").Id();
        Assert.Equal(HttpStatusCode.NoContent, (await c.PutAsJsonAsync($"/api/forecast-rows/{row}", new { amounts = new[] { 1, 2 } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PutAsJsonAsync($"/api/forecast-rows/{row}", new { amounts = new[] { 1, 2, 3 } })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await c.DeleteAsync($"/api/forecast-rows/{row}")).StatusCode);
        // Nothing here ever changes an account.
        Assert.Equal(12_500, (await c.GetJsonAsync("/api/accounts")).EnumerateArray().Single(a => a.Id() == savings).GetProperty("balanceMinor").GetInt64());
    }

    [Fact]
    public async Task A_forecast_starts_from_the_period_before_from_budgets_or_from_a_copy()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var c = api.As(await api.UserAsync("ana"));
        var account = (await c.PostJsonAsync("/api/accounts", new { name = "Everyday" })).Id();
        var (food, old, pay) = (await CategoryAsync(c, "Food"), await CategoryAsync(c, "Old hobby"), await CategoryAsync(c, "Salary", "income"));
        foreach (var (month, amount) in new[] { (-4, 100L), (-3, 200L), (-2, 300L), (-1, 400L) }) await SpendAsync(c, account, month, amount, food);
        await SpendAsync(c, account, -2, 50, old);
        await SpendAsync(c, account, -1, 9000, pay, "income");
        await SpendAsync(c, account, -1, 77, null);
        Assert.Equal(HttpStatusCode.NoContent, (await c.PutAsJsonAsync($"/api/categories/{old}", new { name = "Old hobby", archived = true })).StatusCode);
        await Q.Exec(api.Db.ConnectionString("super"), null, $"update app.categories set monthly_budget_minor = 1500 where id = '{food}'");
        // Editing a category doesn't lose the budget it had, which a first forecast can start from.
        await c.PutAsJsonAsync($"/api/categories/{food}", new { name = "Food and drink" });

        async Task<List<(string Name, long[] Amounts)>> RowsAsync(object body)
        {
            var id = (await c.PostJsonAsync("/api/forecasts", body)).Id();
            return [.. (await c.GetJsonAsync($"/api/forecasts/{id}")).GetProperty("rows").EnumerateArray().Select(r => (r.GetProperty("name").GetString()!, Longs(r.GetProperty("amounts"))))];
        }
        var actual = await RowsAsync(new { name = "A", currency = "EUR", start = Month(0), months = 4, parts = 2, accountIds = new[] { account }, from = "actual" });
        Assert.Equal(["Food and drink", "Salary"], actual.Select(r => r.Name).Order());
        Assert.Equal([300, 700], actual.Single(r => r.Name == "Food and drink").Amounts);
        Assert.Equal([0, 9000], actual.Single(r => r.Name == "Salary").Amounts);
        // What isn't in the plan is said: the archived category and the entry without one.
        var made = await c.PostJsonAsync("/api/forecasts", new { name = "D", currency = "EUR", start = Month(0), months = 4, parts = 2, accountIds = new[] { account }, from = "actual" });
        Assert.Equal((0, 127), (made.GetProperty("skipped").GetProperty("incomeMinor").GetInt64(), made.GetProperty("skipped").GetProperty("expenseMinor").GetInt64()));
        // Budgets never had a currency; they were shown in the default one.
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/forecasts", new { name = "x", currency = "USD", start = Month(0), months = 6, parts = 2, from = "budgets" })).StatusCode);
        var budgets = Assert.Single(await RowsAsync(new { name = "B", currency = "EUR", start = Month(0), months = 6, parts = 2, accountIds = new[] { account }, from = "budgets" }));
        Assert.Equal([4500, 4500], budgets.Amounts);
        var first = (await c.GetJsonAsync("/api/forecasts")).EnumerateArray().Single(f => f.GetProperty("name").GetString() == "A").Id();
        var copy = await RowsAsync(new { name = "C", start = Month(12), months = 0, parts = 0, accountIds = new[] { account }, from = "copy", copyOf = first });
        Assert.Equal([300, 700], copy.Single(r => r.Name == "Food and drink").Amounts);

        foreach (var bad in new object[]
        {
            new { name = "x", currency = "EUR", start = Month(0), months = 5, parts = 2 }, new { name = "x", currency = "EUR", start = "2027", months = 4, parts = 2 }, new { name = "x", currency = "EUR", start = Month(0), months = 61, parts = 1 },
            new { name = "x", currency = "XXX", start = Month(0), months = 4, parts = 2 }, new { name = " ", currency = "EUR", start = Month(0), months = 4, parts = 2 }, new { name = "x", currency = "EUR", start = Month(0), months = 4, parts = 2, from = "copy" },
        })
            Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/forecasts", bad)).StatusCode);
    }

    [Fact]
    public async Task Others_see_only_what_they_may()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var super = api.Db.ConnectionString("super");
        var (ana, luka, eva) = (await api.UserAsync("ana"), await api.UserAsync("luka"), await api.UserAsync("eva"));
        var (a, l, e) = (api.As(ana), api.As(luka), api.As(eva));
        var home = (await a.PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        await Q.Exec(super, null, $"insert into app.community_members (community_id, user_id, role) values ('{home}', '{luka}', 'viewer')");
        var joint = (await a.PostJsonAsync("/api/accounts", new { name = "Joint", communityId = home })).Id();
        var own = (await a.PostJsonAsync("/api/accounts", new { name = "Ana's own" })).Id();
        var (food, clinic) = (await CategoryAsync(a, "Food", community: home), await CategoryAsync(a, "Clinic"));
        var id = (await a.PostJsonAsync("/api/forecasts", new { name = "Household", currency = "EUR", start = Month(0), months = 1, parts = 1, accountIds = new[] { joint, own }, communityId = home })).Id();
        foreach (var k in new[] { food, clinic }) await a.PostJsonAsync($"/api/forecasts/{id}/rows", new { kind = "expense", categoryId = k, amounts = new[] { 1000 } });
        await a.PostJsonAsync($"/api/forecasts/{id}/rows", new { kind = "saving", accountId = own, amounts = new[] { 1000 } });
        await SpendAsync(a, joint, 0, 100, food);
        await SpendAsync(a, joint, 0, 40, clinic, visibility: "amount_only");
        await SpendAsync(a, own, 0, 7777, food);

        // Ana sees everything in its row.
        var hers = await a.GetJsonAsync($"/api/forecasts/{id}");
        Assert.Equal([40, 7877], hers.GetProperty("rows").EnumerateArray().Where(r => r.GetProperty("kind").GetString() == "expense").Select(r => Longs(r.GetProperty("actual"))[0]).Order());
        // Luka: the joint account only; the private entry as a sum without its category; and he is told that an account is missing.
        var text = await (await l.GetAsync($"/api/forecasts/{id}")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("Clinic", text);
        Assert.DoesNotContain("Ana's own", text);
        Assert.DoesNotContain("7777", text);
        var his = JsonDocument.Parse(text).RootElement;
        Assert.Equal([0, 100], his.GetProperty("rows").EnumerateArray().Where(r => r.GetProperty("kind").GetString() == "expense").Select(r => Longs(r.GetProperty("actual"))[0]).Order());
        Assert.Equal(40, Longs(Assert.Single(his.GetProperty("hidden").EnumerateArray()).GetProperty("actual"))[0]);
        Assert.Equal(1, his.GetProperty("hiddenAccounts").GetInt32());
        Assert.False(his.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("kind").GetString() == "saving").TryGetProperty("balances", out _));

        // A shared plan made from real figures holds nothing of the entry marked amount only; Ana's private one does.
        async Task<long[]> PlannedAsync(Guid? community)
        {
            var made = (await a.PostJsonAsync("/api/forecasts", new { name = "Next", currency = "EUR", start = Month(1), months = 1, parts = 1, accountIds = new[] { joint }, from = "actual", communityId = community })).Id();
            return [.. (await a.GetJsonAsync($"/api/forecasts/{made}")).GetProperty("rows").EnumerateArray().Select(r => Longs(r.GetProperty("amounts"))[0]).Order()];
        }
        var (open, own_) = (await PlannedAsync(home), await PlannedAsync(null));
        Assert.Equal([100], open);
        Assert.Equal([40, 100], own_);

        // A viewer changes nothing; a stranger finds nothing.
        var row = hers.GetProperty("rows")[0].Id();
        Assert.Equal(HttpStatusCode.NotFound, (await l.PutAsJsonAsync($"/api/forecast-rows/{row}", new { amounts = new[] { 1 } })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await l.PutAsJsonAsync($"/api/forecasts/{id}", new { name = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await l.DeleteAsync($"/api/forecasts/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await l.PostAsJsonAsync($"/api/forecasts/{id}/rows", new { kind = "expense", group = "Home", amounts = new[] { 1 } })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await e.GetAsync($"/api/forecasts/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await e.PostAsJsonAsync($"/api/forecasts/{id}/rows", new { kind = "expense", group = "Home", amounts = new[] { 1 } })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await e.PostAsJsonAsync("/api/forecasts", new { name = "x", start = Month(0), months = 1, parts = 1, from = "copy", copyOf = id })).StatusCode);
        Assert.Empty((await e.GetJsonAsync("/api/forecasts")).EnumerateArray());

        // A member may change it, but not point it at Ana's own account, and saving the form keeps the account he can't see.
        await Q.Exec(super, null, $"update app.community_members set role = 'member' where user_id = '{luka}'");
        Assert.Equal(HttpStatusCode.Forbidden, (await l.PostAsJsonAsync($"/api/forecasts/{id}/rows", new { kind = "expense", categoryId = clinic, amounts = new[] { 1 } })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await l.PutAsJsonAsync($"/api/forecasts/{id}", new { name = "Ours", communityId = home, accountIds = new[] { joint } })).StatusCode);
        Assert.Equal(2, await Q.Scalar<long>(super, null, $"select count(*) from app.forecast_accounts where forecast_id = '{id}'"));

        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync($"/api/communities/{home}/hand-over", new { kind = "forecast", recordId = id })).StatusCode);
        Assert.True((await l.GetJsonAsync($"/api/forecasts/{id}")).GetProperty("forecast").GetProperty("communityOwned").GetBoolean());
        foreach (var table in new[] { "forecasts", "forecast_rows", "forecast_accounts" })
            Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(api.Db.ConnectionString("ctrack_admin"), null, $"select * from app.{table}"))).SqlState);
    }
}
