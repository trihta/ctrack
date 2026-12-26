using System.Net;
using System.Net.Http.Json;
using Ctrack.Api;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Ctrack.Tests;

public sealed class DemoTests
{
    /// <summary>With the real sessions, as SignInTests does it, not the test's own way to sign in.</summary>
    private sealed class DemoServer(TestDatabase db, string? minutes = "120") : WebApplicationFactory<CsrfHeaderMiddleware>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration(c => c.AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:App"] = db.ConnectionString("ctrack_app"), ["Demo:Minutes"] = minutes,
                ["Files:Path"] = Path.Combine(Path.GetTempPath(), db.Name), ["Files:KeepFreeMegabytes"] = "0", ["Files:Key"] = Convert.ToBase64String(new byte[32]) }));
        }

        public HttpClient Visitor()
        {
            var client = CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true, BaseAddress = new Uri("https://localhost") });
            client.DefaultRequestHeaders.Add(CsrfHeaderMiddleware.HeaderName, "1");
            return client;
        }
    }

    [Fact]
    public async Task Each_visitor_has_a_household_of_their_own_until_the_time_is_over()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var db = await TestDatabase.CreateAsync();
        await using var server = new DemoServer(db);
        var (one, two) = (server.Visitor(), server.Visitor());
        Assert.Equal(120, (await one.GetJsonAsync("/auth/methods")).GetProperty("demoMinutes").GetInt32());
        foreach (var (who, language) in new[] { (one, "en"), (two, "sl") })
        {
            var started = await who.PostAsJsonAsync("/auth/demo", new { language });
            Assert.True(started.StatusCode == HttpStatusCode.NoContent, await started.Content.ReadAsStringAsync());
        }
        var ends = (await one.GetJsonAsync("/api/me")).GetProperty("demoEndsAt").GetDateTimeOffset() - DateTimeOffset.UtcNow;
        Assert.InRange(ends.TotalMinutes, 118, 121);

        async Task<string[]> NamesAsync(HttpClient who) => [.. (await who.GetJsonAsync("/api/accounts")).EnumerateArray().Select(a => a.GetProperty("name").GetString()!)];
        Assert.Contains("Current account", await NamesAsync(one));
        Assert.Contains("Osebni račun", await NamesAsync(two));
        await one.PostJsonAsync("/api/accounts", new { name = "Mine alone", currency = "EUR" });
        Assert.Equal(8, (await NamesAsync(one)).Length);
        Assert.Equal(7, (await NamesAsync(two)).Length);
        foreach (var page in new[] { "/api/items", "/api/projects", "/api/forecasts", "/api/shopping-lists", "/api/cost-centres", "/api/recurring", "/api/documents", "/api/communities" })
            Assert.NotEqual(0, (await two.GetJsonAsync(page)).GetArrayLength());

        // The second person of the household: shares, and keeps something to themselves.
        var super = db.ConnectionString("super");
        Assert.Equal(4, await Q.Scalar<long>(super, null, "select count(*) from app.users"));
        var visitor = await Q.Scalar<Guid>(super, null, "select owner_id from app.accounts where name = 'Mine alone'");
        var app = db.ConnectionString("ctrack_app");
        Assert.Equal(1, await Q.Scalar<long>(app, visitor, "select count(*) from app.entries e where visibility = 'amount_only' and not app.can_see_details(e.id)"));
        Assert.Equal(1, await Q.Scalar<long>(app, visitor, "select count(*) from app.shopping_items where text = 'Toilet paper' and added_by <> app.current_user_id()"));
        Assert.Equal(0, await Q.Scalar<long>(super, null, "select count(*) from app.entries where occurred_on > current_date"));
        // Consumables shows what is counted in stock; receipts know the items.
        Assert.Equal(6, await Q.Scalar<long>(app, visitor, "select count(*) from app.products where track_mode = 'stock'"));
        Assert.Equal(2, await Q.Scalar<long>(app, visitor, "select count(*) from app.receipt_lines where product_id is not null"));
        Assert.Equal(1, await Q.Scalar<long>(app, visitor, "select count(*) from app.receipt_scans where status = 'read'"));
        // Each paper can be opened, and is a PDF.
        foreach (var paper in (await two.GetJsonAsync("/api/documents")).EnumerateArray())
            Assert.StartsWith("%PDF-", await two.GetStringAsync($"/api/document-versions/{paper.GetProperty("versionId").GetGuid()}/file"));
        // Nobody can ask for a third person, and nobody but a visitor for a second.
        await Assert.ThrowsAsync<PostgresException>(() => Q.Scalar<Guid>(app, visitor, "select app.demo_companion('X')"));
        await Assert.ThrowsAsync<PostgresException>(() => Q.Scalar<Guid>(app, null, "select app.demo_companion('X')"));

        // Starting again while signed in keeps what is there.
        Assert.Equal(HttpStatusCode.NoContent, (await one.PostAsJsonAsync("/auth/demo", new { language = "en" })).StatusCode);
        Assert.Contains("Mine alone", await NamesAsync(one));

        await Q.Exec(super, null, $"update app.user_identities set created_at = now() - interval '3 hours' where user_id = '{visitor}' or subject = 'with:{visitor}'");
        await using var data = NpgsqlDataSource.Create(db.ConnectionString("ctrack_app"));
        Assert.Equal((1, 0, null), await DemoClearing.ClearAsync(data, 120));
        Assert.Equal(7, (await NamesAsync(two)).Length);
        foreach (var (what, left) in new[] { ("accounts", 7), ("users", 2), ("communities", 1), ("documents", 4), ("receipt_scans", 2) })
            Assert.Equal((what, left), (what, await Q.Scalar<long>(super, null, $"select count(*) from app.{what}")));
    }

    [Fact]
    public async Task Off_unless_set_and_refused_where_people_have_accounts()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var db = await TestDatabase.CreateAsync();
        await using (var ordinary = new DemoServer(db, null))
        {
            Assert.Equal(HttpStatusCode.NotFound, (await ordinary.Visitor().PostAsJsonAsync("/auth/demo", new { language = "en" })).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await ordinary.Visitor().PostAsJsonAsync("/api/documents", new { })).StatusCode);
        }
        var app = db.ConnectionString("ctrack_app");
        var ana = await Q.Scalar<Guid>(app, null, "select app.resolve_user('google', 'ana', 'ana@example.com', 'Ana', true)");
        await Q.Exec(app, ana, $"insert into app.accounts (owner_id, name) values ('{ana}', 'Real')");
        await using var server = new DemoServer(db);
        Assert.Equal(HttpStatusCode.Conflict, (await server.Visitor().PostAsJsonAsync("/auth/demo", new { language = "en" })).StatusCode);
        // The clean-up never finds anybody but visitors.
        await Q.Exec(db.ConnectionString("super"), null, "update app.users set created_at = now() - interval '1 year'; update app.user_identities set created_at = now() - interval '1 year'");
        await using var data = NpgsqlDataSource.Create(app);
        Assert.Equal((0, 0, null), await DemoClearing.ClearAsync(data, 5));
        Assert.Equal(1, await Q.Scalar<long>(app, ana, "select count(*) from app.accounts"));
    }

    [Theory]
    [InlineData("POST", "/api/documents", true)]
    [InlineData("post", "/API/Documents/", true)]
    [InlineData("POST", "/api/receipts/scans", true)]
    [InlineData("POST", "/api/communities/6f1c/invites", true)]
    [InlineData("POST", "/api/communities/6f1c/links", true)]
    [InlineData("POST", "/api/agents/pairing", true)]
    [InlineData("POST", "/api/calendar/feed", true)]
    [InlineData("POST", "/api/sign-in/password", true)]
    [InlineData("POST", "/auth/local/link/accept", true)]
    [InlineData("GET", "/api/documents", false)]
    [InlineData("POST", "/auth/demo", false)]
    [InlineData("POST", "/api/communities", false)]
    [InlineData("POST", "/api/entries", false)]
    [InlineData("POST", "/api/documentsx", false)]
    public void What_a_visitor_cannot_do(string method, string path, bool refused) => Assert.Equal(refused, DemoMiddleware.Refuses(method, path));
}
