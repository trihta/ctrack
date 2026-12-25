using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ctrack.BankAgent;
using Ctrack.Banking;
using Ctrack.Core;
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
    private static Desk DeskOf(Home home, Pairing p, FakeEnableBanking bank, Action<string>? log = null) =>
        new(home.Vault(p), new EnableBanking(new HttpClient(bank), TimeProvider.System, log ?? (_ => { })), TimeProvider.System, log ?? (_ => { }), a => Runner.ReturnsTo(p.Server, a));

    [Fact]
    public async Task What_opens_the_key_is_for_this_account_of_the_computer_only()
    {
        var home = NewHome();
        Assert.Null(home.Load());
        var pairing = new Pairing(Server, "ctrk_secret-token", RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32), Guid.Empty);
        home.Save(pairing);
        var box = await DeskOf(home, pairing, new FakeEnableBanking()).CreateAsync(pairing.Part);
        home.Save(pairing with { Box = box });
        var back = home.Load()!;
        Assert.Equal((pairing.Token, box, Convert.ToHexString(pairing.Master)), (back.Token, back.Box, Convert.ToHexString(back.Master)));

        var file = Path.Combine(home.Folder, "pairing.bin");
        if (OperatingSystem.IsWindows())
        {
            // Encrypted for the Windows account: neither the token nor the keys can be read from the file.
            var stored = await File.ReadAllBytesAsync(file);
            Assert.DoesNotContain("ctrk_", Encoding.Latin1.GetString(stored));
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
    public async Task It_answers_only_what_it_knows_and_sends_people_back_to_its_own_server_only()
    {
        var (home, bank) = (NewHome(), new FakeEnableBanking());
        var p = new Pairing(Server, "t", RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32), Guid.Empty);
        home.Save(p);
        var desk = DeskOf(home, p, bank);
        var box = await desk.CreateAsync(p.Part);
        var status = await desk.AnswerAsync(box, p.Part, "status", new Ask());
        bank.Certificate = JsonSerializer.SerializeToElement(status.Body, Desk.Web).GetProperty("certificate").GetString()!;
        Assert.DoesNotContain("PRIVATE", JsonSerializer.Serialize(status.Body));
        // A server that was taken over names another address, to get the code of the approval there.
        bank.Returns = ["https://evil.example/settings/bank", FakeEnableBanking.ReturnTo];
        foreach (var wrong in new[] { "https://evil.example/settings/bank", $"{Server}.evil.example/settings/bank", $"{Server}/other", "" })
        {
            Assert.Equal(409, (await desk.AnswerAsync(box, p.Part, "application", new Ask(FakeEnableBanking.ApplicationId, wrong))).Status);
            Assert.Equal(409, (await desk.AnswerAsync(box, p.Part, "start", new Ask(ReturnTo: wrong, Country: "SI", Bank: "Test Bank"))).Status);
        }
        Assert.Empty(bank.Asked);
        Assert.Equal(204, (await desk.AnswerAsync(box, p.Part, "application", new Ask(FakeEnableBanking.ApplicationId, FakeEnableBanking.ReturnTo))).Status);
        foreach (var unknown in new[] { "key", "export", "pay", "", "STATUS" }) Assert.Equal(400, (await desk.AnswerAsync(box, p.Part, unknown, new Ask())).Status);
        Assert.Contains("ExecStart=\"/home/ana/my %% dir/ctrack-bank\" run", Startup.Unit("/home/ana/my % dir/ctrack-bank"));
    }

    [Fact]
    public async Task The_key_stays_on_the_computer_and_the_payments_arrive()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync(), new Dictionary<string, string?> { ["Auth:Domain"] = "budget.example.com", ["Bank:HoldSeconds"] = "1" });
        var (ana, bor) = (await api.UserAsync("ana"), await api.UserAsync("bor"));
        var (a, b) = (api.As(ana), api.As(bor));
        var (super, app) = (api.Db.ConnectionString("super"), api.Db.ConnectionString("ctrack_app"));
        var (home, bank, log) = (NewHome(), new FakeEnableBanking(), new StringWriter());

        // A wrong code leaves nothing behind; the right one works once.
        await Assert.ThrowsAsync<InvalidOperationException>(() => Runner.PairAsync(new BankClient(api.CreateClient(), null), home, Server, "ABCD-2345", "PC", default));
        Assert.False(home.Paired);
        var code = (await a.PostJsonAsync("/api/bank/computer", new { })).GetProperty("code").GetString()!;
        var pairing = await Runner.PairAsync(new BankClient(api.CreateClient(), null), home, Server, code, "PC", default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Runner.PairAsync(new BankClient(api.CreateClient(), null), NewHome(), Server, code, "PC", default));
        Assert.Equal(HttpStatusCode.Conflict, (await a.PostAsJsonAsync("/api/bank/computer", new { })).StatusCode);

        // Paired but not heard of yet: said at once, without waiting.
        var page = await a.GetJsonAsync("/api/bank");
        Assert.Equal((true, false), (page.GetProperty("started").GetBoolean(), page.GetProperty("computer").GetProperty("online").GetBoolean()));
        Assert.Equal(HttpStatusCode.Conflict, (await a.GetAsync("/api/bank/certificate")).StatusCode);

        using var stop = new CancellationTokenSource();
        var client = new BankClient(api.CreateClient(), pairing.Token);
        var running = new Runner(client, home, pairing, DeskOf(home, pairing, bank, log.WriteLine), log) { Pause = TimeSpan.FromMilliseconds(50) }.RunAsync(stop.Token);
        async Task<JsonElement> UntilAsync(Func<JsonElement, bool> right)
        {
            for (var i = 0; ; i++)
            {
                var now = await a.GetJsonAsync("/api/bank");
                if (right(now)) return now;
                Assert.True(i < 100, now.GetRawText());
                await Task.Delay(100);
            }
        }
        await UntilAsync(x => x.GetProperty("computer").GetProperty("online").GetBoolean());
        bank.Certificate = await a.GetStringAsync("/api/bank/certificate");
        Assert.Contains("BEGIN CERTIFICATE", bank.Certificate);
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/api/bank/application", new { applicationId = FakeEnableBanking.ApplicationId })).StatusCode);
        await a.PostJsonAsync("/api/bank/start", new { bank = "Test Bank", country = "SI" });
        await a.PostJsonAsync("/api/bank/finish", new { code = "good", state = bank.State });
        Assert.Equal(2, (await UntilAsync(x => x.GetProperty("ready").GetBoolean())).GetProperty("found").GetArrayLength());

        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-5);
        var account = (await a.PostJsonAsync("/api/accounts", new { name = "Everyday" })).Id();
        await a.PostJsonAsync("/api/bank/bindings", new { @ref = "hash-a", accountId = account, from = $"{day:yyyy-MM-dd}" });
        bank.Lines.Add(FakeEnableBanking.Line("r1", $"{day:yyyy-MM-dd}", "12.50", "DBIT", "Secret Shop"));
        await using var data = NpgsqlDataSource.Create(api.Db.ConnectionString("ctrack_worker"));
        var plugin = new Core.BankPlugin(null, new BankRelay(new Db(data)) { Look = TimeSpan.FromMilliseconds(50) });
        async Task WorkAsync()
        {
            Assert.Equal(1, await new BankSchedule(data, NullLogger<BankSchedule>.Instance).RunOnceAsync(default));
            var id = await Q.Scalar<Guid>(super, null, "select id from app.integration_connections");
            await new IntegrationSyncJob(data, new Db(data), [new BankPluginProvider(data, plugin)], new CredentialProtector(new ConfigurationBuilder().Build()), NullLogger<IntegrationSyncJob>.Instance)
                .HandleAsync(JsonSerializer.SerializeToElement(new { connectionId = id }), default);
        }
        Task<string?> ProblemAsync() => Q.Scalar<string?>(super, null, "select coalesce(last_error, status) from app.integration_connections");
        await WorkAsync();
        Assert.Equal("active", await ProblemAsync());
        Assert.Equal(1L, await Q.Scalar<long>(super, null, $"select count(*) from app.entries where account_id = '{account}' and amount_minor = 1250"));

        // The server has nothing that opens anything, keeps no answer, and nobody else learns of it.
        Assert.Equal(0L, await Q.Scalar<long>(super, null, "select (select count(*) from app.bank_boxes) + (select count(*) from app.bank_questions)"));
        Assert.Equal(0L, await Q.Scalar<long>(app, bor, "select (select count(user_id) from app.bank_agents) + (select count(*) from app.bank_questions)"));
        Assert.Equal(JsonValueKind.Null, (await b.GetJsonAsync("/api/bank")).GetProperty("computer").ValueKind);
        Assert.DoesNotContain("Secret Shop", log.ToString());
        foreach (var (role, sql) in new[] { ("ctrack_admin", "select user_id from app.bank_agents"), ("ctrack_admin", "select answer from app.bank_questions"), ("ctrack_app", "select token_hash from app.bank_agents") })
            Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(api.Db.ConnectionString(role), role == "ctrack_app" ? ana : null, sql))).SqlState);
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.CreateClient().PostAsJsonAsync("/agent/bank/next", new { })).StatusCode);
        // One place for a key.
        Assert.Equal("23505", (await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(app, ana, "insert into app.bank_boxes (box, part) values (gen_random_uuid(), decode(repeat('ab', 32), 'hex'))"))).SqlState);

        // The computer is off: it waits, and goes on as soon as it is back.
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        await Q.Exec(super, null, "update app.bank_agents set last_seen_at = now() - interval '10 minutes'; update app.integration_connections set next_sync_at = now()");
        await WorkAsync();
        Assert.Equal("away", await ProblemAsync());
        client = new BankClient(api.CreateClient(), pairing.Token);
        Assert.Null(await client.NextAsync(default));
        Assert.True(await Q.Scalar<bool>(super, null, "select next_sync_at <= now() and last_error is null from app.integration_connections"));

        // A switched off account is no reason to throw the key away; being disconnected is.
        await Q.Exec(super, null, $"update app.users set status = 'disabled' where id = '{ana}'");
        await Assert.ThrowsAsync<HttpRequestException>(() => client.NextAsync(default));
        await Q.Exec(super, null, $"update app.users set status = 'active' where id = '{ana}'");
        Assert.Equal(HttpStatusCode.NoContent, (await a.DeleteAsync("/api/bank")).StatusCode);
        Assert.True(home.Paired);
        await Assert.ThrowsAsync<DisconnectedException>(() => new Runner(client, home, pairing, DeskOf(home, pairing, bank), log).RunAsync(default));
        Assert.False(home.Paired);
        Assert.Contains(bank.Asked, x => x == "DELETE /sessions/s1");
        Assert.Equal(1L, await Q.Scalar<long>(super, null, $"select count(*) from app.entries where account_id = '{account}'"));
    }
}
