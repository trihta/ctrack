using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Ctrack.Tests;

/// <summary>What the review of 2026-12-23 found (migration 0027).</summary>
public class BugFixTests
{
    private static async Task<ApiFactory> StartAsync() => new(await TestDatabase.CreateAsync());

    private static Task JoinAsync(ApiFactory api, Guid community, Guid user, string role) =>
        Q.Exec(api.Db.ConnectionString("super"), null, $"insert into app.community_members (community_id, user_id, role) values ('{community}', '{user}', '{role}')");

    private static async Task<HttpStatusCode> PutAsync(HttpClient who, string url, object body) => (await who.PutAsJsonAsync(url, body)).StatusCode;

    [Fact]
    public async Task Deleting_a_community_keeps_what_members_planned_about_its_things()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var a = api.As(await api.UserAsync("ana"));
        var home = (await a.PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        var car = (await a.PostJsonAsync("/api/items", new { name = "Car" })).Id();
        var milk = (await a.PostJsonAsync("/api/products", new { name = "Milk" })).Id();
        var food = (await a.PostJsonAsync("/api/categories", new { name = "Food" })).Id();
        var pot = (await a.PostJsonAsync("/api/accounts", new { name = "Holiday pot", currency = "EUR" })).Id();
        await a.PostJsonAsync("/api/recurring", new { name = "Insurance", intervalUnit = "year", nextDue = "2027-05-01", expectedMinor = 40000, itemId = car });
        await a.PostJsonAsync("/api/shopping", new { text = "Milk", productId = milk });
        var forecast = (await a.PostJsonAsync("/api/forecasts", new { name = "2027", currency = "EUR", start = "2027-01", months = 12, parts = 1 })).Id();
        await a.PostJsonAsync($"/api/forecasts/{forecast}/rows", new { kind = "expense", categoryId = food, amounts = new[] { 480000 } });
        await a.PostJsonAsync($"/api/forecasts/{forecast}/rows", new { kind = "saving", accountId = pot, amounts = new[] { 90000 } });
        foreach (var (kind, id) in new[] { ("item", car), ("product", milk), ("category", food), ("account", pot) })
            await a.PostJsonAsync($"/api/communities/{home}/hand-over", new { kind, recordId = id });

        Assert.Equal(HttpStatusCode.NoContent, (await a.DeleteAsync($"/api/communities/{home}?withEverything=true")).StatusCode);

        var plan = Assert.Single((await a.GetJsonAsync("/api/planned")).EnumerateArray());
        Assert.Equal(("Insurance", JsonValueKind.Null), (plan.GetProperty("name").GetString(), plan.GetProperty("itemId").ValueKind));
        var line = Assert.Single((await a.GetJsonAsync("/api/shopping")).EnumerateArray());
        Assert.Equal(("Milk", JsonValueKind.Null), (line.GetProperty("text").GetString(), line.GetProperty("productId").ValueKind));
        var rows = (await a.GetJsonAsync($"/api/forecasts/{forecast}")).GetProperty("rows").EnumerateArray().ToDictionary(r => r.GetProperty("name").GetString()!);
        Assert.True(rows["Food"].GetProperty("gone").GetBoolean());
        Assert.Equal(480000, rows["Food"].GetProperty("amounts")[0].GetInt64());
        Assert.Equal(90000, rows["Holiday pot"].GetProperty("amounts")[0].GetInt64());
        // Such a forecast can still be copied.
        var copy = (await a.PostJsonAsync("/api/forecasts", new { name = "2028", start = "2028-01", months = 12, parts = 1, from = "copy", copyOf = forecast })).Id();
        Assert.Equal(2, (await a.GetJsonAsync($"/api/forecasts/{copy}")).GetProperty("rows").GetArrayLength());
    }

