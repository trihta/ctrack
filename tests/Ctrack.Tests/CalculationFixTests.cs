using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Ctrack.Tests;

/// <summary>The review of all calculations (2026-12-23): each test is a case that gave a wrong number before.</summary>
public class CalculationFixTests
{
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);
    private static string Day(int by) => Today.AddDays(by).ToString("yyyy-MM-dd");
    private static async Task<ApiFactory> StartAsync() => new(await TestDatabase.CreateAsync());

    private static async Task<Guid> AccountAsync(HttpClient c, string name = "Main", Guid? community = null, long opening = 0) =>
        (await c.PostJsonAsync("/api/accounts", new { name, communityId = community, openingMinor = opening })).Id();

    private static async Task<Guid> EntryAsync(HttpClient c, Guid account, string kind, long amount, int day = 0, string? payee = null, string? visibility = null) =>
        (await c.PostJsonAsync("/api/entries", new { accountId = account, kind, occurredOn = Day(day), amountMinor = amount, payee, visibility })).Id();

    private static async Task<JsonElement> ItemAsync(HttpClient c, Guid id) => await c.GetJsonAsync($"/api/items/{id}");
    private static async Task<long> CostAsync(HttpClient c, Guid id) => (await ItemAsync(c, id)).GetProperty("costs").GetProperty("totalCostMinor").GetInt64();

    private static async Task AttachAsync(HttpClient c, Guid entry, params Guid[] items) =>
        Assert.Equal(HttpStatusCode.NoContent, (await c.PutAsJsonAsync($"/api/entries/{entry}/items", new { links = items.Select(i => new { itemId = i }) })).StatusCode);

    [Fact]
    public async Task An_asset_counts_its_purchase_once_and_what_came_back_against_its_costs()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var c = api.As(await api.UserAsync("ana"));
        var account = await AccountAsync(c);
        var washer = (await c.PostJsonAsync("/api/items", new { name = "Washer", purchasedOn = Day(-3), purchaseMinor = 50_000 })).Id();
        await c.PostJsonAsync("/api/payees", new { name = "Big Bang", defaultItemId = washer });
        var bought = await EntryAsync(c, account, "expense", 50_000, payee: "Big Bang");
        await EntryAsync(c, account, "expense", 12_000, payee: "Big Bang");
        await EntryAsync(c, account, "income", 12_000, payee: "big bang");
        Assert.Equal(50_000, await CostAsync(c, washer));
        var costs = (await ItemAsync(c, washer)).GetProperty("attachedCosts").EnumerateArray().ToList();
        Assert.Equal([-12_000, 12_000, 50_000], costs.Select(x => x.GetProperty("amountMinor").GetInt64()).Order());
        Assert.Equal(bought, Assert.Single(costs, x => x.GetProperty("isPurchase").GetBoolean()).GetProperty("entryId").GetGuid());

        // The person decides otherwise, and back.
        Assert.Equal(HttpStatusCode.NoContent, (await c.PutAsJsonAsync($"/api/items/{washer}/purchase-entry", new { entryId = (Guid?)null })).StatusCode);
        Assert.Equal(100_000, await CostAsync(c, washer));
        Assert.Equal(HttpStatusCode.NoContent, (await c.PutAsJsonAsync($"/api/items/{washer}/purchase-entry", new { entryId = bought })).StatusCode);
        Assert.Equal(50_000, await CostAsync(c, washer));
        // Not an entry that isn't attached, and not by someone else.
        var loose = await EntryAsync(c, account, "expense", 1);
        Assert.Equal(HttpStatusCode.NotFound, (await c.PutAsJsonAsync($"/api/items/{washer}/purchase-entry", new { entryId = loose })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await api.As(await api.UserAsync("luka")).PutAsJsonAsync($"/api/items/{washer}/purchase-entry", new { entryId = (Guid?)null })).StatusCode);
        // Another amount, or long after the purchase, is not taken for it.
        var car = (await c.PostJsonAsync("/api/items", new { name = "Car", purchasedOn = Day(-60), purchaseMinor = 70_000 })).Id();
        await AttachAsync(c, await EntryAsync(c, account, "expense", 70_000), car);
        Assert.Equal(140_000, await CostAsync(c, car));
    }

    /// <summary>A copy as the backup program on somebody's computer gets it.</summary>
    internal static async Task<Dictionary<string, string>> CopyAsync(ApiFactory api, HttpClient who)
    {
        var paired = await api.CreateClient().PostJsonAsync("/agent/backup/pair", new { code = (await who.PostJsonAsync("/api/backups/pairing", new { name = "PC" })).GetProperty("code").GetString() });
        var program = api.CreateClient();
        program.DefaultRequestHeaders.Add("Authorization", "Bearer " + paired.GetProperty("token").GetString());
        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(await program.GetByteArrayAsync("/agent/backup/download")));
        return zip.Entries.ToDictionary(x => x.FullName, x => { using var s = new StreamReader(x.Open()); return s.ReadToEnd(); });
    }

    [Fact]
    public async Task An_asset_does_not_say_which_private_entry_it_was_bought_with()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka) = (await api.UserAsync("ana"), await api.UserAsync("luka"));
        var (a, l) = (api.As(ana), api.As(luka));
        var home = (await a.PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        await Q.Exec(api.Db.ConnectionString("super"), null, $"insert into app.community_members (community_id, user_id, role) values ('{home}', '{luka}', 'member')");
        var joint = await AccountAsync(a, "Joint", home);
        async Task<Guid> New(string name) => (await a.PostJsonAsync("/api/items", new { name, communityId = home, purchasedOn = Day(0), purchaseMinor = 50_000 })).Id();
        var (ring, plain) = (await New("Ring"), await New("Ring"));
        var secret = await EntryAsync(a, joint, "expense", 50_000, visibility: "amount_only");
        await AttachAsync(a, secret, ring);
        // Also when it was named by hand, the way the API could since 0004.
        await Q.Exec(api.Db.ConnectionString("super"), null, $"update app.items set purchase_entry_id = '{secret}', sold_entry_id = '{secret}' where id = '{ring}'");
        Assert.Equal(secret, (await ItemAsync(a, ring)).GetProperty("item").GetProperty("purchaseEntryId").GetGuid());

        // For the other member the two rings look the same, in every answer.
        string Same(JsonElement e, Guid id) => e.GetRawText().Replace(id.ToString(), "id");
        Assert.Equal(Same(await ItemAsync(l, plain), plain), Same(await ItemAsync(l, ring), ring));
        Assert.DoesNotContain(secret.ToString(), (await l.GetJsonAsync("/api/items")).GetRawText());
        Assert.Equal((50_000, 50_000), (await CostAsync(l, ring), await CostAsync(a, ring)));
        // Nor does it show in what happens: his own bill is taken for the purchase as if there were no other, and he can't undo hers.
        Assert.Equal(HttpStatusCode.NotFound, (await l.PutAsJsonAsync($"/api/items/{ring}/purchase-entry", new { entryId = (Guid?)null })).StatusCode);
        foreach (var item in new[] { ring, plain }) await AttachAsync(l, await EntryAsync(l, joint, "expense", 50_000), item);
        Assert.Equal((50_000, 50_000), (await CostAsync(l, ring), await CostAsync(l, plain)));
        var body = new { name = "Ring", communityId = home, purchasedOn = Day(0), purchaseMinor = 50_000, purchaseEntryId = secret };
        await l.PutAsJsonAsync($"/api/items/{plain}", body);
        Assert.Equal(0, await Q.Scalar<long>(api.Db.ConnectionString("super"), null, $"select count(*) from app.items where id = '{plain}' and purchase_entry_id is not null"));
        // His copy of the community's data doesn't name it.
        await Q.Exec(api.Db.ConnectionString("super"), null, $"update app.items set owner_id = null where id = '{ring}'");
        var rows = (await CopyAsync(api, l))["restore/items.jsonl"];
        Assert.Contains(ring.ToString(), rows);
        Assert.DoesNotContain(secret.ToString(), rows);
    }

    [Fact]
    public async Task One_bill_counts_once_for_an_asset_and_never_with_more_than_its_amount()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var c = api.As(await api.UserAsync("ana"));
        var account = await AccountAsync(c);
        async Task<Guid> New(string name, Guid? parent = null) => (await c.PostJsonAsync("/api/items", new { name, parentId = parent })).Id();
        var home = await New("Home");
        var (kitchen, fridge) = (await New("Kitchen", home), await New("Fridge", home));
        var bill = await EntryAsync(c, account, "expense", 30_000);
        await AttachAsync(c, bill, kitchen, fridge);
        Assert.Equal((30_000, 30_000), (await CostAsync(c, home), await CostAsync(c, kitchen)));
        // A share stays below the bill when that is corrected.
        await c.PutAsJsonAsync($"/api/entries/{bill}/items", new { links = new[] { new { itemId = kitchen, shareMinor = 15_000 } } });
        await c.PutAsJsonAsync($"/api/entries/{bill}", new { occurredOn = Day(0), amountMinor = 5_000 });
        Assert.Equal(5_000, await CostAsync(c, home));
        // Two contacts with one name: one of them is meant.
        await c.PostJsonAsync("/api/payees", new { name = "Elektro", defaultItemId = kitchen });
        await c.PostJsonAsync("/api/payees", new { name = "elektro", defaultItemId = fridge });
        await EntryAsync(c, account, "expense", 1_000, payee: "Elektro");
        Assert.Equal(6_000, await CostAsync(c, kitchen) + await CostAsync(c, fridge));
        // Bought on a day still to come: worth its price, not more.
        var tv = (await c.PostJsonAsync("/api/items", new { name = "TV", purchasedOn = Day(200), purchaseMinor = 60_000, valuation = "linear", usefulLifeMonths = 12 })).Id();
        Assert.Equal(60_000, (await ItemAsync(c, tv)).GetProperty("costs").GetProperty("valueMinor").GetInt64());
    }

    private static async Task<JsonElement> ReceiptAsync(ApiFactory api, HttpClient c, Guid user, Guid account, params (string Text, decimal Qty, long Total)[] lines)
    {
        var result = JsonSerializer.Serialize(new { store = "Spar", purchasedOn = Day(0), totalMinor = lines.Sum(l => l.Total), currency = "EUR", lines = lines.Select(l => new { text = l.Text, qty = l.Qty, totalMinor = l.Total }) });
        var scan = await Q.Scalar<Guid>(api.Db.ConnectionString("super"), null,
            $"insert into app.receipt_scans (created_by, content_type, image, status, result) values ('{user}', 'image/jpeg', '\\x00', 'read', '{result}') returning id");
        return await c.PostJsonAsync($"/api/receipts/scans/{scan}/apply", new { accountId = account });
    }

    private static async Task<List<(decimal Qty, long Price)>> PricesAsync(HttpClient c, Guid product) =>
        [.. (await c.GetJsonAsync($"/api/products/{product}/prices")).EnumerateArray().Select(x => (x.GetProperty("qty").GetDecimal(), x.GetProperty("pricePerBaseMinor").GetInt64()))];

    [Fact]
    public async Task Packs_and_discounts_on_a_receipt_give_the_right_stock_and_price()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var ana = await api.UserAsync("ana");
        var c = api.As(ana);
        var account = await AccountAsync(c);
        async Task<Guid> New(string name, string unit) => (await c.PostJsonAsync("/api/products", new { name, unit, trackMode = "stock", category = "Dairy" })).Id();
        var (butter, milk) = (await New("Butter", "g"), await New("Milk", "l"));

        // First time: the person says which item it is; the size starts from the text.
        var first = (await ReceiptAsync(api, c, ana, account, ("MASLO 250G", 2, 500), ("POPUST", 1, -100), ("KRUH", 1, 200))).GetProperty("lines").EnumerateArray().ToList();
        Assert.Equal(250, first[0].GetProperty("packs").GetProperty("g").GetDecimal());
        Assert.Equal(JsonValueKind.Null, first[0].GetProperty("packs").GetProperty("l").ValueKind);
        Assert.Equal(HttpStatusCode.NoContent, (await c.PostAsJsonAsync($"/api/receipt-lines/{first[0].GetProperty("id").GetInt64()}/match", new { productId = butter, packQty = 250 })).StatusCode);
        Assert.Equal([(500m, 800L)], await PricesAsync(c, butter)); // 4.00 for half a kilogram
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync($"/api/receipt-lines/{first[1].GetProperty("id").GetInt64()}/match", new { productId = butter })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync($"/api/receipt-lines/{first[2].GetProperty("id").GetInt64()}/match", new { productId = butter, packQty = 0 })).StatusCode);

        // Then by itself, also with a discount that looks like the item.
        await Q.Exec(api.Db.ConnectionString("super"), null, $"insert into app.product_aliases (product_id, store, line_text) values ('{milk}', 'Spar', 'MLEKO 3,5% 1L')");
        var second = await ReceiptAsync(api, c, ana, account, ("MASLO 250 G", 1, 250), ("MLEKO 3.5% 1L", 2, 200), ("MLEKO 3,5% 1L -10%", 1, -20), ("MLEKO 1,5% 1L", 1, 90), ("MLEKO 3,5% 0,5L", 1, 70), ("KAVCIJA", 1, -25));
        Assert.Equal(565, await Q.Scalar<long>(api.Db.ConnectionString("super"), null, $"select total_minor from app.receipts where entry_id = '{second.GetProperty("entryId").GetGuid()}'"));
        Assert.Equal([true, true, false, false, false, false], second.GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("matched").GetBoolean()));
        Assert.Equal([(2m, 90L)], await PricesAsync(c, milk));
        var stock = (await c.GetJsonAsync("/api/products")).EnumerateArray().ToDictionary(p => p.Id(), p => p.GetProperty("onHand").GetDecimal());
        Assert.Equal((750m, 2m), (stock[butter], stock[milk]));
        // The discount is taken off what it was given for, and only once.
        var food = (await c.GetJsonAsync("/api/reports/food-spending")).EnumerateArray().ToDictionary(x => x.GetProperty("category").GetString()!, x => x.GetProperty("totalMinor").GetInt64());
        Assert.Equal((400 + 250 + 180, 200 + 90 + 70 - 25), (food["Dairy"], food["Uncategorised"]));
        // Once per entry.
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync($"/api/entries/{second.GetProperty("entryId").GetGuid()}/receipt", new { purchasedOn = Day(0), lines = new[] { new { text = "x", totalMinor = 1 } } })).StatusCode);

        // Throwing something away bit by bit adds up to its price.
        var eggs = await New("Eggs", "pcs");
        var batch = (await c.PostJsonAsync("/api/stock", new { productId = eggs, qty = 3, totalMinor = 100 })).Id();
        for (var i = 0; i < 3; i++) await c.PostJsonAsync($"/api/stock/{batch}/discard", new { qty = 1 });
        Assert.Equal(100, (await c.GetJsonAsync("/api/reports/waste")).GetProperty("totalMinor").GetInt64());
    }

    [Theory]
    [InlineData("MASLO 250G", "kg", 1, 0.25)]
    [InlineData("PIVO 6X0,5L", "l", 1, 3.0)]
    [InlineData("SOK 0.2L x 3", "ml", 1, 600.0)]
    [InlineData("BANANE 1,254 KG", "kg", 1.254, 1.0)]
    [InlineData("MLEKO 3,5%", "l", 1, null)]
    [InlineData("MLEKO 1L", "g", 1, null)]
    public async Task The_size_of_a_pack_is_read_from_the_line(string text, string unit, double qty, double? size)
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var db = await TestDatabase.CreateAsync();
        Assert.Equal(size is null ? "none" : ((decimal)size).ToString("0.###"),
            await Q.Scalar<string>(db.ConnectionString("super"), null, $"select coalesce(trim_scale(app.pack_size('{text}', '{unit}', {(decimal)qty}))::text, 'none')"));
    }

    [Fact]
    public async Task A_deleted_private_purchase_leaves_no_trace_for_the_others()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka) = (await api.UserAsync("ana"), await api.UserAsync("luka"));
        var (a, l) = (api.As(ana), api.As(luka));
        var home = (await a.PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        await Q.Exec(api.Db.ConnectionString("super"), null, $"insert into app.community_members (community_id, user_id, role) values ('{home}', '{luka}', 'member')");
        var joint = await AccountAsync(a, "Joint", home);
        var wine = (await a.PostJsonAsync("/api/products", new { name = "Wine", trackMode = "stock", communityId = home })).Id();
        await Q.Exec(api.Db.ConnectionString("super"), null, $"insert into app.product_aliases (product_id, store, line_text) values ('{wine}', 'Spar', 'VINO')");
        var entry = await EntryAsync(a, joint, "expense", 9_900, payee: "Spar", visibility: "amount_only");
        await a.PostJsonAsync($"/api/entries/{entry}/receipt", new { store = "Spar", purchasedOn = Day(0), totalMinor = 9_900, lines = new[] { new { text = "VINO", qty = 1, totalMinor = 9_900 } } });
        Assert.Single((await a.GetJsonAsync("/api/stock")).EnumerateArray());
        Assert.Empty((await l.GetJsonAsync("/api/stock")).EnumerateArray());

        Assert.Equal(HttpStatusCode.NoContent, (await a.DeleteAsync($"/api/entries/{entry}")).StatusCode);
        foreach (var c in new[] { a, l })
        {
            Assert.Empty((await c.GetJsonAsync("/api/stock")).EnumerateArray());
            Assert.Empty((await c.GetJsonAsync($"/api/products/{wine}/prices")).EnumerateArray());
            Assert.Empty((await c.GetJsonAsync("/api/reports/stores")).EnumerateArray());
        }
        Assert.Equal(0, await Q.Scalar<long>(api.Db.ConnectionString("super"), null, "select (select count(*) from app.stock_batches) + (select count(*) from app.stock_movements) + (select count(*) from app.receipts)"));
    }

    [Fact]
    public async Task Today_is_the_day_of_the_person_not_of_the_server()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var ana = await api.UserAsync("ana");
        // Fourteen hours ahead and eleven behind: at any moment at least one of them has another date than UTC.
        foreach (var (zone, offset) in new[] { ("Pacific/Kiritimati", 14), ("pacific/pago_pago", -11), ("Europe/Nowhere'; drop", 0) })
        {
            var c = api.As(ana);
            c.DefaultRequestHeaders.TryAddWithoutValidation("X-Time-Zone", zone);
            var theirs = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(offset));
            var plan = (await c.PostJsonAsync("/api/planned", new { name = zone, nextDue = theirs.ToString("yyyy-MM-dd") })).Id();
            Assert.Equal(0, (await c.GetJsonAsync("/api/planned")).EnumerateArray().Single(p => p.Id() == plan).GetProperty("daysLeft").GetInt32());
            Assert.Equal(theirs.ToString("yyyy-MM"), (await c.GetJsonAsync("/api/reports/cashflow?months=1")).EnumerateArray().Single().GetProperty("month").GetString());
            Assert.Equal(new DateOnly(theirs.Year, theirs.Month, 1).ToString("yyyy-MM-dd"), (await c.GetJsonAsync("/api/reports/waste")).GetProperty("from").GetString());
        }
        // Without it, and for the next request on the same connection: the server's.
        var plain = (await api.As(ana).GetJsonAsync("/api/reports/cashflow?months=1")).EnumerateArray().Single().GetProperty("month").GetString();
        Assert.Equal(DateTime.UtcNow.ToString("yyyy-MM"), plain);
    }

    [Fact]
    public async Task Planned_costs_carry_their_day_of_the_month_and_their_rate()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        await Q.Exec(api.Db.ConnectionString("super"), null, "insert into app.exchange_rates (currency, on_date, per_euro) values ('USD', current_date, 4)");
        var c = api.As(await api.UserAsync("ana"));
        var account = await AccountAsync(c);
        await c.PostJsonAsync("/api/planned", new { name = "Rent", nextDue = "2027-01-31", expectedMinor = 100, intervalUnit = "month", accountId = account });
        await c.PostJsonAsync("/api/planned", new { name = "Hosting", nextDue = "2027-01-10", expectedMinor = 100, currency = "USD" });
        await c.PostJsonAsync("/api/planned", new { name = "Lek", nextDue = "2027-01-10", expectedMinor = 100, currency = "ALL" });
        async Task<Dictionary<string, JsonElement>> Plans() => (await c.GetJsonAsync("/api/planned")).EnumerateArray().ToDictionary(p => p.GetProperty("name").GetString()!);
        var plans = await Plans();
        Assert.Equal((1m, 0.25m), (plans["Rent"].GetProperty("rate").GetDecimal(), plans["Hosting"].GetProperty("rate").GetDecimal()));
        Assert.Equal(JsonValueKind.Null, plans["Lek"].GetProperty("rate").ValueKind);
        await c.PostJsonAsync($"/api/planned/{plans["Rent"].Id()}/pay", new { dueOn = "2027-01-31", accountId = account, paidOn = Day(0), amountMinor = 100 });
        var rent = (await Plans())["Rent"];
        Assert.Equal(("2027-02-28", 31), (rent.GetProperty("nextDue").GetString(), rent.GetProperty("dueDay").GetInt32()));
    }

    [Fact]
    public async Task Amounts_have_a_limit_and_an_opening_balance_can_be_corrected_by_the_owner()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka) = (await api.UserAsync("ana"), await api.UserAsync("luka"));
        var (a, l) = (api.As(ana), api.As(luka));
        var account = await AccountAsync(a, opening: 1_000);
        var refused = await a.PostAsJsonAsync("/api/entries", new { accountId = account, kind = "income", occurredOn = Day(0), amountMinor = 9_000_000_000_000_000_000 });
        Assert.Equal((HttpStatusCode.BadRequest, "\"The amount is too large\""), (refused.StatusCode, await refused.Content.ReadAsStringAsync()));
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PostAsJsonAsync("/api/items", new { name = "x", purchaseMinor = 100_000_000_000_001 })).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync($"/api/accounts/{account}/members", new { email = "luka@example.com", role = "manager" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await l.PutAsJsonAsync($"/api/accounts/{account}/opening", new { openingMinor = 5 })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync($"/api/accounts/{account}/opening", new { openingMinor = 150_000 })).StatusCode);
        var seen = (await l.GetJsonAsync("/api/accounts")).EnumerateArray().Single();
        Assert.Equal((150_000, 150_000), (seen.GetProperty("openingMinor").GetInt64(), seen.GetProperty("balanceMinor").GetInt64()));

        // A project line without a price has none; one with an absurd quantity doesn't make the others unreadable.
        var project = (await a.PostJsonAsync("/api/projects", new { name = "P", currency = "EUR" })).Id();
        var section = (await a.GetJsonAsync($"/api/projects/{project}")).GetProperty("sections")[0].Id();
        foreach (var line in new object[] { new { sectionId = section, text = "a", qty = 1 }, new { sectionId = section, text = "b", qty = 999_999_999, unitPriceMinor = 99_000_000_000_000 } })
            await a.PostJsonAsync($"/api/projects/{project}/lines", line);
        var p = (await a.GetJsonAsync("/api/projects")).EnumerateArray().Single();
        Assert.Equal((100_000_000_000_000, 1), (p.GetProperty("chosenMinor").GetInt64(), p.GetProperty("unpriced").GetInt32()));
    }

    [Fact]
    public async Task Recent_entries_include_money_that_came_from_an_account_one_cannot_see()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka) = (await api.UserAsync("ana"), await api.UserAsync("luka"));
        var (a, l) = (api.As(ana), api.As(luka));
        var (own, joint) = (await AccountAsync(a, "Own"), await AccountAsync(a, "Joint"));
        await a.PostAsJsonAsync($"/api/accounts/{joint}/members", new { email = "luka@example.com", role = "viewer" });
        await a.PostJsonAsync("/api/entries", new { accountId = own, toAccountId = joint, kind = "transfer", occurredOn = Day(0), amountMinor = 700 });
        var row = Assert.Single((await l.GetJsonAsync("/api/entries/recent")).EnumerateArray());
        Assert.Equal(("Joint", 700), (row.GetProperty("accountName").GetString(), row.GetProperty("amountMinor").GetInt64()));
    }

    [Fact]
    public async Task What_there_is_now_stops_at_today()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var c = api.As(await api.UserAsync("ana"));
        var (account, other) = (await AccountAsync(c), await AccountAsync(c, "Other", opening: 7));
        var car = (await c.PostJsonAsync("/api/items", new { name = "Car", purchasedOn = Day(-10), purchaseMinor = 1_000 })).Id();
        await c.PostJsonAsync("/api/items", new { name = "Bike", purchasedOn = Day(5), purchaseMinor = 500 });
        await EntryAsync(c, account, "income", 100_000);
        await AttachAsync(c, await EntryAsync(c, account, "expense", 60_000, day: 1), car);
        await c.PostJsonAsync("/api/entries", new { accountId = account, toAccountId = other, kind = "transfer", occurredOn = Day(1), amountMinor = 300 });
        var accounts = (await c.GetJsonAsync("/api/accounts")).EnumerateArray().ToDictionary(x => x.Id());
        Assert.Equal((100_000, 39_700), (accounts[account].GetProperty("balanceMinor").GetInt64(), accounts[account].GetProperty("laterMinor").GetInt64()));
        Assert.Equal((7, 307), (accounts[other].GetProperty("balanceMinor").GetInt64(), accounts[other].GetProperty("laterMinor").GetInt64()));
        Assert.Equal(100_000 + 7 + 1_000, (await c.GetJsonAsync("/api/networth")).GetProperty("netWorthMinor").GetInt64());
        var month = (await c.GetJsonAsync("/api/reports/cashflow?months=1")).EnumerateArray().Single();
        Assert.Equal((100_000, 0), (month.GetProperty("incomeMinor").GetInt64(), month.GetProperty("expenseMinor").GetInt64()));
        Assert.Equal(1_000, await CostAsync(c, car));
        // The ledger still has it: at the end of tomorrow's month it is gone.
        Assert.Equal(39_700, (await c.GetJsonAsync($"/api/accounts/{account}/balance?month={Today.AddDays(1):yyyy-MM}")).GetProperty("closingMinor").GetInt64());
        // A project's spending too; its forecast knows of what is coming.
        var project = (await c.PostJsonAsync("/api/projects", new { name = "P", currency = "EUR" })).Id();
        foreach (var (amount, day) in new[] { (400, 0), (100, 1) })
            await c.PutAsJsonAsync($"/api/entries/{await EntryAsync(c, account, "expense", amount, day)}/project", new { projectId = project });
        var p = (await c.GetJsonAsync("/api/projects")).EnumerateArray().Single();
        Assert.Equal((400, 100, 500), (p.GetProperty("spentMinor").GetInt64(), p.GetProperty("aheadMinor").GetInt64(), p.GetProperty("forecastMinor").GetInt64()));
        // Nothing ahead: no second figure.
        var plain = await AccountAsync(c, "Plain");
        Assert.Equal(JsonValueKind.Null, (await c.GetJsonAsync("/api/accounts")).EnumerateArray().Single(x => x.Id() == plain).GetProperty("laterMinor").ValueKind);
    }

    [Fact]
    public async Task A_refund_lowers_the_spending_and_is_no_income()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka) = (await api.UserAsync("ana"), await api.UserAsync("luka"));
        var (a, l) = (api.As(ana), api.As(luka));
        var account = await AccountAsync(a);
        await a.PostAsJsonAsync($"/api/accounts/{account}/members", new { email = "luka@example.com", role = "viewer" });
        var clothes = (await a.PostJsonAsync("/api/categories", new { name = "Clothes" })).Id();
        object Entry(string kind, long amount, bool refund, string visibility = "account") =>
            new { accountId = account, kind, occurredOn = Day(0), amountMinor = amount, refund, visibility, categoryId = clothes, payee = "Shop" };
        await a.PostJsonAsync("/api/entries", Entry("expense", 10_000, false));
        await a.PostJsonAsync("/api/entries", new { accountId = account, kind = "income", occurredOn = Day(0), amountMinor = 100_000 });
        var back = (await a.PostJsonAsync("/api/entries", Entry("income", 8_000, true, "amount_only"))).Id();
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PostAsJsonAsync("/api/entries", Entry("expense", 1, true))).StatusCode);

        // The same totals for everyone on the account, also for who may not see the details.
        async Task CheckAsync(long income, long expense)
        {
            foreach (var c in new[] { a, l })
            {
                var month = (await c.GetJsonAsync("/api/reports/cashflow?months=1")).EnumerateArray().Single();
                Assert.Equal((income, expense), (month.GetProperty("incomeMinor").GetInt64(), month.GetProperty("expenseMinor").GetInt64()));
                Assert.Equal(98_000, (await c.GetJsonAsync("/api/accounts")).EnumerateArray().Single().GetProperty("balanceMinor").GetInt64());
            }
        }
        await CheckAsync(100_000, 2_000);
        var seen = (await l.GetJsonAsync($"/api/accounts/{account}/entries?month={Today:yyyy-MM}")).EnumerateArray().Single(e => e.Id() == back);
        Assert.True(seen.GetProperty("refund").GetBoolean());
        Assert.Equal(JsonValueKind.Null, seen.GetProperty("details").ValueKind);

        // A forecast takes it off its category.
        var forecast = (await a.PostJsonAsync("/api/forecasts", new { name = "F", currency = "EUR", start = Today.ToString("yyyy-MM"), months = 1, parts = 1, accountIds = new[] { account } })).Id();
        await a.PostJsonAsync($"/api/forecasts/{forecast}/rows", new { kind = "expense", categoryId = clothes, amounts = new[] { 5_000 } });
        var row = Assert.Single((await a.GetJsonAsync($"/api/forecasts/{forecast}")).GetProperty("rows").EnumerateArray());
        Assert.Equal(2_000, row.GetProperty("actual")[0].GetInt64());

        // Editing without a word about it keeps the mark; it can be taken off.
        await a.PutAsJsonAsync($"/api/entries/{back}", new { occurredOn = Day(0), amountMinor = 8_000, categoryId = clothes });
        await CheckAsync(100_000, 2_000);
        Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync($"/api/entries/{back}", new { occurredOn = Day(0), amountMinor = 8_000, refund = false })).StatusCode);
        await CheckAsync(108_000, 10_000);
    }

    [Fact]
    public async Task A_plan_from_a_period_with_more_refunds_than_spending_starts_at_zero()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var c = api.As(await api.UserAsync("ana"));
        var account = await AccountAsync(c);
        var clothes = (await c.PostJsonAsync("/api/categories", new { name = "Clothes" })).Id();
        await c.PostJsonAsync("/api/entries", new { accountId = account, kind = "income", refund = true, occurredOn = Day(0), amountMinor = 900, categoryId = clothes });
        var next = new DateOnly(Today.Year, Today.Month, 1).AddMonths(1);
        var id = (await c.PostJsonAsync("/api/forecasts", new { name = "F", currency = "EUR", start = next.ToString("yyyy-MM"), months = 1, parts = 1, accountIds = new[] { account }, from = "actual" })).Id();
        Assert.Equal(0, Assert.Single((await c.GetJsonAsync($"/api/forecasts/{id}")).GetProperty("rows").EnumerateArray()).GetProperty("amounts")[0].GetInt64());
    }
}
