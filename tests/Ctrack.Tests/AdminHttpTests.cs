using System.Net;
using System.Text.RegularExpressions;
using Ctrack.Admin;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Ctrack.Tests;

/// <summary>The admin console over HTTP: nothing without sign-in, password alone is never enough.</summary>
public partial class AdminHttpTests
{
    private sealed class AdminFactory(TestDatabase db, string identityConnectionString, Func<HttpMessageHandler>? gate) : WebApplicationFactory<AdminData>
    {
        public TestDatabase Db => db;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration(c => c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:AdminIdentity"] = identityConnectionString,
                ["ConnectionStrings:AppDirectory"] = db.ConnectionString("ctrack_admin"),
                ["SignIn:PublicKey"] = SignInFactory.Pair.Public, ["SignIn:PasswordKeySet"] = "true", ["SignIn:Domain"] = "budget.example.com",
                ["SignIn:Server:google:ClientId"] = "from-env", ["SignIn:Server:google:SecretSet"] = "true",
                ["Docker:Gate"] = gate is null ? "" : "http://docker-gate:8080",
            }));
            if (gate is not null) builder.ConfigureTestServices(s => s.AddHttpClient(DockerClient.ClientName).ConfigurePrimaryHttpMessageHandler(gate));
        }
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"")]
    private static partial Regex TokenPattern();

    private static async Task<(AdminFactory Factory, HttpClient Client)> StartAsync(Func<HttpMessageHandler>? gate = null)
    {
        var db = await TestDatabase.CreateAsync();
        // Admin accounts live in a database of their own; EnsureCreated makes it on first start.
        var identity = new NpgsqlConnectionStringBuilder(TestDatabase.SuperConnectionString!)
            { Database = db.Name + "_admin", Pooling = false }.ConnectionString;
        var factory = new AdminFactory(db, identity, gate);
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
    public async Task A_removed_admin_or_a_new_password_ends_sessions_within_a_minute()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var (factory, _) = await StartAsync();
        Assert.True(factory.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<SecurityStampValidatorOptions>>().Value.ValidationInterval <= TimeSpan.FromMinutes(1));
        await factory.DisposeAsync();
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
        foreach (var page in new[] { "/Services", "/Logs", "/Database", "/Database/jobs", "/Versions", "/SignIn" })
            Assert.StartsWith("/Login", (await client.GetAsync(page)).Headers.Location!.PathAndQuery, StringComparison.OrdinalIgnoreCase);
        foreach (var action in new[] { "/Services?handler=Restart", "/Database?handler=Cancel", "/SignIn?handler=Save", "/SignIn?handler=Invite" })
            Assert.StartsWith("/Login", (await client.PostAsync(action, new FormUrlEncodedContent([]))).Headers.Location!.PathAndQuery, StringComparison.OrdinalIgnoreCase);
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
        Assert.Contains("The user name or password is incorrect", await wrong.Content.ReadAsStringAsync());

        var step1 = await PostFormAsync(client, "/Login", new() { ["UserName"] = "root", ["Password"] = "correct horse battery staple 42" });
        Assert.Equal(HttpStatusCode.Redirect, step1.StatusCode);
        Assert.StartsWith("/LoginWith2fa", step1.Headers.Location!.OriginalString, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/")).StatusCode);   // half signed in: still no access

        var step2 = await PostFormAsync(client, "/LoginWith2fa", new() { ["Code"] = Totp.Code(key) });
        Assert.Equal(HttpStatusCode.Redirect, step2.StatusCode);

        var overview = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, overview.StatusCode);
        var html = await overview.Content.ReadAsStringAsync();
        Assert.Contains("They have no access to", html);
        Assert.Contains("User database: available", html);
        Assert.Contains("ana@example.com", html);

        // The directory has pages of 50: the oldest user is on the first one only.
        await Q.Exec(factory.Db.ConnectionString("ctrack_app"), null,
            "select app.resolve_user('google', 'p' || n, 'p' || n || '@example.com', 'P', true) from generate_series(1, 50) n");
        var first = await (await client.GetAsync("/")).Content.ReadAsStringAsync();
        Assert.Contains("1-50 of 51", first);
        Assert.Contains("ana@example.com", first);
        var second = await (await client.GetAsync("/?number=2")).Content.ReadAsStringAsync();
        Assert.Contains("51-51 of 51", second);
        Assert.DoesNotContain("ana@example.com", second);

        // System defaults: a value outside the lists is refused, a valid one is saved and audited.
        var bad = await PostFormAsync(client, "/Settings", new() { ["Currency"] = "QQQ", ["Visibility"] = "account", ["LedgerShowsAll"] = "false", ["Locale"] = "sl-SI" });
        Assert.Contains("Select a value from each list", await bad.Content.ReadAsStringAsync());
        var saved = await PostFormAsync(client, "/Settings", new() { ["Currency"] = "CHF", ["Visibility"] = "account", ["LedgerShowsAll"] = "true", ["Locale"] = "sl-SI" });
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        Assert.Contains("value=\"CHF\" selected", await (await client.GetAsync("/Settings")).Content.ReadAsStringAsync());

        // Documents: limits and the accepted risk; the page knows sums only.
        Assert.Equal(HttpStatusCode.OK, (await PostFormAsync(client, "/Files", new() { ["MaxFileMb"] = "0", ["MaxPersonMb"] = "500", ["WithoutBackup"] = "true" })).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await PostFormAsync(client, "/Files", new() { ["MaxFileMb"] = "50", ["MaxPersonMb"] = "500", ["WithoutBackup"] = "true" })).StatusCode);
        Assert.Contains("value=\"50\"", await (await client.GetAsync("/Files")).Content.ReadAsStringAsync());

        // Which builds are in use: sums, the server's own, and the rules.
        await Q.Exec(factory.Db.ConnectionString("super"), null, "insert into app.ocr_agents (owner_id, name, token_hash, version, last_seen_at) select id, 'Ana''s PC', 'x', '0.2.0', now() from app.users where email = 'ana@example.com'");
        var versions = await (await client.GetAsync("/Versions")).Content.ReadAsStringAsync();
        foreach (var text in new[] { "development build", Ctrack.Core.Schema.Newest, "1 computer, version 0.2.0", "update available", "Agent - Backup" }) Assert.Contains(text, versions);
        foreach (var text in new[] { "s PC", "ana@", "database is newer" }) Assert.DoesNotContain(text, versions);
        await Q.Exec(factory.Db.ConnectionString("super"), null, "insert into public.schema_migrations (name) values ('9999_later.sql')");
        Assert.Contains("The database is newer than this server", await (await client.GetAsync("/Versions")).Content.ReadAsStringAsync());

        // The server's backup: pair a program, set it up, disconnect it.
        var page = await client.GetAsync("/Backups");
        Assert.Contains("no recovery key is set", await page.Content.ReadAsStringAsync());
        var paired = await (await PostFormAsync(client, "/Backups?handler=Pair", new() { ["Name"] = "NAS" })).Content.ReadAsStringAsync();
        var code = Regex.Match(paired, ">\\s*([A-Z2-9]{4}-[A-Z2-9]{4})\\s*<").Groups[1].Value; // between tags: a random token on the page can look like a code
        var agent = await Q.Scalar<Guid>(factory.Db.ConnectionString("ctrack_app"), null,
            $"select app.backup_agent_pair(sha256('{code.Replace("-", "")}'), 'n', sha256('t'))");
        Dictionary<string, string> Settings(string folder) => new()
            { ["Name"] = "NAS", ["Folder"] = folder, ["Every"] = "week", ["At"] = "02:30", ["KeepLast"] = "5", ["KeepMonths"] = "6", ["Paused"] = "false" };
        var refused = await PostFormAsync(client, $"/Backups?handler=Save&id={agent}", Settings("../etc"));
        Assert.Contains("Enter the complete folder path", await refused.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Redirect, (await PostFormAsync(client, $"/Backups?handler=Save&id={agent}", Settings("/srv/backups"))).StatusCode);
        Assert.Contains("value=\"/srv/backups\"", await (await client.GetAsync("/Backups")).Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Redirect, (await PostFormAsync(client, $"/Backups?handler=Revoke&id={agent}", [])).StatusCode);
        Assert.DoesNotContain("/srv/backups", await (await client.GetAsync("/Backups")).Content.ReadAsStringAsync());
    }

    private sealed class GateFactory(FakeDocker docker) : WebApplicationFactory<Ctrack.DockerGate.DockerApi>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration(c => c.AddInMemoryCollection(new Dictionary<string, string?> { ["Gate:Socket"] = docker.Socket, ["Gate:Project"] = "ctrack" }));
        }
    }

    private static async Task SignInAsync(AdminFactory factory, HttpClient client)
    {
        const string password = "correct horse battery staple 42";
        var key = await CreateAdminAsync(factory, "root", password, withAuthenticator: true);
        await PostFormAsync(client, "/Login", new() { ["UserName"] = "root", ["Password"] = password });
        Assert.Equal(HttpStatusCode.Redirect, (await PostFormAsync(client, "/LoginWith2fa", new() { ["Code"] = Totp.Code(key) })).StatusCode);
    }

    private static async Task<string> PageAsync(HttpClient client, string page)
    {
        var response = await client.GetAsync(page);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
    }

    private static Task<long> AuditedAsync(AdminFactory factory, string action, string target) => Q.Scalar<long>(factory.Db.ConnectionString("super"), null,
        $"select count(*) from app.audit_log where action = '{action}' and target = '{target}' and actor = 'root' and actor_kind = 'admin'");

    [Fact]
    public async Task The_regular_check_of_a_session_keeps_the_second_factor()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var (factory, client) = await StartAsync();
        await using var _ = factory;
        // As if a minute had passed before every page.
        factory.Services.GetRequiredService<IOptions<SecurityStampValidatorOptions>>().Value.ValidationInterval = TimeSpan.Zero;
        await SignInAsync(factory, client);
        foreach (var page in new[] { "/", "/Database", "/Versions", "/" }) await PageAsync(client, page);
    }

    [Fact]
    public async Task Without_the_gate_the_console_says_so_and_works()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var (factory, client) = await StartAsync();
        await using var _ = factory;
        await SignInAsync(factory, client);
        foreach (var page in new[] { "/Services", "/Logs" }) Assert.Contains("the Docker gate is missing", await PageAsync(client, page));
        Assert.Contains("User database: available", await PageAsync(client, "/"));
        Assert.Contains("Applied migrations", await PageAsync(client, "/Database"));

        // Set up, but not answering.
        var (broken, other) = await StartAsync(() => new NoAnswer());
        await using var __ = broken;
        await SignInAsync(broken, other);
        foreach (var page in new[] { "/Services", "/Logs" }) Assert.Contains("The Docker gate does not respond", await PageAsync(other, page));
    }

    private sealed class NoAnswer : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => throw new HttpRequestException("refused");
    }

    [Fact]
    public async Task Services_and_logs_through_the_gate()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        FakeDocker.Container api = new(FakeDocker.Id('a'), "api"), caddy = new(FakeDocker.Id('b'), "caddy"), admin = new(FakeDocker.Id('c'), "admin");
        await using var docker = await FakeDocker.StartAsync(api, caddy, admin, new FakeDocker.Container(FakeDocker.Id('d'), "stranger", Project: "other"));
        docker.Logs[api.Id] = FakeDocker.Lines("fail: Some.Category[0]", "      <script>alert(1)</script> /api/entries?search=Lekarna");
        await using var gate = new GateFactory(docker);
        var (factory, client) = await StartAsync(() => gate.Server.CreateHandler());
        await using var _ = factory;
        await SignInAsync(factory, client);

        var services = await PageAsync(client, "/Services");
        foreach (var expected in new[] { "running, healthy", "ctrack-api:1a2b3c", "ask=api" }) Assert.Contains(expected, services);
        foreach (var never in new[] { "stranger", FakeDocker.Password, "ask=caddy" }) Assert.DoesNotContain(never, services);

        // Encoded, and without what somebody searched for.
        var logs = await (await client.GetAsync("/Logs?Service=api&Range=15m&Level=error")).Content.ReadAsStringAsync();
        Assert.Contains("&lt;script&gt;alert(1)", logs);
        Assert.DoesNotContain("<script", logs);
        Assert.DoesNotContain("Lekarna", logs);
        Assert.Contains("Enter a start and an end time", await PageAsync(client, "/Logs?Range=custom"));
        // Refreshing by itself comes to an end, or it would keep the console signed in.
        Assert.DoesNotContain("http-equiv", logs);
        Assert.Contains("Left=59", await PageAsync(client, "/Logs?Auto=true"));
        Assert.DoesNotContain("http-equiv", await PageAsync(client, "/Logs?Auto=true&Left=0"));

        // Asking doesn't restart, nor does a request without the form's token.
        Assert.Contains("Restart App?", await PageAsync(client, "/Services?ask=api"));
        Assert.DoesNotContain("Confirm the restart", await PageAsync(client, "/Services?ask=caddy"));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/Services?handler=Restart", new FormUrlEncodedContent(new Dictionary<string, string> { ["service"] = "api" }))).StatusCode);
        foreach (var service in new[] { "caddy", "stranger", "../containers/json", "" })
            Assert.Equal(HttpStatusCode.NotFound, (await PostFormAsync(client, "/Services?handler=Restart", new() { ["service"] = service })).StatusCode);
        Assert.False(docker.Asked("POST"));
        Assert.Equal(0, await Q.Scalar<long>(factory.Db.ConnectionString("super"), null, "select count(*) from app.audit_log where action like 'service.%'"));

        var restarted = await PostFormAsync(client, "/Services?handler=Restart", new() { ["service"] = "api" });
        Assert.Equal(HttpStatusCode.Redirect, restarted.StatusCode);
        Assert.Contains("App has been restarted", await PageAsync(client, restarted.Headers.Location!.OriginalString));
        Assert.True(docker.Asked($"POST /containers/{api.Id}/restart"));
        Assert.Equal(1, await AuditedAsync(factory, "service.restart", "api"));

        // The console itself answers first.
        var self = await PostFormAsync(client, "/Services?handler=Restart", new() { ["service"] = "admin" });
        Assert.Contains("The console is restarting", await self.Content.ReadAsStringAsync());
        Assert.Equal(1, await AuditedAsync(factory, "service.restart", "admin"));
    }

    [Fact]
    public async Task Plugins_are_installed_switched_off_and_uninstalled()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        FakeDocker.Container plugin = new(FakeDocker.Id('a'), "plugin-example", Status: "created");
        await using var docker = await FakeDocker.StartAsync(plugin, new FakeDocker.Container(FakeDocker.Id('b'), "api"));
        await using var gate = new GateFactory(docker);
        var (factory, client) = await StartAsync(() => gate.Server.CreateHandler());
        await using var _ = factory;
        await SignInAsync(factory, client);
        var super = factory.Db.ConnectionString("super");
        Task<string?> StateAsync() => Q.Scalar<string?>(super, null, "select max(state) from app.plugins where id = 'example'");
        string Container() => docker.Containers.Single(c => c.Service == "plugin-example").Status;
        async Task DoAsync(string handler, string says, string? data = null)
        {
            var form = new Dictionary<string, string> { ["id"] = "example" };
            if (data is not null) form["data"] = data;
            var answer = await PostFormAsync(client, $"/Plugins?handler={handler}", form);
            Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
            Assert.Contains(says, await PageAsync(client, answer.Headers.Location!.OriginalString));
        }

        // Looking and asking change nothing; the question says what it may do.
        Assert.Contains("not installed", await PageAsync(client, "/Plugins"));
        var ask = await PageAsync(client, "/Plugins?ask=install&id=example");
        foreach (var part in new[] { "Install Example?", "Show dates in your calendar", "No internet access" }) Assert.Contains(part, ask);
        Assert.DoesNotContain("Uninstall Example?", await PageAsync(client, "/Plugins?ask=uninstall&id=example"));
        foreach (var id in new[] { "postgres", "api", "../api", "" }) Assert.Equal(HttpStatusCode.NotFound, (await PostFormAsync(client, "/Plugins?handler=On", new() { ["id"] = id })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostFormAsync(client, "/Plugins?handler=Uninstall", new() { ["id"] = "example", ["data"] = "delete" })).StatusCode);
        Assert.False(docker.Asked("POST"));
        Assert.Null(await StateAsync());

        await DoAsync("On", "Example is installed");
        Assert.Equal(("on", "running"), (await StateAsync(), Container()));
        await DoAsync("Off", "Example is turned off");
        Assert.Equal(("off", "exited"), (await StateAsync(), Container()));
        await DoAsync("On", "Example is turned on");

        // Somebody uses it. Kept, their setting is there after installing it again; deleted, it isn't.
        var ana = await Q.Scalar<Guid>(factory.Db.ConnectionString("ctrack_app"), null, "select app.resolve_user('google', 'ana', 'ana@example.com', 'ana', true)");
        await Q.Exec(factory.Db.ConnectionString("ctrack_app"), ana, "insert into app.plugin_people (plugin) values ('example')");
        Assert.Contains("1 user.", await PageAsync(client, "/Plugins?ask=uninstall&id=example"));
        await DoAsync("Uninstall", "Example was uninstalled", "keep");
        Assert.Equal(("removed", "exited"), (await StateAsync(), Container()));
        Assert.Equal(1L, await Q.Scalar<long>(super, null, "select count(*) from app.plugin_people"));
        await DoAsync("On", "Example is installed");
        await DoAsync("Uninstall", "Example was uninstalled", "delete");
        Assert.Equal(0L, await Q.Scalar<long>(super, null, "select (select count(*) from app.plugins) + (select count(*) from app.plugin_people)"));
        foreach (var action in new[] { "plugin.install", "plugin.switch_off", "plugin.switch_on", "plugin.uninstall", "plugin.delete" }) Assert.True(await AuditedAsync(factory, action, "example") >= 1, action);

        // Its container isn't there: said, and nothing is offered to people.
        docker.Containers.RemoveAll(c => c.Service == "plugin-example");
        Assert.Contains("on this server yet", await PageAsync(client, "/Plugins"));
        Assert.Contains("is installed with a release", await (await PostFormAsync(client, "/Plugins?handler=On", new() { ["id"] = "example" })).Content.ReadAsStringAsync());
        Assert.Null(await StateAsync());
    }

    [Fact]
    public async Task Database_page_shows_technical_tables_and_no_contents()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var (factory, client) = await StartAsync();
        await using var _ = factory;
        await SignInAsync(factory, client);
        await Q.Exec(factory.Db.ConnectionString("super"), null, """
            insert into app.jobs (kind, payload, last_error) select 'ping', '{"note": "Lekarna"}', 'Lekarna' from generate_series(1, 60)
            """);

        // Somebody's long query, with a value in its text.
        var stuck = Q.Exec(factory.Db.ConnectionString("ctrack_app"), null, "select pg_sleep(60), 'Lekarna Kranj', 424242");
        var html = "";
        Match found = Match.Empty;
        for (var i = 0; i < 40 && !found.Success; i++)
        {
            await Task.Delay(500);
            html = await PageAsync(client, "/Database");
            found = Regex.Match(html, "name=\"pid\" value=\"(\\d+)\"><input type=\"hidden\" name=\"started\" value=\"(\\d+)\"");
        }
        Assert.True(found.Success, "The query cannot be stopped");
        Assert.Contains("select pg_sleep(?), ?", html);
        Assert.DoesNotContain("Lekarna", html);
        Assert.DoesNotContain("424242", html);
        Assert.Contains("entry_details", html);     // its size only

        var (pid, started) = (found.Groups[1].Value, found.Groups[2].Value);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync($"/Database?handler=Cancel&pid={pid}&started={started}", new FormUrlEncodedContent([]))).StatusCode);
        // Another query than the one that was seen: nothing happens, nothing is written.
        var over = await PostFormAsync(client, "/Database?handler=Cancel", new() { ["pid"] = pid, ["started"] = "1" });
        Assert.Contains("result=over", over.Headers.Location!.OriginalString);
        Assert.False(stuck.IsCompleted);
        Assert.Equal(0, await AuditedAsync(factory, "database.cancel_query", pid));
        var stopped = await PostFormAsync(client, "/Database?handler=Cancel", new() { ["pid"] = pid, ["started"] = started });
        Assert.Contains("result=stopped", stopped.Headers.Location!.OriginalString);
        Assert.Equal("57014", (await Assert.ThrowsAsync<PostgresException>(() => stuck)).SqlState);
        Assert.Equal(1, await AuditedAsync(factory, "database.cancel_query", pid));

        // The list of tables and columns is closed. A new one is a decision: change it here too.
        Assert.Equal(["public.schema_migrations", "app.jobs", "app.system_backups", "app.system_settings", "app.currencies", "app.exchange_rates"], AdminData.TechnicalTables.Select(t => t.From));
        Assert.Equal(["Number", "Kind", "Status", "Runs at (UTC)", "Attempts", "Created (UTC)", "Finished (UTC)"], AdminData.TechnicalTables[1].Columns.Select(c => c.Heading));
        Assert.DoesNotContain(AdminData.TechnicalTables.SelectMany(t => t.Columns), c => Regex.IsMatch(c.Sql, "payload|last_error|sha256|locked"));
        foreach (var table in AdminData.TechnicalTables) Assert.Contains(table.Name, await PageAsync(client, $"/Database/{table.Id}"));
        Assert.Contains("0025_admin_operations.sql", await PageAsync(client, "/Database/migrations"));
        foreach (var other in new[] { "users", "entries", "app.jobs", "audit_log", "jobs;select" })
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/Database/{other}")).StatusCode);

        var first = await PageAsync(client, "/Database/jobs");
        Assert.Contains("<td>60</td>", first);
        Assert.Contains("number=2", first);
        Assert.DoesNotContain("Lekarna", first);
        var second = await PageAsync(client, "/Database/jobs?number=2");
        Assert.Contains("<td>10</td>", second);
        Assert.DoesNotContain("<td>11</td>", second);
        Assert.DoesNotContain("number=3", second);
    }

    [Fact]
    public async Task Sign_in_methods_are_set_up_and_secrets_never_come_back()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var (factory, client) = await StartAsync();
        await using var _ = factory;
        await SignInAsync(factory, client);
        var super = factory.Db.ConnectionString("super");
        var page = await PageAsync(client, "/SignIn");
        foreach (var text in new[] { "On, from the server's settings", "from-env", "https://budget.example.com/auth/callback/google" }) Assert.Contains(text, page);
        async Task<string> Post(string handler, Dictionary<string, string> fields)
        {
            var r = await PostFormAsync(client, "/SignIn?handler=" + handler, fields);
            return r.StatusCode == HttpStatusCode.Redirect ? "to " + r.Headers.Location!.OriginalString : WebUtility.HtmlDecode(await r.Content.ReadAsStringAsync());
        }

        // The last one stays on.
        Assert.Contains("the only sign-in method and", await Post("Switch", new() { ["key"] = "google", ["on"] = "false" }));
        // Another provider: complete or not at all.
        Dictionary<string, string> oidc = new() { ["key"] = "oidc", ["name"] = "Home", ["f_issuer"] = "http://home.example", ["f_clientId"] = "c", ["f_clientSecret"] = "very-secret-value" };
        Assert.Contains("begins with https://", await Post("Save", new(oidc)));
        oidc["f_issuer"] = "https://home.example";
        Assert.Contains("Enter the client secret", await Post("Save", new(oidc) { ["f_clientSecret"] = "" }));
        Assert.StartsWith("to ", await Post("Save", new(oidc) { ["on"] = "true" }));
        page = await PageAsync(client, "/SignIn");
        Assert.DoesNotContain("very-secret-value", page);
        var id = await Q.Scalar<Guid>(super, null, "select id from app.sign_in_methods");
        Assert.Contains($"/auth/callback/oidc-{id:N}", page);
        // The issuer can't be changed, and another client needs its own secret.
        Dictionary<string, string> change = new() { ["key"] = id.ToString(), ["name"] = "Home", ["f_issuer"] = "https://evil.example", ["f_clientId"] = "c" };
        Assert.StartsWith("to ", await Post("Save", new(change)));
        Assert.Equal("https://home.example", await Q.Scalar<string>(super, null, "select settings ->> 'issuer' from app.sign_in_methods"));
        Assert.True(await Q.Scalar<bool>(super, null, "select has_secret from app.sign_in_methods"));
        Assert.Contains("belongs to a different client ID", await Post("Save", new(change) { ["f_clientId"] = "other" }));

        // Somebody who has only Google: it is asked for first; when it is everybody, refused.
        await Q.Exec(factory.Db.ConnectionString("ctrack_app"), null, "select app.resolve_user('google', 'ana', 'ana@example.com', 'Ana', true)");
        Assert.Contains("the only sign-in method of all users", await Post("Switch", new() { ["key"] = "google", ["on"] = "false" }));
        await Q.Exec(factory.Db.ConnectionString("ctrack_app"), null, "select app.resolve_user('oidc:https://home.example', 'bor', 'bor@example.com', 'Bor', false)");
        Assert.Contains("1 user has no other sign-in method", await Post("Switch", new() { ["key"] = "google", ["on"] = "false" }));
        Assert.StartsWith("to ", await Post("Switch", new() { ["key"] = "google", ["on"] = "false", ["sure"] = "true" }));
        Assert.Equal("false from-env", await Q.Scalar<string>(super, null, "select enabled || ' ' || (settings ->> 'clientId') from app.sign_in_methods where kind = 'google'"));

        // Invitations: only with passwords switched on; the link is shown once.
        Assert.Contains("Turn on password sign-in first", await Post("Invite", new() { ["email"] = "vanessa@example.com" }));
        Assert.StartsWith("to ", await Post("Save", new() { ["key"] = "local", ["name"] = "Password", ["on"] = "true", ["f_secondFactor"] = "required" }));
        Assert.Contains("https://budget.example.com/welcome#", await Post("Invite", new() { ["email"] = "vanessa@example.com", ["name"] = "Vanessa" }));
        page = await PageAsync(client, "/SignIn");
        Assert.DoesNotContain("/welcome#", page);
        Assert.Contains("vanessa@example.com", page);
        Assert.Equal(0L, await Q.Scalar<long>(super, null, "select count(*) from app.audit_log where action like 'sign_in.%' and (meta::text <> '{}' or target like '%@%' or target like '%secret%')"));
    }
}