    [Fact]
    public async Task A_planned_cost_paid_meanwhile_keeps_its_new_date()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var a = api.As(await api.UserAsync("ana"));
        var account = (await a.PostJsonAsync("/api/accounts", new { name = "Everyday" })).Id();
        var rent = (await a.PostJsonAsync("/api/planned", new { name = "Rent", nextDue = "2027-01-01", expectedMinor = 60000, intervalUnit = "month", intervalCount = 1 })).Id();
        object Changed(string due, string? seen) => new { name = "Rent, flat", nextDue = due, expectedMinor = 60000, intervalUnit = "month", intervalCount = 1, seenDue = seen };
        async Task<string> DueAsync() => (await a.GetJsonAsync("/api/planned"))[0].GetProperty("nextDue").GetString()!;

        await a.PostJsonAsync($"/api/planned/{rent}/pay", new { dueOn = "2027-01-01", accountId = account, paidOn = "2027-01-01", amountMinor = 60000 });
        Assert.Equal(HttpStatusCode.Conflict, await PutAsync(a, $"/api/planned/{rent}", Changed("2027-01-01", "2027-01-01")));
        Assert.Equal("2027-02-01", await DueAsync());
        Assert.Equal(HttpStatusCode.NoContent, await PutAsync(a, $"/api/planned/{rent}", Changed("2027-02-05", "2027-02-01")));
        Assert.Equal("2027-02-05", await DueAsync());
        Assert.Equal(HttpStatusCode.NotFound, await PutAsync(a, $"/api/planned/{Guid.NewGuid()}", Changed("2027-02-05", "2027-02-01")));

        // "Done" twice for the same date moves on once.
        Assert.Equal(HttpStatusCode.OK, (await a.PostAsJsonAsync($"/api/recurring/{rent}/done", new { dueOn = "2027-02-05" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await a.PostAsJsonAsync($"/api/recurring/{rent}/done", new { dueOn = "2027-02-05" })).StatusCode);
        Assert.Equal("2027-03-05", await DueAsync());
    }

    [Fact]
    public async Task Small_changes_leave_the_rest_as_someone_else_set_it()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var a = api.As(await api.UserAsync("ana"));
        var milk = (await a.PostJsonAsync("/api/shopping", new { text = "Milk", qty = 1 })).Id();
        async Task<JsonElement> LineAsync() => (await a.GetJsonAsync("/api/shopping"))[0];

        Assert.Equal(HttpStatusCode.NoContent, await PutAsync(a, $"/api/shopping/{milk}", new { done = true }));
        Assert.Equal(HttpStatusCode.NoContent, await PutAsync(a, $"/api/shopping/{milk}", new { qty = 3 }));
        var line = await LineAsync();
        Assert.Equal((true, 3m, "Milk"), (line.GetProperty("done").GetBoolean(), line.GetProperty("qty").GetDecimal(), line.GetProperty("text").GetString()));
        Assert.Equal(HttpStatusCode.NoContent, await PutAsync(a, $"/api/shopping/{milk}", new { qty = (decimal?)null, done = false }));
        line = await LineAsync();
        Assert.Equal((false, JsonValueKind.Null), (line.GetProperty("done").GetBoolean(), line.GetProperty("qty").ValueKind));
        foreach (var wrong in new object[] { new { qty = 0 }, new { qty = "many" }, new { text = " " }, new { done = "yes" }, new { listId = "x" }, 5 })
            Assert.Equal(HttpStatusCode.BadRequest, await PutAsync(a, $"/api/shopping/{milk}", wrong));

        var project = (await a.PostJsonAsync("/api/projects", new { name = "Kitchen", currency = "EUR", budgetMinor = 100000 })).Id();
        Assert.Equal(HttpStatusCode.NoContent, await PutAsync(a, $"/api/projects/{project}", new { name = "Kitchen", currency = "USD" })); // nothing priced yet
        var section = (await a.GetJsonAsync($"/api/projects/{project}")).GetProperty("sections")[0].Id();
        var tiles = (await a.PostJsonAsync($"/api/projects/{project}/lines", new { sectionId = section, text = "Tiles", unitPriceMinor = 3200 })).Id();
        Assert.Equal(HttpStatusCode.NoContent, await PutAsync(a, $"/api/project-lines/{tiles}/state", new { state = "decided" }));
        Assert.Equal(HttpStatusCode.BadRequest, await PutAsync(a, $"/api/project-lines/{tiles}/state", new { state = "lost" }));
        Assert.Equal(HttpStatusCode.NoContent, await PutAsync(a, $"/api/projects/{project}/status", new { state = "active" }));
        Assert.Equal(HttpStatusCode.NotFound, await PutAsync(api.As(await api.UserAsync("eve")), $"/api/projects/{project}/status", new { state = "done" }));

        // Prices are in the project's currency, so it stays.
        var refused = await a.PutAsJsonAsync($"/api/projects/{project}", new { name = "Kitchen", currency = "EUR" });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("currency cannot change", await refused.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NoContent, await PutAsync(a, $"/api/projects/{project}", new { name = "New kitchen", currency = "USD", status = "active" }));
    }

