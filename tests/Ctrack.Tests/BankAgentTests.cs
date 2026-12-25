using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ctrack.BankAgent;
using Ctrack.Banking;
using Ctrack.Core;
using Ctrack.Plugins;
using Ctrack.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Ctrack.Tests;

/// <summary>The key to the bank on the person's own computer: the real program's parts against the real server.</summary>
public sealed class BankAgentTests
{
    private const string Server = "https://budget.example.com";
    private static Home NewHome() => new(Path.Combine(Directory.CreateTempSubdirectory("ctrack-bank-home").FullName, "home"));
    private static BankPlugin PluginOf(Home home, Pairing p, FakeEnableBanking bank, Action<string>? log = null) => Runner.PluginOf(home, p, new HttpClient(bank), log ?? (_ => { }));

    [Fact]
    public async Task What_opens_the_key_is_for_this_account_of_the_computer_only()
    {
        var home = NewHome();
        Assert.Null(home.Load());
        var pairing = new Pairing(Server, "ctrp_secret-token", RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32), Guid.NewGuid());
        home.Save(pairing);
        await PluginOf(home, pairing, new FakeEnableBanking()).MakeAsync(new Storage(pairing.Box, pairing.Part));
        var back = home.Load()!;
        Assert.Equal((pairing.Token, pairing.Box, Convert.ToHexString(pairing.Master)), (back.Token, back.Box, Convert.ToHexString(back.Master)));

