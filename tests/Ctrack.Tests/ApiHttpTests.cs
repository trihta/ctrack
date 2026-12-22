using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Ctrack.Worker;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Ctrack.Tests;

/// <summary>
/// The API over HTTP, in memory, against a real PostgreSQL: authentication, CSRF, sharing privacy,
/// the inventory flow and receipt scanning (with a fake OCR reader).
/// </summary>
public class ApiHttpTests
{
    private static async Task<ApiFactory> StartAsync() => new(await TestDatabase.CreateAsync());

    [Fact]
    public async Task Requires_sign_in_and_csrf_header()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var ana = await api.UserAsync("ana");

        Assert.Equal(HttpStatusCode.OK, (await api.As(null).GetAsync("/health")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.As(null).GetAsync("/api/me")).StatusCode);

        var me = await api.As(ana).GetJsonAsync("/api/me");
        Assert.Equal(ana, me.GetProperty("id").GetGuid());

        var noCsrf = await api.As(ana, csrf: false).PostAsJsonAsync("/api/accounts", new { name = "Sneaky" });
        Assert.Equal(HttpStatusCode.Forbidden, noCsrf.StatusCode);
        Assert.Empty((await api.As(ana).GetJsonAsync("/api/accounts")).EnumerateArray());
    }

    [Fact]
    public async Task Shared_account_shows_amount_but_hides_private_details()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka, eve) = (await api.UserAsync("ana"), await api.UserAsync("luka"), await api.UserAsync("eve"));
        var a = api.As(ana);

        var account = (await a.PostJsonAsync("/api/accounts", new { name = "Joint" })).Id();
        Assert.Equal(HttpStatusCode.NoContent,
            (await a.PostAsJsonAsync($"/api/accounts/{account}/members", new { email = "luka@example.com", role = "contributor" })).StatusCode);

        await a.PostJsonAsync("/api/entries", new
        {
            accountId = account, kind = "expense", occurredOn = "2026-12-15", amountMinor = 3250,
            visibility = "amount_only", payee = "Bookshop", note = "gift for Luka",
        });
        await a.PostJsonAsync("/api/entries", new
        {
            accountId = account, kind = "expense", occurredOn = "2026-12-18", amountMinor = 8420, payee = "Mercator",
        });

        var lukaView = (await api.As(luka).GetJsonAsync($"/api/accounts/{account}/entries?month=2026-12")).EnumerateArray().ToList();
        Assert.Equal(2, lukaView.Count);
        var gift = lukaView.Single(e => e.GetProperty("amountMinor").GetInt64() == 3250);
        Assert.Equal(JsonValueKind.Null, gift.GetProperty("details").ValueKind);
        var groceries = lukaView.Single(e => e.GetProperty("amountMinor").GetInt64() == 8420);
        Assert.Equal("Mercator", groceries.GetProperty("details").GetProperty("payee").GetString());

        var anaView = (await a.GetJsonAsync($"/api/accounts/{account}/entries?month=2026-12")).EnumerateArray();
        Assert.Contains(anaView, e => e.GetProperty("details").ValueKind == JsonValueKind.Object
                                      && e.GetProperty("details").GetProperty("note").GetString() == "gift for Luka");

        // Both see the same balance: hidden details never change the numbers.
        var lukaBalance = (await api.As(luka).GetJsonAsync("/api/accounts")).EnumerateArray().Single().GetProperty("balanceMinor").GetInt64();
        Assert.Equal(-11670, lukaBalance);

        // Eve is not a member: she sees nothing and cannot write.
        Assert.Empty((await api.As(eve).GetJsonAsync($"/api/accounts/{account}/entries?month=2026-12")).EnumerateArray());
        var eveWrite = await api.As(eve).PostAsJsonAsync("/api/entries", new { accountId = account, kind = "expense", occurredOn = "2026-12-20", amountMinor = 100 });
        Assert.True(eveWrite.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound, $"Eve got {eveWrite.StatusCode}");
    }

    [Fact]
    public async Task Lists_are_edited_by_their_owner_and_shared_only_with_ones_own_community()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka) = (await api.UserAsync("ana"), await api.UserAsync("luka"));
        var (a, l) = (api.As(ana), api.As(luka));
        var lukasHome = (await l.PostJsonAsync("/api/communities", new { name = "Luka's home" })).Id();
        var category = (await a.PostJsonAsync("/api/categories", new { name = "Fod" })).Id();
        var place = (await a.PostJsonAsync("/api/locations", new { name = "Fridge", kind = "fridge" })).Id();
        var item = (await a.PostJsonAsync("/api/products", new { name = "Milk", defaultLocationId = place })).Id();

        // Someone else can't touch them.
        Assert.Equal(HttpStatusCode.NotFound, (await l.PutAsJsonAsync($"/api/categories/{category}", new { name = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await l.PutAsJsonAsync($"/api/locations/{place}", new { name = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await l.DeleteAsync($"/api/locations/{place}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await l.PostAsJsonAsync($"/api/products/{item}/archive", new { archived = true })).StatusCode);

        // Nor can the owner push them into a community they are not in.
        Assert.Equal(HttpStatusCode.Forbidden, (await a.PutAsJsonAsync($"/api/categories/{category}", new { name = "Food", communityId = lukasHome })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await a.PutAsJsonAsync($"/api/locations/{place}", new { name = "Fridge", communityId = lukasHome })).StatusCode);

        // Rename and archive: gone from the choices, still there when asked for.
        Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync($"/api/categories/{category}", new { name = "Food", group = "Household", archived = true })).StatusCode);
        Assert.Empty((await a.GetJsonAsync("/api/categories")).EnumerateArray());
        Assert.Equal("Food", (await a.GetJsonAsync("/api/categories?archived=true"))[0].GetProperty("name").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync($"/api/products/{item}/archive", new { archived = true })).StatusCode);
        Assert.Empty((await a.GetJsonAsync("/api/products")).EnumerateArray());

        // Deleting a place keeps what was kept there.
        Assert.Equal(HttpStatusCode.NoContent, (await a.DeleteAsync($"/api/locations/{place}")).StatusCode);
        Assert.Equal(JsonValueKind.Null, (await a.GetJsonAsync("/api/products?archived=true"))[0].GetProperty("defaultLocationId").ValueKind);
    }

    [Fact]
    public async Task Balance_at_month_end_counts_income_expenses_and_transfers_up_to_then()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka) = (await api.UserAsync("ana"), await api.UserAsync("luka"));
        var a = api.As(ana);
        var card = (await a.PostJsonAsync("/api/accounts", new { name = "Card", openingMinor = 10000 })).Id();
        var savings = (await a.PostJsonAsync("/api/accounts", new { name = "Savings" })).Id();
        await a.PostJsonAsync("/api/entries", new { accountId = card, kind = "income", occurredOn = "2026-11-30", amountMinor = 5000 });
        await a.PostJsonAsync("/api/entries", new { accountId = card, kind = "expense", occurredOn = "2026-12-01", amountMinor = 1234 });
        await a.PostJsonAsync("/api/entries", new { accountId = card, toAccountId = savings, kind = "transfer", occurredOn = "2026-12-31", amountMinor = 3000 });

        async Task<long> At(Guid account, string month) => (await a.GetJsonAsync($"/api/accounts/{account}/balance?month={month}")).GetProperty("closingMinor").GetInt64();
        Assert.Equal(10000, await At(card, "2026-10"));
        Assert.Equal(15000, await At(card, "2026-11"));
        Assert.Equal(10766, await At(card, "2026-12"));
        Assert.Equal(3000, await At(savings, "2026-12"));
        Assert.Equal(HttpStatusCode.BadRequest, (await a.GetAsync($"/api/accounts/{card}/balance?month=December")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await api.As(luka).GetAsync($"/api/accounts/{card}/balance?month=2026-12")).StatusCode);
    }

    [Fact]
    public async Task Only_the_author_edits_an_entry_and_managers_can_delete_it()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka) = (await api.UserAsync("ana"), await api.UserAsync("luka"));
        var (a, l) = (api.As(ana), api.As(luka));
        var account = (await a.PostJsonAsync("/api/accounts", new { name = "Joint" })).Id();
        await a.PostAsJsonAsync($"/api/accounts/{account}/members", new { email = "luka@example.com", role = "contributor" });
        object New(string payee) => new { accountId = account, kind = "expense", occurredOn = "2022-12-22", amountMinor = 4074, payee };
        var anas = (await a.PostJsonAsync("/api/entries", New("Petrol"))).Id();
        var lukas = (await l.PostJsonAsync("/api/entries", New("Kiosk"))).Id();

        var change = new { occurredOn = "2026-12-22", amountMinor = 4100, payee = "Petrol d.d.", note = "fuel" };
        Assert.Equal(HttpStatusCode.NotFound, (await l.PutAsJsonAsync($"/api/entries/{anas}", change)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await l.DeleteAsync($"/api/entries/{anas}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PutAsJsonAsync($"/api/entries/{anas}", new { occurredOn = "2026-12-22", amountMinor = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync($"/api/entries/{anas}", change)).StatusCode);

        var moved = (await a.GetJsonAsync($"/api/accounts/{account}/entries?month=2026-12")).EnumerateArray().Single();
        Assert.Equal(4100, moved.GetProperty("amountMinor").GetInt64());
        Assert.Equal("Petrol d.d.", moved.GetProperty("details").GetProperty("payee").GetString());
        var months = (await a.GetJsonAsync($"/api/accounts/{account}/months")).EnumerateArray().Select(m => m.GetProperty("month").GetString());
        Assert.Equal(["2026-12", "2022-12"], months);

        // Ana owns the account: she may delete Luka's entry, but not rewrite it.
        Assert.Equal(HttpStatusCode.NotFound, (await a.PutAsJsonAsync($"/api/entries/{lukas}", change)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.DeleteAsync($"/api/entries/{lukas}")).StatusCode);
    }

    [Fact]
    public async Task Inventory_flow_over_http()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka) = (await api.UserAsync("ana"), await api.UserAsync("luka"));
        var a = api.As(ana);
        var l = api.As(luka);
        var account = (await a.PostJsonAsync("/api/accounts", new { name = "Joint" })).Id();
        await a.PostAsJsonAsync($"/api/accounts/{account}/members", new { email = "luka@example.com", role = "contributor" });

        // Apartment with electricity attached automatically through the payee.
        var flat = (await a.PostJsonAsync("/api/items", new { name = "Apartment", sharedAccountId = account, purchasedOn = "2020-05-01", purchaseMinor = 18000000 })).Id();
        await a.PostJsonAsync("/api/payees", new { name = "Elektro Ljubljana", defaultItemId = flat, sharedAccountId = account });
        await a.PostJsonAsync("/api/entries", new { accountId = account, kind = "expense", occurredOn = "2026-12-05", amountMinor = 9640, payee = "Elektro Ljubljana" });
        var flatDetail = await l.GetJsonAsync($"/api/items/{flat}");
        Assert.Equal(9640, flatDetail.GetProperty("costs").GetProperty("attachedMinor").GetInt64());
        Assert.Single(flatDetail.GetProperty("attachedCosts").EnumerateArray());

        // Milk: learned from the first receipt, then stock, waste and the shopping list.
        var milk = (await a.PostJsonAsync("/api/products", new { name = "Milk 3.5%", unit = "l", trackMode = "stock", minQty = 2, keepsOpenedDays = 5, sharedAccountId = account })).Id();
        var entry = (await a.PostJsonAsync("/api/entries", new { accountId = account, kind = "expense", occurredOn = "2026-06-10", amountMinor = 238, payee = "Mercator" })).Id();
        var receipt = await a.PostJsonAsync($"/api/entries/{entry}/receipt", new
        {
            store = "Mercator", purchasedOn = "2026-06-10", totalMinor = 238,
            lines = new[] { new { text = "MLEKO 3,5% 1L", qty = 2, totalMinor = 238 } },
        });
        var line = receipt.GetProperty("lines")[0];
        Assert.False(line.GetProperty("matched").GetBoolean());
        Assert.Equal(HttpStatusCode.NoContent,
            (await a.PostAsJsonAsync($"/api/receipt-lines/{line.GetProperty("id").GetInt64()}/match", new { productId = milk })).StatusCode);

        var products = (await l.GetJsonAsync("/api/products")).EnumerateArray().ToList();
        Assert.Equal(2m, products.Single().GetProperty("onHand").GetDecimal());

        var batch = (await l.GetJsonAsync("/api/stock")).EnumerateArray().Single().Id();
        var opened = await l.PostJsonAsync($"/api/stock/{batch}/open", new { });
        Assert.Equal(DateOnly.FromDateTime(DateTime.UtcNow).AddDays(5), DateOnly.Parse(opened.GetProperty("bestBefore").GetString()!));
        await l.PostJsonAsync($"/api/stock/{batch}/discard", new { qty = 1, reason = "spoiled" });

        var shopping = (await a.GetJsonAsync("/api/shopping")).EnumerateArray().ToList();
        Assert.Equal("low_stock", shopping.Single().GetProperty("source").GetString());
        var waste = await a.GetJsonAsync("/api/reports/waste?from=2000-01-01&to=2100-01-01");
        Assert.Equal(119, waste.GetProperty("totalMinor").GetInt64());

        var worth = await a.GetJsonAsync("/api/networth");
        Assert.Equal(18000000, worth.GetProperty("assetsMinor").GetInt64());
    }

    [Fact]
    public async Task Receipt_scan_upload_read_review_and_apply()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka) = (await api.UserAsync("ana"), await api.UserAsync("luka"));
        var a = api.As(ana);
        var account = (await a.PostJsonAsync("/api/accounts", new { name = "Joint" })).Id();
        await a.PostAsJsonAsync($"/api/accounts/{account}/members", new { email = "luka@example.com", role = "contributor" });

        var groceries = await Q.Scalar<Guid>(api.Db.ConnectionString("ctrack_app"), ana,
            $"insert into app.categories (owner_id, shared_account_id, name) values ('{ana}', '{account}', 'Groceries') returning id");
        await a.PostJsonAsync("/api/payees", new { name = "Mercator", defaultCategoryId = groceries, sharedAccountId = account });
        var milk = (await a.PostJsonAsync("/api/products", new { name = "Milk 3.5%", unit = "l", trackMode = "stock", sharedAccountId = account })).Id();
        // Teach the alias once through a typed-in receipt.
        var first = (await a.PostJsonAsync("/api/entries", new { accountId = account, kind = "expense", occurredOn = "2026-06-10", amountMinor = 238, payee = "Mercator" })).Id();
        var r1 = await a.PostJsonAsync($"/api/entries/{first}/receipt", new { store = "Mercator", purchasedOn = "2026-06-10", totalMinor = 238, lines = new[] { new { text = "MLEKO 3,5% 1L", qty = 2, totalMinor = 238 } } });
        await a.PostAsJsonAsync($"/api/receipt-lines/{r1.GetProperty("lines")[0].GetProperty("id").GetInt64()}/match", new { productId = milk });

        // Rejected: not an image.
        var bad = new MultipartFormDataContent { { new ByteArrayContent("hello"u8.ToArray()), "file", "receipt.txt" } };
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PostAsync("/api/receipts/scans", bad)).StatusCode);

        // Upload a PNG.
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13 };
        var image = new ByteArrayContent(png);
        image.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        var upload = await a.PostAsync("/api/receipts/scans", new MultipartFormDataContent { { image, "file", "receipt.png" } });
        Assert.Equal(HttpStatusCode.Accepted, upload.StatusCode);
        var scan = (await upload.JsonAsync()).Id();

        // Private to the uploader until applied.
        Assert.Equal(HttpStatusCode.NotFound, (await api.As(luka).GetAsync($"/api/receipts/scans/{scan}")).StatusCode);

        // The worker reads it (OCR replaced by a fake that reads it slightly differently than last time).
        await using (var worker = NpgsqlDataSource.Create(api.Db.ConnectionString("ctrack_worker")))
        {
            var job = new ReceiptScanJob(worker, [new FakeReader()], NullLogger<ReceiptScanJob>.Instance);
            await job.HandleAsync(JsonDocument.Parse($$"""{"scanId": "{{scan}}"}""").RootElement, CancellationToken.None);
        }
        var read = await a.GetJsonAsync($"/api/receipts/scans/{scan}");
        Assert.Equal("read", read.GetProperty("status").GetString());
        Assert.Equal(2, read.GetProperty("result").GetProperty("lines").GetArrayLength());

        // The user corrects the bread price, then applies to the joint account.
        Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync($"/api/receipts/scans/{scan}", new
        {
            store = "MERCATOR, D.D.", purchasedOn = "2026-12-20", totalMinor = 517,
            lines = new object[] { new { text = "MLEKO 3.5% 1L", qty = 2, totalMinor = 258 }, new { text = "KRUH BELI", qty = 1, totalMinor = 259 } },
        })).StatusCode);
        var applied = await a.PostJsonAsync($"/api/receipts/scans/{scan}/apply", new { accountId = account });
        var lines = applied.GetProperty("lines").EnumerateArray().ToList();
        Assert.True(lines[0].GetProperty("matched").GetBoolean());       // fuzzy alias: "3.5%" vs "3,5%"
        Assert.False(lines[1].GetProperty("matched").GetBoolean());

        // The entry uses the known payee's name and default category; stock went up.
        var entries = (await api.As(luka).GetJsonAsync($"/api/accounts/{account}/entries?month=2026-12")).EnumerateArray().ToList();
        var fromScan = entries.Single(e => e.GetProperty("source").GetString() == "receipt");
        Assert.Equal(517, fromScan.GetProperty("amountMinor").GetInt64());
        Assert.Equal("Mercator", fromScan.GetProperty("details").GetProperty("payee").GetString());
        Assert.Equal(groceries, fromScan.GetProperty("details").GetProperty("categoryId").GetGuid());
        Assert.Equal(4m, (await a.GetJsonAsync("/api/products")).EnumerateArray().Single().GetProperty("onHand").GetDecimal());

        // Applying twice is refused.
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PostAsJsonAsync($"/api/receipts/scans/{scan}/apply", new { accountId = account })).StatusCode);
    }

    [Fact]
    public void Azure_receipt_result_is_parsed()
    {
        const string body = """
            {"status": "succeeded", "analyzeResult": {"documents": [{"fields": {
              "MerchantName": {"type": "string", "valueString": "MERCATOR, D.D."},
              "TransactionDate": {"type": "date", "valueDate": "2026-12-20"},
              "Total": {"type": "currency", "valueCurrency": {"amount": 5.17, "currencyCode": "EUR"}},
              "Items": {"type": "array", "valueArray": [
                {"type": "object", "valueObject": {
                  "Description": {"type": "string", "valueString": "MLEKO 3.5% 1L"},
                  "Quantity": {"type": "number", "valueNumber": 2},
                  "TotalPrice": {"type": "currency", "valueCurrency": {"amount": 2.58}}}},
                {"type": "object", "valueObject": {
                  "Description": {"type": "string", "valueString": "KRUH BELI"},
                  "Price": {"type": "currency", "valueCurrency": {"amount": 2.59}}}}
              ]}}}]}}
            """;
        var r = AzureReceiptReader.Parse(JsonDocument.Parse(body).RootElement);
        Assert.Equal("MERCATOR, D.D.", r.Store);
        Assert.Equal(new DateOnly(2026, 12, 20), r.PurchasedOn);
        Assert.Equal(517, r.TotalMinor);
        Assert.Equal("EUR", r.Currency);
        Assert.Equal(2, r.Lines.Count);
        Assert.Equal(new ReadLine("MLEKO 3.5% 1L", 2m, 258), r.Lines[0]);
        Assert.Equal(new ReadLine("KRUH BELI", 1m, 259), r.Lines[1]);
    }

    private sealed class FakeReader : IReceiptReader
    {
        public string Id => "fake";

        public Task<ReadReceipt> ReadAsync(byte[] image, string contentType, CancellationToken ct) =>
            Task.FromResult(new ReadReceipt("MERCATOR, D.D.", new DateOnly(2026, 12, 20), 1517, "EUR",
                [new ReadLine("MLEKO 3.5% 1L", 2, 258), new ReadLine("KRUH BELI", 1, 1259)]));
    }
}
