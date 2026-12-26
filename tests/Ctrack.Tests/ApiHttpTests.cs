using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Ctrack.Api;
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
        var place = (await a.PostJsonAsync("/api/locations", new { name = "Fridge" })).Id();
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
    public async Task Paying_a_planned_cost_writes_the_entry_once_and_moves_on()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var a = api.As(await api.UserAsync("ana"));
        var card = (await a.PostJsonAsync("/api/accounts", new { name = "Card", openingMinor = 100000 })).Id();
        var loan = (await a.PostJsonAsync("/api/accounts", new { name = "Home loan", type = "loan", openingMinor = -5000000 })).Id();
        async Task<JsonElement> Only() => (await a.GetJsonAsync("/api/planned")).EnumerateArray().Single();

        // A monthly instalment is a transfer to the loan and moves to the next month.
        var instalment = (await a.PostJsonAsync("/api/planned", new { name = "Instalment", nextDue = "2027-01-31", expectedMinor = 51200, intervalUnit = "month", toAccountId = loan, accountId = card })).Id();
        var pay = new { dueOn = "2027-01-31", accountId = card, paidOn = "2026-12-01", amountMinor = 51200 };
        Assert.Equal(HttpStatusCode.OK, (await a.PostAsJsonAsync($"/api/planned/{instalment}/pay", pay)).StatusCode);
        Assert.Equal("2027-02-28", (await Only()).GetProperty("nextDue").GetString());
        // The same click again, or a partner's: refused, nothing booked twice.
        Assert.Equal(HttpStatusCode.Conflict, (await a.PostAsJsonAsync($"/api/planned/{instalment}/pay", pay)).StatusCode);
        var balances = (await a.GetJsonAsync("/api/accounts")).EnumerateArray().ToDictionary(x => x.Id(), x => x.GetProperty("balanceMinor").GetInt64());
        Assert.Equal(100000 - 51200, balances[card]);
        Assert.Equal(-5000000 + 51200, balances[loan]);
        Assert.Equal(HttpStatusCode.NoContent, (await a.DeleteAsync($"/api/planned/{instalment}")).StatusCode);

        // A one-off bill leaves the list; the same bill again is recognised, also after it was paid.
        var bill = new { name = "Elektro", nextDue = "2027-01-15", expectedMinor = 8642, iban = "SI56 9999 9123 4567 893", reference = "SI12 1234567890", note = "November" };
        var id = (await a.PostJsonAsync("/api/planned", bill)).Id();
        Assert.Equal(HttpStatusCode.Conflict, (await a.PostAsJsonAsync("/api/planned", bill)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await a.PostAsJsonAsync($"/api/planned/{id}/pay", new { dueOn = "2027-01-15", accountId = card, paidOn = "2027-01-10", amountMinor = 8642 })).StatusCode);
        Assert.Empty((await a.GetJsonAsync("/api/planned")).EnumerateArray());
        var again = await a.PostAsJsonAsync("/api/planned", bill);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Contains("already been paid", await again.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await a.PostAsJsonAsync($"/api/planned/{Guid.NewGuid()}/pay", pay)).StatusCode);
        var entry = (await a.GetJsonAsync($"/api/accounts/{card}/entries?month=2027-01")).EnumerateArray().Single(e => e.GetProperty("kind").GetString() == "expense");
        Assert.Equal("Elektro", entry.GetProperty("details").GetProperty("payee").GetString());
        Assert.Equal("November", entry.GetProperty("details").GetProperty("note").GetString());
    }

    [Fact]
    public async Task Planned_costs_are_seen_and_paid_only_by_those_they_are_shared_with()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka, eve) = (await api.UserAsync("ana"), await api.UserAsync("luka"), await api.UserAsync("eve"));
        var (a, l) = (api.As(ana), api.As(luka));
        var home = (await a.PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        await a.PostJsonAsync($"/api/communities/{home}/invites", new { email = "luka@example.com", role = "viewer" });
        var invite = (await l.GetJsonAsync("/api/invitations")).EnumerateArray().Single();
        await l.PostJsonAsync($"/api/invitations/{invite.Id()}/accept", new { });
        var shared = (await a.PostJsonAsync("/api/planned", new { name = "Rent", nextDue = "2027-01-05", expectedMinor = 70000, intervalUnit = "month", communityId = home })).Id();
        await a.PostJsonAsync("/api/planned", new { name = "Surprise party", nextDue = "2027-01-05", expectedMinor = 9000 });

        var seen = (await l.GetJsonAsync("/api/planned")).EnumerateArray().Single();
        Assert.Equal("Rent", seen.GetProperty("name").GetString());
        Assert.False(seen.GetProperty("canEdit").GetBoolean());
        Assert.Empty((await api.As(eve).GetJsonAsync("/api/planned")).EnumerateArray());

        // A viewer may look, not pay: no entry is left behind in their own account either.
        var own = (await l.PostJsonAsync("/api/accounts", new { name = "Luka's" })).Id();
        var pay = new { dueOn = "2027-01-05", accountId = own, paidOn = "2027-01-05", amountMinor = 70000 };
        Assert.Equal(HttpStatusCode.NotFound, (await l.PostAsJsonAsync($"/api/planned/{shared}/pay", pay)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await api.As(eve).PostAsJsonAsync($"/api/planned/{shared}/pay", pay)).StatusCode);
        Assert.Empty((await l.GetJsonAsync($"/api/accounts/{own}/entries?month=2027-01")).EnumerateArray());
        // Nor can it be paid from an account that isn't one's own.
        Assert.False((await a.PostAsJsonAsync($"/api/planned/{shared}/pay", pay)).IsSuccessStatusCode);
    }

    [Fact]
    public async Task Records_can_be_shared_only_with_ones_own_accounts_and_communities()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka) = (await api.UserAsync("ana"), await api.UserAsync("luka"));
        var home = (await api.As(ana).PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        var account = (await api.As(ana).PostJsonAsync("/api/accounts", new { name = "Ana's" })).Id();
        var app = api.Db.ConnectionString("ctrack_app");
        // Table, and its columns besides the owner.
        foreach (var (table, columns, values) in new[]
                 {
                     ("categories", "name", "'x'"), ("payees", "name", "'x'"), ("locations", "name", "'x'"), ("location_types", "name", "'x'"), ("items", "name", "'x'"), ("products", "name", "'x'"),
                     ("recurring_costs", "name, next_due", "'x', '2027-01-01'"), ("shopping_items", "text", "'x'"),
                 })
        {
            foreach (var (share, id) in new[] { ("community_id", home), ("shared_account_id", account) })
            {
                var ex = await Assert.ThrowsAsync<PostgresException>(() =>
                    Q.Exec(app, luka, $"insert into app.{table} (owner_id, {columns}, {share}) values ('{luka}', {values}, '{id}')"));
                Assert.Equal("42501", ex.SqlState);
                ex = await Assert.ThrowsAsync<PostgresException>(async () =>
                {
                    await Q.Exec(app, luka, $"insert into app.{table} (owner_id, {columns}) values ('{luka}', {values})");
                    await Q.Exec(app, luka, $"update app.{table} set {share} = '{id}' where owner_id = '{luka}'");
                });
                Assert.Equal("42501", ex.SqlState);
                await Q.Exec(app, ana, $"insert into app.{table} (owner_id, {columns}, {share}) values ('{ana}', {values}, '{id}')");
            }
        }
    }

    [Fact]
    public async Task Defaults_are_personal_and_accept_only_ones_own_accounts_and_communities()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka) = (await api.UserAsync("ana"), await api.UserAsync("luka"));
        var (a, l) = (api.As(ana), api.As(luka));
        var account = (await a.PostJsonAsync("/api/accounts", new { name = "Card" })).Id();
        var home = (await a.PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        Assert.Equal("EUR", (await a.GetJsonAsync("/api/preferences")).GetProperty("defaultCurrency").GetString());

        var mine = new { defaultCurrency = "usd", defaultVisibility = "amount_only", defaultAccountId = account, defaultCommunityId = home, ledgerShowsAll = true, locale = "sl-SI" };
        Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync("/api/preferences/defaults", mine)).StatusCode);
        // Choosing a reader doesn't touch them.
        Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync("/api/preferences", new { receiptReader = "server" })).StatusCode);
        var saved = await a.GetJsonAsync("/api/preferences");
        Assert.Equal("USD", saved.GetProperty("defaultCurrency").GetString());
        Assert.Equal("amount_only", saved.GetProperty("defaultVisibility").GetString());
        Assert.Equal(account, saved.GetProperty("defaultAccountId").GetGuid());
        Assert.True(saved.GetProperty("ledgerShowsAll").GetBoolean());

        // Nobody else gets them, and nobody can point at someone else's account or community.
        Assert.Equal(JsonValueKind.Null, (await l.GetJsonAsync("/api/preferences")).GetProperty("locale").ValueKind);
        Assert.Equal(HttpStatusCode.BadRequest, (await l.PutAsJsonAsync("/api/preferences/defaults", new { defaultCurrency = "EUR", defaultAccountId = account })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await l.PutAsJsonAsync("/api/preferences/defaults", new { defaultCurrency = "EUR", defaultCommunityId = home })).StatusCode);
        foreach (var bad in new object[] { new { defaultCurrency = "EURO" }, new { defaultCurrency = "QQQ" }, new { defaultCurrency = "BTC" }, new { defaultCurrency = "EUR", locale = "../x" }, new { defaultCurrency = "EUR", defaultVisibility = "custom" } })
            Assert.Equal(HttpStatusCode.BadRequest, (await a.PutAsJsonAsync("/api/preferences/defaults", bad)).StatusCode);
    }

    /// <summary>The admin sets what everyone starts with; a user's own choice wins; only the admin role can change the system's.</summary>
    [Fact]
    public async Task System_defaults_apply_until_a_user_chooses_otherwise()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var ana = await api.UserAsync("ana");
        var a = api.As(ana);
        await Q.Exec(api.Db.ConnectionString("ctrack_admin"), null,
            "update app.system_settings set default_currency = 'CHF', default_visibility = 'amount_only', ledger_shows_all = true, locale = 'de-DE'");
        var p = await a.GetJsonAsync("/api/preferences");
        Assert.Equal("CHF", p.GetProperty("defaultCurrency").GetString());
        Assert.Equal("amount_only", p.GetProperty("defaultVisibility").GetString());
        Assert.True(p.GetProperty("ledgerShowsAll").GetBoolean());
        Assert.Equal("de-DE", p.GetProperty("locale").GetString());
        Assert.Equal(JsonValueKind.Null, p.GetProperty("own").GetProperty("defaultCurrency").ValueKind);

        Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync("/api/preferences/defaults",
            new { defaultCurrency = "EUR", defaultVisibility = "by_account", ledgerShowsAll = false, locale = "browser" })).StatusCode);
        p = await a.GetJsonAsync("/api/preferences");
        Assert.Equal("EUR", p.GetProperty("defaultCurrency").GetString());
        Assert.Equal(JsonValueKind.Null, p.GetProperty("defaultVisibility").ValueKind); // as each account is set
        Assert.False(p.GetProperty("ledgerShowsAll").GetBoolean());
        Assert.Equal(JsonValueKind.Null, p.GetProperty("locale").ValueKind);
        Assert.Equal("CHF", p.GetProperty("system").GetProperty("defaultCurrency").GetString());

        foreach (var sql in new[] { "update app.system_settings set default_currency = 'USD'", "update app.currencies set active = false", "delete from app.system_settings" })
            await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(api.Db.ConnectionString("ctrack_app"), ana, sql));
    }

    /// <summary>The language works like the other defaults, and the admin can also allow only one. It is known before anybody signs in.</summary>
    [Fact]
    public async Task The_language_is_the_servers_unless_a_user_chooses_and_may_choose()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var a = api.As(await api.UserAsync("ana"));
        async Task<string?> SpokenAsync() => (await a.GetJsonAsync("/api/preferences")).GetProperty("language").GetString();
        Task AdminAsync(string set) => Q.Exec(api.Db.ConnectionString("ctrack_admin"), null, $"update app.system_settings set {set}");

        Assert.Equal("en", await SpokenAsync());
        await AdminAsync("language = 'sl'");
        Assert.Equal("sl", await SpokenAsync());
        var look = await api.As(null).GetJsonAsync("/auth/look");
        Assert.Equal(("sl", false), (look.GetProperty("language").GetString(), look.GetProperty("forced").GetBoolean()));

        Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync("/api/preferences/defaults", new { language = "en" })).StatusCode);
        Assert.Equal("en", await SpokenAsync());
        await AdminAsync("language_forced = true");
        Assert.Equal("sl", await SpokenAsync());
        await AdminAsync("language_forced = false");
        Assert.Equal("en", await SpokenAsync()); // the own choice was only out of use

        foreach (var bad in new[] { "SL", "../x", "slo", "" })
            Assert.Equal(HttpStatusCode.BadRequest, (await a.PutAsJsonAsync("/api/preferences/defaults", new { language = bad })).StatusCode);
    }

    [Fact]
    public async Task Totals_are_in_the_default_currency_and_other_currencies_are_listed_apart()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var a = api.As(await api.UserAsync("ana"));
        var card = (await a.PostJsonAsync("/api/accounts", new { name = "Card", openingMinor = 10000 })).Id();
        await a.PostJsonAsync("/api/accounts", new { name = "Loan", type = "loan", openingMinor = -50000 });
        await a.PostJsonAsync("/api/accounts", new { name = "Dollars", currency = "USD", openingMinor = 700 });
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PostAsJsonAsync("/api/accounts", new { name = "X", currency = "QQQ" })).StatusCode);
        Assert.Contains((await a.GetJsonAsync("/api/currencies")).EnumerateArray(), c => c.GetProperty("code").GetString() == "CHF");

        var worth = await a.GetJsonAsync("/api/networth");
        Assert.Equal("EUR", worth.GetProperty("currency").GetString());
        Assert.Equal(-40000, worth.GetProperty("netWorthMinor").GetInt64());
        Assert.Equal(10000, worth.GetProperty("liquidMinor").GetInt64()); // the loan isn't money at hand
        var other = Assert.Single(worth.GetProperty("others").EnumerateArray());
        Assert.Equal(700, other.GetProperty("netWorthMinor").GetInt64());

        // Names to choose from: from the contact list and from entries, each once.
        await a.PostJsonAsync("/api/payees", new { name = "Lipa" });
        foreach (var payee in new[] { "lipa ", "Kiosk", "Kiosk" })
            await a.PostJsonAsync("/api/entries", new { accountId = card, kind = "expense", occurredOn = "2026-12-01", amountMinor = 100, payee });
        Assert.Equal(["Kiosk", "Lipa"], (await a.GetJsonAsync("/api/contacts/names")).EnumerateArray().Select(n => n.GetProperty("name").GetString()!).ToArray());
        Assert.Empty((await api.As(await api.UserAsync("eve")).GetJsonAsync("/api/contacts/names")).EnumerateArray());
    }

    /// <summary>The export holds what is the user's own, never what others only share, and is safe to open in a spreadsheet.</summary>
    [Fact]
    public async Task Export_holds_the_users_own_data_and_nobody_elses()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka) = (await api.UserAsync("ana"), await api.UserAsync("luka"));
        var (a, l) = (api.As(ana), api.As(luka));
        var joint = (await a.PostJsonAsync("/api/accounts", new { name = "Joint", openingMinor = 123456 })).Id();
        await a.PostJsonAsync($"/api/accounts/{joint}/members", new { email = "luka@example.com", role = "contributor" });
        await a.PostJsonAsync("/api/entries", new { accountId = joint, kind = "expense", occurredOn = "2026-12-01", amountMinor = 1250, payee = "Čevljar", note = "=HYPERLINK(1)" });
        await l.PostJsonAsync("/api/accounts", new { name = "Luka secret" });
        await l.PostJsonAsync("/api/entries", new { accountId = joint, kind = "expense", occurredOn = "2026-12-02", amountMinor = 700, visibility = "amount_only", payee = "Luka's gift" });

        async Task<Dictionary<string, string>> Export(HttpClient who, bool comma)
        {
            var r = await who.GetAsync($"/api/export?decimalComma={comma}");
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.Equal("application/zip", r.Content.Headers.ContentType!.MediaType);
            using var zip = new System.IO.Compression.ZipArchive(await r.Content.ReadAsStreamAsync());
            return zip.Entries.ToDictionary(e => e.FullName, e => { using var s = new StreamReader(e.Open()); return s.ReadToEnd(); });
        }

        var mine = await Export(a, comma: true);
        Assert.Contains(";1234,56;", mine["accounts.csv"]);
        Assert.Contains("Čevljar", mine["entries.csv"]);
        Assert.Contains("'=HYPERLINK(1)", mine["entries.csv"]);
        Assert.Contains(";7,00;", mine["entries.csv"]); // Luka's entry on Ana's account: the amount, not the details
        using var json = JsonDocument.Parse(mine["data.json"]);
        Assert.Equal(2, json.RootElement.GetProperty("entries").GetArrayLength());
        Assert.DoesNotContain("Luka's gift", string.Concat(mine.Values));
        Assert.DoesNotContain("Luka secret", string.Concat(mine.Values));

        var his = await Export(l, comma: false);
        Assert.Contains(",7.00,", his["entries.csv"]);
        Assert.Contains("Luka's gift", his["entries.csv"]);
        Assert.DoesNotContain("Čevljar", string.Concat(his.Values)); // shared with him, but Ana's
        Assert.DoesNotContain("1234.56", string.Concat(his.Values));

        Assert.Equal(HttpStatusCode.Unauthorized, (await api.CreateClient().GetAsync("/api/export")).StatusCode);
    }

    /// <summary>A backup is the owner's own data with its ids, fetched with a token that can do nothing else.</summary>
    [Fact]
    public async Task Backup_program_gets_its_owners_data_and_settings_only()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka) = (await api.UserAsync("ana"), await api.UserAsync("luka"));
        var (a, l) = (api.As(ana), api.As(luka));
        var account = (await a.PostJsonAsync("/api/accounts", new { name = "Everyday" })).Id();
        await a.PostJsonAsync("/api/entries", new { accountId = account, kind = "expense", occurredOn = "2026-12-01", amountMinor = 1250, payee = "Lipa" });
        await a.PostJsonAsync($"/api/accounts/{account}/members", new { email = "luka@example.com", role = "contributor" });
        await l.PostJsonAsync("/api/entries", new { accountId = account, kind = "expense", occurredOn = "2026-12-02", amountMinor = 700, visibility = "amount_only", payee = "Luka's gift" });
        await l.PostJsonAsync("/api/accounts", new { name = "Luka secret" });

        var code = (await a.PostJsonAsync("/api/backups/pairing", new { name = "Ana's PC" })).GetProperty("code").GetString()!;
        var program = api.CreateClient();
        var paired = await program.PostJsonAsync("/agent/backup/pair", new { code });
        var id = paired.GetProperty("agentId").GetGuid();
        Assert.Equal(HttpStatusCode.Unauthorized, (await program.PostAsJsonAsync("/agent/backup/pair", new { code })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await program.GetAsync("/agent/backup/download")).StatusCode);
        program.DefaultRequestHeaders.Add("Authorization", "Bearer " + paired.GetProperty("token").GetString());

        // Settings: the owner's only, checked, and handed to the program.
        object Settings(string? folder, int keep = 5, string every = "week") =>
            new { name = "Ana's PC", folder, every, weekday = 6, monthDay = 1, at = "21:30", keepLast = keep, keepMonths = 6, paused = false };
        Assert.Equal(HttpStatusCode.NotFound, (await l.PutAsJsonAsync($"/api/backups/{id}", Settings("/tmp"))).StatusCode);
        foreach (var bad in new[] { "backups", "..\\x", "/home/../etc", "C:backups", "//x" })
            Assert.Equal(HttpStatusCode.BadRequest, (await a.PutAsJsonAsync($"/api/backups/{id}", Settings(bad))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PutAsJsonAsync($"/api/backups/{id}", Settings("/b", keep: 1))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PutAsJsonAsync($"/api/backups/{id}", Settings("/b", every: "year"))).StatusCode);
        foreach (var good in new[] { @"\\nas\backup", "/home/ana/backups", @"D:\Backups" })
            Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync($"/api/backups/{id}", Settings(good))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync($"/api/backups/{id}/now", new { })).StatusCode);
        var settings = await program.PostJsonAsync("/agent/backup/heartbeat", new { state = "idle" });
        Assert.Equal(@"D:\Backups", settings.GetProperty("folder").GetString());
        Assert.Equal("21:30", settings.GetProperty("at").GetString());
        Assert.Equal(5, settings.GetProperty("keepLast").GetInt32());
        Assert.NotEqual(JsonValueKind.Null, settings.GetProperty("requestedAt").ValueKind);

        // The copy: readable lists and the rows with their ids, matching the checksum, nothing hidden or foreign.
        var response = await program.GetAsync("/agent/backup/download");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)), response.Headers.GetValues("X-Content-SHA256").Single());
        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(bytes));
        var files = zip.Entries.ToDictionary(e => e.FullName, e => { using var s = new StreamReader(e.Open()); return s.ReadToEnd(); });
        Assert.Contains("Lipa", files["entries.csv"]);
        Assert.Contains(account.ToString(), files["restore/accounts.jsonl"]);
        Assert.Equal(2, files["restore/entries.jsonl"].Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Contains("Lipa", files["restore/entry_details.jsonl"]);
        Assert.DoesNotContain("Luka", string.Concat(files.Values));

        // The token opens nothing else.
        Assert.Equal(HttpStatusCode.Unauthorized, (await program.GetAsync("/api/accounts")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await program.GetAsync("/agent/jobs/next")).StatusCode);

        // Reports: only known errors, shown to the owner alone.
        Assert.Equal(HttpStatusCode.NoContent, (await program.PostAsJsonAsync("/agent/backup/runs", new { bytes = bytes.Length, copies = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await program.PostAsJsonAsync("/agent/backup/runs", new { error = "space" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await program.PostAsJsonAsync("/agent/backup/runs", new { error = "Lipa 12.50" })).StatusCode);
        var shown = (await a.GetJsonAsync("/api/backups")).EnumerateArray().Single();
        Assert.True(shown.GetProperty("online").GetBoolean());
        Assert.False(shown.GetProperty("late").GetBoolean());
        Assert.Equal(bytes.Length, shown.GetProperty("lastGoodBytes").GetInt64());
        Assert.Equal("space", shown.GetProperty("runs")[0].GetProperty("error").GetString());
        Assert.Empty((await l.GetJsonAsync("/api/backups")).EnumerateArray());

        // Revoked: at once.
        Assert.Equal(HttpStatusCode.NotFound, (await l.PostAsJsonAsync($"/api/backups/{id}/revoke", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync($"/api/backups/{id}/revoke", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await program.GetAsync("/agent/backup/download")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await program.PostAsJsonAsync("/agent/backup/heartbeat", new { })).StatusCode);
    }

    /// <summary>What a community owns has no other owner: it must be in its members' copies, without what one of them keeps private.</summary>
    [Fact]
    public async Task Backup_and_export_hold_what_ones_communities_own()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka, eve) = (await api.UserAsync("ana"), await api.UserAsync("luka"), await api.UserAsync("eve"));
        var (a, l, e) = (api.As(ana), api.As(luka), api.As(eve));
        var home = (await a.PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        var account = (await a.PostJsonAsync("/api/accounts", new { name = "Household", openingMinor = 777700 })).Id();
        await a.PostJsonAsync("/api/categories", new { name = "Eve's own", kind = "expense" });
        await e.PostJsonAsync("/api/accounts", new { name = "Eve secret" });
        var super = api.Db.ConnectionString("super");
        await Q.Exec(super, null, $"insert into app.community_members (community_id, user_id, role) values ('{home}', '{luka}', 'member')");
        await Q.Exec(super, null, $"update app.accounts set owner_id = null, community_id = '{home}' where id = '{account}'");
        await a.PostJsonAsync("/api/entries", new { accountId = account, kind = "expense", occurredOn = "2026-12-01", amountMinor = 1250, payee = "Lipa" });
        await l.PostJsonAsync("/api/entries", new { accountId = account, kind = "expense", occurredOn = "2026-12-02", amountMinor = 700, visibility = "amount_only", payee = "Luka's gift" });
        await Q.Exec(super, null, $"update app.entries set source = 'bank', source_ref = 'BANKREF-' || amount_minor where account_id = '{account}'");

        async Task<Dictionary<string, string>> CopyAsync(HttpClient who)
        {
            var paired = await api.CreateClient().PostJsonAsync("/agent/backup/pair", new { code = (await who.PostJsonAsync("/api/backups/pairing", new { name = "PC" })).GetProperty("code").GetString() });
            var program = api.CreateClient();
            program.DefaultRequestHeaders.Add("Authorization", "Bearer " + paired.GetProperty("token").GetString());
            using var zip = new System.IO.Compression.ZipArchive(await (await program.GetAsync("/agent/backup/download")).Content.ReadAsStreamAsync());
            return zip.Entries.ToDictionary(x => x.FullName, x => { using var s = new StreamReader(x.Open()); return s.ReadToEnd(); });
        }
        var his = await CopyAsync(l);
        Assert.Contains("Household", his["restore/accounts.jsonl"]);
        Assert.Contains("7777.00", his["accounts.csv"]);
        Assert.Equal(2, his["restore/entries.jsonl"].Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Contains("Lipa", his["restore/entry_details.jsonl"]);
        Assert.Contains("BANKREF-700", his["restore/entries.jsonl"]);
        Assert.DoesNotContain("BANKREF-1250", string.Concat(his.Values)); // Ana's entry: not the bank's reference
        Assert.DoesNotContain("Eve", string.Concat(his.Values));
        Assert.DoesNotContain("Household", string.Concat((await CopyAsync(e)).Values)); // not in the community
    }

    /// <summary>The server's own backup: an encrypted file from the backup service, for the program paired in the admin console only.</summary>
    [Fact]
    public async Task Server_backup_goes_to_its_own_program_only_and_the_console_sees_no_users_backups()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var folder = Directory.CreateTempSubdirectory("ctrack-test-").FullName;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync(), new Dictionary<string, string?> { ["Backups:SystemPath"] = folder });
        var ana = await api.UserAsync("ana");
        var (super, admin) = (api.Db.ConnectionString("super"), api.Db.ConnectionString("ctrack_admin"));

        async Task<HttpClient> PairAsync(string code)
        {
            var program = api.CreateClient();
            var paired = await program.PostJsonAsync("/agent/backup/pair", new { code });
            program.DefaultRequestHeaders.Add("Authorization", "Bearer " + paired.GetProperty("token").GetString());
            return program;
        }
        var users = await PairAsync((await api.As(ana).PostJsonAsync("/api/backups/pairing", new { name = "Ana's PC" })).GetProperty("code").GetString()!);
        await Q.Exec(admin, null, "insert into app.backup_agent_pairings (code_hash, user_id, system, name) values (sha256('ABCD2345'), null, true, 'NAS')");
        var servers = await PairAsync("ABCD-2345");

        // The console: the server's program only. It can't make a pairing for a user, read tokens, or ask for the file itself.
        Assert.Equal("NAS", await Q.Scalar<string>(admin, null, "select string_agg(name, ',') from app.backup_agents"));
        foreach (var sql in new[]
        {
            $"insert into app.backup_agent_pairings (code_hash, user_id, system) values (sha256('x'), '{ana}', false)",
            "select token_hash from app.backup_agents", "select status from app.backup_agents", "select code_hash from app.backup_agent_pairings",
            "select app.system_backup_prepare(gen_random_uuid())", "insert into app.system_backups default values",
        })
            Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(admin, null, sql))).SqlState);
        Assert.Single((await api.As(ana).GetJsonAsync("/api/backups")).EnumerateArray()); // and users don't see the server's

        // Waiting, then ready once the backup service has put the file there.
        Assert.Equal("ready", (await users.PostJsonAsync("/agent/backup/prepare", new { })).GetProperty("state").GetString());
        Assert.True((await servers.PostJsonAsync("/agent/backup/heartbeat", new { })).GetProperty("system").GetBoolean());
        Assert.Equal("waiting", (await servers.PostJsonAsync("/agent/backup/prepare", new { })).GetProperty("state").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await servers.GetAsync("/agent/backup/download")).StatusCode);
        var id = await Q.Scalar<Guid>(super, null, "select id from app.system_backups");
        await File.WriteAllTextAsync(Path.Combine(folder, $"{id}.tar"), "encrypted");
        await Q.Exec(super, null, "update app.system_backups set created_at = now(), finished_at = now(), bytes = 9, sha256 = 'abc'");
        Assert.Equal("ready", (await servers.PostJsonAsync("/agent/backup/prepare", new { })).GetProperty("state").GetString());
        var file = await servers.GetAsync("/agent/backup/download");
        Assert.Equal("encrypted", await file.Content.ReadAsStringAsync());
        Assert.Equal("abc", file.Headers.GetValues("X-Content-SHA256").Single());
        // Documents that are missing on the server: the program is told, and keeps its older copies.
        Assert.False(file.Headers.Contains("X-Missing-Files"));
        await Q.Exec(super, null, "update app.system_backups set missing_files = 2");
        Assert.Equal("2", (await servers.GetAsync("/agent/backup/download")).Headers.GetValues("X-Missing-Files").Single());

        // A user's program still gets that user's own data, never the server's file.
        Assert.Equal("application/zip", (await users.GetAsync("/agent/backup/download")).Content.Headers.ContentType!.MediaType);
        // A failed copy is told, and not asked for again at once.
        await Q.Exec(super, null, "update app.system_backups set created_at = null, bytes = null, sha256 = null, error = 'space'");
        Assert.Equal("space", (await servers.PostJsonAsync("/agent/backup/prepare", new { })).GetProperty("error").GetString());
        Assert.Equal(1, await Q.Scalar<long>(super, null, "select count(*) from app.system_backups"));
        Directory.Delete(folder, recursive: true);
    }

    /// <summary>A new table must be put into the backup, or on this list with a reason.</summary>
    [Fact]
    public async Task Every_table_with_users_data_is_in_the_backup()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var db = await TestDatabase.CreateAsync();
        string[] left =
        [
            "users", "user_identities", "local_accounts", "recovery_codes", "sessions", "sign_in_links", "sign_in_tries", "sign_in_methods", "sign_in_settings", "sign_in_clients", "integration_connections", "import_staging", // sign-in and bank access: never leave the server
            "audit_log", "jobs", "barcode_cache", "currencies", "system_settings", "file_settings", "exchange_rates", "plugins", // the server's own
            "account_members", "community_invites", "community_links", // other people
            "plugin_boxes", "plugin_computers", "plugin_questions", // what opens a plugin's own storage, and the way to one's own computer: never leave the server
            "plugin_people", // which plugins are switched on: what they are allowed is agreed to again
            "calendar_feeds", // a secret address: a new one is made in no time
            "ocr_agents", "ocr_agent_pairings", "backup_agents", "backup_agent_pairings", "backup_runs", "system_backups", // paired programs: paired again
        ];
        var tables = (await Q.Scalar<string>(db.ConnectionString("super"), null, """
            select string_agg(table_name, ',') from information_schema.tables where table_schema = 'app' and table_type = 'BASE TABLE'
            """))!.Split(',');
        Assert.Empty(tables.Except(ExportEndpoints.Raw.Select(r => r.Table)).Except(left));
    }

    [Fact]
    public async Task Location_types_are_private_or_shared_and_deleting_one_keeps_the_locations()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka) = (await api.UserAsync("ana"), await api.UserAsync("luka"));
        var (a, l) = (api.As(ana), api.As(luka));
        var type = (await a.PostJsonAsync("/api/location-types", new { name = "Fridge" })).Id();
        await a.PostJsonAsync("/api/locations", new { name = "Kitchen", typeId = type });
        Assert.Empty((await l.GetJsonAsync("/api/location-types")).EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await l.PutAsJsonAsync($"/api/location-types/{type}", new { name = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await l.DeleteAsync($"/api/location-types/{type}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PostAsJsonAsync("/api/location-types", new { name = " " })).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync($"/api/location-types/{type}", new { name = "Freezer" })).StatusCode);
        Assert.Equal("Freezer", (await a.GetJsonAsync("/api/locations"))[0].GetProperty("type").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await a.DeleteAsync($"/api/location-types/{type}")).StatusCode);
        Assert.Equal(JsonValueKind.Null, (await a.GetJsonAsync("/api/locations"))[0].GetProperty("type").ValueKind);

        var ex = await Assert.ThrowsAsync<PostgresException>(() => Q.Scalar<long>(api.Db.ConnectionString("ctrack_admin"), null, "select count(*) from app.location_types"));
        Assert.Equal("42501", ex.SqlState);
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

    /// <summary>The page shows a photo, and a link for a PDF, which must open and not be saved or taken for something else.</summary>
    [Fact]
    public async Task Pdf_scan_says_what_it_is_and_opens_in_the_browser()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var a = api.As(await api.UserAsync("ana"));
        var file = new ByteArrayContent("%PDF-1.4 <script>made up</script>"u8.ToArray());
        file.Headers.ContentType = new MediaTypeHeaderValue("text/html"); // what the sender says doesn't count
        var scan = (await (await a.PostAsync("/api/receipts/scans", new MultipartFormDataContent { { file, "file", "r.html" } })).JsonAsync()).Id();
        Assert.Equal("application/pdf", (await a.GetJsonAsync($"/api/receipts/scans/{scan}")).GetProperty("contentType").GetString());
        using var opened = await a.GetAsync($"/api/receipts/scans/{scan}/image");
        Assert.Equal("application/pdf", opened.Content.Headers.ContentType!.ToString());
        Assert.Null(opened.Content.Headers.ContentDisposition);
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