    [Fact]
    public async Task Sending_an_entry_again_with_other_details_is_refused()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var a = api.As(await api.UserAsync("ana"));
        var account = (await a.PostJsonAsync("/api/accounts", new { name = "Everyday" })).Id();
        var id = Guid.NewGuid();
        object Entry(string? payee, string? note, string visibility) => new { id, accountId = account, kind = "expense", occurredOn = "2026-12-01", amountMinor = 500, payee, note, visibility };
        async Task<HttpStatusCode> SendAsync(object entry) => (await a.PostAsJsonAsync("/api/entries", entry)).StatusCode;

        Assert.Equal(HttpStatusCode.Created, await SendAsync(Entry("Lipa", null, "account")));
        Assert.Equal(HttpStatusCode.OK, await SendAsync(Entry("Lipa ", null, "account")));
        Assert.Equal(HttpStatusCode.Conflict, await SendAsync(Entry("Hrast", null, "account")));
        Assert.Equal(HttpStatusCode.Conflict, await SendAsync(Entry("Lipa", "gift", "account")));
        Assert.Equal(HttpStatusCode.Conflict, await SendAsync(Entry("Lipa", null, "amount_only")));
    }

    [Fact]
    public async Task A_receipt_agent_that_is_gone_leaves_nothing_waiting_and_blocks_no_settings()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var super = api.Db.ConnectionString("super");
        var (ana, luka) = (await api.UserAsync("ana"), await api.UserAsync("luka"));
        var (a, l) = (api.As(ana), api.As(luka));
        var home = (await a.PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        await JoinAsync(api, home, luka, "member");
        var agent = Guid.NewGuid();
        await Q.Exec(super, null, $"insert into app.ocr_agents (id, owner_id, name, token_hash, community_id) values ('{agent}', '{ana}', 'PC', sha256('t'), '{home}')");
        async Task<Guid> WaitingAsync(Guid user)
        {
            await Q.Exec(super, null, $"insert into app.receipt_scans (created_by, content_type, image, agent_id) values ('{user}', 'image/png', '\\x89', '{agent}')");
            return await Q.Scalar<Guid>(super, null, $"select id from app.receipt_scans where created_by = '{user}'");
        }
        foreach (var who in new[] { a, l }) Assert.Equal(HttpStatusCode.NoContent, await PutAsync(who, "/api/preferences", new { receiptReader = "agent", receiptAgentId = agent }));
        var (anas, lukas) = (await WaitingAsync(ana), await WaitingAsync(luka));
        Task<long> JobsAsync(Guid scan) => Q.Scalar<long>(super, null, $"select count(*) from app.jobs where kind = 'receipt.scan' and payload ->> 'scanId' = '{scan}'");

        // Luka leaves: his photo stops and he has to choose again; it never goes to the server's reader by itself. Ana's stay with her agent.
        await l.DeleteAsync($"/api/communities/{home}/members/{luka}");
        var his = await l.GetJsonAsync("/api/preferences");
        Assert.Equal(("agent", JsonValueKind.Null), (his.GetProperty("receiptReader").GetString(), his.GetProperty("receiptAgentId").ValueKind));
        var stopped = await l.GetJsonAsync($"/api/receipts/scans/{lukas}");
        Assert.Equal("failed", stopped.GetProperty("status").GetString());
        Assert.Contains("Select who reads your receipts", stopped.GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await l.PostAsJsonAsync($"/api/receipts/scans/{lukas}/retry", new { })).StatusCode);
        Assert.Equal("failed", (await l.GetJsonAsync($"/api/receipts/scans/{lukas}")).GetProperty("status").GetString());
        Assert.Equal((0L, 0L), (await JobsAsync(lukas), await JobsAsync(anas)));
        Assert.Equal("agent", (await a.GetJsonAsync("/api/preferences")).GetProperty("receiptReader").GetString());

        await a.PostAsJsonAsync($"/api/agents/{agent}/revoke", new { });
        Assert.Equal(0L, await JobsAsync(anas));
        Assert.Equal(0L, await Q.Scalar<long>(super, null, "select count(*) from app.receipt_scans where agent_id is not null"));
        Assert.Equal(HttpStatusCode.NoContent, await PutAsync(a, "/api/preferences/defaults", new { locale = "sl-SI", keepReceipts = true }));

        // After choosing the server's reader it can be read again. Only one's own.
        Assert.Equal(HttpStatusCode.NoContent, await PutAsync(a, "/api/preferences", new { receiptReader = "server" }));
        Assert.Equal(HttpStatusCode.Conflict, (await l.PostAsJsonAsync($"/api/receipts/scans/{anas}/retry", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync($"/api/receipts/scans/{anas}/retry", new { })).StatusCode);
        Assert.Equal("pending", (await a.GetJsonAsync($"/api/receipts/scans/{anas}")).GetProperty("status").GetString());
        Assert.Equal(1L, await JobsAsync(anas));
    }

    [Fact]
    public async Task A_community_one_only_looks_at_is_no_default_for_new_records()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka) = (await api.UserAsync("ana"), await api.UserAsync("luka"));
        var (a, l) = (api.As(ana), api.As(luka));
        var home = (await a.PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        await JoinAsync(api, home, luka, "member");
        async Task<JsonValueKind> DefaultAsync() => (await l.GetJsonAsync("/api/preferences")).GetProperty("defaultCommunityId").ValueKind;

        Assert.Equal(HttpStatusCode.NoContent, await PutAsync(l, "/api/preferences/defaults", new { defaultCommunityId = home, keepReceipts = false }));
        Assert.Equal(JsonValueKind.String, await DefaultAsync());
        Assert.Equal(HttpStatusCode.NoContent, await PutAsync(a, $"/api/communities/{home}/members/{luka}", new { role = "viewer" }));
        Assert.Equal(JsonValueKind.Null, await DefaultAsync());
        Assert.Equal(HttpStatusCode.BadRequest, await PutAsync(l, "/api/preferences/defaults", new { defaultCommunityId = home, keepReceipts = false }));
    }

    /// <summary>Names of contacts come from entries whose details one may see, and from no others.</summary>
    [Fact]
    public async Task Contact_names_and_recent_entries_follow_the_details_rules()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka) = (await api.UserAsync("ana"), await api.UserAsync("luka"));
        var (a, l) = (api.As(ana), api.As(luka));
        var account = (await a.PostJsonAsync("/api/accounts", new { name = "Joint" })).Id();
        await a.PostJsonAsync($"/api/accounts/{account}/members", new { email = "luka@example.com", role = "viewer" });
        foreach (var (payee, visibility) in new[] { ("SECRET Jeweller", "amount_only"), ("Lipa", "amount_only"), ("lipa ", "account"), ("Hrast", "account") })
            await a.PostJsonAsync("/api/entries", new { accountId = account, kind = "expense", occurredOn = "2026-12-01", amountMinor = 100, payee, visibility });
        async Task<string[]> NamesAsync(HttpClient who) => [.. (await who.GetJsonAsync("/api/contacts/names")).EnumerateArray().Select(x => x.GetProperty("name").GetString()!.ToLowerInvariant()).Order()];

        Assert.Equal(["hrast", "lipa", "secret jeweller"], await NamesAsync(a));
        Assert.Equal(["hrast", "lipa"], await NamesAsync(l));
        Assert.Empty(await NamesAsync(api.As(await api.UserAsync("eve"))));
        Assert.Equal(4, (await l.GetJsonAsync("/api/entries/recent")).GetArrayLength());
        Assert.Equal(2, (await l.GetJsonAsync("/api/entries/recent?limit=2")).GetArrayLength());
        Assert.DoesNotContain("SECRET", (await l.GetJsonAsync("/api/entries/recent")).GetRawText());
        Assert.Equal(0, (await api.As(await api.UserAsync("eve2")).GetJsonAsync("/api/entries/recent")).GetArrayLength());
    }

    /// <summary>An account from before 0014 may be in a currency that is no longer in use. The upgrade must not stop at it.</summary>
    [Fact]
    public async Task Upgrade_with_an_account_in_a_currency_of_the_past()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var db = await TestDatabase.CreateAsync(before: "0014");
        var super = db.ConnectionString("super");
        await Q.Exec(super, null, """
            insert into app.users (id, email) values ('00000000-0000-0000-0000-00000000000d', 'd@example.com');
            insert into app.accounts (id, owner_id, name, currency) values ('10000000-0000-0000-0000-00000000000d', '00000000-0000-0000-0000-00000000000d', 'Kune', 'HRK');
            insert into app.entries (id, account_id, created_by, kind, occurred_on, amount_minor, currency)
              values ('20000000-0000-0000-0000-00000000000d', '10000000-0000-0000-0000-00000000000d', '00000000-0000-0000-0000-00000000000d', 'expense', '2022-05-05', 100, 'HRK');
            insert into app.receipts (entry_id, store, purchased_on, created_by) values ('20000000-0000-0000-0000-00000000000d', 'Konzum', '2022-05-05', '00000000-0000-0000-0000-00000000000d')
            """);
        await db.UpgradeAsync();
        Assert.Equal("HRK", await Q.Scalar<string>(super, null, "select currency::text from app.receipts"));
        Assert.False(await Q.Scalar<bool>(super, null, "select active from app.currencies where code = 'HRK'")); // known, not offered
    }

    [Fact]
    public async Task The_phone_bar_is_four_pages_and_ones_own()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (a, l) = (api.As(await api.UserAsync("ana")), api.As(await api.UserAsync("luka")));
        const string url = "/api/preferences/phone-bar";
        Assert.Equal(HttpStatusCode.NoContent, await PutAsync(a, url, new { bar = new[] { "/shopping", "/ledger", "/receipts", "/" } }));
        var bar = (await a.GetJsonAsync("/api/preferences")).GetProperty("phoneBar");
        Assert.Equal(["/shopping", "/ledger", "/receipts", "/"], bar.EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(JsonValueKind.Null, (await l.GetJsonAsync("/api/preferences")).GetProperty("phoneBar").ValueKind);
        foreach (string[] wrong in new string[][] { ["/ledger"], ["/", "/", "/ledger", "/planned"], ["/", "/ledger", "/planned", "https://example.com"], ["/", "/ledger", "/planned", "/" + new string('a', 60)] })
            Assert.Equal(HttpStatusCode.BadRequest, await PutAsync(a, url, new { bar = wrong }));
        // The other settings leave it alone.
        Assert.Equal(HttpStatusCode.NoContent, await PutAsync(a, "/api/preferences/defaults", new { locale = "sl-SI" }));
        Assert.Equal(4, (await a.GetJsonAsync("/api/preferences")).GetProperty("phoneBar").GetArrayLength());
        Assert.Equal(HttpStatusCode.NoContent, await PutAsync(a, url, new { bar = (string[]?)null }));
        Assert.Equal(JsonValueKind.Null, (await a.GetJsonAsync("/api/preferences")).GetProperty("phoneBar").ValueKind);
    }
}
