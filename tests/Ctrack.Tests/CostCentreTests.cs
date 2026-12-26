using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;

namespace Ctrack.Tests;

/// <summary>Cost centres (docs/cost-centres.md): what the household costs, whoever paid, with the money left where it is.</summary>
public sealed class CostCentreTests
{
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);

    private sealed record House(ApiFactory Api, HttpClient A, HttpClient B, HttpClient E, Guid Ana, Guid Bor, Guid Home, Guid Anas, Guid Bors, Guid Centre) : IAsyncDisposable
    {
        public string Super => Api.Db.ConnectionString("super");
        public ValueTask DisposeAsync() => Api.DisposeAsync();
    }

    /// <summary>Ana and Bor live together, each pays from an account of their own; Eva only looks on.</summary>
    private static async Task<House> SetUpAsync()
    {
        var api = new ApiFactory(await TestDatabase.CreateAsync());
        var (ana, bor, eva) = (await api.UserAsync("ana"), await api.UserAsync("bor"), await api.UserAsync("eva"));
        var (a, b, e) = (api.As(ana), api.As(bor), api.As(eva));
        var home = (await a.PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        await Q.Exec(api.Db.ConnectionString("super"), null, $"insert into app.community_members (community_id, user_id, role) values ('{home}', '{bor}', 'member'), ('{home}', '{eva}', 'viewer')");
        var anas = (await a.PostJsonAsync("/api/accounts", new { name = "Ana's", currency = "EUR", openingMinor = 100_000 })).Id();
        var bors = (await b.PostJsonAsync("/api/accounts", new { name = "Bor's", currency = "EUR", openingMinor = 100_000 })).Id();
        var centre = (await a.PostJsonAsync("/api/cost-centres", new { name = "Household", currency = "EUR", communityId = home })).Id();
        return new(api, a, b, e, ana, bor, home, anas, bors, centre);
    }

    private static async Task<Guid> PayAsync(HttpClient c, Guid account, long minor, DateOnly? on = null, string kind = "expense", string payee = "Shop", string visibility = "account")
    {
        var id = Guid.NewGuid();
        await c.PostJsonAsync("/api/entries", new { id, accountId = account, kind, occurredOn = $"{on ?? Today:yyyy-MM-dd}", amountMinor = minor, payee, visibility, refund = kind == "income" });
        return id;
    }
    private static async Task<HttpStatusCode> PartsAsync(HttpClient c, Guid entry, params (Guid Centre, long? Minor)[] parts) =>
        (await c.PutAsJsonAsync($"/api/entries/{entry}/cost-centres", new { parts = parts.Select(p => new { centreId = p.Centre, amountMinor = p.Minor }) })).StatusCode;
    private static Task<JsonElement> LookAsync(HttpClient c, Guid centre, string more = "") => c.GetJsonAsync($"/api/cost-centres/{centre}?months=1{more}");
    private static async Task<long> TotalAsync(HttpClient c, Guid centre, string more = "") => (await LookAsync(c, centre, more)).GetProperty("totalMinor").GetInt64();

    [Fact]
    public async Task An_entry_and_what_it_was_for_are_saved_together_and_an_old_form_changes_nothing()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var h = await SetUpAsync();
        var hobby = (await h.A.PostJsonAsync("/api/cost-centres", new { name = "Hobby", currency = "EUR" })).Id();
        var project = (await h.A.PostJsonAsync("/api/projects", new { name = "Garden", currency = "EUR" })).Id();
        async Task<JsonElement> NowAsync(Guid e) => (await h.A.GetJsonAsync($"/api/accounts/{h.Anas}/entries")).EnumerateArray().Single(x => x.Id() == e);
        async Task<string> PartsOfAsync(Guid e) => string.Join(", ", (await h.A.GetJsonAsync($"/api/entries/{e}/cost-centres")).EnumerateArray().Select(p => p.GetProperty("amountMinor").ToString()));

        // A new one, sent twice after a lost answer.
        var id = Guid.NewGuid();
        object New(long part) => new { id, accountId = h.Anas, kind = "expense", occurredOn = $"{Today:yyyy-MM-dd}", amountMinor = 101, payee = "Shop", visibility = "account", costCentres = new[] { new { centreId = hobby, amountMinor = part } }, project = new { projectId = project } };
        Assert.Equal(HttpStatusCode.BadRequest, (await h.A.PostAsJsonAsync("/api/entries", New(102))).StatusCode); // the parts are too much: no entry either
        Assert.DoesNotContain((await h.A.GetJsonAsync($"/api/accounts/{h.Anas}/entries")).EnumerateArray(), x => x.Id() == id);
        for (var i = 0; i < 2; i++) await h.A.PostJsonAsync("/api/entries", New(100));
        Assert.Equal("100", await PartsOfAsync(id));
        Assert.Equal(101, (await h.A.GetJsonAsync($"/api/projects/{project}")).GetProperty("project").GetProperty("spentMinor").GetInt64());

        // Two forms opened on the same state; the second one is refused as a whole.
        var seen = (await NowAsync(id)).GetProperty("changedAt").GetString();
        Task<HttpResponseMessage> SaveAsync(long amount, string? note, object? costCentres, string? changedAt) => h.A.PutAsJsonAsync($"/api/entries/{id}",
            new { occurredOn = $"{Today:yyyy-MM-dd}", amountMinor = amount, payee = "Shop", note, costCentres, changedAt });
        Assert.Equal(HttpStatusCode.NoContent, (await SaveAsync(50, null, new[] { new { centreId = hobby, amountMinor = 50 } }, seen)).StatusCode); // both smaller, in one step
        Assert.Equal(HttpStatusCode.Conflict, (await SaveAsync(101, "old", Array.Empty<object>(), seen)).StatusCode);
        Assert.Equal((50L, "50", JsonValueKind.Null), ((await NowAsync(id)).GetProperty("amountMinor").GetInt64(), await PartsOfAsync(id), (await NowAsync(id)).GetProperty("details").GetProperty("note").ValueKind));

        // Another payee or note alone makes a new state too. Parts that don't fit leave the amount as it was.
        seen = (await NowAsync(id)).GetProperty("changedAt").GetString();
        Assert.Equal(HttpStatusCode.BadRequest, (await SaveAsync(40, null, null, seen)).StatusCode);
        Assert.Equal(50, (await NowAsync(id)).GetProperty("amountMinor").GetInt64());
        Assert.Equal(HttpStatusCode.NoContent, (await SaveAsync(50, "note", null, seen)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await SaveAsync(50, "other", null, seen)).StatusCode);
        Assert.Equal("50", await PartsOfAsync(id)); // not said, so not touched
        Assert.Equal(HttpStatusCode.NoContent, (await SaveAsync(60, "a page from before", null, null)).StatusCode);

        // Somebody else on the account isn't told when; an entry that isn't one's own is not found, as before.
        var bors = await PayAsync(h.B, h.Bors, 100);
        Assert.Equal(HttpStatusCode.NotFound, (await h.A.PutAsJsonAsync($"/api/entries/{bors}", new { occurredOn = $"{Today:yyyy-MM-dd}", amountMinor = 1, changedAt = seen })).StatusCode);
    }

    [Fact]
    public async Task What_something_costs_is_counted_once_whoever_paid_and_no_money_moves()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var h = await SetUpAsync();
        var private_ = (await h.A.PostJsonAsync("/api/cost-centres", new { name = "Hobby", currency = "EUR" })).Id();
        var shop = await PayAsync(h.A, h.Anas, 10_000);
        var power = await PayAsync(h.B, h.Bors, 6_000);
        var back = await PayAsync(h.B, h.Bors, 500, kind: "income");
        // One payment as a whole, one receipt split between two, money back, and one dated ahead.
        Assert.Equal(HttpStatusCode.NoContent, await PartsAsync(h.A, shop, (h.Centre, 7_000), (private_, 3_000)));
        Assert.Equal(HttpStatusCode.NoContent, await PartsAsync(h.B, power, (h.Centre, null)));
        Assert.Equal(HttpStatusCode.NoContent, await PartsAsync(h.B, back, (h.Centre, null)));
        var ahead = await PayAsync(h.B, h.Bors, 900, Today.AddMonths(1));
        await PartsAsync(h.B, ahead, (h.Centre, null));
        var all = await LookAsync(h.A, h.Centre);
        Assert.Equal(12_500, all.GetProperty("totalMinor").GetInt64());
        Assert.Equal([7_000, 5_500], all.GetProperty("people").EnumerateArray().Select(p => p.GetProperty("minor").GetInt64()));
        Assert.Equal(3_000, await TotalAsync(h.A, private_));
        Assert.Equal(12_500, all.GetProperty("months").EnumerateArray().Last().GetProperty("minor").GetInt64());
        Assert.Equal(12, all.GetProperty("months").GetArrayLength());
        Assert.Equal(12_500, (await h.B.GetJsonAsync("/api/cost-centres"))[0].GetProperty("monthMinor").GetInt64());
        // Next month's payment is there to see and counts when its day comes.
        var next = await LookAsync(h.A, h.Centre, $"&month={Today.AddMonths(1):yyyy-MM-dd}");
        Assert.Equal((0L, true), (next.GetProperty("totalMinor").GetInt64(), next.GetProperty("entries")[0].GetProperty("ahead").GetBoolean()));
        Assert.Equal(90_000, (await h.A.GetJsonAsync("/api/accounts"))[0].GetProperty("balanceMinor").GetInt64()); // it left the account once

        // Never more than was paid, also when the payment is changed. "All of it" follows the payment.
        Assert.Equal(HttpStatusCode.BadRequest, await PartsAsync(h.A, shop, (h.Centre, 7_000), (private_, 3_001)));
        Assert.Equal(HttpStatusCode.BadRequest, await PartsAsync(h.A, shop, (h.Centre, null), (private_, 1)));
        Assert.Equal(HttpStatusCode.BadRequest, await PartsAsync(h.A, shop, (h.Centre, 0)));
        Assert.Equal(12_500, await TotalAsync(h.A, h.Centre));
        async Task<HttpResponseMessage> ChangeAsync(HttpClient c, Guid entry, long minor) => await c.PutAsJsonAsync($"/api/entries/{entry}", new { occurredOn = $"{Today:yyyy-MM-dd}", amountMinor = minor });
        var refused = await ChangeAsync(h.A, shop, 9_000);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("exceed the amount", await refused.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NoContent, (await ChangeAsync(h.B, power, 6_100)).StatusCode);
        Assert.Equal(12_600, await TotalAsync(h.A, h.Centre));

        // Not a transfer, not another currency, and the currency stays while something counts.
        var savings = (await h.A.PostJsonAsync("/api/accounts", new { name = "Savings", currency = "EUR" })).Id();
        var moved = Guid.NewGuid();
        await h.A.PostJsonAsync("/api/entries", new { id = moved, accountId = h.Anas, toAccountId = savings, kind = "transfer", occurredOn = $"{Today:yyyy-MM-dd}", amountMinor = 100 });
        Assert.Equal(HttpStatusCode.BadRequest, await PartsAsync(h.A, moved, (h.Centre, null)));
        var dollars = (await h.A.PostJsonAsync("/api/cost-centres", new { name = "Trip", currency = "USD" })).Id();
        Assert.Equal(HttpStatusCode.BadRequest, await PartsAsync(h.A, shop, (dollars, null)));
        Assert.Equal(HttpStatusCode.BadRequest, (await h.A.PutAsJsonAsync($"/api/cost-centres/{h.Centre}", new { name = "Household", currency = "USD", communityId = h.Home })).StatusCode);

        // Several at once from what counts nowhere yet; deleting the cost centre leaves the payments.
        var (x, y) = (await PayAsync(h.A, h.Anas, 100), await PayAsync(h.A, h.Anas, 200));
        Assert.Equal(new[] { x, y }.Order(), (await h.A.GetJsonAsync($"/api/cost-centres/{h.Centre}/candidates")).EnumerateArray().Select(r => r.Id()).Order());
        Assert.Equal(HttpStatusCode.NoContent, (await h.A.PostAsJsonAsync($"/api/cost-centres/{h.Centre}/entries", new { entryIds = new[] { x, y } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await h.A.PostAsJsonAsync($"/api/cost-centres/{private_}/entries", new { entryIds = new[] { x } })).StatusCode); // it would count twice
        Assert.Equal(12_900, await TotalAsync(h.A, h.Centre));
        Assert.Equal(HttpStatusCode.NoContent, (await h.A.DeleteAsync($"/api/entries/{x}")).StatusCode);
        Assert.Equal(12_800, await TotalAsync(h.A, h.Centre));
        var before = await Q.Scalar<long>(h.Super, null, "select count(*) from app.entries");
        Assert.Equal(HttpStatusCode.NoContent, (await h.A.DeleteAsync($"/api/cost-centres/{h.Centre}")).StatusCode);
        Assert.Equal(before, await Q.Scalar<long>(h.Super, null, "select count(*) from app.entries"));
    }

    [Fact]
    public async Task Two_parts_saved_at_once_are_not_more_than_the_payment()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var h = await SetUpAsync();
        var other = (await h.A.PostJsonAsync("/api/cost-centres", new { name = "Other", currency = "EUR" })).Id();
        var entry = await PayAsync(h.A, h.Anas, 1_000);
        var app = h.Api.Db.ConnectionString("ctrack_app");
        await Task.WhenAll(new[] { h.Centre, other }.Select(async c =>
        {
            try { await Q.Exec(app, h.Ana, $"insert into app.cost_centre_entries (entry_id, centre_id, amount_minor) values ('{entry}', '{c}', 800)"); }
            catch (PostgresException e) { Assert.Equal("23514", e.SqlState); }
        }));
        Assert.Equal(800L, await Q.Scalar<long>(h.Super, null, "select sum(amount_minor)::bigint from app.cost_centre_entries"));
    }

    [Fact]
    public async Task Others_see_date_amount_and_who_paid_and_the_rest_only_if_they_could_anyway()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var h = await SetUpAsync();
        var gift = await PayAsync(h.A, h.Anas, 5_000, payee: "SecretShop");
        await PartsAsync(h.A, gift, (h.Centre, 2_000));
        var seen = (await LookAsync(h.B, h.Centre)).GetRawText();
        Assert.DoesNotContain("SecretShop", seen);
        Assert.DoesNotContain("Ana's", seen);
        Assert.DoesNotContain(":5000", seen); // nor that it is a part of something bigger
        var row = (await LookAsync(h.B, h.Centre)).GetProperty("entries")[0];
        Assert.Equal((2_000L, "ana", false, true), (row.GetProperty("minor").GetInt64(), row.GetProperty("paidBy").GetString(), row.GetProperty("part").GetBoolean(), row.GetProperty("detailsHidden").GetBoolean()));
        Assert.True((await LookAsync(h.A, h.Centre)).GetProperty("entries")[0].GetProperty("part").GetBoolean());

        // Who only looks on changes nothing; nobody counts somebody else's payment; a stranger sees nothing.
        var evas = (await h.E.PostJsonAsync("/api/accounts", new { name = "Eva's", currency = "EUR" })).Id();
        var hers = await PayAsync(h.E, evas, 100);
        Assert.Equal(2_000, await TotalAsync(h.E, h.Centre));
        Assert.Equal(HttpStatusCode.Forbidden, await PartsAsync(h.E, hers, (h.Centre, null)));
        Assert.Equal(HttpStatusCode.NotFound, (await h.E.DeleteAsync($"/api/cost-centres/{h.Centre}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, await PartsAsync(h.B, gift, (h.Centre, 1)));
        await h.A.PostJsonAsync($"/api/accounts/{h.Anas}/members", new { email = "bor@example.com", role = "manager" });
        var plain = await PayAsync(h.A, h.Anas, 700);
        Assert.Equal(HttpStatusCode.Forbidden, await PartsAsync(h.B, plain, (h.Centre, null)));
        var mine = (await h.B.PostJsonAsync("/api/cost-centres", new { name = "Bor's own", currency = "EUR" })).Id();
        Assert.Equal(HttpStatusCode.NotFound, (await h.A.GetAsync($"/api/cost-centres/{mine}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, await PartsAsync(h.A, plain, (mine, null)));
        Assert.Single((await h.A.GetJsonAsync("/api/cost-centres")).EnumerateArray());

        foreach (var role in new[] { "ctrack_admin", "ctrack_worker" })
            foreach (var sql in new[] { "select * from app.cost_centres", "select * from app.cost_centre_entries", $"select * from app.cost_centre_spending('{h.Centre}', '2020-01-01', '2030-01-01')" })
                Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(h.Api.Db.ConnectionString(role), null, sql))).SqlState);

        // Handed over to the household it stays when its maker leaves; what they paid still counts.
        Assert.Equal(HttpStatusCode.NoContent, (await h.A.PostAsJsonAsync($"/api/communities/{h.Home}/hand-over", new { kind = "cost-centre", recordId = h.Centre })).StatusCode);
        Assert.True((await LookAsync(h.B, h.Centre)).GetProperty("centre").GetProperty("communityOwned").GetBoolean());
        await Q.Exec(h.Super, null, $"delete from app.community_members where user_id = '{h.Bor}'");
        Assert.Equal(HttpStatusCode.NotFound, (await h.B.GetAsync($"/api/cost-centres/{h.Centre}")).StatusCode);
    }
}
