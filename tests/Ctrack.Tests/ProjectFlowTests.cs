using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ctrack.Api;

namespace Ctrack.Tests;

/// <summary>The project page of 2026-12-23: what is committed, buying a line in one step, offers with a note and files.</summary>
public sealed class ProjectFlowTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"ctrack-flow-{Guid.NewGuid():N}");
    private static readonly string Today = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd");
    public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }

    private async Task<ApiFactory> StartAsync()
    {
        var api = new ApiFactory(await TestDatabase.CreateAsync(), new Dictionary<string, string?> { ["Files:Path"] = _dir, ["Files:Key"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) });
        await Q.Exec(api.Db.ConnectionString("super"), null, "update app.file_settings set accepted_without_backup = true");
        return api;
    }

    private static async Task<(Guid Project, Guid Section)> ProjectAsync(HttpClient c, Guid? community = null)
    {
        var id = (await c.PostJsonAsync("/api/projects", new { name = "Trailer", currency = "EUR", budgetMinor = 150_000, reservePercent = 10, communityId = community })).Id();
        return (id, (await c.GetJsonAsync($"/api/projects/{id}")).GetProperty("sections")[0].Id());
    }
    private static async Task<Guid> LineAsync(HttpClient c, (Guid Project, Guid Section) p, string text, long? price, string state = "idea") =>
        (await c.PostJsonAsync($"/api/projects/{p.Project}/lines", new { sectionId = p.Section, text, unitPriceMinor = price, state })).Id();
    private static async Task<JsonElement> LineOfAsync(HttpClient c, Guid project, Guid line) =>
        (await c.GetJsonAsync($"/api/projects/{project}")).GetProperty("lines").EnumerateArray().Single(l => l.Id() == line);
    private static async Task<(long Committed, long Paid, long Expected)> TotalsAsync(HttpClient c, Guid project)
    {
        var p = (await c.GetJsonAsync($"/api/projects/{project}")).GetProperty("project");
        return (p.GetProperty("committedMinor").GetInt64(), p.GetProperty("spentMinor").GetInt64(), p.GetProperty("withReserveMinor").GetInt64());
    }

    [Fact]
    public async Task Committed_is_what_is_decided_or_bought_and_what_was_paid_once_it_is_known()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var a = api.As(await api.UserAsync("ana"));
        var account = (await a.PostJsonAsync("/api/accounts", new { name = "Main" })).Id();
        var p = await ProjectAsync(a);
        var wheels = await LineAsync(a, p, "Wheels", 16_000, "bought");
        await LineAsync(a, p, "Profiles", 2_200, "bought");
        Assert.Equal((18_200, 0, 18_200), await TotalsAsync(a, p.Project)); // marked, nothing entered
        await LineAsync(a, p, "Lights", 10_000, "decided");
        var idea = await LineAsync(a, p, "Paint", 5_000);
        Assert.Equal((28_200, 0, 34_700), await TotalsAsync(a, p.Project)); // the idea only in what is expected, with 10 % on what is open

        object Buy(Guid? line, long amount, bool bought = true) => new { entryId = Guid.NewGuid(), lineId = line, bought, accountId = account, amountMinor = amount, paidOn = Today };
        await a.PostJsonAsync($"/api/projects/{p.Project}/purchases", Buy(wheels, 15_000));
        await a.PostJsonAsync($"/api/projects/{p.Project}/purchases", Buy(idea, 1_000, bought: false)); // a deposit
        await a.PostJsonAsync($"/api/projects/{p.Project}/purchases", Buy(null, 700, bought: false));
        Assert.Equal((15_000 + 2_200 + 10_000 + 1_000 + 700, 16_700, 15_000 + 2_200 + 10_000 + 5_000 + 700 + 1_400), await TotalsAsync(a, p.Project));
        Assert.Equal("idea", (await LineOfAsync(a, p.Project, idea)).GetProperty("state").GetString());
    }

    [Fact]
    public async Task Buying_a_line_enters_assigns_and_marks_it_once()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var a = api.As(await api.UserAsync("ana"));
        var account = (await a.PostJsonAsync("/api/accounts", new { name = "Main" })).Id();
        var category = (await a.PostJsonAsync("/api/categories", new { name = "Car" })).Id();
        await a.PostJsonAsync("/api/payees", new { name = "Lipa", defaultCategoryId = category });
        var p = await ProjectAsync(a);
        var url = $"/api/projects/{p.Project}/purchases";
        var line = await LineAsync(a, p, "Wheels", 16_000);
        var list = (await a.PostJsonAsync("/api/shopping-lists", new { name = "Hardware" })).Id();
        Assert.Equal(JsonValueKind.Null, (await a.GetJsonAsync($"/api/projects/{p.Project}")).GetProperty("lastList").ValueKind);
        await a.PostJsonAsync($"/api/project-lines/{line}/purchase", new { listId = list });
        Assert.Equal(list, (await a.GetJsonAsync($"/api/projects/{p.Project}")).GetProperty("lastList").Id());

        var id = Guid.NewGuid();
        object Buy(Guid entry, long amount = 15_500, string? visibility = null) =>
            new { entryId = entry, lineId = line, bought = true, accountId = account, amountMinor = amount, paidOn = Today, payee = "lipa", visibility };
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PostAsJsonAsync(url, Buy(id, 0))).StatusCode);
        // A double click, at the same moment and later: one entry.
        var answers = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => a.PostAsJsonAsync(url, Buy(id, visibility: "amount_only"))));
        Assert.All(answers, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Equal(HttpStatusCode.OK, (await a.PostAsJsonAsync(url, Buy(id))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await a.PostAsJsonAsync(url, Buy(id, 99))).StatusCode);
        // The same line from another tab: not a second time.
        Assert.Equal(HttpStatusCode.Conflict, (await a.PostAsJsonAsync(url, Buy(Guid.NewGuid()))).StatusCode);
        var entry = Assert.Single((await a.GetJsonAsync($"/api/accounts/{account}/entries")).EnumerateArray());
        Assert.Equal((id, 15_500, "amount_only"), (entry.Id(), entry.GetProperty("amountMinor").GetInt64(), entry.GetProperty("visibility").GetString()));
        Assert.Equal(category, entry.GetProperty("details").GetProperty("categoryId").GetGuid());
        var now = await LineOfAsync(a, p.Project, line);
        Assert.Equal(("bought", 15_500, true), (now.GetProperty("state").GetString(), now.GetProperty("spentMinor").GetInt64(), now.GetProperty("toBuy")[0].GetProperty("done").GetBoolean()));

        // One that is in the ledger already; and only marked, which also ticks the list.
        var there = (await a.PostJsonAsync("/api/entries", new { accountId = account, kind = "expense", occurredOn = Today, amountMinor = 700 })).Id();
        var paint = await LineAsync(a, p, "Paint", 800);
        Assert.Equal(HttpStatusCode.OK, (await a.PostAsJsonAsync(url, new { entryId = there, lineId = paint, bought = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await a.PostAsJsonAsync(url, new { entryId = there, lineId = line, bought = false })).StatusCode); // counts once
        var lamp = await LineAsync(a, p, "Lamp", 900);
        await a.PostJsonAsync($"/api/project-lines/{lamp}/purchase", new { listId = list });
        Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync($"/api/project-lines/{lamp}/state", new { state = "bought" })).StatusCode);
        Assert.True((await LineOfAsync(a, p.Project, lamp)).GetProperty("toBuy")[0].GetProperty("done").GetBoolean());
        Assert.Equal(2, (await a.GetJsonAsync($"/api/accounts/{account}/entries")).GetArrayLength());
    }

    [Fact]
    public async Task A_purchase_from_a_private_account_shows_the_project_its_amount_only()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka, eve) = (await api.UserAsync("ana"), await api.UserAsync("luka"), await api.UserAsync("eve"));
        var (a, l, e) = (api.As(ana), api.As(luka), api.As(eve));
        var home = (await a.PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        await Q.Exec(api.Db.ConnectionString("super"), null, $"insert into app.community_members (community_id, user_id, role) values ('{home}', '{luka}', 'member')");
        var account = (await a.PostJsonAsync("/api/accounts", new { name = "Anas secret" })).Id();
        var p = await ProjectAsync(a, home);
        var line = await LineAsync(a, p, "Wheels", 16_000);
        var url = $"/api/projects/{p.Project}/purchases";
        object Buy(Guid? from) => new { entryId = Guid.NewGuid(), lineId = line, bought = true, accountId = from, amountMinor = 15_500, paidOn = Today, payee = "Secret shop" };
        Assert.Equal(HttpStatusCode.Forbidden, (await l.PostAsJsonAsync(url, Buy(account))).StatusCode); // not his account
        Assert.Equal(HttpStatusCode.Forbidden, (await e.PostAsJsonAsync(url, Buy(null))).StatusCode);    // not her project
        await a.PostJsonAsync(url, Buy(account));
        var seen = await (await l.GetAsync($"/api/projects/{p.Project}")).Content.ReadAsStringAsync();
        Assert.Contains("\"minor\":15500", seen);
        Assert.DoesNotContain("Secret shop", seen);
        Assert.DoesNotContain("Anas secret", seen);
        // Luka can't count Ana's other entries, nor take part once the project is finished.
        var own = (await a.PostJsonAsync("/api/entries", new { accountId = account, kind = "expense", occurredOn = Today, amountMinor = 700 })).Id();
        Assert.Equal(HttpStatusCode.Forbidden, (await l.PostAsJsonAsync(url, new { entryId = own, bought = false })).StatusCode);
        await a.PutAsJsonAsync($"/api/projects/{p.Project}/status", new { state = "done" });
        Assert.Equal(HttpStatusCode.Forbidden, (await a.PostAsJsonAsync(url, new { entryId = own, bought = false })).StatusCode);
    }

    [Fact]
    public async Task Offers_keep_their_note_and_files_and_a_link_follows_project_and_document()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka, eve) = (await api.UserAsync("ana"), await api.UserAsync("luka"), await api.UserAsync("eve"));
        var (a, l, e) = (api.As(ana), api.As(luka), api.As(eve));
        var home = (await a.PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        await Q.Exec(api.Db.ConnectionString("super"), null, $"insert into app.community_members (community_id, user_id, role) values ('{home}', '{luka}', 'member')");
        var p = await ProjectAsync(a, home);
        var line = await LineAsync(a, p, "Profiles", 5_000);
        async Task<Guid> OfferAsync(string name, long price) => (await a.PostJsonAsync($"/api/project-lines/{line}/offers", new { name, unitPriceMinor = price, note = $"Note of {name}" })).Id();
        async Task<(string, bool)[]> OffersAsync() => [.. (await LineOfAsync(a, p.Project, line)).GetProperty("offers").EnumerateArray().Select(o => (o.GetProperty("name").GetString()!, o.GetProperty("chosen").GetBoolean()))];
        var (x, y, z) = (await OfferAsync("X", 2_300), await OfferAsync("Y", 2_200), await OfferAsync("Z", 2_100));
        Assert.Equal([("X", true), ("Y", false), ("Z", false)], await OffersAsync());

        async Task<JsonElement> StoreAsync(string query)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"/api/documents?{query}") { Content = new ByteArrayContent(Encoding.ASCII.GetBytes("%PDF-1.7\noffer\n%%EOF")) };
            request.Headers.Add(DocumentEndpoints.NameHeader, "offer.pdf");
            return await (await a.SendAsync(request)).JsonAsync();
        }
        var shared = (await StoreAsync($"community={home}&kind=offer&record={x}")).Id();
        var secret = (await StoreAsync($"kind=offer&record={x}")).Id();
        async Task<string[]> LinksAsync(HttpClient who, Guid document) =>
            [.. (await who.GetJsonAsync($"/api/documents/{document}")).GetProperty("document").GetProperty("links").EnumerateArray().Select(k => $"{k.GetProperty("kind").GetString()} {k.GetProperty("name").GetString()}")];

        // Changing the offer, choosing and adding others leaves its files where they are.
        Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync($"/api/project-offers/{x}", new { name = "X2", unitPriceMinor = 2_400, note = "Later" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync($"/api/project-offers/{y}/chosen", new { })).StatusCode);
        Assert.Equal(["offer X2 (Profiles)"], await LinksAsync(a, shared));
        Assert.Equal(["offer X2 (Profiles)"], await LinksAsync(l, shared));
        Assert.Equal(HttpStatusCode.NotFound, (await l.GetAsync($"/api/documents/{secret}")).StatusCode); // the project is shared, this file isn't
        Assert.Equal(HttpStatusCode.NotFound, (await e.PutAsJsonAsync($"/api/project-offers/{x}", new { name = "E", unitPriceMinor = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await e.DeleteAsync($"/api/project-offers/{x}")).StatusCode);

        // A line of Ana's private project: Luka sees the document, not what else it is about, and can't attach it there.
        var mine = await ProjectAsync(a);
        var hidden = await LineAsync(a, mine, "Surprise", 1);
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync($"/api/documents/{shared}/links", new { kind = "project-line", recordId = hidden })).StatusCode);
        Assert.Equal(2, (await LinksAsync(a, shared)).Length);
        Assert.Equal(["offer X2 (Profiles)"], await LinksAsync(l, shared));
        Assert.Equal(HttpStatusCode.Forbidden, (await l.PostAsJsonAsync($"/api/documents/{shared}/links", new { kind = "project-line", recordId = hidden })).StatusCode);

        // Nobody else.
        var raw = await Q.Scalar<long>(api.Db.ConnectionString("ctrack_app"), eve, "select count(*) from app.document_links");
        Assert.Equal(0, raw);
        foreach (var role in new[] { "ctrack_admin", "ctrack_worker" })
            Assert.Equal("42501", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => Q.Exec(api.Db.ConnectionString(role), null, "select * from app.document_links"))).SqlState);

        // Deleting the chosen offer chooses the cheapest left; deleting one with files keeps the files.
        Assert.Equal(HttpStatusCode.NoContent, (await a.DeleteAsync($"/api/project-offers/{y}")).StatusCode);
        Assert.Equal([("X2", false), ("Z", true)], await OffersAsync());
        Assert.Equal(HttpStatusCode.NoContent, (await a.DeleteAsync($"/api/project-offers/{x}")).StatusCode);
        Assert.Equal(["project-line Surprise"], await LinksAsync(a, shared));
        Assert.Empty(await LinksAsync(a, secret));
        await a.DeleteAsync($"/api/project-offers/{z}");
        Assert.Empty(await OffersAsync());
        Assert.Equal(5_000, (await LineOfAsync(a, p.Project, line)).GetProperty("totalMinor").GetInt64()); // its own price again
    }

    [Fact]
    public async Task A_project_adds_up_in_its_currency_whatever_its_prices_and_payments_are_in()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var a = api.As(await api.UserAsync("ana"));
        var super = api.Db.ConnectionString("super");
        // Four dirhams to the euro now, five a month ago; two dollars.
        await Q.Exec(super, null, "insert into app.exchange_rates (currency, on_date, per_euro, source) values ('AED', current_date - 40, 5, 'frankfurter'), ('AED', current_date - 1, 4, 'frankfurter'), ('USD', current_date - 40, 2, 'ecb')");
        var euros = (await a.PostJsonAsync("/api/accounts", new { name = "Euros", currency = "EUR" })).Id();
        var dirhams = (await a.PostJsonAsync("/api/accounts", new { name = "Dirhams", currency = "AED" })).Id();
        var p = await ProjectAsync(a);
        async Task<Guid> PricedAsync(string text, long price, string? currency, decimal qty = 1) =>
            (await a.PostJsonAsync($"/api/projects/{p.Project}/lines", new { sectionId = p.Section, text, unitPriceMinor = price, currency, qty, state = "decided" })).Id();
        var flight = await PricedAsync("Flight", 60_000, "EUR");
        var hotel = await PricedAsync("Hotel", 40_000, "AED", 3); // 3 x 400 dirhams: 300 euros
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PostAsJsonAsync($"/api/projects/{p.Project}/lines", new { sectionId = p.Section, text = "x", unitPriceMinor = 1, currency = "QQQ" })).StatusCode);
        var line = await LineOfAsync(a, p.Project, hotel);
        Assert.Equal(("AED", 40_000L, 30_000L), (line.GetProperty("currency").GetString(), line.GetProperty("unitPriceMinor").GetInt64(), line.GetProperty("totalMinor").GetInt64()));
        Assert.Equal((90_000L, 0L), ((await TotalsAsync(a, p.Project)) is var t ? (t.Committed, t.Paid) : default));

        // Offers in three currencies: compared in the project's. The cheapest is chosen when the chosen one goes.
        var tour = await LineAsync(a, p, "Tour", null);
        async Task<Guid> OfferAsync(string name, long price, string currency) => (await a.PostJsonAsync($"/api/project-lines/{tour}/offers", new { name, unitPriceMinor = price, currency })).Id();
        var first = await OfferAsync("Desert", 10_000, "EUR"); // 100
        await OfferAsync("Dunes", 30_000, "AED");  // 75
        await OfferAsync("Camp", 16_000, "USD");   // 80
        line = await LineOfAsync(a, p.Project, tour);
        Assert.Equal((10_000L, 7_500L, 10_000L), (line.GetProperty("totalMinor").GetInt64(), line.GetProperty("lowMinor").GetInt64(), line.GetProperty("highMinor").GetInt64()));
        await a.DeleteAsync($"/api/project-offers/{first}");
        Assert.Equal(7_500, (await LineOfAsync(a, p.Project, tour)).GetProperty("totalMinor").GetInt64());

        // Paid from an account in another currency: the ledger has that account's amount, the project its own.
        async Task BuyAsync(Guid what, Guid account, long minor, string on) =>
            await a.PostJsonAsync($"/api/projects/{p.Project}/purchases", new { entryId = Guid.NewGuid(), lineId = what, bought = true, accountId = account, amountMinor = minor, paidOn = on });
        await BuyAsync(hotel, euros, 30_500, Today);
        await BuyAsync(flight, dirhams, 250_000, $"{DateTime.UtcNow.AddDays(-30):yyyy-MM-dd}"); // the rate of its day: 500 euros
        Assert.Equal(-30_500, (await a.GetJsonAsync("/api/accounts")).EnumerateArray().Single(x => x.Id() == euros).GetProperty("balanceMinor").GetInt64());
        Assert.Equal(-250_000, (await a.GetJsonAsync("/api/accounts")).EnumerateArray().Single(x => x.Id() == dirhams).GetProperty("balanceMinor").GetInt64());
        Assert.Equal(80_500, (await TotalsAsync(a, p.Project)).Paid);
        var paid = (await a.GetJsonAsync($"/api/projects/{p.Project}")).GetProperty("spending").EnumerateArray().Single(s => s.GetProperty("lineId").GetGuid() == flight);
        Assert.Equal((50_000L, 250_000L, "AED"), (paid.GetProperty("minor").GetInt64(), paid.GetProperty("originalMinor").GetInt64(), paid.GetProperty("currency").GetString()));

        // Entries that could belong to it come in every currency. Without a rate there is no price, and the page says why.
        await a.PostJsonAsync("/api/entries", new { accountId = dirhams, kind = "expense", occurredOn = Today, amountMinor = 4_000 });
        Assert.Equal(1_000, Assert.Single((await a.GetJsonAsync($"/api/projects/{p.Project}/candidates")).EnumerateArray()).GetProperty("inProjectMinor").GetInt64());
        var strange = await PricedAsync("Visa", 5_000, "ALL");
        line = await LineOfAsync(a, p.Project, strange);
        Assert.Equal((JsonValueKind.Null, true), (line.GetProperty("totalMinor").ValueKind, line.GetProperty("noRate").GetBoolean()));
        Assert.Equal(1, (await a.GetJsonAsync($"/api/projects/{p.Project}")).GetProperty("project").GetProperty("unpriced").GetInt32());
    }

    [Fact]
    public async Task Totals_say_what_they_leave_out_add_up_exactly_and_have_no_ceiling()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var a = api.As(await api.UserAsync("ana"));
        await Q.Exec(api.Db.ConnectionString("super"), null, "insert into app.exchange_rates (currency, on_date, per_euro, source) values ('USD', current_date - 5, 2, 'ecb')");
        var dollars = (await a.PostJsonAsync("/api/accounts", new { name = "Dollars", currency = "USD" })).Id();
        var p = await ProjectAsync(a);
        async Task PayAsync(Guid? line, long minor, int daysAgo) => await a.PostJsonAsync($"/api/projects/{p.Project}/purchases",
            new { entryId = Guid.NewGuid(), lineId = line, bought = false, accountId = dollars, amountMinor = minor, paidOn = $"{DateTime.UtcNow.AddDays(-daysAgo):yyyy-MM-dd}" });
        async Task<JsonElement> HeadAsync(string from = "one") => from == "list" ? (await a.GetJsonAsync("/api/projects")).EnumerateArray().Single(x => x.Id() == p.Project) : (await a.GetJsonAsync($"/api/projects/{p.Project}")).GetProperty("project");

        // Two payments of 1.01 dollars are 50.5 cents each: together 1.01 euros, not 1.02.
        await PayAsync(null, 101, 1);
        await PayAsync(null, 101, 1);
        Assert.Equal((101L, 0), ((await HeadAsync()).GetProperty("spentMinor").GetInt64(), (await HeadAsync()).GetProperty("unrated").GetInt32()));

        // From before the first rate: in no total, and both pages say so. So does the line it belongs to.
        await PayAsync(null, 10_000, 9);
        var lamp = await LineAsync(a, p, "Lamp", 5_000);
        await PayAsync(lamp, 2_000, 9);
        foreach (var from in new[] { "one", "list" })
            Assert.Equal((101L, 2), ((await HeadAsync(from)).GetProperty("spentMinor").GetInt64(), (await HeadAsync(from)).GetProperty("unrated").GetInt32()));
        Assert.Equal(1, (await LineOfAsync(a, p.Project, lamp)).GetProperty("unrated").GetInt32());
        // Once the rate is there, nothing is missing.
        await Q.Exec(api.Db.ConnectionString("super"), null, "insert into app.exchange_rates (currency, on_date, per_euro, source) values ('USD', current_date - 20, 2, 'ecb')");
        Assert.Equal((101L + 5_000 + 1_000, 0), ((await HeadAsync()).GetProperty("spentMinor").GetInt64(), (await HeadAsync()).GetProperty("unrated").GetInt32()));

        // Large, but right.
        var tower = (await a.PostJsonAsync($"/api/projects/{p.Project}/lines", new { sectionId = p.Section, text = "Tower", qty = 2, unitPriceMinor = 60_000_000_000_000 })).Id();
        Assert.Equal(120_000_000_000_000, (await LineOfAsync(a, p.Project, tower)).GetProperty("totalMinor").GetInt64());
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PostAsJsonAsync($"/api/projects/{p.Project}/lines", new { sectionId = p.Section, text = "x", qty = 2_000_000_000, unitPriceMinor = 1 })).StatusCode);
    }

    [Fact]
    public async Task A_page_from_before_prices_had_a_currency_keeps_the_one_that_is_there()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var a = api.As(await api.UserAsync("ana"));
        await Q.Exec(api.Db.ConnectionString("super"), null, "insert into app.exchange_rates (currency, on_date, per_euro, source) values ('USD', current_date - 1, 2, 'ecb')");
        var p = await ProjectAsync(a);
        var line = (await a.PostJsonAsync($"/api/projects/{p.Project}/lines", new { sectionId = p.Section, text = "Hotel", qty = 1, unitPriceMinor = 10_000, currency = "USD" })).Id();
        async Task<(string?, long)> NowAsync() => await LineOfAsync(a, p.Project, line) is var l ? (l.GetProperty("currency").GetString(), l.GetProperty("totalMinor").GetInt64()) : default;

        await (await a.PutAsJsonAsync($"/api/project-lines/{line}", new { sectionId = p.Section, text = "Hotel by the sea", qty = 1, unitPriceMinor = 10_000, state = "idea" })).JsonAsync();
        Assert.Equal(("USD", 5_000), await NowAsync());
        await (await a.PutAsJsonAsync($"/api/project-lines/{line}", new { sectionId = p.Section, text = "Hotel", qty = 1, unitPriceMinor = 10_000, currency = "EUR", state = "idea" })).JsonAsync();
        Assert.Equal(("EUR", 10_000), await NowAsync());

        var offer = (await a.PostJsonAsync($"/api/project-lines/{line}/offers", new { name = "Palm", unitPriceMinor = 8_000, currency = "USD" })).Id();
        await (await a.PutAsJsonAsync($"/api/project-offers/{offer}", new { name = "Palm Beach", unitPriceMinor = 8_000 })).JsonAsync();
        Assert.Equal(4_000, (await NowAsync()).Item2);
    }
}
