using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Ctrack.Tests;

/// <summary>What testing by hand brought up: accounts and assets out of use, stock used in part, notes on purchase lists.</summary>
public sealed class TestingFixTests
{
    private static readonly string Today = $"{DateTime.UtcNow:yyyy-MM-dd}";
    private static object Entry(Guid account, long minor) => new { accountId = account, kind = "expense", occurredOn = Today, amountMinor = minor };
    private static async Task<HttpStatusCode> PutAsync(HttpClient c, string url, object body) => (await c.PutAsJsonAsync(url, body)).StatusCode;
    private static async Task<HttpStatusCode> PostAsync(HttpClient c, string url, object body) => (await c.PostAsJsonAsync(url, body)).StatusCode;
    private static async Task<HttpStatusCode> DeleteAsync(HttpClient c, string url) => (await c.DeleteAsync(url)).StatusCode;

    [Fact]
    public async Task An_inactive_account_keeps_its_history_and_gets_nothing_new()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var (ana, bor) = (await api.UserAsync("ana"), await api.UserAsync("bor"));
        var (a, b) = (api.As(ana), api.As(bor));
        var used = (await a.PostJsonAsync("/api/accounts", new { name = "Old", currency = "EUR" })).Id();
        var other = (await a.PostJsonAsync("/api/accounts", new { name = "New", currency = "EUR" })).Id();
        await a.PostJsonAsync("/api/entries", Entry(used, 500));
        await Q.Exec(api.Db.ConnectionString("super"), null, $"insert into app.account_members (account_id, user_id, role) values ('{used}', '{bor}', 'manager')");

        // The owner's alone, a manager's not.
        Assert.Equal(HttpStatusCode.NotFound, await PutAsync(b, $"/api/accounts/{used}/archived", new { archived = true }));
        Assert.Equal(HttpStatusCode.NotFound, await DeleteAsync(b, $"/api/accounts/{used}"));
        Assert.Equal(HttpStatusCode.NoContent, await PutAsync(a, $"/api/accounts/{used}/archived", new { archived = true }));
        Assert.Equal([other], (await a.GetJsonAsync("/api/accounts")).EnumerateArray().Select(x => x.Id()));
        Assert.Equal([used], (await a.GetJsonAsync("/api/accounts?archived=true")).EnumerateArray().Select(x => x.Id()));
        Assert.Single((await a.GetJsonAsync($"/api/accounts/{used}/entries")).EnumerateArray());
        Assert.Equal(HttpStatusCode.BadRequest, await PostAsync(a, "/api/entries", Entry(used, 100)));
        Assert.Equal(HttpStatusCode.BadRequest, await PostAsync(a, "/api/entries", new { accountId = other, toAccountId = used, kind = "transfer", occurredOn = Today, amountMinor = 100 }));
        Assert.Equal(HttpStatusCode.NoContent, await PutAsync(a, $"/api/accounts/{used}/archived", new { archived = false }));
        Assert.Equal(HttpStatusCode.Created, await PostAsync(a, "/api/entries", Entry(used, 100)));

        // Deleting is for one that was never used.
        Assert.Equal(HttpStatusCode.BadRequest, await DeleteAsync(a, $"/api/accounts/{used}"));
        Assert.Equal(HttpStatusCode.NoContent, await DeleteAsync(a, $"/api/accounts/{other}"));
        Assert.Equal([used], (await a.GetJsonAsync("/api/accounts")).EnumerateArray().Select(x => x.Id()));

