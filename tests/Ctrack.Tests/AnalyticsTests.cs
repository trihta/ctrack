using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ctrack.Api;

namespace Ctrack.Tests;

/// <summary>Analytics (docs/analytics.md): the same figures as elsewhere, only what one may see, and nothing of the question ever runs as SQL.</summary>
public sealed class AnalyticsTests
{
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);
    private static string Day(int back) => $"{Today.AddDays(-back):yyyy-MM-dd}";

    private static async Task<Guid> PayAsync(HttpClient c, Guid account, long minor, string? payee, int back = 1, string kind = "expense", Guid? category = null, string visibility = "account", bool refund = false)
    {
        var id = Guid.NewGuid();
        await c.PostJsonAsync("/api/entries", new { id, accountId = account, kind, occurredOn = Day(back), amountMinor = minor, payee, categoryId = category, visibility, refund });
        return id;
    }
    private static object Question(string by = "category", object[]? filters = null, string? compare = null, int from = 40, int to = 0, string step = "day") => new { from = Day(from), to = Day(to), step, by, compare, filters = filters ?? [] };
    private static async Task<JsonElement> AskAsync(HttpClient c, object question)
    {
        var r = await c.PostAsJsonAsync("/api/analytics", question);
        Assert.True(r.StatusCode == HttpStatusCode.OK, await r.Content.ReadAsStringAsync());
        return await r.Content.ReadFromJsonAsync<JsonElement>();
    }
    private static long Spent(JsonElement a) => a.GetProperty("totals").GetProperty("expenseMinor").GetInt64();
    private static string Groups(JsonElement a, string kind = "expense") => string.Join(", ", a.GetProperty("groups").EnumerateArray().Where(g => g.GetProperty("kind").GetString() == kind)
        .Select(g => $"{(g.GetProperty("hidden").GetBoolean() ? "(hidden)" : g.GetProperty("name").GetString() ?? "-")} {g.GetProperty("minor").GetInt64()}"));

    [Fact]
    public async Task The_figures_are_those_of_the_ledger_whatever_one_asks_for()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var a = api.As(await api.UserAsync("ana"));
        var main = (await a.PostJsonAsync("/api/accounts", new { name = "Everyday", currency = "EUR", openingMinor = 100_000 })).Id();
        var savings = (await a.PostJsonAsync("/api/accounts", new { name = "Savings", currency = "EUR" })).Id();
        var food = (await a.PostJsonAsync("/api/categories", new { name = "Živila" })).Id();
        await PayAsync(a, main, 5_000, "Lipa", 1, category: food);
        await PayAsync(a, main, 3_000, "LIPA", 2, category: food);
        await PayAsync(a, main, 1_000, "Lipa", 3, "income", food, refund: true);
        await PayAsync(a, main, 2_000, "100% Kino", 4);
        await PayAsync(a, main, 90_000, "Work", 5, "income");
        await PayAsync(a, main, 700, "Lipa", 45, category: food); // before the period
        await a.PostJsonAsync("/api/entries", new { id = Guid.NewGuid(), accountId = main, toAccountId = savings, kind = "transfer", occurredOn = Day(1), amountMinor = 4_000 });

        var all = await AskAsync(a, Question());
        Assert.Equal((9_000L, 90_000L), (Spent(all), all.GetProperty("totals").GetProperty("incomeMinor").GetInt64()));
        Assert.Equal("Živila 7000, - 2000", Groups(all));
        Assert.Equal(5, all.GetProperty("entries").GetArrayLength());
        Assert.Equal(9_000L, all.GetProperty("series").EnumerateArray().Sum(s => s.GetProperty("expenseMinor").GetInt64()));
        Assert.Contains(" 7000", Groups(await AskAsync(a, Question("shop"))), StringComparison.Ordinal); // written in two ways, one shop

        async Task<long> FilteredAsync(params object[] filters) => Spent(await AskAsync(a, Question(filters: filters)));
        Assert.Equal(7_000, await FilteredAsync(new { field = "shop", values = new[] { "lipa" } }));
        Assert.Equal(2_000, await FilteredAsync(new { field = "shop", values = new[] { "Lipa" }, not = true }));
        Assert.Equal(9_000, await FilteredAsync(new { field = "category", values = new[] { "živila" }, none = true }));
        Assert.Equal(7_000, await FilteredAsync(new { field = "text", values = new[] { "ŽIVILA" } }));
        Assert.Equal(2_000, await FilteredAsync(new { field = "category", none = true }));
        Assert.Equal(5_000, await FilteredAsync(new { field = "amount", op = ">", minor = 3_000 }));
        Assert.Equal(8_000, await FilteredAsync(new { field = "amount", op = ">=", minor = 3_000 }));
        Assert.Equal(2_000, await FilteredAsync(new { field = "text", values = new[] { "KINO", "100%" } }));
        Assert.Equal(0, await FilteredAsync(new { field = "text", values = new[] { "%" } }, new { field = "shop", values = new[] { "Lipa" } }));
        Assert.Equal(0, await FilteredAsync(new { field = "kind", values = new[] { "income" } }));

        // The days right before, as many as there are in the period.
        var before = (await AskAsync(a, Question(compare: "previous"))).GetProperty("before");
        Assert.Equal(700, before.GetProperty("totals").GetProperty("expenseMinor").GetInt64());
        // What is exported is what was asked for.
        var ids = await (await a.PostAsJsonAsync("/api/analytics/entries", Question(filters: [new { field = "shop", values = new[] { "Lipa" } }]))).Content.ReadFromJsonAsync<Guid[]>();
        Assert.Equal(3, ids!.Length);
    }

    [Fact]
    public async Task A_question_is_checked_and_its_words_are_only_words()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var a = api.As(await api.UserAsync("ana"));
        var main = (await a.PostJsonAsync("/api/accounts", new { name = "Everyday", currency = "EUR" })).Id();
        const string Nasty = "x') or true; drop table app.entries; --";
        await PayAsync(a, main, 1_200, Nasty);
        await PayAsync(a, main, 300, "Shop");
        foreach (var field in new[] { "shop", "text" }) Assert.Equal(1_200, Spent(await AskAsync(a, Question(filters: [new { field, values = new[] { Nasty } }]))));
        foreach (var value in new[] { "' or '1'='1", "%", "_", "\\", "$1", "@from", "{0}" }) Assert.Equal(0, Spent(await AskAsync(a, Question(filters: [new { field = "shop", values = new[] { value } }]))));

        object[] wrong =
        [
            Question("id"), Question("category from rows; drop table app.entries; --"), Question(step: "hour"), Question(step: "day'"), Question(compare: "x"), Question(from: 0, to: 5), Question(from: 2_000),
            Question(filters: [new { field = "owner_id", values = new[] { "x" } }]), Question(filters: [new { field = "amount", op = "> 0 or 1 =", minor = 1 }]), Question(filters: [new { field = "amount", op = ">", minor = -1 }]),
            Question(filters: [new { field = "amount", op = ">" }]), Question(filters: [new { field = "shop" }]), Question(filters: [new { field = "shop", values = new[] { new string('x', 301) } }]),
            Question(filters: [new { field = "shop", values = new string?[] { null } }]), Question(filters: [.. Enumerable.Repeat((object)new { field = "shop", none = true }, 21)]), Question(filters: [null!]),
        ];
        foreach (var question in wrong)
            foreach (var url in new[] { "/api/analytics", "/api/analytics/entries" })
                Assert.True((await a.PostAsJsonAsync(url, question)).StatusCode == HttpStatusCode.BadRequest, JsonSerializer.Serialize(question));
        Assert.Equal(1_500, Spent(await AskAsync(a, Question())));
    }

    [Fact]
    public async Task Everybody_sees_only_their_part_and_cost_centres_say_the_same_as_their_page()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var (ana, bor) = (await api.UserAsync("ana"), await api.UserAsync("bor"));
        var (a, b, stranger) = (api.As(ana), api.As(bor), api.As(await api.UserAsync("eva")));
        var super = api.Db.ConnectionString("super");
        var home = (await a.PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        await Q.Exec(super, null, $"insert into app.community_members (community_id, user_id, role) values ('{home}', '{bor}', 'member')");
        var shared = (await a.PostJsonAsync("/api/accounts", new { name = "Shared", currency = "EUR" })).Id();
        await Q.Exec(super, null, $"insert into app.account_members (account_id, user_id, role) values ('{shared}', '{bor}', 'contributor')");
        var own = (await b.PostJsonAsync("/api/accounts", new { name = "Bor's own", currency = "EUR" })).Id();
        var centre = (await a.PostJsonAsync("/api/cost-centres", new { name = "Household", currency = "EUR", communityId = home })).Id();
        var gift = await PayAsync(a, shared, 4_000, "Secret jeweller", visibility: "amount_only");
        var shop = await PayAsync(a, shared, 10_000, "Lipa");
        var power = await PayAsync(b, own, 6_000, "Power company");
        async Task PartAsync(HttpClient c, Guid entry, long? minor) => Assert.Equal(HttpStatusCode.NoContent, (await c.PutAsJsonAsync($"/api/entries/{entry}/cost-centres", new { parts = new[] { new { centreId = centre, amountMinor = minor } } })).StatusCode);
        await PartAsync(a, shop, 7_000);
        await PartAsync(b, power, null);

        // Bor: the amount of the gift, but not for what, however he asks.
        var his = await AskAsync(b, Question("shop"));
        Assert.Equal("Lipa 10000, Power company 6000, (hidden) 4000", Groups(his));
        Assert.DoesNotContain("jeweller", his.GetRawText());
        Assert.DoesNotContain("jeweller", await b.GetStringAsync("/api/analytics/names"));
        foreach (var filter in new object[] { new { field = "shop", values = new[] { "Secret jeweller" } }, new { field = "text", values = new[] { "jeweller" } }, new { field = "category", none = true } })
            Assert.DoesNotContain("4000", Groups(await AskAsync(b, Question("shop", [filter]))));
        Assert.Equal(4_000, Spent(await AskAsync(b, Question(filters: [new { field = "details", values = new[] { "hidden" } }]))));
        // Ana doesn't see Bor's account at all.
        Assert.Equal("Lipa 10000, Secret jeweller 4000", Groups(await AskAsync(a, Question("shop"))));

        // By cost centre: for both what its page says, also what was paid from an account one doesn't see, and the rest once.
        foreach (var who in new[] { a, b })
        {
            var by = await AskAsync(who, Question("centre", [new { field = "centre", values = new[] { "household" } }]));
            Assert.Equal((13_000L, "Household 13000"), (Spent(by), Groups(by)));
        }
        Assert.Equal("Household 13000, - 7000", Groups(await AskAsync(a, Question("centre"))));
        var ids = await (await a.PostAsJsonAsync("/api/analytics/entries", Question("centre", [new { field = "centre", values = new[] { "Household" } }]))).Content.ReadFromJsonAsync<Guid[]>();
        Assert.Equal([shop], ids!); // not Bor's

        var nothing = await AskAsync(stranger, Question());
        Assert.Equal((0L, 0, 0), (Spent(nothing), nothing.GetProperty("groups").GetArrayLength(), nothing.GetProperty("entries").GetArrayLength()));
        Assert.DoesNotContain("Lipa", await stranger.GetStringAsync("/api/analytics/names"));
        Assert.NotEqual(gift, shop);
    }

    [Fact]
    public async Task Saved_views_are_ones_own()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var (ana, bor) = (await api.UserAsync("ana"), await api.UserAsync("bor"));
        var (a, b) = (api.As(ana), api.As(bor));
        async Task<HttpStatusCode> SaveAsync(HttpClient c, string? name, object query) => (await c.PostAsJsonAsync("/api/analytics/views", new { name, query })).StatusCode;
        Assert.Equal(HttpStatusCode.OK, await SaveAsync(a, "Food", new { by = "shop" }));
        Assert.Equal(HttpStatusCode.OK, await SaveAsync(a, " food ", new { by = "person" }));
        Assert.Equal(HttpStatusCode.OK, await SaveAsync(b, "Food", new { by = "account" }));
        foreach (var (name, query) in new (string?, object)[] { ("", new { }), (null, new { }), ("x", "text"), ("x", new { a = new string('x', 16_000) }), (new string('x', 101), new { }) }) Assert.Equal(HttpStatusCode.BadRequest, await SaveAsync(a, name, query));
        var view = Assert.Single((await a.GetJsonAsync("/api/analytics/views")).EnumerateArray());
        Assert.Equal(("food", "person"), (view.GetProperty("name").GetString(), view.GetProperty("query").GetProperty("by").GetString()));
        Assert.Equal(HttpStatusCode.NotFound, (await b.DeleteAsync($"/api/analytics/views/{view.Id()}")).StatusCode);
        foreach (var role in new[] { "ctrack_admin", "ctrack_worker" }) await Assert.ThrowsAsync<Npgsql.PostgresException>(() => Q.Exec(api.Db.ConnectionString(role), null, "select * from app.analytics_views"));
        await Q.Exec(api.Db.ConnectionString("ctrack_app"), ana, "select app.reset_my_data()");
        Assert.Equal((0, 1), ((await a.GetJsonAsync("/api/analytics/views")).GetArrayLength(), (await b.GetJsonAsync("/api/analytics/views")).GetArrayLength()));
    }

    [Theory]
    [InlineData("2026-01-01", "2026-12-25", "previous", "2025-01-01", "2025-12-25")]
    [InlineData("2026-10-01", "2026-12-31", "previous", "2026-07-01", "2026-09-30")]
    [InlineData("2026-03-01", "2026-03-31", "previous", "2026-02-01", "2026-02-28")]
    [InlineData("2026-03-10", "2026-03-16", "previous", "2026-03-03", "2026-03-09")]
    [InlineData("2026-03-01", "2026-03-10", "previous", "2026-02-19", "2026-02-28")] // over, and not whole months: ten days before ten days
    [InlineData("2026-03-01", "2026-03-30", "previous", "2026-01-30", "2026-02-28")]
    [InlineData("2024-02-01", "2024-02-29", "year", "2023-02-01", "2023-02-28")]
    [InlineData("2025-02-01", "2025-02-28", "year", "2024-02-01", "2024-02-29")]
    public void The_period_before_is_as_long(string from, string to, string compare, string wasFrom, string wasTo) =>
        Assert.Equal((DateOnly.Parse(wasFrom), DateOnly.Parse(wasTo)), AnalyticsEndpoints.Before(DateOnly.Parse(from), DateOnly.Parse(to), compare, new(2026, 12, 25)));
}
