using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Ctrack.Api;
using static Ctrack.Tests.ImportFileTests;

namespace Ctrack.Tests;

/// <summary>Export and import through the API: every list there and back, and bank statements that are imported once, whatever happens in between.</summary>
public class ImportExportTests
{
    private static async Task<ApiFactory> StartAsync() => new(await TestDatabase.CreateAsync());

    private static async Task<HttpResponseMessage> SendAsync(HttpClient c, string list, byte[] file, object? options = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/import/{list}") { Content = new ByteArrayContent(file) };
        if (options is not null) request.Headers.Add(ImportExportEndpoints.OptionsHeader, Uri.EscapeDataString(JsonSerializer.Serialize(options)));
        return await c.SendAsync(request);
    }
    private static async Task<JsonElement> ReadAsync(HttpClient c, string list, byte[] file, object? options = null) => await (await SendAsync(c, list, file, options)).JsonAsync();
    private static string[] States(JsonElement preview) => [.. preview.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("status").GetString()!)];

    /// <summary>Saves what the app proposes: everything new, and everything that is clear.</summary>
    private static async Task<JsonElement> SaveAsync(HttpClient c, JsonElement p, Func<JsonElement, bool>? only = null)
    {
        var rows = p.GetProperty("rows").EnumerateArray().Where(only ?? (r => r.GetProperty("status").GetString() is "new" || r.GetProperty("status").GetString() is "same" or "other-side" && r.GetProperty("clear").GetBoolean())).Select(r =>
        {
            var row = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(r)!;
            row["action"] = JsonSerializer.SerializeToElement(r.GetProperty("status").GetString() switch { "same" => "link", "other-side" => "join", _ => "new" });
            return row;
        }).ToList();
        return await c.PostJsonAsync("/api/import/ledger/save", new { format = p.GetProperty("format").GetString(), rows, account = p.GetProperty("account").GetGuid(), statement = p.GetProperty("statement").GetString() });
    }
    private static async Task<Guid> AccountAsync(HttpClient c, string name, string currency = "EUR", Guid? community = null) => (await c.PostJsonAsync("/api/accounts", new { name, currency, communityId = community })).Id();
    private static async Task<long> BalanceAsync(HttpClient c, Guid account) =>
        (await c.GetJsonAsync("/api/accounts")).EnumerateArray().Single(a => a.Id() == account).GetProperty("balanceMinor").GetInt64();
    private static async Task<Dictionary<string, JsonElement>[]> EntriesAsync(HttpClient c, Guid account) =>
        [.. (await c.GetJsonAsync($"/api/accounts/{account}/entries?month=2026-12")).EnumerateArray().Select(e => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(e)!)];
    private static readonly string First = Ntry("35.20", true, "2026-12-02", "B1", "ELEKTRO LJUBLJANA D.D.", Shop, "Račun 11") + Ntry("300.00", false, "2026-12-03", "B2", "Ana") + Ntry("1.80", true, "2026-12-03", "", "Kavarna") + Ntry("1.80", true, "2026-12-03", "", "Kavarna");

    [Fact]
    public async Task A_statement_is_imported_once()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var c = api.As(await api.UserAsync("ana"));
        var main = await AccountAsync(c, "Main");
        var category = (await c.PostJsonAsync("/api/categories", new { name = "Utilities" })).Id();
        await c.PostJsonAsync("/api/payees", new { name = "Elektro Ljubljana", defaultCategoryId = category });
        // Entered by hand the day before the bank booked it.
        var typed = (await c.PostJsonAsync("/api/entries", new { accountId = main, kind = "expense", occurredOn = "2026-12-04", amountMinor = 700, payee = "Lipa", note = "mine" })).Id();
        var file = U(Camt("08", First + Ntry("7.00", true, "2026-12-05", "B5", "LIPA 12 LJUBLJANA") + Ntry("9.99", true, "2026-12-06", "B6", "Kino", status: "PDNG", newer: true), "252.40"));

        var p = await ReadAsync(c, "ledger", file, new { account = main });
        Assert.Equal(["new", "new", "new", "new", "same", "problem"], States(p));
        var first = p.GetProperty("rows")[0];
        Assert.Equal(("Elektro Ljubljana", category), (first.GetProperty("payee").GetString(), first.GetProperty("category").GetGuid()));
        Assert.Equal((typed, true, "Lipa"), (p.GetProperty("rows")[4].GetProperty("entry").GetGuid(), p.GetProperty("rows")[4].GetProperty("clear").GetBoolean(), p.GetProperty("rows")[4].GetProperty("entryName").GetString()));
        Assert.Equal((25_240, -700), (p.GetProperty("balance").GetProperty("statementMinor").GetInt64(), p.GetProperty("balance").GetProperty("oursMinor").GetInt64()));
        Assert.Equal(-700, await BalanceAsync(c, main)); // nothing is saved yet

        var saved = await SaveAsync(c, p);
        Assert.Equal((4, 1), (saved.GetProperty("made").GetInt32(), saved.GetProperty("linked").GetInt32()));
        Assert.Equal(-3520 + 30_000 - 360 - 700, await BalanceAsync(c, main)); // the amounts of the statement, once each
        Assert.All(States(await ReadAsync(c, "ledger", file)).Take(5), s => Assert.Equal("there", s));

        // The next statement overlaps, and finds its account by its number. The same as MT940 adds nothing either.
        p = await ReadAsync(c, "ledger", U(Camt("02", First + Ntry("4.00", true, "2026-12-05", "B7", "Kino"))));
        Assert.Equal(["there", "there", "there", "there", "new"], States(p));
        Assert.True(p.GetProperty("guessed").GetBoolean());
        await SaveAsync(c, p);
        p = await ReadAsync(c, "ledger", U($":20:X\n:25:{Own}EUR\n:28C:1\n:60F:C261130EUR0,00\n:61:2612021202D35,20NTRFX//OTHER\n:86:Elektro\n:62F:C261205EUR248,40\n"));
        Assert.Equal(["same"], States(p));
        Assert.True(p.GetProperty("rows")[0].GetProperty("clear").GetBoolean());

        // Deleted here: it doesn't come back by itself, but it can.
        var kino = (await EntriesAsync(c, main)).Single(e => e["amountMinor"].GetInt64() == 400)["id"].GetGuid();
        await c.DeleteAsync($"/api/entries/{kino}");
        p = await ReadAsync(c, "ledger", U(Camt("02", Ntry("4.00", true, "2026-12-05", "B7", "Kino"))));
        Assert.Equal(["deleted"], States(p));
        Assert.Equal(1, (await SaveAsync(c, p, _ => true)).GetProperty("made").GetInt32());

        // Undo: what was changed since stays and is named, the entry typed by hand too.
        var elektro = (await EntriesAsync(c, main)).Single(e => e["amountMinor"].GetInt64() == 3520)["id"].GetGuid();
        await c.PutAsJsonAsync($"/api/entries/{elektro}", new { occurredOn = "2026-12-02", amountMinor = 3521, payee = "Elektro Ljubljana" });
        var past = await c.GetJsonAsync("/api/imports?list=ledger");
        Assert.Equal(3, past.GetArrayLength());
        var undone = await (await c.PostAsync($"/api/imports/{saved.Id()}/undo", null)).JsonAsync();
        Assert.Equal((3, 1, "2026-12-02 Elektro Ljubljana 35.21 EUR"), (undone.GetProperty("removed").GetInt32(), undone.GetProperty("kept").GetInt32(), undone.GetProperty("names")[0].GetString()));
        Assert.Equal(-3521 - 700 - 400, await BalanceAsync(c, main));
        Assert.Equal(HttpStatusCode.NotFound, (await c.PostAsync($"/api/imports/{saved.Id()}/undo", null)).StatusCode);
        Assert.Equal(["there", "new", "new", "new"], States(await ReadAsync(c, "ledger", U(Camt("08", First)))));
    }

    [Fact]
    public async Task A_transfer_between_two_own_accounts_is_one_entry()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var c = api.As(await api.UserAsync("ana"));
        var (main, savings) = (await AccountAsync(c, "Main"), await AccountAsync(c, "Savings"));
        var gone = U(Camt("08", Ntry("300.00", true, "2026-12-03", "A1", "Ana", Savings)));
        var came = U(Camt("08", Ntry("300.00", false, "2026-12-04", "S1", "Ana", Own), own: Savings));
        // The first statement can't know the other account yet; the second says whose number that is.
        await SaveAsync(c, await ReadAsync(c, "ledger", gone, new { account = main, sure = true }));
        var p = await ReadAsync(c, "ledger", came, new { account = savings, sure = true });
        Assert.Equal(["other-side"], States(p));
        Assert.Equal((true, "Main"), (p.GetProperty("rows")[0].GetProperty("clear").GetBoolean(), p.GetProperty("rows")[0].GetProperty("entryAccount").GetString()));
        await SaveAsync(c, p);
        Assert.Equal((-30_000, 30_000), (await BalanceAsync(c, main), await BalanceAsync(c, savings)));
        Assert.Equal("transfer", Assert.Single(await EntriesAsync(c, main))["kind"].GetString());
        // Next month both are known: a transfer at once, and the other statement only finds it.
        p = await ReadAsync(c, "ledger", U(Camt("08", Ntry("50.00", true, "2026-12-10", "A2", "Ana", Savings))));
        Assert.Equal(savings, p.GetProperty("rows")[0].GetProperty("other").GetGuid());
        await SaveAsync(c, p);
        p = await ReadAsync(c, "ledger", U(Camt("08", Ntry("50.00", false, "2026-12-10", "S2", "Ana", Own), own: Savings)));
        Assert.Equal(["same"], States(p));
        await SaveAsync(c, p);
        Assert.Equal((-35_000, 35_000), (await BalanceAsync(c, main), await BalanceAsync(c, savings)));

        // Another currency than the account's: said, and nothing to save.
        var dollars = await AccountAsync(c, "Dollars", "USD");
        p = await ReadAsync(c, "ledger", gone, new { account = dollars, sure = true });
        Assert.Contains("EUR", p.GetProperty("rows")[0].GetProperty("problem").GetString());
    }

    [Fact]
    public async Task Others_see_nothing_of_an_import()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka) = (await api.UserAsync("ana"), await api.UserAsync("luka"));
        var (a, l) = (api.As(ana), api.As(luka));
        var home = (await a.PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        await Q.Exec(api.Db.ConnectionString("super"), null, $"insert into app.community_members (community_id, user_id, role) values ('{home}', '{luka}', 'member')");
        var (own, joint) = (await AccountAsync(a, "Secret account"), await AccountAsync(a, "Joint", community: home));
        await AccountAsync(l, "Luka");
        var file = U(Camt("08", Ntry("12.00", true, "2026-12-02", "SECRETREF", "Clinic", text: "Therapy")));
        var p = await ReadAsync(a, "ledger", file, new { account = joint, sure = true });
        var id = (await a.PostJsonAsync("/api/import/ledger/save", new { format = "CAMT.053", account = joint, visibility = "amount_only", rows = p.GetProperty("rows").EnumerateArray().Select(r => new
        {
            n = 1, action = "new", account = joint, @ref = r.GetProperty("ref").GetString(), on = "2026-12-02", minor = -1200, payee = "Clinic", note = "Therapy",
        }) })).Id();

        // Luka imports the same statement: it is known, and that is all he learns.
        var his = await ReadAsync(l, "ledger", file, new { account = joint, sure = true });
        Assert.Equal(["there"], States(his));
        Assert.Equal(JsonValueKind.Null, his.GetProperty("rows")[0].GetProperty("entryName").ValueKind);
        var entry = (await EntriesAsync(l, joint)).Single();
        var csv = await (await l.PostAsJsonAsync("/api/export/ledger", new { ids = new[] { entry["id"].GetGuid() }, accounts = new[] { joint }, format = "csv" })).Content.ReadAsStringAsync();
        Assert.Contains("-12.00", csv);
        Assert.DoesNotContain("Clinic", csv);
        Assert.DoesNotContain("Therapy", csv);
        Assert.Equal(0, (await l.GetJsonAsync("/api/imports")).GetArrayLength());
        Assert.Equal(HttpStatusCode.NotFound, (await l.PostAsync($"/api/imports/{id}/undo", null)).StatusCode);
        foreach (var table in new[] { "imports", "import_rows", "bank_refs", "import_memory" })
        {
            Assert.Equal(0, await Q.Scalar<long>(api.Db.ConnectionString("ctrack_app"), luka, $"select count(*) from app.{table}"));
            Assert.Equal("42501", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => Q.Exec(api.Db.ConnectionString("ctrack_admin"), null, $"select * from app.{table}"))).SqlState);
        }

        // Not into or out of what he can't see.
        object Row(Guid account) => new { format = "CSV", rows = new[] { new { n = 1, action = "new", account, on = "2026-12-02", minor = -5 } } };
        Assert.Equal(HttpStatusCode.Forbidden, (await l.PostAsJsonAsync("/api/import/ledger/save", Row(own))).StatusCode);
        var secret = (await a.PostJsonAsync("/api/entries", new { accountId = own, kind = "expense", occurredOn = "2026-12-01", amountMinor = 100, payee = "Clinic" })).Id();
        Assert.DoesNotContain("1.00", await (await l.PostAsJsonAsync("/api/export/ledger", new { ids = new[] { secret }, accounts = new[] { own }, format = "csv" })).Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(api.As(await api.UserAsync("eve")), "ledger", file)).StatusCode); // no account
        // The audit log knows that, never what.
        Assert.Equal(0, await Q.Scalar<long>(api.Db.ConnectionString("super"), null, "select count(*) from app.audit_log where meta::text ilike '%clinic%' or target ilike '%SECRETREF%'"));
        // All of it is in the person's own copy.
        Assert.Contains("SECRETREF", (await CalculationFixTests.CopyAsync(api, a))["restore/bank_refs.jsonl"]);
        Assert.False((await CalculationFixTests.CopyAsync(api, l)).GetValueOrDefault("restore/bank_refs.jsonl", "").Contains("SECRETREF"));
    }

    [Theory]
    [InlineData("xlsx")]
    [InlineData("csv")]
    public async Task Every_list_goes_out_and_comes_back(string format)
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (a, b) = (api.As(await api.UserAsync("ana")), api.As(await api.UserAsync("ben")));
        async Task<byte[]> ExportAsync(HttpClient c, string list, Guid? into = null, bool template = false) =>
            await (await c.PostAsJsonAsync($"/api/export/{list}", new { format, comma = true, into, template })).EnsureSuccessStatusCode().Content.ReadAsByteArrayAsync();
        async Task SaveListAsync(HttpClient c, string list, JsonElement p, Guid? into) =>
            await c.PostJsonAsync($"/api/import/{list}/save", new { format = p.GetProperty("format").GetString(), into, rows = p.GetProperty("rows").EnumerateArray().Where(r => r.GetProperty("status").GetString() == "new"), layout = p.GetProperty("layout").GetString(), table = p.GetProperty("choice") });

        await a.PostJsonAsync("/api/categories", new { name = "Food", kind = "expense", group = "Home" });
        var food = (await a.GetJsonAsync("/api/categories"))[0].Id();
        await a.PostJsonAsync("/api/payees", new { name = "=cmd|x", defaultCategoryId = food });
        var milk = (await a.PostJsonAsync("/api/products", new { name = "Milk; 1 l", unit = "l", category = "Dairy", trackMode = "stock", isFood = true, minQty = 1.5 })).Id();
        await a.PostJsonAsync("/api/stock", new { productId = milk, qty = 2.5, totalMinor = 250, purchasedOn = "2026-12-01", bestBefore = "2026-12-31" });
        await a.PostJsonAsync("/api/shopping", new { text = "Bread", qty = 2 });
        await a.PostJsonAsync("/api/planned", new { name = "Rent", nextDue = "2027-01-05", expectedMinor = 123456, intervalUnit = "month", intervalCount = 1, currency = "EUR" });
        await a.PostJsonAsync("/api/items", new { name = "Car", purchasedOn = "2025-01-01", purchaseMinor = 2_000_000, valuation = "linear", usefulLifeMonths = 96, residualMinor = 100_000 });
        var project = (await a.PostJsonAsync("/api/projects", new { name = "Trailer", currency = "EUR", budgetMinor = 150_000, reservePercent = 5, startsOn = "2027-01-01" })).Id();
        var section = (await a.GetJsonAsync($"/api/projects/{project}")).GetProperty("sections")[0].Id();
        await a.PostJsonAsync($"/api/projects/{project}/lines", new { sectionId = section, text = "Wheels", qty = 4, unitPriceMinor = 4000, state = "decided", link = "https://example.com/?a=1&b=2" });
        var forecast = (await a.PostJsonAsync("/api/forecasts", new { name = "2027", currency = "EUR", start = "2027-01", months = 4, parts = 2 })).Id();

        foreach (var list in new[] { "categories", "contacts", "products", "stock", "shopping", "planned", "assets", "projects", "forecasts" })
        {
            var file = await ExportAsync(a, list);
            Assert.All(States(await ReadAsync(a, list, file)), s => Assert.Equal("there", s)); // adding what is there again: nothing
            var p = await ReadAsync(b, list, file);
            Assert.All(States(p), s => Assert.Equal("new", s));
            Assert.Empty(p.GetProperty("questions").EnumerateArray());
            await SaveListAsync(b, list, p, null);
            // The same comes out again on the other side, cell by cell.
            Assert.Equal(Told(p), Told(await ReadAsync(b, list, await ExportAsync(b, list))));
            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(b, list, await ExportAsync(b, list, template: true))).StatusCode); // only headings
        }
        Assert.Equal("=cmd|x", (await b.GetJsonAsync("/api/payees"))[0].GetProperty("name").GetString());

        var theirs = (await b.GetJsonAsync("/api/projects"))[0].Id();
        var lines = await ReadAsync(b, "project-lines", await ExportAsync(a, "project-lines", project), new { into = theirs });
        await SaveListAsync(b, "project-lines", lines, theirs);
        var there = (await b.GetJsonAsync($"/api/projects/{theirs}")).GetProperty("lines")[0];
        Assert.Equal(("Wheels", 16_000, "decided"), (there.GetProperty("text").GetString(), there.GetProperty("totalMinor").GetInt64(), there.GetProperty("state").GetString()));
        Assert.Equal(HttpStatusCode.NotFound, (await b.PostAsJsonAsync("/api/export/project-lines", new { format, into = project })).StatusCode);

        // A forecast has a column for each period.
        var plan = await ReadAsync(a, "forecast-rows", U("Kind;Category or account;2027-01;2027-03\nExpense;Food;1.000,50;2.000,00\nIncome;Lottery;0;5,00\n"), new { into = forecast });
        await SaveListAsync(a, "forecast-rows", plan, forecast);
        Assert.Equal(["there", "there"], States(await ReadAsync(a, "forecast-rows", await ExportAsync(a, "forecast-rows", forecast), new { into = forecast })));
        Assert.Equal(100_050, (await a.GetJsonAsync($"/api/forecasts/{forecast}")).GetProperty("rows").EnumerateArray().First(r => r.GetProperty("kind").GetString() == "expense").GetProperty("amounts")[0].GetInt64());

        // Undo empties the lists again; what is used stays.
        foreach (var i in (await b.GetJsonAsync("/api/imports")).EnumerateArray()) await (await b.PostAsync($"/api/imports/{i.Id()}/undo", null)).JsonAsync();
        foreach (var url in new[] { "categories", "payees", "products", "shopping", "planned", "items", "projects", "forecasts" }) Assert.Equal(0, (await b.GetJsonAsync($"/api/{url}")).GetArrayLength());

        static string[] Told(JsonElement p) => [.. p.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("values").GetRawText())];
    }

    [Theory]
    [InlineData("xlsx")]
    [InlineData("csv")]
    [InlineData("ofx")]
    public async Task The_ledger_goes_out_and_comes_back_with_the_same_sums(string format)
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (a, b) = (api.As(await api.UserAsync("ana")), api.As(await api.UserAsync("ben")));
        var (main, cash) = (await AccountAsync(a, "Main"), await AccountAsync(a, "Cash"));
        var category = (await a.PostJsonAsync("/api/categories", new { name = "Food" })).Id();
        foreach (var (kind, amount, to, refund) in new[] { ("expense", 123_456, (Guid?)null, false), ("income", 50, null, true), ("transfer", 700, cash, false), ("expense", 180, null, false), ("expense", 180, null, false) })
            await a.PostJsonAsync("/api/entries", new { accountId = main, toAccountId = to, kind, occurredOn = "2026-12-01", amountMinor = amount, payee = "-Lipa", note = "a;\"b\"", tags = new[] { "x", "y" }, categoryId = kind == "expense" ? category : (Guid?)null, refund });
        var ids = (await EntriesAsync(a, main)).Select(e => e["id"].GetGuid()).ToArray();
        var response = await a.PostAsJsonAsync("/api/export/ledger", new { ids, accounts = new[] { main, cash }, format, comma = true });
        Assert.Matches(@"^ctrack-ledger-\d{4}-\d\d-\d\d\." + format + "$", response.Content.Headers.ContentDisposition!.FileName!.Trim('"'));
        var file = await response.Content.ReadAsByteArrayAsync();

        // Back into the same ledger: everything is there.
        Assert.All(States(await ReadAsync(a, "ledger", file, new { account = main, sure = true })), s => Assert.Equal("same", s));
        // Into somebody's empty one.
        var (main2, cash2) = (await AccountAsync(b, "Main"), await AccountAsync(b, "Cash"));
        await b.PostJsonAsync("/api/categories", new { name = "Food" });
        var p = await ReadAsync(b, "ledger", file, new { account = main2, sure = true, statement = format == "ofx" ? (await ReadAsync(b, "ledger", file)).GetProperty("statements").EnumerateArray().Single(s => s.GetProperty("rows").GetInt32() == 5).GetProperty("account").GetString() : null });
        Assert.All(States(p), s => Assert.Equal("new", s));
        await SaveAsync(b, p);
        Assert.Equal(await BalanceAsync(a, main), await BalanceAsync(b, main2));
        Assert.All(States(await ReadAsync(b, "ledger", file, new { account = main2, sure = true, statement = p.GetProperty("statement").GetString() })), s => Assert.Equal("there", s));
        if (format == "ofx") return; // it has no transfers, categories or tags
        Assert.Equal(700, await BalanceAsync(b, cash2));
        static string Said(Dictionary<string, JsonElement> e) => $"{e["kind"]} {e["amountMinor"]} {e["refund"]} {e["details"].GetProperty("payee")} {e["details"].GetProperty("note")} {e["details"].GetProperty("tags")} {e["details"].GetProperty("categoryId").ValueKind}";
        Assert.Equal((await EntriesAsync(a, main)).Select(Said).Order(), (await EntriesAsync(b, main2)).Select(Said).Order());
        if (format == "csv") Assert.Contains("'-Lipa", Encoding.UTF8.GetString(file));
    }

    [Fact]
    public async Task A_table_of_a_bank_is_matched_asked_about_and_remembered()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var c = api.As(await api.UserAsync("ana"));
        var main = await AccountAsync(c, "Main");
        var file = U("Kdaj,Kdo,V breme,V dobro\n03/04/2026,Lipa,1.234,\n05/06/2026,Ana,,2.500\n05/06/2026,Broken,x,\n");
        var p = await ReadAsync(c, "ledger", file);
        Assert.Equal(["problem", "problem", "problem"], States(p)); // it can't know what "Kdaj" is
        var columns = new Dictionary<string, int> { ["on"] = 0, ["payee"] = 1, ["out"] = 2, ["in"] = 3 };
        p = await ReadAsync(c, "ledger", file, new { table = new { columns } });
        Assert.Equal(["dates", "decimal"], p.GetProperty("questions").EnumerateArray().Select(q => q.GetProperty("kind").GetString()));
        p = await ReadAsync(c, "ledger", file, new { table = new { columns, dates = "mdy", @decimal = "," } });
        Assert.Equal(["new", "new", "problem"], States(p));
        Assert.Equal(("2026-03-04", -123_400, 250_000), (p.GetProperty("rows")[0].GetProperty("on").GetString(), p.GetProperty("rows")[0].GetProperty("minor").GetInt64(), p.GetProperty("rows")[1].GetProperty("minor").GetInt64()));
        await c.PostJsonAsync("/api/import/ledger/save", new { format = "CSV", account = main, layout = p.GetProperty("layout").GetString(), table = p.GetProperty("choice"), rows = new[] { new { n = 2, action = "new", account = main, on = "2026-03-04", minor = -123_400, @ref = p.GetProperty("rows")[0].GetProperty("ref").GetString() } } });
        // The next file of this kind is understood at once.
        Assert.Equal(["there", "new", "problem"], States(await ReadAsync(c, "ledger", file)));
    }

    [Fact]
    public async Task Bad_files_and_bad_rows_are_refused_with_a_reason()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var c = api.As(await api.UserAsync("ana"));
        var main = await AccountAsync(c, "Main");
        async Task RefusedAsync(string text, Task<HttpResponseMessage> request)
        {
            var r = await request;
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            Assert.Contains(text, (await r.Content.ReadAsStringAsync()).Replace("\\u0027", "'"));
        }
        await RefusedAsync("empty", SendAsync(c, "contacts", []));
        await RefusedAsync("PDF", SendAsync(c, "ledger", U("%PDF-1.7 x")));
        await RefusedAsync("from the Ledger page", SendAsync(c, "contacts", U(Camt("08", First))));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await SendAsync(c, "contacts", new byte[(10 << 20) + 1])).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(c, "secrets", U("Name\nx\n"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(c, "project-lines", U("What\nx\n"), new { into = Guid.NewGuid() })).StatusCode);
        // One row that can't be saved: none is, and it says which.
        object Row(int n, long minor) => new { n, action = "new", account = main, on = "2026-12-01", minor };
        await RefusedAsync("Row 7", c.PostAsJsonAsync("/api/import/ledger/save", new { format = "CSV", rows = new[] { Row(6, -5), Row(7, -1_000_000_000_000_000) } }));
        Assert.Equal(0, await BalanceAsync(c, main));
        await RefusedAsync("Row 3: Name is missing", c.PostAsJsonAsync("/api/import/contacts/save", new { format = "CSV", rows = new[] { new { n = 3, values = new { category = "x" } } } }));
        await RefusedAsync("Row 3: Kind cannot be read", c.PostAsJsonAsync("/api/import/categories/save", new { format = "CSV", rows = new[] { new { n = 3, values = new { name = "x", kind = "loan" } } } }));
        await RefusedAsync("Unknown visibility", c.PostAsJsonAsync("/api/import/ledger/save", new { format = "CSV", visibility = "all", rows = new[] { Row(1, -5) } }));
    }
}
