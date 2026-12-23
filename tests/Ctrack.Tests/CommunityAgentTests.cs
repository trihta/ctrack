using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Ctrack.ReceiptAgent;
using Npgsql;
using OpenCvSharp;

namespace Ctrack.Tests;

/// <summary>Communities and the local receipt agent, over HTTP against a real PostgreSQL.</summary>
public class CommunityAgentTests
{
    private static async Task<ApiFactory> StartAsync() => new(await TestDatabase.CreateAsync());

    private static async Task<Guid> JoinAsync(ApiFactory api, Guid admin, Guid community, Guid user, string email, string role = "member")
    {
        await api.As(admin).PostJsonAsync($"/api/communities/{community}/invites", new { email, role });
        var invite = (await api.As(user).GetJsonAsync("/api/invitations")).EnumerateArray().Single(i => i.GetProperty("communityId").GetGuid() == community);
        await api.As(user).PostJsonAsync($"/api/invitations/{invite.Id()}/accept", new { });
        return invite.Id();
    }

    [Fact]
    public async Task Community_shares_accounts_and_records_with_its_members_only()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka, eve) = (await api.UserAsync("ana"), await api.UserAsync("luka"), await api.UserAsync("eve"));
        var a = api.As(ana);

        var home = (await a.PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        await a.PostJsonAsync($"/api/communities/{home}/invites", new { email = "luka@example.com", role = "member" });

        // Luka sees the invitation with the community's name before joining, but nothing else yet.
        var invites = (await api.As(luka).GetJsonAsync("/api/invitations")).EnumerateArray().ToList();
        Assert.Equal("Home", invites.Single().GetProperty("communityName").GetString());
        Assert.Empty((await api.As(luka).GetJsonAsync("/api/communities")).EnumerateArray());

        // Eve cannot accept someone else's invitation.
        Assert.Equal(HttpStatusCode.Forbidden, (await api.As(eve).PostAsJsonAsync($"/api/invitations/{invites[0].Id()}/accept", new { })).StatusCode);

        await api.As(luka).PostJsonAsync($"/api/invitations/{invites[0].Id()}/accept", new { });
        var communities = (await api.As(luka).GetJsonAsync("/api/communities")).EnumerateArray().ToList();
        Assert.Equal("member", communities.Single().GetProperty("myRole").GetString());
        Assert.Equal(2, communities.Single().GetProperty("members").GetArrayLength());

        // Shared account and pantry product; a private account stays private.
        var joint = (await a.PostJsonAsync("/api/accounts", new { name = "Joint", communityId = home })).Id();
        await a.PostJsonAsync("/api/accounts", new { name = "My salary" });
        await a.PostJsonAsync("/api/products", new { name = "Milk", unit = "l", trackMode = "stock", communityId = home });

        var lukaAccounts = (await api.As(luka).GetJsonAsync("/api/accounts")).EnumerateArray().ToList();
        Assert.Equal("Joint", lukaAccounts.Single().GetProperty("name").GetString());
        Assert.Equal("contributor", lukaAccounts.Single().GetProperty("role").GetString());
        Assert.Single((await api.As(luka).GetJsonAsync("/api/products")).EnumerateArray());
        Assert.Empty((await api.As(eve).GetJsonAsync("/api/accounts")).EnumerateArray());

        // Luka can add an expense to the shared account; per-entry privacy still holds for Ana.
        await api.As(luka).PostJsonAsync("/api/entries", new { accountId = joint, kind = "expense", occurredOn = "2026-12-20", amountMinor = 4500, visibility = "amount_only", payee = "Gift shop", note = "for Ana" });
        var anaView = (await a.GetJsonAsync($"/api/accounts/{joint}/entries?month=2026-12")).EnumerateArray().Single();
        Assert.Equal(4500, anaView.GetProperty("amountMinor").GetInt64());
        Assert.Equal(JsonValueKind.Null, anaView.GetProperty("details").ValueKind);

        // Leaving removes access.
        Assert.Equal(HttpStatusCode.NoContent, (await api.As(luka).DeleteAsync($"/api/communities/{home}/members/{luka}")).StatusCode);
        Assert.Empty((await api.As(luka).GetJsonAsync("/api/accounts")).EnumerateArray());
        Assert.Empty((await api.As(luka).GetJsonAsync("/api/products")).EnumerateArray());

        // The owner cannot be removed.
        Assert.Equal(HttpStatusCode.NotFound, (await a.DeleteAsync($"/api/communities/{home}/members/{ana}")).StatusCode);
    }

    [Fact]
    public async Task Local_agent_pairs_reads_scans_for_owner_and_shared_community_and_can_be_revoked()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka, eve) = (await api.UserAsync("ana"), await api.UserAsync("luka"), await api.UserAsync("eve"));
        var a = api.As(ana);
        var home = (await a.PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        await JoinAsync(api, ana, home, luka, "luka@example.com");

        // Pairing: Ana gets a code in the app, the agent exchanges it for its own token.
        var code = (await a.PostJsonAsync("/api/agents/pairing", new { name = "Ana's PC" })).GetProperty("code").GetString()!;
        var (agentId, token) = await new CtrackClient(api.CreateClient(), null).PairAsync(code.ToLowerInvariant(), "Ana's PC");
        Assert.StartsWith("ctra_", token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => new CtrackClient(api.CreateClient(), null).PairAsync(code, "again"));
        Assert.Equal("agent", (await a.GetJsonAsync("/api/preferences")).GetProperty("receiptReader").GetString());

        // Ana's scans go to her agent; Luka's go to the server until the agent is shared with him.
        Assert.Equal("agent", (await UploadAsync(api, ana)).Reader);
        Assert.Equal("server", (await UploadAsync(api, luka)).Reader);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await api.As(luka).PutAsJsonAsync("/api/preferences", new { receiptReader = "agent", receiptAgentId = agentId })).StatusCode);

        await a.PutAsJsonAsync($"/api/agents/{agentId}", new { name = "Ana's PC", communityId = home });
        Assert.Equal(HttpStatusCode.NoContent,
            (await api.As(luka).PutAsJsonAsync("/api/preferences", new { receiptReader = "agent", receiptAgentId = agentId })).StatusCode);
        var lukaScan = await UploadAsync(api, luka);
        Assert.Equal("agent", lukaScan.Reader);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await api.As(eve).PutAsJsonAsync("/api/preferences", new { receiptReader = "agent", receiptAgentId = agentId })).StatusCode);

        // The agent reads both queued scans with its (fake) local model.
        var agentClient = new CtrackClient(api.CreateClient(), token);
        var runner = new AgentRunner(agentClient, new FakeHost(), TempConfig(), TextWriter.Null);
        Assert.True(await runner.ProcessOnceAsync(CancellationToken.None));
        Assert.True(await runner.ProcessOnceAsync(CancellationToken.None));
        Assert.False(await runner.ProcessOnceAsync(CancellationToken.None));

        var read = await api.As(luka).GetJsonAsync($"/api/receipts/scans/{lukaScan.Id}");
        Assert.Equal("read", read.GetProperty("status").GetString());
        Assert.Equal("Mercator", read.GetProperty("result").GetProperty("store").GetString());
        Assert.Equal(259, read.GetProperty("result").GetProperty("lines")[0].GetProperty("totalMinor").GetInt64());

        // Revoked: the agent is locked out.
        await a.PostJsonAsync($"/api/agents/{agentId}/revoke", new { });
        await Assert.ThrowsAsync<AgentUnauthorizedException>(() => agentClient.NextAsync());
    }

    [Fact]
    public async Task Agent_reports_unreadable_images_as_failed_scans()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var ana = await api.UserAsync("ana");
        var code = (await api.As(ana).PostJsonAsync("/api/agents/pairing", new { })).GetProperty("code").GetString()!;
        var (_, token) = await new CtrackClient(api.CreateClient(), null).PairAsync(code, null);

        // A PNG header with no image data: uploads fine, but cannot be decoded.
        var scan = await UploadAsync(api, ana, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13]);
        await new AgentRunner(new CtrackClient(api.CreateClient(), token), new FakeHost(), TempConfig(), TextWriter.Null).ProcessOnceAsync(CancellationToken.None);
        var failed = await api.As(ana).GetJsonAsync($"/api/receipts/scans/{scan.Id}");
        Assert.Equal("failed", failed.GetProperty("status").GetString());
        Assert.StartsWith("Local agent:", failed.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Failed_scans_get_a_fixed_reason_not_the_librarys_message()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var ana = await api.UserAsync("ana");
        var code = (await api.As(ana).PostJsonAsync("/api/agents/pairing", new { })).GetProperty("code").GetString()!;
        var (_, token) = await new CtrackClient(api.CreateClient(), null).PairAsync(code, null);
        var scan = await UploadAsync(api, ana);
        await new AgentRunner(new CtrackClient(api.CreateClient(), token), new FakeHost(new OpenCvErrorModel()), TempConfig(), TextWriter.Null).ProcessOnceAsync(CancellationToken.None);
        var failed = await api.As(ana).GetJsonAsync($"/api/receipts/scans/{scan.Id}");
        Assert.Equal("Local agent: Reading failed (OpenCVException)", failed.GetProperty("error").GetString());
    }

    /// <summary>Fails with a real OpenCV error, whose message names source files and values.</summary>
    private sealed class OpenCvErrorModel : IReceiptModel
    {
        public Task<ReceiptResult> ReadAsync(byte[] jpeg, string? text, CancellationToken ct)
        {
            using var empty = new Mat();
            Cv2.CvtColor(empty, empty, ColorConversionCodes.BGR2GRAY);
            throw new InvalidOperationException("OpenCV took an empty picture");
        }
        public Task<DateOnly?> ReadDateAsync(byte[] jpeg, CancellationToken ct) => Task.FromResult<DateOnly?>(null);
    }

    [Fact]
    public void Agent_status_errors_never_quote_receipt_content()
    {
        var leaky = new System.Text.Json.JsonException("'TRGOVINA LIPA' total 16,62 is invalid after property name");
        var shown = Ctrack.ReceiptAgent.AgentRunner.Describe(leaky);
        Assert.DoesNotContain("LIPA", shown);
        Assert.DoesNotContain("16", shown);
        Assert.Equal("Reading failed (InvalidOperationException)",
            Ctrack.ReceiptAgent.AgentRunner.Describe(new InvalidOperationException("Milk 1,29")));
    }

    [Fact]
    public async Task Agent_pulls_settings_reports_status_and_can_be_paused()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka) = (await api.UserAsync("ana"), await api.UserAsync("luka"));
        var a = api.As(ana);
        var code = (await a.PostJsonAsync("/api/agents/pairing", new { name = "Ana's PC" })).GetProperty("code").GetString()!;
        var (agentId, token) = await new CtrackClient(api.CreateClient(), null).PairAsync(code, "Ana's PC");

        // Settings are validated and only the owner may change them.
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PutAsJsonAsync($"/api/agents/{agentId}/settings", new { pollSeconds = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await api.As(luka).PutAsJsonAsync($"/api/agents/{agentId}/settings", new { threads = 2 })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync($"/api/agents/{agentId}/settings", new { threads = 4, maxImageSide = 1600 })).StatusCode);

        // The agent pulls them with its heartbeat and applies them (model restart with 4 threads).
        var host = new FakeHost();
        var runner = new AgentRunner(new CtrackClient(api.CreateClient(), token), host, TempConfig(), TextWriter.Null);
        await runner.HeartbeatAsync(CancellationToken.None, force: true);
        Assert.Equal(4, host.Last.Threads);
        Assert.Equal(1600, runner.MaxImageSide);

        // The app shows status and metrics.
        await UploadAsync(api, ana);
        Assert.True(await runner.ProcessOnceAsync(CancellationToken.None));
        await runner.HeartbeatAsync(CancellationToken.None, force: true);
        var agent = (await a.GetJsonAsync("/api/agents")).EnumerateArray().Single();
        Assert.True(agent.GetProperty("online").GetBoolean());
        Assert.Equal("idle", agent.GetProperty("status").GetProperty("state").GetString());
        Assert.Equal(1, agent.GetProperty("status").GetProperty("read").GetInt32());
        Assert.Equal("fake-model", agent.GetProperty("status").GetProperty("model").GetString());
        Assert.Equal(1, agent.GetProperty("stats").GetProperty("read24h").GetInt64());
        Assert.Equal(0, agent.GetProperty("stats").GetProperty("pending").GetInt64());

        // Paused: new uploads wait and the agent takes nothing. They don't go to the server's reader, which can be a cloud service.
        await a.PutAsJsonAsync($"/api/agents/{agentId}/settings", new { paused = true });
        Assert.Equal("agent", (await UploadAsync(api, ana)).Reader);
        await runner.HeartbeatAsync(CancellationToken.None, force: true);
        Assert.True(runner.Paused);
        Assert.False(await runner.ProcessOnceAsync(CancellationToken.None));
        Assert.Equal("paused", runner.State);
    }

    /// <summary>Projects (issue #56): totals follow the chosen offers, a finished one is read-only, and access follows its home.</summary>
    [Fact]
    public async Task Projects_add_up_and_follow_their_home()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka, eve) = (await api.UserAsync("ana"), await api.UserAsync("luka"), await api.UserAsync("eve"));
        var (a, l, e) = (api.As(ana), api.As(luka), api.As(eve));
        var home = (await a.PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        await JoinAsync(api, ana, home, luka, "luka@example.com");

        var id = (await a.PostJsonAsync("/api/projects", new { name = "Kitchen", currency = "EUR", budgetMinor = 500000, reservePercent = 10 })).Id();
        var section = (await a.GetJsonAsync($"/api/projects/{id}")).GetProperty("sections")[0].Id();
        var windows = (await a.PostJsonAsync($"/api/projects/{id}/lines", new { sectionId = section, text = "Windows", qty = 3, state = "decided" })).Id();
        await a.PostJsonAsync($"/api/projects/{id}/lines", new { sectionId = section, text = "Paint", qty = 2.5, unitPriceMinor = 1999 });
        object Offers(int chosen) => new { offers = new[] { new { name = "A", unitPriceMinor = 10000, chosen = chosen == 0 }, new { name = "B", unitPriceMinor = 15000, chosen = chosen == 1 } } };
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PutAsJsonAsync($"/api/project-lines/{windows}/offers", Offers(2))).StatusCode); // none chosen
        Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync($"/api/project-lines/{windows}/offers", Offers(1))).StatusCode);
        async Task<long> Total(string what) => (await a.GetJsonAsync($"/api/projects/{id}")).GetProperty("project").GetProperty(what).GetInt64();
        Assert.Equal(49998, await Total("chosenMinor"));
        Assert.Equal(34998, await Total("lowMinor"));
        Assert.Equal(54998, await Total("withReserveMinor"));
        Assert.Equal(45000, await Total("decidedMinor"));
        await a.PutAsJsonAsync($"/api/project-lines/{windows}/offers", Offers(0));
        Assert.Equal(34998, await Total("chosenMinor"));

        // Bad input: a link that could run something, a section of another project, an unknown currency.
        foreach (var link in new[] { "javascript:alert(1)", "example.com", "httpx://a" })
            Assert.Equal(HttpStatusCode.BadRequest, (await a.PostAsJsonAsync($"/api/projects/{id}/lines", new { sectionId = section, text = "x", link })).StatusCode);
        var evesProject = (await e.PostJsonAsync("/api/projects", new { name = "Eve", currency = "EUR" })).Id();
        Assert.Equal(HttpStatusCode.BadRequest, (await e.PostAsJsonAsync($"/api/projects/{evesProject}/lines", new { sectionId = section, text = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PostAsJsonAsync("/api/projects", new { name = "x", currency = "QQQ" })).StatusCode);

        // Private until it is shared.
        Assert.Equal(HttpStatusCode.NotFound, (await l.GetAsync($"/api/projects/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await l.PostAsJsonAsync($"/api/projects/{id}/lines", new { sectionId = section, text = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await l.PutAsJsonAsync($"/api/project-lines/{windows}/offers", Offers(1))).StatusCode);
        object Project(string status, Guid? community) => new { name = "Kitchen", currency = "EUR", budgetMinor = 500000, reservePercent = 10, status, communityId = community };
        Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync($"/api/projects/{id}", Project("active", home))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await l.PostAsJsonAsync($"/api/projects/{id}/lines", new { sectionId = section, text = "Lamp", unitPriceMinor = 100 })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await l.DeleteAsync($"/api/projects/{id}")).StatusCode);

        // Finished is read-only, for everyone, until it is opened again.
        await a.PutAsJsonAsync($"/api/projects/{id}", Project("done", home));
        Assert.Equal(HttpStatusCode.Forbidden, (await a.PostAsJsonAsync($"/api/projects/{id}/lines", new { sectionId = section, text = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await l.PutAsJsonAsync($"/api/project-lines/{windows}", new { sectionId = section, text = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await a.PutAsJsonAsync($"/api/project-lines/{windows}/offers", Offers(1))).StatusCode);

        // Handed over, it stays with the community; Luka loses it when he leaves.
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync($"/api/communities/{home}/hand-over", new { kind = "project", recordId = id })).StatusCode);
        Assert.Equal(1, (await a.GetJsonAsync($"/api/communities/{home}/owned")).GetProperty("projects").GetInt32());
        await l.DeleteAsync($"/api/communities/{home}/members/{luka}");
        Assert.Empty((await l.GetJsonAsync("/api/projects")).EnumerateArray());
        Assert.Equal(3, (await a.GetJsonAsync($"/api/projects/{id}")).GetProperty("lines").GetArrayLength());
    }

    /// <summary>Real spending on a project: counted once, amounts visible to the project, details only to those who may see them.</summary>
    [Fact]
    public async Task Project_spending_is_counted_once_and_keeps_details_private()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka, eve) = (await api.UserAsync("ana"), await api.UserAsync("luka"), await api.UserAsync("eve"));
        var (a, l, e) = (api.As(ana), api.As(luka), api.As(eve));
        var home = (await a.PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        await JoinAsync(api, ana, home, luka, "luka@example.com");
        var id = (await a.PostJsonAsync("/api/projects", new { name = "Kitchen", currency = "EUR", budgetMinor = 100000, reservePercent = 10, communityId = home })).Id();
        var section = (await a.GetJsonAsync($"/api/projects/{id}")).GetProperty("sections")[0].Id();
        var line = (await a.PostJsonAsync($"/api/projects/{id}/lines", new { sectionId = section, text = "Cabinets", unitPriceMinor = 10000 })).Id();
        var account = (await a.PostJsonAsync("/api/accounts", new { name = "Ana's own" })).Id();
        async Task<Guid> Entry(string kind, long amount) =>
            (await a.PostJsonAsync("/api/entries", new { accountId = account, kind, occurredOn = "2026-12-01", amountMinor = amount, payee = "Secret shop" })).Id();
        Task<HttpResponseMessage> Put(HttpClient who, Guid entry, Guid? project, Guid? of = null) => who.PutAsJsonAsync($"/api/entries/{entry}/project", new { projectId = project, lineId = of });

        var (deposit, extra, refund) = (await Entry("expense", 4000), await Entry("expense", 500), await Entry("income", 100));
        Assert.Equal(HttpStatusCode.NoContent, (await Put(a, deposit, id, line)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Put(a, extra, id)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Put(a, refund, id)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Put(a, deposit, id, line)).StatusCode); // again: still once
        var p = (await a.GetJsonAsync($"/api/projects/{id}")).GetProperty("project");
        Assert.Equal(4400, p.GetProperty("spentMinor").GetInt64());
        Assert.Equal(10400, p.GetProperty("forecastMinor").GetInt64());
        Assert.Equal(11000, p.GetProperty("withReserveMinor").GetInt64()); // 10 % of the 6000 still open

        // Luka is in the project but not on Ana's account: he sees date and amount, nothing else, and can't take or add her entries.
        var seen = await (await l.GetAsync($"/api/projects/{id}")).Content.ReadAsStringAsync();
        Assert.Contains("\"minor\":4000", seen);
        Assert.DoesNotContain("Secret shop", seen);
        Assert.DoesNotContain("Ana's own", seen.Replace("\\u0027", "'"));
        var another = await Entry("expense", 900);
        Assert.Equal(HttpStatusCode.Forbidden, (await Put(l, another, id)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Put(e, another, id)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Put(e, deposit, null)).StatusCode);
        Assert.DoesNotContain((await l.GetJsonAsync($"/api/projects/{id}/candidates")).EnumerateArray(), c => c.Id() == another);

        // Not in another currency, not a transfer.
        var dollars = (await a.PostJsonAsync("/api/accounts", new { name = "Dollars", currency = "USD" })).Id();
        var inDollars = (await a.PostJsonAsync("/api/entries", new { accountId = dollars, kind = "expense", occurredOn = "2026-12-01", amountMinor = 100 })).Id();
        Assert.Equal(HttpStatusCode.Forbidden, (await Put(a, inDollars, id)).StatusCode);

        // Planned from the line, with the project's home; Luka pays it, and it counts.
        Assert.Equal(HttpStatusCode.NotFound, (await e.PostAsJsonAsync($"/api/project-lines/{line}/plan", new { dueOn = "2027-01-15", amountMinor = 6000 })).StatusCode);
        var plan = (await a.PostJsonAsync($"/api/project-lines/{line}/plan", new { dueOn = "2027-01-15", amountMinor = 6000 })).Id();
        var lukasAccount = (await l.PostJsonAsync("/api/accounts", new { name = "Luka's" })).Id();
        await l.PostJsonAsync($"/api/planned/{plan}/pay", new { dueOn = "2027-01-15", accountId = lukasAccount, paidOn = "2027-01-14", amountMinor = 6500 });
        var line1 = (await a.GetJsonAsync($"/api/projects/{id}")).GetProperty("lines")[0];
        Assert.Equal(10500, line1.GetProperty("spentMinor").GetInt64());
        Assert.Equal("decided", line1.GetProperty("state").GetString());
        Assert.Equal(0, line1.GetProperty("planned").GetArrayLength());

        // On a purchase list and ticked by Luka: bought.
        var item = (await a.PostJsonAsync($"/api/project-lines/{line}/purchase", new { listId = (Guid?)null })).Id();
        Assert.Equal(HttpStatusCode.Conflict, (await a.PostAsJsonAsync($"/api/project-lines/{line}/purchase", new { listId = (Guid?)null })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await l.PostAsJsonAsync($"/api/shopping/{item}/done", new { })).StatusCode);
        Assert.Equal("bought", (await a.GetJsonAsync($"/api/projects/{id}")).GetProperty("lines")[0].GetProperty("state").GetString());

        // Deleting the entry takes its money out again; deleting the project leaves entries and accounts alone.
        await a.DeleteAsync($"/api/entries/{deposit}");
        Assert.Equal(6900, (await a.GetJsonAsync($"/api/projects/{id}")).GetProperty("project").GetProperty("spentMinor").GetInt64());
        await a.DeleteAsync($"/api/projects/{id}");
        Assert.Contains((await a.GetJsonAsync($"/api/accounts/{account}/entries?month=2026-12")).EnumerateArray(), x => x.Id() == extra);
    }

    /// <summary>Purchase lists (issue #59): a line shares the fate of its list, order and ticks are kept, strangers get nothing.</summary>
    [Fact]
    public async Task Purchase_lists_carry_their_lines_when_shared_moved_and_handed_over()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka, eve) = (await api.UserAsync("ana"), await api.UserAsync("luka"), await api.UserAsync("eve"));
        var (a, l, e) = (api.As(ana), api.As(luka), api.As(eve));
        var home = (await a.PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        await JoinAsync(api, ana, home, luka, "luka@example.com");
        async Task<string[]> Texts(HttpClient who) => (await who.GetJsonAsync("/api/shopping")).EnumerateArray().Select(x => x.GetProperty("text").GetString()!).ToArray();

        var list = (await a.PostJsonAsync("/api/shopping-lists", new { name = "Party" })).Id();
        var ids = new List<Guid>();
        foreach (var text in new[] { "Cake", "Candles", "Juice" })
            ids.Add((await a.PostJsonAsync("/api/shopping", new { text, qty = 2.5, listId = list })).Id());
        Assert.Empty(await Texts(l));

        // Ticking keeps the line; the order is the one that was sent.
        Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync($"/api/shopping/{ids[0]}", new { text = "Cake", qty = 1, done = true, listId = list })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync("/api/shopping/order", new { ids = new[] { ids[2], ids[0], ids[1] } })).StatusCode);
        Assert.Equal(["Juice", "Cake", "Candles"], await Texts(a));
        Assert.True((await a.GetJsonAsync("/api/shopping")).EnumerateArray().Single(x => x.Id() == ids[0]).GetProperty("done").GetBoolean());

        // A stranger can't see, add to, rearrange, or move their own line into it; nor can Luka before it is shared.
        foreach (var who in new[] { e, l })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await who.PostAsJsonAsync("/api/shopping", new { text = "x", listId = list })).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await who.PutAsJsonAsync($"/api/shopping-lists/{list}", new { name = "x" })).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await who.DeleteAsync($"/api/shopping-lists/{list}")).StatusCode);
            await who.PutAsJsonAsync("/api/shopping/order", new { ids = new[] { ids[1], ids[0], ids[2] } });
        }
        Assert.Equal(["Juice", "Cake", "Candles"], await Texts(a));
        var evesLine = (await e.PostJsonAsync("/api/shopping", new { text = "Eve's" })).Id();
        Assert.Equal(HttpStatusCode.Forbidden, (await e.PutAsJsonAsync($"/api/shopping/{evesLine}", new { text = "Eve's", done = false, listId = list })).StatusCode);

        // Shared: its lines come along, and Luka can add and tick but not delete the list or take it over.
        Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync($"/api/shopping-lists/{list}", new { name = "Party", communityId = home })).StatusCode);
        Assert.Equal(3, (await Texts(l)).Length);
        var ice = (await l.PostJsonAsync("/api/shopping", new { text = "Ice", listId = list })).Id();
        Assert.Contains("Ice", await Texts(a));
        Assert.Equal(HttpStatusCode.NotFound, (await l.DeleteAsync($"/api/shopping-lists/{list}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await l.PostAsJsonAsync($"/api/communities/{home}/hand-over", new { kind = "shopping-list", recordId = list })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PostAsJsonAsync($"/api/communities/{home}/hand-over", new { kind = "shopping", recordId = ids[0] })).StatusCode);

        // Handed over: the community keeps the list and all lines when people leave.
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync($"/api/communities/{home}/hand-over", new { kind = "shopping-list", recordId = list })).StatusCode);
        Assert.All((await l.GetJsonAsync("/api/shopping")).EnumerateArray(), x => Assert.True(x.GetProperty("communityOwned").GetBoolean()));
        await l.DeleteAsync($"/api/communities/{home}/members/{luka}");
        Assert.Empty(await Texts(l));
        Assert.Equal(4, (await Texts(a)).Length);

        // A line moved to General leaves the list; deleting the list deletes the rest.
        Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync($"/api/shopping/{ice}", new { text = "Ice", done = false, listId = (Guid?)null })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.DeleteAsync($"/api/shopping-lists/{list}")).StatusCode);
        Assert.Equal(["Ice"], await Texts(a));
    }

    /// <summary>What a community owns stays with it; what people share leaves with them (issue #75).</summary>
    [Fact]
    public async Task A_community_keeps_what_it_owns_and_members_keep_what_they_share()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka, eve) = (await api.UserAsync("ana"), await api.UserAsync("luka"), await api.UserAsync("eve"));
        var (a, l) = (api.As(ana), api.As(luka));
        var home = (await a.PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        await JoinAsync(api, ana, home, luka, "luka@example.com");
        Task<HttpResponseMessage> Give(HttpClient who, string kind, Guid id, Guid? to = null) =>
            who.PostAsJsonAsync($"/api/communities/{to ?? home}/hand-over", new { kind, recordId = id });

        // Luka gives an account and one record of every other kind to the community.
        var account = (await l.PostJsonAsync("/api/accounts", new { name = "House costs", communityId = home })).Id();
        await l.PostJsonAsync("/api/entries", new { accountId = account, kind = "expense", occurredOn = "2026-12-01", amountMinor = 1000, visibility = "amount_only", payee = "Before" });
        var records = new Dictionary<string, Guid>
        {
            ["account"] = account,
            ["category"] = (await l.PostJsonAsync("/api/categories", new { name = "Repairs", kind = "expense", communityId = home })).Id(),
            ["payee"] = (await l.PostJsonAsync("/api/payees", new { name = "Plumber", communityId = home })).Id(),
            ["location"] = (await l.PostJsonAsync("/api/locations", new { name = "Cellar", communityId = home })).Id(),
            ["location-type"] = (await l.PostJsonAsync("/api/location-types", new { name = "Shed", communityId = home })).Id(),
            ["item"] = (await l.PostJsonAsync("/api/items", new { name = "Mower", communityId = home })).Id(),
            ["product"] = (await l.PostJsonAsync("/api/products", new { name = "Salt", unit = "kg", communityId = home })).Id(),
            ["planned"] = (await l.PostJsonAsync("/api/planned", new { name = "Insurance", nextDue = "2027-01-10", communityId = home })).Id(),
            ["shopping"] = (await l.PostJsonAsync("/api/shopping", new { text = "Bulbs", communityId = home })).Id(),
        };
        foreach (var (kind, id) in records)
        {
            // Not even the community's owner can take someone's record, and nobody can give it to a community they are not in.
            Assert.Equal(HttpStatusCode.NotFound, (await Give(a, kind, id)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await Give(l, kind, id)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await Give(l, kind, id)).StatusCode); // no longer Luka's to give
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await Give(l, "nonsense", account)).StatusCode);

        var evesHome = (await api.As(eve).PostJsonAsync("/api/communities", new { name = "Eve's" })).Id();
        var private1 = (await l.PostJsonAsync("/api/categories", new { name = "Mine", kind = "expense" })).Id();
        Assert.Equal(HttpStatusCode.NotFound, (await Give(api.As(eve), "category", private1, evesHome)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Give(l, "category", private1, evesHome)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Give(api.As(eve), "category", private1)).StatusCode);

        // The community's owner runs the account now; Luka is a member like any other.
        JsonElement Row(JsonElement rows, Guid id) => rows.EnumerateArray().Single(r => r.Id() == id);
        var seen = Row(await a.GetJsonAsync("/api/accounts"), account);
        Assert.Equal("owner", seen.GetProperty("role").GetString());
        Assert.True(seen.GetProperty("communityOwned").GetBoolean());
        Assert.False(seen.GetProperty("mine").GetBoolean());
        Assert.Equal("contributor", Row(await l.GetJsonAsync("/api/accounts"), account).GetProperty("role").GetString());

        // Its owner answers for the money, so sees details, but only of entries made since it became the community's.
        await l.PostJsonAsync("/api/entries", new { accountId = account, kind = "expense", occurredOn = "2026-12-02", amountMinor = 2000, visibility = "amount_only", payee = "After" });
        var entries = (await a.GetJsonAsync($"/api/accounts/{account}/entries?month=2026-12")).EnumerateArray().ToDictionary(e => e.GetProperty("amountMinor").GetInt64());
        Assert.Equal(JsonValueKind.Null, entries[1000].GetProperty("details").ValueKind);
        Assert.Equal("After", entries[2000].GetProperty("details").GetProperty("payee").GetString());

        // Editing can't take a record out of the community.
        await l.PutAsJsonAsync($"/api/categories/{records["category"]}", new { name = "Repairs and tools", communityId = (Guid?)null });
        Assert.Equal("Repairs and tools", Row(await a.GetJsonAsync("/api/categories"), records["category"]).GetProperty("name").GetString());

        // Luka leaves: his shared list leaves with him, the community's things stay.
        var shared = (await l.PostJsonAsync("/api/categories", new { name = "Luka's", kind = "expense", communityId = home })).Id();
        Assert.Contains((await a.GetJsonAsync("/api/categories")).EnumerateArray(), c => c.Id() == shared);
        Assert.Equal(HttpStatusCode.NoContent, (await l.DeleteAsync($"/api/communities/{home}/members/{luka}")).StatusCode);
        Assert.DoesNotContain((await a.GetJsonAsync("/api/categories")).EnumerateArray(), c => c.Id() == shared);
        Assert.Contains((await l.GetJsonAsync("/api/categories")).EnumerateArray(), c => c.Id() == shared);
        Assert.Empty((await l.GetJsonAsync("/api/accounts")).EnumerateArray());
        Assert.Contains((await a.GetJsonAsync("/api/items")).EnumerateArray(), i => i.Id() == records["item"]);
        Assert.Contains((await a.GetJsonAsync("/api/planned")).EnumerateArray(), i => i.Id() == records["planned"]);
    }

    [Fact]
    public async Task A_community_is_passed_on_or_deleted_only_by_its_owner()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka, eve) = (await api.UserAsync("ana"), await api.UserAsync("luka"), await api.UserAsync("eve"));
        var (a, l) = (api.As(ana), api.As(luka));
        var home = (await a.PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        await JoinAsync(api, ana, home, luka, "luka@example.com", "admin");

        // An admin is not the owner, an outsider is nothing, and an outsider can't be made the owner.
        Assert.Equal(HttpStatusCode.Forbidden, (await l.PutAsJsonAsync($"/api/communities/{home}/owner", new { userId = luka })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await api.As(eve).PutAsJsonAsync($"/api/communities/{home}/owner", new { userId = eve })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PutAsJsonAsync($"/api/communities/{home}/owner", new { userId = eve })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await l.DeleteAsync($"/api/communities/{home}?withEverything=true")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await api.As(eve).DeleteAsync($"/api/communities/{home}?withEverything=true")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync($"/api/communities/{home}/owner", new { userId = luka })).StatusCode);
        Assert.Equal("admin", (await a.GetJsonAsync("/api/communities")).EnumerateArray().Single().GetProperty("myRole").GetString());

        // The community's account, money sent to it from Ana's own, and a list Ana only shares.
        var own = (await a.PostJsonAsync("/api/accounts", new { name = "Ana", openingMinor = 10000 })).Id();
        var joint = (await a.PostJsonAsync("/api/accounts", new { name = "Joint", communityId = home })).Id();
        await a.PostJsonAsync($"/api/communities/{home}/hand-over", new { kind = "account", recordId = joint });
        await a.PostJsonAsync("/api/entries", new { accountId = own, toAccountId = joint, kind = "transfer", occurredOn = "2026-12-03", amountMinor = 3000 });
        await a.PostJsonAsync("/api/entries", new { accountId = joint, kind = "expense", occurredOn = "2026-12-04", amountMinor = 500 });
        var list = (await a.PostJsonAsync("/api/categories", new { name = "Ana's", kind = "expense", communityId = home })).Id();

        // Deleting says what goes along, and needs a confirmation.
        Assert.Equal(1, (await l.GetJsonAsync($"/api/communities/{home}/owned")).GetProperty("accounts").GetInt32());
        Assert.Equal(HttpStatusCode.Conflict, (await l.DeleteAsync($"/api/communities/{home}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await l.DeleteAsync($"/api/communities/{home}?withEverything=true")).StatusCode);

        // Ana keeps her account with the same balance, and her list.
        var left = (await a.GetJsonAsync("/api/accounts")).EnumerateArray().Single();
        Assert.Equal(own, left.Id());
        Assert.Equal(7000, left.GetProperty("balanceMinor").GetInt64());
        Assert.Contains((await a.GetJsonAsync("/api/categories")).EnumerateArray(), c => c.Id() == list);
    }

    [Fact]
    public async Task Admin_cannot_read_communities_or_agents()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var db = await TestDatabase.CreateAsync();
        var admin = db.ConnectionString("ctrack_admin");
        foreach (var table in new[] { "communities", "community_members", "community_invites", "ocr_agents", "ocr_agent_pairings", "user_preferences" })
        {
            var ex = await Assert.ThrowsAsync<PostgresException>(() => Q.Scalar<long>(admin, null, $"select count(*) from app.{table}"));
            Assert.Equal("42501", ex.SqlState);
        }
    }

    [Theory]
    [InlineData("""{"store":"MERCATOR D.D.","date":"2026-12-20","currency":"EUR","total":5.17,"lines":[{"text":"MLEKO 3,5% 1L","qty":2,"total":2.58},{"text":"KRUH","qty":1,"total":2.59}]}""")]
    [InlineData("""Here you go: ```json {"store":"MERCATOR D.D.","date":"20.12.2026","currency":"€","total":"5,17","lines":[{"text":"MLEKO 3,5% 1L","qty":2,"total":"2,58"},{"text":"KRUH","total":2.59}]} ```""")]
    public void Model_answers_are_parsed_into_minor_units(string content)
    {
        var r = LlamaReceiptModel.Parse(content);
        Assert.Equal("MERCATOR D.D.", r.Store);
        Assert.Equal(new DateOnly(2026, 12, 20), r.PurchasedOn);
        Assert.Equal("EUR", r.Currency);
        Assert.Equal(517, r.TotalMinor);
        Assert.Equal(new[] { new ResultLine("MLEKO 3,5% 1L", 2m, 258), new ResultLine("KRUH", 1m, 259) }, r.Lines);
    }

    [Theory]
    [InlineData("image/heif")]
    public void Unsupported_formats_are_refused_with_a_reason(string contentType) =>
        Assert.Contains("not supported", Assert.Throws<NotSupportedException>(() => ImagePrep.Prepare([1, 2, 3], contentType, 1280)).Message);

    [Fact]
    public void Agent_log_writes_daily_files_and_keeps_two_weeks()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ctrack-log-" + Guid.NewGuid().ToString("N"));
        var day = new DateTime(2026, 12, 1, 9, 0, 0);
        var console = new StringWriter();
        using (var log = new AgentLog(console, dir, () => day))
        {
            for (var i = 0; i < 20; i++) { log.WriteLine($"line {i}"); day = day.AddDays(1); }
            log.Write("partial ");
            log.Write("line\n");
        }
        var files = Directory.GetFiles(dir, "agent-*.log").Select(Path.GetFileName).Order().ToList();
        Assert.Equal(AgentLog.KeepDays, files.Count);
        Assert.Equal("agent-2026-12-21.log", files[^1]);
        Assert.Contains("2026-12-21 09:00:00 partial line", File.ReadAllText(Path.Combine(dir, files[^1])));
        Assert.Contains("line 19", console.ToString());
        Directory.Delete(dir, true);
    }

    [Fact]
    public async Task Agent_keeps_retrying_when_the_server_is_unreachable()
    {
        var log = new StringWriter();
        var config = TempConfig();
        var runner = new AgentRunner(CtrackClient.For("http://127.0.0.1:9", "ctra_test"), new FakeHost(), config, log);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await runner.RunAsync(cts.Token); // must return quietly when stopped, not throw
        Assert.Equal("offline", runner.Connection);
        Assert.Contains("server not reachable", log.ToString());
    }

    [Fact]
    public void Malformed_and_oversized_photos_are_refused_without_decoding()
    {
        // Garbage, a truncated PNG, and a PNG whose header claims 50,000 x 50,000 pixels (a decompression bomb).
        Assert.Throws<FormatException>(() => ImagePrep.Prepare([1, 2, 3, 4, 5, 6, 7, 8], "image/png", 1280));

        using var image = new Mat(30, 40, MatType.CV_8UC3, Scalar.White);
        var png = image.ToBytes(".png");
        Assert.Throws<FormatException>(() => ImagePrep.Prepare(png[..40], "image/png", 1280));

        var bomb = (byte[])png.Clone();
        // IHDR data starts at byte 16: width, height (big-endian), then the chunk's CRC over type + data at 29.
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bomb.AsSpan(16), 50_000);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bomb.AsSpan(20), 50_000);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bomb.AsSpan(29), Crc32(bomb.AsSpan(12, 17)));
        var ex = Assert.Throws<NotSupportedException>(() => ImagePrep.Prepare(bomb, "image/png", 1280));
        Assert.Contains("too large", ex.Message);
    }

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }

    internal static async Task<(Guid Id, string Reader)> UploadAsync(ApiFactory api, Guid user, byte[]? bytes = null)
    {
        if (bytes is null)
        {
            using var image = new Mat(60, 40, MatType.CV_8UC3, Scalar.White);
            bytes = image.ToBytes(".jpg");
        }
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        var response = await api.As(user).PostAsync("/api/receipts/scans", new MultipartFormDataContent { { content, "file", "r.jpg" } });
        var body = await response.JsonAsync();
        return (body.Id(), body.GetProperty("reader").GetString()!);
    }

    private static AgentConfig TempConfig() => AgentConfig.Load(Path.Combine(Path.GetTempPath(), $"agent-{Guid.NewGuid():N}.json"));

    internal sealed class FakeHost(IReceiptModel? model = null) : IModelHost
    {
        public IReceiptModel Model { get; } = model ?? new FakeModel();
        public string ModelName => "fake-model";
        public bool IsRunning => true;
        public int Applied { get; private set; }
        public (int? Threads, int? Context) Last { get; private set; }
        public Task ApplyAsync(int? threads, int? contextSize, CancellationToken ct) { Applied++; Last = (threads, contextSize); return Task.CompletedTask; }
        public Task EnsureRunningAsync(CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeModel : IReceiptModel
    {
        public Task<ReceiptResult> ReadAsync(byte[] jpeg, string? text, CancellationToken ct) =>
            Task.FromResult(new ReceiptResult("Mercator", new DateOnly(2026, 12, 20), 259, "EUR", [new ResultLine("KRUH BELI", 1, 259)]));
        public Task<DateOnly?> ReadDateAsync(byte[] jpeg, CancellationToken ct) => Task.FromResult<DateOnly?>(null);
    }
}