        // A loan that is still owed is still a debt.
        var loan = (await a.PostJsonAsync("/api/accounts", new { name = "Loan", currency = "EUR", type = "loan", openingMinor = -1000 })).Id();
        Assert.Equal(HttpStatusCode.BadRequest, await PutAsync(a, $"/api/accounts/{loan}/archived", new { archived = true }));
    }

    [Fact]
    public async Task An_asset_can_be_retired_brought_back_and_deleted_by_its_owner()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var (ana, bor) = (await api.UserAsync("ana"), await api.UserAsync("bor"));
        var (a, b) = (api.As(ana), api.As(bor));
        var home = (await a.PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        await Q.Exec(api.Db.ConnectionString("super"), null, $"insert into app.community_members (community_id, user_id, role) values ('{home}', '{bor}', 'member')");
        var car = (await a.PostJsonAsync("/api/items", new { name = "Car", category = "Vehicles", currency = "EUR", purchaseMinor = 100_000, valuation = "manual", currentValueMinor = 80_000, communityId = home })).Id();
        Assert.Equal(HttpStatusCode.NoContent, await PostAsync(b, $"/api/items/{car}/sell", new { soldOn = Today, soldMinor = 70_000, status = "sold" }));
        var item = (await a.GetJsonAsync($"/api/items/{car}")).GetProperty("item");
        Assert.Equal(("sold", 70_000L, true), (item.GetProperty("status").GetString(), item.GetProperty("soldMinor").GetInt64(), item.GetProperty("canDelete").GetBoolean()));
        Assert.Equal(HttpStatusCode.NoContent, await PostAsync(a, $"/api/items/{car}/reactivate", new { }));
        Assert.Equal("active", (await a.GetJsonAsync($"/api/items/{car}")).GetProperty("item").GetProperty("status").GetString());
        Assert.False((await b.GetJsonAsync($"/api/items/{car}")).GetProperty("item").GetProperty("canDelete").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound, await DeleteAsync(b, $"/api/items/{car}"));
        Assert.Equal(HttpStatusCode.NoContent, await DeleteAsync(a, $"/api/items/{car}"));
        Assert.Equal(HttpStatusCode.NotFound, (await a.GetAsync($"/api/items/{car}")).StatusCode);
    }

    [Fact]
    public async Task Part_of_the_stock_is_used_and_what_is_gone_goes_on_the_list_once()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var (ana, bor) = (await api.UserAsync("ana"), await api.UserAsync("bor"));
        var (a, b) = (api.As(ana), api.As(bor));
        var milk = (await a.PostJsonAsync("/api/products", new { name = "Milk", unit = "pcs", trackMode = "stock" })).Id();
        await a.PostJsonAsync("/api/stock", new { productId = milk, qty = 3, bestBefore = "2030-02-01" });
        await a.PostJsonAsync("/api/stock", new { productId = milk, qty = 2, bestBefore = "2030-01-01" });
        async Task<decimal> UseAsync(object body) => (await a.PostJsonAsync($"/api/products/{milk}/use", body)).GetProperty("qtyLeft").GetDecimal();

        Assert.Equal(4, await UseAsync(new { qty = 1 }));
        // What expires first went first; the rest comes from the next package.
        Assert.Equal([1m, 3m], (await a.GetJsonAsync("/api/stock")).EnumerateArray().OrderBy(x => x.GetProperty("bestBefore").GetString()).Select(x => x.GetProperty("qtyLeft").GetDecimal()));
        Assert.Equal(2, await UseAsync(new { qty = 2, discard = true }));
        Assert.Equal(HttpStatusCode.BadRequest, await PostAsync(a, $"/api/products/{milk}/use", new { qty = 5 }));
        Assert.Equal(HttpStatusCode.BadRequest, await PostAsync(a, $"/api/products/{milk}/use", new { qty = 0 }));
        Assert.Equal(HttpStatusCode.NotFound, await PostAsync(b, $"/api/products/{milk}/use", new { qty = 1 }));
        Assert.Equal(1, await UseAsync(new { qty = 1, toList = true }));
        Assert.Equal(0, await UseAsync(new { qty = 1, toList = true }));
        var line = Assert.Single((await a.GetJsonAsync("/api/shopping")).EnumerateArray());
        Assert.Equal(milk, line.GetProperty("productId").GetGuid());

        // A note, and which item a line is, change by themselves; someone else's item can't be named.
        Assert.Equal(HttpStatusCode.NoContent, await PutAsync(a, $"/api/shopping/{line.Id()}", new { note = " the blue one " }));
        Assert.Equal(HttpStatusCode.NoContent, await PutAsync(a, $"/api/shopping/{line.Id()}", new { qty = 2 }));
        line = Assert.Single((await a.GetJsonAsync("/api/shopping")).EnumerateArray());
        Assert.Equal(("the blue one", 2m), (line.GetProperty("note").GetString(), line.GetProperty("qty").GetDecimal()));
        var bors = (await b.PostJsonAsync("/api/products", new { name = "Secret", unit = "pcs", trackMode = "stock" })).Id();
        Assert.Equal(HttpStatusCode.NotFound, await PutAsync(a, $"/api/shopping/{line.Id()}", new { productId = bors }));
        Assert.Equal(HttpStatusCode.NoContent, await PutAsync(a, $"/api/shopping/{line.Id()}", new { productId = (Guid?)null, note = "" }));
        line = Assert.Single((await a.GetJsonAsync("/api/shopping")).EnumerateArray());
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null), (line.GetProperty("note").ValueKind, line.GetProperty("productId").ValueKind));
    }
}