        var file = Path.Combine(home.Folder, "pairing.bin");
        if (OperatingSystem.IsWindows())
        {
            // Encrypted for the Windows account: neither the token nor the keys can be read from the file.
            var stored = await File.ReadAllBytesAsync(file);
            Assert.DoesNotContain("ctrp_", Encoding.Latin1.GetString(stored));
            Assert.DoesNotContain(Convert.ToBase64String(pairing.Master)[..20], Encoding.Latin1.GetString(stored));
        }
        else
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(home.Folder));
        }
        // Damaged: said, and never replaced by a new one.
        await File.WriteAllBytesAsync(file, [1, 2, 3]);
        Assert.Throws<InvalidOperationException>(() => home.Load());
        Assert.True(home.Paired);
        home.Forget();
        Assert.False(home.Paired);
        Assert.False(Directory.Exists(home.Boxes));
    }

    [Fact]
    public async Task It_sends_people_back_to_its_own_server_only_and_uses_its_own_box_whatever_it_is_told()
    {
        var (home, bank) = (NewHome(), new FakeEnableBanking());
        var p = new Pairing(Server, "t", RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32), Guid.NewGuid());
        home.Save(p);
        var plugin = PluginOf(home, p, bank);
        var look = BankHost.Look(BankHost.NewSeat()); // not its own
        await plugin.MakeAsync(new Storage(p.Box, p.Part));
        bank.Certificate = BankHost.CertificateOf((await BankHost.OverTheWireAsync(plugin, look)).Page!);
        Assert.Single(Directory.GetFiles(home.Boxes));
        // A server that was taken over names another address, to get the code of the approval there.
        bank.Returns = ["https://evil.example/p/bank/main", FakeEnableBanking.ReturnTo];
        Ask Press(string what, string address, string name, string value) => look with { Do = what, Address = address, Values = new() { [name] = value } };
        foreach (var wrong in new[] { "https://evil.example/p/bank/main", $"{Server}.evil.example/p/bank/main", $"{Server}/other", "" })
        {
            Assert.Contains("does not match the server", (await BankHost.OverTheWireAsync(plugin, Press("application", wrong, "id", FakeEnableBanking.ApplicationId))).Problem);
            Assert.Contains("does not match the server", (await BankHost.OverTheWireAsync(plugin, Press("start", wrong, "bank", "Test Bank"))).Problem);
        }
        Assert.Empty(bank.Asked);
        Assert.Null((await BankHost.OverTheWireAsync(plugin, Press("application", FakeEnableBanking.ReturnTo, "id", FakeEnableBanking.ApplicationId))).Problem);
        foreach (var unknown in new[] { "key", "export", "pay" }) Assert.NotNull((await BankHost.OverTheWireAsync(plugin, look with { Do = unknown, Values = [] })).Problem);
        Assert.Contains("ExecStart=\"/home/ana/my %% dir/ctrack-bank\" run", Startup.Unit("/home/ana/my % dir/ctrack-bank"));
        // A newer server may say more than this program knows.
        Assert.Equal("main", JsonSerializer.Deserialize<Question>($$"""{"id":"{{Guid.NewGuid()}}","new":1,"ask":{"page":"main","language":"en","today":"2027-01-01","mayEdit":true,"records":[],"later":{} } }""", Wire.Newer)!.Ask.Page);
    }

    [Fact]
    public async Task The_key_stays_on_the_computer_and_the_payments_arrive()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync(), new Dictionary<string, string?> { ["Auth:Domain"] = "budget.example.com", ["Plugins:HoldSeconds"] = "1" });
        var (ana, bor) = (await api.UserAsync("ana"), await api.UserAsync("bor"));
        var (a, b) = (api.As(ana), api.As(bor));
        var (super, app) = (api.Db.ConnectionString("super"), api.Db.ConnectionString("ctrack_app"));
        var (home, bank, log) = (NewHome(), new FakeEnableBanking(), new StringWriter());

        const string Page = "/api/plugins/bank/pages/main";
        await Q.Exec(super, null, "insert into app.plugins (id) values ('bank')");
        Assert.Equal(HttpStatusCode.NotFound, (await a.PostAsJsonAsync("/api/plugins/bank/computer", new { })).StatusCode); // not switched on
        foreach (var c in new[] { a, b }) Assert.Equal(HttpStatusCode.NoContent, (await c.PutAsJsonAsync("/api/plugins/bank", new { allow = new[] { "add:entries" }, runs = "computer" })).StatusCode);
        async Task<JsonElement> AboutAsync(HttpClient c) => (await c.GetJsonAsync("/api/plugins")).EnumerateArray().Single();
        Task<HttpResponseMessage> PressAsync(string what, object values) => a.PostAsJsonAsync($"{Page}/{what}?language=en", new { values });

        // A wrong code leaves nothing behind; the right one works once.
        await Assert.ThrowsAsync<InvalidOperationException>(() => Runner.PairAsync(new BankClient(api.CreateClient(), null), home, Server, "ABCD-2345", "PC", default));
        Assert.False(home.Paired);
        var code = (await a.PostJsonAsync("/api/plugins/bank/computer", new { })).GetProperty("code").GetString()!;
        var pairing = await Runner.PairAsync(new BankClient(api.CreateClient(), null), home, Server, code, "PC", default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Runner.PairAsync(new BankClient(api.CreateClient(), null), NewHome(), Server, code, "PC", default));
        Assert.Equal(HttpStatusCode.Conflict, (await a.PostAsJsonAsync("/api/plugins/bank/computer", new { })).StatusCode);

        // Paired but not heard of yet: said at once, without waiting.
        Assert.Equal(("computer", false), ((await AboutAsync(a)).GetProperty("kept").GetString(), (await AboutAsync(a)).GetProperty("computer").GetProperty("online").GetBoolean()));
        Assert.Contains("Your computer is not responding", await (await a.GetAsync(Page)).Content.ReadAsStringAsync());

        using var stop = new CancellationTokenSource();
        var client = new BankClient(api.CreateClient(), pairing.Token);
        var running = new Runner(client, PluginOf(home, pairing, bank, log.WriteLine), log) { Pause = TimeSpan.FromMilliseconds(50) }.RunAsync(stop.Token);
        for (var i = 0; !(await AboutAsync(a)).GetProperty("computer").GetProperty("online").GetBoolean(); i++) { Assert.True(i < 100); await Task.Delay(100); }
        bank.Certificate = BankHost.CertificateOf(JsonSerializer.Deserialize<PageView>(await a.GetStringAsync(Page), Wire.Json)!);
        Assert.Equal(HttpStatusCode.OK, (await PressAsync("application", new { id = FakeEnableBanking.ApplicationId })).StatusCode);
        Assert.Equal(bank.Url, (await (await PressAsync("start", new { bank = "Test Bank" })).JsonAsync()).GetProperty("go").GetString());
        Assert.Equal(HttpStatusCode.OK, (await PressAsync("back", new { code = "good", state = bank.State })).StatusCode);
        var source = (await a.GetJsonAsync("/api/sources")).EnumerateArray().Single(x => x.GetProperty("currency").GetString() == "EUR").Id();

        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-5);
        var account = (await a.PostJsonAsync("/api/accounts", new { name = "Everyday" })).Id();
        Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync($"/api/sources/{source}/account", new { accountId = account, from = $"{day:yyyy-MM-dd}" })).StatusCode);
        bank.Lines.Add(FakeEnableBanking.Line("r1", $"{day:yyyy-MM-dd}", "12.50", "DBIT", "Secret Shop"));
        await using var data = NpgsqlDataSource.Create(api.Db.ConnectionString("ctrack_worker"));
        var way = new PluginClient(new HttpClient(), null, new PluginRelay(new Db(data)) { Look = TimeSpan.FromMilliseconds(50) }, NullLogger<PluginClient>.Instance);
        async Task WorkAsync()
        {
            Assert.Equal(1, await new SourceSchedule(data, NullLogger<SourceSchedule>.Instance).RunOnceAsync(default));
            await new IntegrationSyncJob(data, new Db(data), [new PluginSourceProvider(BankHost.About, new Db(data), way)], new CredentialProtector(new ConfigurationBuilder().Build()), NullLogger<IntegrationSyncJob>.Instance)
                .HandleAsync(JsonSerializer.SerializeToElement(new { connectionId = source }), default);
        }
        Task<string?> ProblemAsync() => Q.Scalar<string?>(super, null, $"select coalesce(last_error, status) from app.integration_connections where id = '{source}'");
        await WorkAsync();
        Assert.Equal("active", await ProblemAsync());
        Assert.Equal(1L, await Q.Scalar<long>(super, null, $"select count(*) from app.entries where account_id = '{account}' and amount_minor = 1250"));

        // The server has nothing that opens anything, keeps no answer, and nobody else learns of it.
        Assert.Equal(0L, await Q.Scalar<long>(super, null, "select (select count(*) from app.plugin_boxes) + (select count(*) from app.plugin_questions)"));
        Assert.Equal(0L, await Q.Scalar<long>(app, bor, "select (select count(user_id) from app.plugin_computers) + (select count(*) from app.plugin_questions)"));
        Assert.Equal(JsonValueKind.Null, (await AboutAsync(b)).GetProperty("computer").ValueKind);
        Assert.DoesNotContain("Secret Shop", log.ToString());
        foreach (var (role, sql) in new[] { ("ctrack_admin", "select user_id from app.plugin_computers"), ("ctrack_admin", "select answer from app.plugin_questions"), ("ctrack_app", "select token_hash from app.plugin_computers") })
            Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(api.Db.ConnectionString(role), role == "ctrack_app" ? ana : null, sql))).SqlState);
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.CreateClient().PostAsJsonAsync("/agent/plugin/next", new { })).StatusCode);

        // The computer is off: it waits, and goes on as soon as it is back.
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        await Q.Exec(super, null, "update app.plugin_computers set last_seen_at = now() - interval '10 minutes'; update app.integration_connections set next_sync_at = now() where account_id is not null");
        await WorkAsync();
        Assert.Equal("away", await ProblemAsync());
        client = new BankClient(api.CreateClient(), pairing.Token);
        Assert.Null(await client.NextAsync(default));
        Assert.True(await Q.Scalar<bool>(super, null, "select next_sync_at <= now() and last_error is null from app.integration_connections where account_id is not null"));

        // A switched off account, or a pause, is no reason to throw the key away; being disconnected is.
        await Q.Exec(super, null, $"update app.users set status = 'disabled' where id = '{ana}'");
        await Assert.ThrowsAsync<HttpRequestException>(() => client.NextAsync(default));
        await Q.Exec(super, null, $"update app.users set status = 'active' where id = '{ana}'");
        Assert.Equal(HttpStatusCode.NoContent, (await a.DeleteAsync("/api/plugins/bank")).StatusCode);
        await Assert.ThrowsAsync<HttpRequestException>(() => client.NextAsync(default));
        var removed = await (await a.DeleteAsync("/api/plugins/bank/data")).JsonAsync();
        Assert.Equal("ctrack-bank forget", removed.GetProperty("command").GetString());
        // It stops, and the key stays: a server that was restored or taken over can't delete it. Connected again, it is the same key.
        await Assert.ThrowsAsync<DisconnectedException>(() => new Runner(client, PluginOf(home, pairing, bank), log).RunAsync(default));
        Assert.True(home.Paired);
        Assert.DoesNotContain(bank.Asked, x => x.StartsWith("DELETE /sessions/"));
        await a.PutAsJsonAsync("/api/plugins/bank", new { allow = new[] { "add:entries" }, runs = "computer" });
        code = (await a.PostJsonAsync("/api/plugins/bank/computer", new { })).GetProperty("code").GetString()!;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Runner.PairAsync(new BankClient(api.CreateClient(), null), home, "https://other.example.com", code, "PC", default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Runner.PairAsync(new BankClient(api.CreateClient(), null), home, Server, "ABCD-2345", "PC", default));
        Assert.True(home.Paired);
        var again = await Runner.PairAsync(new BankClient(api.CreateClient(), null), home, Server, code, "PC", default);
        Assert.Equal((pairing.Box, Convert.ToHexString(pairing.Master), true), (again.Box, Convert.ToHexString(again.Master), again.Token != pairing.Token));
        // Pairing that was interrupted leaves a key without a token; the next code finishes it.
        home.Save(again with { Token = "" });
        await a.DeleteAsync("/api/plugins/bank/data");
        await a.PutAsJsonAsync("/api/plugins/bank", new { allow = new[] { "add:entries" }, runs = "computer" });
        code = (await a.PostJsonAsync("/api/plugins/bank/computer", new { })).GetProperty("code").GetString()!;
        Assert.Equal(pairing.Box, (await Runner.PairAsync(new BankClient(api.CreateClient(), null), home, Server, code, "PC", default)).Box);
        Assert.True(await PluginOf(home, again, bank).EndAsync(new Storage(again.Box, again.Part)));
        Assert.Contains(bank.Asked, x => x == "DELETE /sessions/s1");
        Assert.Equal(1L, await Q.Scalar<long>(super, null, $"select count(*) from app.entries where account_id = '{account}'"));
    }
}
