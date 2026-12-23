using System.Net;
using System.Text.RegularExpressions;
using Ctrack.Admin;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Ctrack.Tests;

/// <summary>The admin console over HTTP: nothing without sign-in, password alone is never enough.</summary>
public partial class AdminHttpTests
{
    private sealed class AdminFactory(TestDatabase db, string identityConnectionString) : WebApplicationFactory<AdminData>
    {
        public TestDatabase Db => db;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration(c => c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:AdminIdentity"] = identityConnectionString,
                ["ConnectionStrings:AppDirectory"] = db.ConnectionString("ctrack_admin"),
            }));
        }
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"")]
    private static partial Regex TokenPattern();

    private static async Task<(AdminFactory Factory, HttpClient Client)> StartAsync()
    {
        var db = await TestDatabase.CreateAsync();
        // Admin accounts live in a database of their own; EnsureCreated makes it on first start.
        var identity = new NpgsqlConnectionStringBuilder(TestDatabase.SuperConnectionString!)
            { Database = db.Name + "_admin", Pooling = false }.ConnectionString;
        var factory = new AdminFactory(db, identity);
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
        return (factory, client);
    }

    private static async Task<string> CreateAdminAsync(AdminFactory factory, string name, string password, bool withAuthenticator)
    {
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var user = new IdentityUser(name);
        Assert.True((await users.CreateAsync(user, password)).Succeeded);
        if (!withAuthenticator) return "";
        await users.ResetAuthenticatorKeyAsync(user);
        await users.SetTwoFactorEnabledAsync(user, true);
        return (await users.GetAuthenticatorKeyAsync(user))!;
    }

    private static async Task<HttpResponseMessage> PostFormAsync(HttpClient client, string page, Dictionary<string, string> fields)
    {
        var html = await (await client.GetAsync(page)).Content.ReadAsStringAsync();
        var token = TokenPattern().Match(html);
        Assert.True(token.Success, $"No antiforgery token on {page}");
        fields["__RequestVerificationToken"] = token.Groups[1].Value;
        return await client.PostAsync(page, new FormUrlEncodedContent(fields));
    }

    [Fact]
    public async Task Pages_require_sign_in()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var (factory, client) = await StartAsync();
        await using var _ = factory;

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
        var index = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, index.StatusCode);
        Assert.StartsWith("/Login", index.Headers.Location!.PathAndQuery, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Password_alone_is_refused()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var (factory, client) = await StartAsync();
        await using var _ = factory;
        await CreateAdminAsync(factory, "nopasskey", "correct horse battery staple 42", withAuthenticator: false);

        var login = await PostFormAsync(client, "/Login", new() { ["UserName"] = "nopasskey", ["Password"] = "correct horse battery staple 42" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.Contains("no authenticator", await login.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/")).StatusCode);
    }

    [Fact]
    public async Task Password_and_authenticator_code_sign_in_and_show_the_directory()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var (factory, client) = await StartAsync();
        await using var _ = factory;
        var key = await CreateAdminAsync(factory, "root", "correct horse battery staple 42", withAuthenticator: true);

        // A user exists in the app database; the admin sees them in the directory.
        await Q.Exec(factory.Db.ConnectionString("ctrack_app"), null,
            "select app.resolve_user('google', 'ana', 'ana@example.com', 'Ana', true)");

        var wrong = await PostFormAsync(client, "/Login", new() { ["UserName"] = "root", ["Password"] = "wrong password here" });
        Assert.Contains("Wrong user name or password", await wrong.Content.ReadAsStringAsync());

        var step1 = await PostFormAsync(client, "/Login", new() { ["UserName"] = "root", ["Password"] = "correct horse battery staple 42" });
        Assert.Equal(HttpStatusCode.Redirect, step1.StatusCode);
        Assert.StartsWith("/LoginWith2fa", step1.Headers.Location!.OriginalString, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/")).StatusCode);   // half signed in: still no access

        var step2 = await PostFormAsync(client, "/LoginWith2fa", new() { ["Code"] = Totp.Code(key) });
        Assert.Equal(HttpStatusCode.Redirect, step2.StatusCode);

        var overview = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, overview.StatusCode);
        var html = await overview.Content.ReadAsStringAsync();
        Assert.Contains("cannot open anyone", html);
        Assert.Contains("User database: reachable", html);
        Assert.Contains("ana@example.com", html);

        // System defaults: a value outside the lists is refused, a valid one is saved and audited.
        var bad = await PostFormAsync(client, "/Settings", new() { ["Currency"] = "QQQ", ["Visibility"] = "account", ["LedgerShowsAll"] = "false", ["Locale"] = "sl-SI" });
        Assert.Contains("Choose a value from each list", await bad.Content.ReadAsStringAsync());
        var saved = await PostFormAsync(client, "/Settings", new() { ["Currency"] = "CHF", ["Visibility"] = "account", ["LedgerShowsAll"] = "true", ["Locale"] = "sl-SI" });
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        Assert.Contains("value=\"CHF\" selected", await (await client.GetAsync("/Settings")).Content.ReadAsStringAsync());

        // Documents: limits and the accepted risk; the page knows sums only.
        Assert.Equal(HttpStatusCode.OK, (await PostFormAsync(client, "/Files", new() { ["MaxFileMb"] = "0", ["MaxPersonMb"] = "500", ["WithoutBackup"] = "true" })).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await PostFormAsync(client, "/Files", new() { ["MaxFileMb"] = "50", ["MaxPersonMb"] = "500", ["WithoutBackup"] = "true" })).StatusCode);
        Assert.Contains("value=\"50\"", await (await client.GetAsync("/Files")).Content.ReadAsStringAsync());

        // The server's backup: pair a program, set it up, disconnect it.
        var page = await client.GetAsync("/Backups");
        Assert.Contains("No recovery key is set", await page.Content.ReadAsStringAsync());
        var paired = await (await PostFormAsync(client, "/Backups?handler=Pair", new() { ["Name"] = "NAS" })).Content.ReadAsStringAsync();
        var code = Regex.Match(paired, ">\\s*([A-Z2-9]{4}-[A-Z2-9]{4})\\s*<").Groups[1].Value; // between tags: a random token on the page can look like a code
        var agent = await Q.Scalar<Guid>(factory.Db.ConnectionString("ctrack_app"), null,
            $"select app.backup_agent_pair(sha256('{code.Replace("-", "")}'), 'n', sha256('t'))");
        Dictionary<string, string> Settings(string folder) => new()
            { ["Name"] = "NAS", ["Folder"] = folder, ["Every"] = "week", ["At"] = "02:30", ["KeepLast"] = "5", ["KeepMonths"] = "6", ["Paused"] = "false" };
        var refused = await PostFormAsync(client, $"/Backups?handler=Save&id={agent}", Settings("../etc"));
        Assert.Contains("Enter the full folder", await refused.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Redirect, (await PostFormAsync(client, $"/Backups?handler=Save&id={agent}", Settings("/srv/backups"))).StatusCode);
        Assert.Contains("value=\"/srv/backups\"", await (await client.GetAsync("/Backups")).Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Redirect, (await PostFormAsync(client, $"/Backups?handler=Revoke&id={agent}", [])).StatusCode);
        Assert.DoesNotContain("/srv/backups", await (await client.GetAsync("/Backups")).Content.ReadAsStringAsync());
    }
}
