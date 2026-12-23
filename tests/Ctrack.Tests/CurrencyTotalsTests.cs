using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Ctrack.Tests;

/// <summary>Amounts in several currencies outside the ledger: what an asset costs, prices, waste, receipts and planned costs.</summary>
public class CurrencyTotalsTests
{
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);
    private static string Day(int by) => Today.AddDays(by).ToString("yyyy-MM-dd");

    /// <summary>One euro is 2 dollars until 40 days ago and 4 since then; there is no rate for the lek.</summary>
    private static async Task<ApiFactory> StartAsync()
    {
        var api = new ApiFactory(await TestDatabase.CreateAsync());
        await Q.Exec(api.Db.ConnectionString("super"), null, "insert into app.exchange_rates (currency, on_date, per_euro) "
            + "select 'USD', d::date, case when d::date < current_date - 40 then 2 else 4 end from generate_series(current_date - 800, current_date, interval '5 days') d");
        return api;
    }

    private static async Task<Guid> AccountAsync(HttpClient c, string currency, string type = "checking") =>
        (await c.PostJsonAsync("/api/accounts", new { name = currency + " " + type, currency, type })).Id();

    [Fact]
    public async Task An_asset_adds_up_in_its_own_currency_at_the_rate_of_each_day()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var c = api.As(await api.UserAsync("ana"));
        var (eur, usd, all) = (await AccountAsync(c, "EUR"), await AccountAsync(c, "USD"), await AccountAsync(c, "ALL"));
        var car = (await c.PostJsonAsync("/api/items", new { name = "Car", purchasedOn = Day(-700), purchaseMinor = 1_000_000 })).Id();
        var radio = (await c.PostJsonAsync("/api/items", new { name = "Radio", parentId = car, purchasedOn = Day(-100), purchaseMinor = 20_000, currency = "USD" })).Id();
        async Task CostAsync(Guid account, int day, long amount, Guid item, long? share = null)
        {
            var id = (await c.PostJsonAsync("/api/entries", new { accountId = account, kind = "expense", occurredOn = Day(day), amountMinor = amount })).Id();
            Assert.Equal(HttpStatusCode.NoContent, (await c.PutAsJsonAsync($"/api/entries/{id}/items", new { links = new[] { new { itemId = item, shareMinor = share } } })).StatusCode);
        }
        await CostAsync(eur, -10, 5_000, car);
        await CostAsync(usd, -10, 8_000, car, 4_000);   // half of it, at 4 dollars: 10.00
        await CostAsync(usd, -500, 6_000, radio);       // at 2 dollars: 30.00, more than a year ago
        await CostAsync(all, -10, 777, car);            // no rate: said, not counted
        var costs = (await c.GetJsonAsync($"/api/items/{car}")).GetProperty("costs");
        long Of(string name) => costs.GetProperty(name).GetInt64();
        Assert.Equal((1_010_000, 5_000 + 1_000 + 3_000, 6_000, 500, 1_019_000), (Of("purchaseMinor"), Of("attachedMinor"), Of("attached12mMinor"), Of("monthlyMinor"), Of("totalCostMinor")));
        Assert.Equal("ALL", Assert.Single(costs.GetProperty("leftOut").EnumerateArray()).GetString());
        // The radio itself counts in dollars.
        Assert.Equal(26_000, (await c.GetJsonAsync($"/api/items/{radio}")).GetProperty("costs").GetProperty("totalCostMinor").GetInt64());
        // Each cost is listed as it was paid.
        Assert.Equal(["ALL 777", "EUR 5000", "USD 4000", "USD 6000"], (await c.GetJsonAsync($"/api/items/{car}")).GetProperty("attachedCosts").EnumerateArray()
            .Select(x => $"{x.GetProperty("currency").GetString()} {x.GetProperty("amountMinor").GetInt64()}").Order());
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/items", new { name = "x", currency = "QQQ" })).StatusCode);
    }

    [Fact]
    public async Task A_receipt_from_abroad_keeps_its_currency_and_books_what_left_the_account()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var ana = await api.UserAsync("ana");
        var c = api.As(ana);
        var super = api.Db.ConnectionString("super");
        var eur = await AccountAsync(c, "EUR");
        var milk = (await c.PostJsonAsync("/api/products", new { name = "Milk", unit = "l", trackMode = "stock" })).Id();
        await Q.Exec(super, null, $"insert into app.product_aliases (product_id, store, line_text) values ('{milk}', '', 'MILK')");
        async Task<Guid> ScanAsync(string currency) => await Q.Scalar<Guid>(super, null, $$"""
            insert into app.receipt_scans (uploaded_by, content_type, image, status, result) values ('{{ana}}', 'image/jpeg', '\x00', 'read',
              '{"store":"Corner shop","purchasedOn":"{{Day(-10)}}","totalMinor":800,"currency":"{{currency}}","lines":[{"text":"MILK","qty":2,"totalMinor":800}]}') returning id
            """);

        var scan = await ScanAsync("USD");
        var refused = await c.PostAsJsonAsync($"/api/receipts/scans/{scan}/apply", new { accountId = eur });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("how much left the account", await refused.Content.ReadAsStringAsync());
        var entry = (await c.PostJsonAsync($"/api/receipts/scans/{scan}/apply", new { accountId = eur, paidMinor = 205 })).GetProperty("entryId").GetGuid();
        Assert.Equal("205 EUR", await Q.Scalar<string>(super, null, $"select amount_minor || ' ' || currency from app.entries where id = '{entry}'"));
        Assert.Equal("800 USD", await Q.Scalar<string>(super, null, $"select total_minor || ' ' || currency from app.receipts where entry_id = '{entry}'"));
        Assert.Equal("800 USD", await Q.Scalar<string>(super, null, $"select total_minor || ' ' || currency from app.stock_batches where entry_id = '{entry}'"));

        // The same milk at home: 1.50 a litre there, 4 dollars at 4 for a euro here.
        await c.PostJsonAsync("/api/stock", new { productId = milk, qty = 1, totalMinor = 150, purchasedOn = Day(-5), store = "Home shop" });
        var stores = (await c.GetJsonAsync("/api/reports/stores")).EnumerateArray().Select(x => (x.GetProperty("store").GetString(), x.GetProperty("pricePerBaseMinor").GetInt64())).ToList();
        Assert.Equal([("Corner shop", 100L), ("Home shop", 150L)], stores);
        Assert.Equal(["EUR 150", "USD 400"], (await c.GetJsonAsync($"/api/products/{milk}/prices")).EnumerateArray()
            .Select(x => $"{x.GetProperty("currency").GetString()} {x.GetProperty("pricePerBaseMinor").GetInt64()}").Order());

        // Throwing away one litre of each: 1.00 and 1.50.
        foreach (var batch in (await c.GetJsonAsync("/api/stock")).EnumerateArray().Select(x => x.Id()).ToList())
            await c.PostJsonAsync($"/api/stock/{batch}/discard", new { qty = 1, reason = "spoiled" });
        var waste = await c.GetJsonAsync("/api/reports/waste");
        Assert.Equal(250, waste.GetProperty("totalMinor").GetInt64());
        Assert.Equal(250, Assert.Single(waste.GetProperty("top").EnumerateArray()).GetProperty("valueMinor").GetInt64());
        Assert.Empty(waste.GetProperty("leftOut").EnumerateArray());

        // Something the reader took for a currency and isn't one doesn't stand in the way.
        var odd = await ScanAsync("??");
        var done = (await c.PostJsonAsync($"/api/receipts/scans/{odd}/apply", new { accountId = eur })).GetProperty("entryId").GetGuid();
        Assert.Equal("800 EUR", await Q.Scalar<string>(super, null, $"select total_minor || ' ' || currency from app.receipts where entry_id = '{done}'"));
    }

    [Fact]
    public async Task A_loan_in_another_currency_is_paid_from_planned_with_both_amounts()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var c = api.As(await api.UserAsync("ana"));
        var (eur, usd) = (await AccountAsync(c, "EUR"), await AccountAsync(c, "USD"));
        var loan = (await c.PostJsonAsync("/api/accounts", new { name = "Loan", currency = "USD", type = "loan", openingMinor = -100_000 })).Id();
        // The instalment is in the loan's currency, whatever is sent.
        var plan = (await c.PostJsonAsync("/api/planned", new { name = "Instalment", nextDue = Day(0), expectedMinor = 40_000, intervalUnit = "month", toAccountId = loan, accountId = eur, currency = "EUR" })).Id();
        var listed = Assert.Single((await c.GetJsonAsync("/api/planned")).EnumerateArray());
        Assert.Equal("USD", listed.GetProperty("currency").GetString());

        var pay = await c.PostAsJsonAsync($"/api/planned/{plan}/pay", new { dueOn = Day(0), accountId = eur, paidOn = Day(0), amountMinor = 10_100 });
        Assert.Equal(HttpStatusCode.BadRequest, pay.StatusCode);
        Assert.Contains("how much arrived in USD", await pay.Content.ReadAsStringAsync());
        await c.PostJsonAsync($"/api/planned/{plan}/pay", new { dueOn = Day(0), accountId = eur, paidOn = Day(0), amountMinor = 10_100, toAmountMinor = 40_000 });
        var balances = (await c.GetJsonAsync("/api/accounts")).EnumerateArray().ToDictionary(x => x.Id(), x => x.GetProperty("balanceMinor").GetInt64());
        Assert.Equal((-10_100, -60_000, 0), (balances[eur], balances[loan], balances[usd]));

        // A cost planned in dollars and paid from euros: the ledger gets the euros. Changing it without a currency keeps the one it has.
        var cost = (await c.PostJsonAsync("/api/planned", new { name = "Hosting", nextDue = Day(0), expectedMinor = 2_000, currency = "usd" })).Id();
        Assert.Equal(HttpStatusCode.NoContent, (await c.PutAsJsonAsync($"/api/planned/{cost}", new { name = "Hosting", nextDue = Day(0), expectedMinor = 2_400 })).StatusCode);
        Assert.Equal("USD", (await c.GetJsonAsync("/api/planned")).EnumerateArray().Single(x => x.Id() == cost).GetProperty("currency").GetString());
        var entry = (await c.PostJsonAsync($"/api/planned/{cost}/pay", new { dueOn = Day(0), accountId = eur, paidOn = Day(0), amountMinor = 615 })).GetProperty("entryId").GetGuid();
        Assert.Equal("615 EUR", await Q.Scalar<string>(api.Db.ConnectionString("super"), null, $"select amount_minor || ' ' || currency from app.entries where id = '{entry}'"));
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/planned", new { name = "x", nextDue = Day(0), currency = "QQQ" })).StatusCode);

        // Without a currency: one's own.
        await Q.Exec(api.Db.ConnectionString("super"), null, "update app.system_settings set default_currency = 'CHF'");
        var plain = (await c.PostJsonAsync("/api/planned", new { name = "Rent", nextDue = Day(0), expectedMinor = 1 })).Id();
        Assert.Equal("CHF", (await c.GetJsonAsync("/api/planned")).EnumerateArray().Single(x => x.Id() == plain).GetProperty("currency").GetString());
    }
}
