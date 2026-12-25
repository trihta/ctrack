using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Ctrack.BankPlugin;
using Ctrack.Core;
using Ctrack.Worker;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Client = Ctrack.Core.BankPlugin;

namespace Ctrack.Tests;

/// <summary>A made-up Enable Banking. It checks every token with the certificate that was "uploaded", as the real one does.</summary>
public sealed class FakeEnableBanking : HttpMessageHandler
{
    public const string ApplicationId = "0f0e0d0c-1111-2222-3333-444455556666", ReturnTo = "https://budget.example.com/settings/bank";
    public string Certificate = "", State = "", Url = "https://tilisy.enablebanking.com/welcome?sessionid=1";
    public List<string> Asked { get; } = [];
    public List<object> Lines { get; } = [];
    public (HttpStatusCode Status, string Error)? Fails;
    public string[] Returns = [ReturnTo];
    public bool Active = true;
    public int Session;
    public string Balance = "1000.00";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.PathAndQuery;
        Assert.Equal("https://api.enablebanking.com", request.RequestUri.GetLeftPart(UriPartial.Authority));
        Asked.Add($"{request.Method} {path}");
        if (!Signed(request.Headers.Authorization!.Parameter!)) return Json(new { message = "x", code = 401 }, HttpStatusCode.Unauthorized);
        if (Fails is { } f && path.Contains("/transactions")) return Json(new { message = "Ana Novak SI56", code = (int)f.Status, error = f.Error }, f.Status);
        var body = request.Content is null ? default : JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct)).RootElement;
        switch (path)
        {
            case "/application": return Json(new { active = Active, redirect_urls = Returns });
            case var p when p.StartsWith("/aspsps?"): return Json(new { aspsps = new[] { new { name = "Test Bank", country = "SI", maximum_consent_validity = 15_552_000 } } });
            case "/auth":
                State = body.GetProperty("state").GetString()!;
                Assert.False(body.GetProperty("access").TryGetProperty("payments", out _));
                Assert.Equal(ReturnTo, body.GetProperty("redirect_url").GetString());
                return Json(new { url = Url });
            case "/sessions":
                if (body.GetProperty("code").GetString() != "good") return Json(new { error = "WRONG_AUTHORIZATION_CODE" }, HttpStatusCode.BadRequest);
                Session++;
                return Json(new { session_id = $"s{Session}", access = new { valid_until = DateTimeOffset.UtcNow.AddDays(180) }, accounts = new[]
                {
                    new { uid = $"u{Session}a", identification_hash = "hash-a", account_id = new { iban = "SI56000000000001234" }, name = "Everyday", currency = "EUR" },
                    new { uid = $"u{Session}b", identification_hash = "hash-b", account_id = new { iban = "SI56000000000009876" }, name = "Dollars", currency = "USD" },
                } });
            case var p when request.Method == HttpMethod.Delete && p.StartsWith("/sessions/"): return Json(new { message = "OK" });
            case var p when p.StartsWith($"/accounts/u{Session}a/balances"):
                return Json(new { balances = new object[] { new { balance_type = "ITAV", balance_amount = new { amount = "1.00", currency = "EUR" } }, new { balance_type = "CLBD", balance_amount = new { amount = Balance, currency = "EUR" } } } });
            case var p when p.StartsWith($"/accounts/u{Session}a/transactions"):
                // Two pages, the first of them empty.
                return p.Contains("continuation_key=next") ? Json(new { transactions = Lines, continuation_key = (string?)null }) : Json(new { transactions = Array.Empty<object>(), continuation_key = "next" });
            default: return Json(new { error = "ACCOUNT_DOES_NOT_EXIST" }, HttpStatusCode.NotFound);
        }
    }

    private bool Signed(string token)
    {
        var parts = token.Split('.');
        static byte[] Bytes(string s) => Convert.FromBase64String(s.Replace('-', '+').Replace('_', '/').PadRight((s.Length + 3) / 4 * 4, '='));
        var head = JsonDocument.Parse(Bytes(parts[0])).RootElement;
        var body = JsonDocument.Parse(Bytes(parts[1])).RootElement;
        if (head.GetProperty("alg").GetString() != "RS256" || head.GetProperty("kid").GetString() != ApplicationId || body.GetProperty("aud").GetString() != "api.enablebanking.com") return false;
        Assert.InRange(body.GetProperty("exp").GetInt64() - body.GetProperty("iat").GetInt64(), 1, 600);
        using var certificate = X509Certificate2.CreateFromPem(Certificate);
        using var key = certificate.GetRSAPublicKey()!;
        return key.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), Bytes(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    private static HttpResponseMessage Json(object o, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = JsonContent.Create(o) };

    public static object Line(string? reference, string on, string amount, string kind, string? other, string? text = null, string status = "BOOK", string currency = "EUR") => new
    {
        entry_reference = reference, booking_date = on, transaction_amount = new { amount, currency }, credit_debit_indicator = kind, status,
        creditor = kind == "DBIT" && other is not null ? new { name = other } : null, debtor = kind == "CRDT" && other is not null ? new { name = other } : null, remittance_information = text is null ? null : new[] { text },
    };
}

/// <summary>The real plugin in memory, with a made-up bank service behind it.</summary>
public sealed class PluginFactory(FakeEnableBanking bank) : WebApplicationFactory<Vault>
{
    public string Folder { get; } = Directory.CreateTempSubdirectory("ctrack-bank").FullName;
    public string KeyFile { get; } = Path.GetTempFileName();
    public StringBuilder Log { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        if (new FileInfo(KeyFile).Length == 0) File.WriteAllText(KeyFile, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        builder.UseSetting("Bank:Folder", Folder).UseSetting("Bank:KeyFile", KeyFile);
        builder.ConfigureLogging(l => l.AddProvider(new Lines(Log)));
        builder.ConfigureTestServices(s => s.AddSingleton(new HttpClient(bank)));
    }

    private sealed class Lines(StringBuilder log) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string name) => this;
        public IDisposable? BeginScope<T>(T state) where T : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<T>(LogLevel level, EventId id, T state, Exception? e, Func<T, Exception?, string> text) { lock (log) log.AppendLine(text(state, e)).AppendLine(e?.ToString()); }
        public void Dispose() { }
    }
}

public sealed class BankPluginTests
{
    private const string Returns = FakeEnableBanking.ReturnTo;
    private static async Task<string> SaysAsync(Func<Task> work) => (await Assert.ThrowsAsync<BankPluginException>(work)).Reason;

    /// <summary>A box as far as the approval at the bank.</summary>
    private static async Task<BankBox> LinkedAsync(Client client, FakeEnableBanking bank)
    {
        var part = RandomNumberGenerator.GetBytes(32);
        var box = new BankBox(await client.CreateAsync(part, default), part);
        bank.Certificate = (await client.StatusAsync(box, default)).Certificate;
        await client.ApplicationAsync(box, FakeEnableBanking.ApplicationId, Returns, default);
        await client.StartAsync(box, "Test Bank", "SI", Returns, "sl", default);
        await client.FinishAsync(box, "good", bank.State, default);
        return box;
    }

    [Fact]
    public async Task A_box_opens_only_with_the_server_key_and_the_persons_part_and_nothing_readable_is_stored()
    {
        var bank = new FakeEnableBanking();
        await using var plugin = new PluginFactory(bank);
        var client = new Client(plugin.CreateClient());
        var (a, b) = (await LinkedAsync(client, bank), await LinkedAsync(client, bank));

        // Another part, somebody else's part, somebody else's file in the place of one's own, one byte changed: always the same answer.
        Assert.Equal("gone", await SaysAsync(() => client.StatusAsync(a with { Part = b.Part }, default)));
        Assert.Equal("gone", await SaysAsync(() => client.StatusAsync(a with { Part = [] }, default)));
        Assert.Equal("gone", await SaysAsync(() => client.StatusAsync(a with { Id = Guid.NewGuid() }, default)));
        Assert.Equal("gone", await SaysAsync(() => client.DeleteAsync(a with { Part = b.Part }, default)));
        string File_(BankBox x) => Path.Combine(plugin.Folder, x.Id.ToString("N"));
        var (mine, theirs) = (await File.ReadAllBytesAsync(File_(a)), await File.ReadAllBytesAsync(File_(b)));
        await File.WriteAllBytesAsync(File_(a), theirs);
        Assert.Equal("gone", await SaysAsync(() => client.StatusAsync(a with { Part = b.Part }, default)));
        foreach (var at in new[] { 0, 5, 40, 60, mine.Length - 1 })
        {
            var broken = mine.ToArray();
            broken[at] ^= 1;
            await File.WriteAllBytesAsync(File_(a), broken);
            Assert.Equal("gone", await SaysAsync(() => client.StatusAsync(a, default)));
        }
        await File.WriteAllBytesAsync(File_(a), mine);
        Assert.Equal(2, (await client.StatusAsync(a, default)).Accounts.Count);

        var stored = Encoding.Latin1.GetString(mine);
        foreach (var word in new[] { "PrivateKey", "BEGIN", "SI56", "Test Bank", FakeEnableBanking.ApplicationId }) Assert.DoesNotContain(word, stored);
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(File_(a)));
        // Every write has a key and a nonce of its own.
        bank.Certificate = (await client.StatusAsync(a, default)).Certificate;
        await client.StartAsync(a, "Test Bank", "SI", Returns, "en", default);
        Assert.NotEqual(mine[1..45], (await File.ReadAllBytesAsync(File_(a)))[1..45]);

        // With another server key the same files are noise.
        Assert.Throws<InvalidOperationException>(() => new Vault(plugin.Folder, new byte[16]));
        await Assert.ThrowsAsync<NoBoxException>(() => new Vault(plugin.Folder, RandomNumberGenerator.GetBytes(32)).UseAsync(a.Id, a.Part, c => Task.FromResult((true, false))));
        await client.DeleteAsync(a, default);
        Assert.False(File.Exists(File_(a)));
        Assert.Contains(bank.Asked, x => x.StartsWith("DELETE /sessions/"));
    }

    [Fact]
    public async Task No_answer_and_no_log_has_the_key_or_what_the_bank_said()
    {
        var bank = new FakeEnableBanking();
        await using var plugin = new PluginFactory(bank);
        var http = plugin.CreateClient();
        var client = new Client(http);
        var box = await LinkedAsync(client, bank);
        bank.Lines.Add(FakeEnableBanking.Line("r1", "2026-12-01", "12.50", "DBIT", "Secret Shop"));
        await client.ReadAsync(box, "hash-a", new DateOnly(2026, 11, 1), default);
        bank.Fails = (HttpStatusCode.BadRequest, "ASPSP_ERROR");
        Assert.Equal("bank", await SaysAsync(() => client.ReadAsync(box, "hash-a", new DateOnly(2026, 11, 1), default)));

        var status = await (await http.PostAsJsonAsync($"/v1/boxes/{box.Id}/status", new { part = box.Part })).Content.ReadAsStringAsync();
        Assert.Contains("BEGIN CERTIFICATE", status);
        foreach (var hidden in new[] { "PRIVATE", "privateKey", "SI56000000000001234", "u1a", "\"s1\"" }) Assert.DoesNotContain(hidden, status);
        var log = plugin.Log.ToString();
        foreach (var hidden in new[] { "Secret Shop", "12.50", "Ana Novak", Convert.ToBase64String(box.Part), "good", bank.State, "hash-a" }) Assert.DoesNotContain(hidden, log);
        // Nothing asked for a payment, and nothing went anywhere else (FakeEnableBanking checks the host).
        Assert.DoesNotContain(bank.Asked, a => a.Contains("payment"));
    }

    [Fact]
    public async Task An_approval_works_once_and_only_for_whom_it_was_started()
    {
        var bank = new FakeEnableBanking();
        await using var plugin = new PluginFactory(bank);
        var client = new Client(plugin.CreateClient());
        var (a, b) = (await LinkedAsync(client, bank), await LinkedAsync(client, bank));
        Assert.Equal("state", await SaysAsync(() => client.FinishAsync(a, "good", bank.State, default)));       // b's, and used
        bank.Certificate = (await client.StatusAsync(a, default)).Certificate;
        await client.StartAsync(a, "Test Bank", "SI", Returns, "en", default);
        Assert.Equal("state", await SaysAsync(() => client.FinishAsync(b, "good", bank.State, default)));
        Assert.Equal("state", await SaysAsync(() => client.FinishAsync(a, "good", "", default)));
        Assert.Equal("refused", await SaysAsync(() => client.FinishAsync(a, "bad", bank.State, default)));
        Assert.Equal("state", await SaysAsync(() => client.FinishAsync(a, "good", bank.State, default)));       // it counted
        // The browser is sent to the service's own address only.
        foreach (var url in new[] { "http://tilisy.enablebanking.com/x", "https://enablebanking.com.evil.example/x", "https://evilenablebanking.com/x", "https://a@evil.example/", "javascript:alert(1)", "" })
        {
            bank.Url = url;
            Assert.Equal("refused", await SaysAsync(() => client.StartAsync(a, "Test Bank", "SI", Returns, "en", default)));
        }
        Assert.Equal("refused", await SaysAsync(() => client.StartAsync(a, "No Such Bank", "SI", Returns, "en", default)));
        // An application that isn't right is not kept.
        bank.Returns = ["https://elsewhere.example.com/"];
        Assert.Equal("return-address", await SaysAsync(() => client.ApplicationAsync(a, FakeEnableBanking.ApplicationId, Returns, default)));
        (bank.Returns, bank.Active) = ([Returns], false);
        Assert.Equal("inactive", await SaysAsync(() => client.ApplicationAsync(a, FakeEnableBanking.ApplicationId, Returns, default)));
        Assert.Equal("application", await SaysAsync(() => client.ApplicationAsync(a, Guid.NewGuid().ToString(), Returns, default)));
        Assert.Equal(2, (await client.StatusAsync(a, default)).Accounts.Count);
    }

    [Fact]
    public async Task Lines_are_read_whole_with_names_that_stay_the_same()
    {
        var bank = new FakeEnableBanking();
        await using var plugin = new PluginFactory(bank);
        var client = new Client(plugin.CreateClient());
        var box = await LinkedAsync(client, bank);
        bank.Lines.AddRange([
            FakeEnableBanking.Line("r1", "2026-12-01", "12.50", "DBIT", "Shop", "Card 1"), FakeEnableBanking.Line("r1", "2026-12-01", "0.30", "DBIT", null, "Fee"),
            FakeEnableBanking.Line(null, "2026-12-02", "2.00", "DBIT", "Kiosk"), FakeEnableBanking.Line(null, "2026-12-02", "2.00", "DBIT", "Kiosk"),
            FakeEnableBanking.Line("r2", "2026-12-03", "-1500", "CRDT", "Work"), FakeEnableBanking.Line("r3", "2026-12-04", "9.99", "DBIT", "Later", status: "PDNG"),
            FakeEnableBanking.Line("r4", "2026-10-01", "7", "DBIT", "Too old"), FakeEnableBanking.Line("r5", "2026-12-04", "abc", "DBIT", "Broken")]);
        async Task<List<BankLine>> ReadAsync() => (await client.ReadAsync(box, "hash-a", new DateOnly(2026, 11, 1), default)).Lines;
        var lines = await ReadAsync();
        Assert.Equal(["Shop 12.50 out", " 0.30 out", "Kiosk 2.00 out", "Kiosk 2.00 out", "Work 1500 in"], lines.Select(l => $"{l.Name} {l.Amount} {(l.In ? "in" : "out")}"));
        Assert.Equal(5, lines.Select(l => l.Id).Distinct().Count());
        Assert.Equal(lines.Select(l => l.Id), (await ReadAsync()).Select(l => l.Id));
        Assert.Equal("expired", await SaysAsync(() => client.ReadAsync(box, "hash-x", new DateOnly(2026, 11, 1), default)));
        foreach (var (error, says) in new[] { ("EXPIRED_SESSION", "expired"), ("ASPSP_RATE_LIMIT_EXCEEDED", "busy"), ("ASPSP_TIMEOUT", "bank"), ("WRONG_REQUEST_PARAMETERS", "refused") })
        {
            bank.Fails = (HttpStatusCode.BadRequest, error);
            Assert.Equal(says, await SaysAsync(ReadAsync));
        }
    }

    [Fact]
    public async Task A_real_account_is_bound_to_one_here_and_its_payments_arrive()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var bank = new FakeEnableBanking();
        await using var plugin = new PluginFactory(bank);
        var client = new Client(plugin.CreateClient());
        await using var api = new ApiFactory(await TestDatabase.CreateAsync(), new Dictionary<string, string?> { ["Auth:Domain"] = "budget.example.com" });
        var host = api.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton(client)));
        HttpClient As(Guid user) { var c = host.CreateClient(); c.DefaultRequestHeaders.Add(TestAuthHandler.Header, user.ToString()); c.DefaultRequestHeaders.Add("X-Ctrack-Csrf", "1"); return c; }
        var (ana, bor) = (await api.UserAsync("ana"), await api.UserAsync("bor"));
        var (a, b) = (As(ana), As(bor));
        var super = api.Db.ConnectionString("super");
        async Task<HttpStatusCode> PostAsync(HttpClient c, string url, object? body = null) => (await c.PostAsJsonAsync(url, body ?? new { })).StatusCode;

        Assert.Equal(HttpStatusCode.NotFound, await PostAsync(a, "/api/bank/application", new { applicationId = FakeEnableBanking.ApplicationId }));
        Assert.Equal(HttpStatusCode.NoContent, await PostAsync(a, "/api/bank/key"));
        Assert.Equal(HttpStatusCode.NoContent, await PostAsync(a, "/api/bank/key")); // twice makes one
        Assert.Single(Directory.GetFiles(plugin.Folder));
        bank.Certificate = await a.GetStringAsync("/api/bank/certificate");
        Assert.Equal(HttpStatusCode.BadRequest, await PostAsync(a, "/api/bank/application", new { applicationId = "no" }));
        Assert.Equal(HttpStatusCode.NoContent, await PostAsync(a, "/api/bank/application", new { applicationId = FakeEnableBanking.ApplicationId }));
        Assert.StartsWith("https://tilisy.enablebanking.com/", (await a.PostJsonAsync("/api/bank/start", new { bank = "Test Bank", country = "SI" })).GetProperty("url").GetString());
        Assert.Equal(HttpStatusCode.Conflict, await PostAsync(a, "/api/bank/finish", new { code = "good", state = "x" }));
        await a.PostJsonAsync("/api/bank/start", new { bank = "Test Bank", country = "SI" });
        await a.PostJsonAsync("/api/bank/finish", new { code = "good", state = bank.State });

        // One real account, one here; same currency; only where one may enter something; not somebody else's.
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-10);
        var everyday = (await a.PostJsonAsync("/api/accounts", new { name = "Everyday", currency = "EUR" })).Id();
        var other = (await a.PostJsonAsync("/api/accounts", new { name = "Other", currency = "EUR" })).Id();
        var bors = (await b.PostJsonAsync("/api/accounts", new { name = "Bor's", currency = "EUR" })).Id();
        object Bind(string real, Guid account) => new { @ref = real, accountId = account, from = $"{day:yyyy-MM-dd}", matchBalance = true };
        Assert.Equal(HttpStatusCode.NotFound, await PostAsync(a, "/api/bank/bindings", Bind("hash-a", bors)));
        Assert.Equal(HttpStatusCode.NotFound, await PostAsync(a, "/api/bank/bindings", Bind("hash-x", everyday)));
        Assert.Equal(HttpStatusCode.BadRequest, await PostAsync(a, "/api/bank/bindings", Bind("hash-b", everyday)));
        var connection = (await a.PostJsonAsync("/api/bank/bindings", Bind("hash-a", everyday))).Id();

        // Typed by hand before the bank knew it: recognised, not entered twice.
        await a.PostJsonAsync("/api/entries", new { accountId = everyday, kind = "expense", occurredOn = $"{day.AddDays(1):yyyy-MM-dd}", amountMinor = 1250, payee = "Shop" });
        bank.Lines.AddRange([FakeEnableBanking.Line("r1", $"{day.AddDays(2):yyyy-MM-dd}", "12.50", "DBIT", "Shop"), FakeEnableBanking.Line("r2", $"{day.AddDays(3):yyyy-MM-dd}", "100.00", "CRDT", "Work")]);
        await using var data = NpgsqlDataSource.Create(api.Db.ConnectionString("ctrack_worker"));
        async Task<int> WorkAsync()
        {
            var due = await new BankSchedule(data, NullLogger<BankSchedule>.Instance).RunOnceAsync(default);
            if (due > 0) await new IntegrationSyncJob(data, new Db(data), [new BankPluginProvider(data, client)], new CredentialProtector(new ConfigurationBuilder().Build()), NullLogger<IntegrationSyncJob>.Instance)
                .HandleAsync(JsonSerializer.SerializeToElement(new { connectionId = connection }), default);
            return due;
        }
        async Task<JsonElement> AccountAsync(HttpClient c, Guid id) => (await c.GetJsonAsync("/api/accounts")).EnumerateArray().Single(x => x.Id() == id);
        async Task<JsonElement> BoundAsync() => (await a.GetJsonAsync("/api/bank/bindings")).EnumerateArray().Single();

        Assert.Equal(1, await WorkAsync());
        Assert.Equal(0, await WorkAsync()); // not again for twelve hours
        var here = await AccountAsync(a, everyday);
        Assert.Equal((100_000L, "mine"), (here.GetProperty("balanceMinor").GetInt64(), here.GetProperty("bank").GetString())); // set to the bank's, once
        Assert.Equal(100_000 - 10_000 + 1250, here.GetProperty("openingMinor").GetInt64());
        Assert.Equal(2L, await Q.Scalar<long>(super, null, $"select count(*) from app.entries where account_id = '{everyday}'"));
        Assert.Equal(0L, await Q.Scalar<long>(super, null, "select count(payload) from app.import_staging"));
        Assert.Equal("SI56 … 1234", (await BoundAsync()).GetProperty("number").GetString());
        Assert.Equal(HttpStatusCode.Conflict, await PostAsync(a, $"/api/bank/bindings/{connection}/update")); // read a moment ago

        // Read again with a new line and another balance: the difference shows, nothing is moved by itself.
        async Task AgainAsync() { await Q.Exec(super, null, "update app.integration_connections set next_sync_at = now(), last_sync_at = now() - interval '1 day'"); await WorkAsync(); }
        bank.Lines.Add(FakeEnableBanking.Line("r3", $"{day.AddDays(4):yyyy-MM-dd}", "20.00", "DBIT", "Cafe"));
        bank.Balance = "985.00";
        await AgainAsync();
        Assert.Equal(98_000, (await AccountAsync(a, everyday)).GetProperty("balanceMinor").GetInt64());
        Assert.Equal(98_500, (await BoundAsync()).GetProperty("balanceMinor").GetInt64());
        Assert.Equal(HttpStatusCode.NotFound, await PostAsync(b, $"/api/bank/bindings/{connection}/match"));
        Assert.Equal(HttpStatusCode.NoContent, await PostAsync(a, $"/api/bank/bindings/{connection}/match"));
        Assert.Equal(98_500, (await AccountAsync(a, everyday)).GetProperty("balanceMinor").GetInt64());

        // The bank is busy: later, without five tries. The access ended: nothing until it is approved again, then it goes on.
        bank.Fails = (HttpStatusCode.TooManyRequests, "ASPSP_RATE_LIMIT_EXCEEDED");
        await AgainAsync();
        Assert.Equal(("active", "busy"), ((await BoundAsync()).GetProperty("status").GetString(), (await BoundAsync()).GetProperty("problem").GetString()));
        bank.Fails = (HttpStatusCode.Unauthorized, "EXPIRED_SESSION");
        await AgainAsync();
        Assert.Equal("expired", (await BoundAsync()).GetProperty("status").GetString());
        await Q.Exec(super, null, "update app.integration_connections set next_sync_at = now()");
        Assert.Equal(0, await WorkAsync());
        bank.Fails = null;
        await a.PostJsonAsync("/api/bank/start", new { bank = "Test Bank", country = "SI" });
        Assert.Equal(1, (await a.PostJsonAsync("/api/bank/finish", new { code = "good", state = bank.State })).GetProperty("renewed").GetInt32());
        Assert.Equal(1, await WorkAsync());
        Assert.Equal(3L, await Q.Scalar<long>(super, null, $"select count(*) from app.entries where account_id = '{everyday}'"));

        // Others: see on a shared account that a bank feeds it, can't bind it a second time, and nothing else.
        await a.PostJsonAsync($"/api/accounts/{everyday}/members", new { email = "bor@example.com", role = "contributor" });
        Assert.Equal("other", (await AccountAsync(b, everyday)).GetProperty("bank").GetString());
        Assert.Equal(0, (await b.GetJsonAsync("/api/bank/bindings")).GetArrayLength());
        Assert.Equal(HttpStatusCode.NotFound, (await b.DeleteAsync($"/api/bank/bindings/{connection}")).StatusCode);
        foreach (var (role, sql) in new[] { ("ctrack_admin", "select part from app.bank_boxes"), ("ctrack_admin", "select bank_name from app.integration_connections"), ("ctrack_worker", "delete from app.bank_boxes") })
            Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(api.Db.ConnectionString(role), null, sql))).SqlState);
        Assert.Equal(0L, await Q.Scalar<long>(api.Db.ConnectionString("ctrack_app"), bor, "select count(*) from app.bank_boxes"));
        var end = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(180);
        Assert.Contains((await a.GetJsonAsync($"/api/calendar?from={end.AddDays(-2):yyyy-MM-dd}&to={end.AddDays(2):yyyy-MM-dd}")).EnumerateArray(), x => x.GetProperty("kind").GetString() == "bank");

        // Moved to another account, unbound, and all of it removed: entries stay, the key is gone.
        connection = (await a.PostJsonAsync("/api/bank/bindings", Bind("hash-a", other))).Id();
        await Q.Exec(super, null, $"update app.users set status = 'disabled' where id = '{ana}'");
        Assert.Equal(0, await WorkAsync());
        await Q.Exec(super, null, $"update app.users set status = 'active' where id = '{ana}'");
        Assert.Equal(JsonValueKind.Null, (await AccountAsync(a, everyday)).GetProperty("bank").ValueKind);
        Assert.Equal(HttpStatusCode.NoContent, (await a.DeleteAsync($"/api/bank/bindings/{connection}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.DeleteAsync("/api/bank")).StatusCode);
        Assert.Empty(Directory.GetFiles(plugin.Folder));
        Assert.Equal(0L, await Q.Scalar<long>(super, null, "select count(*) from app.bank_boxes"));
        Assert.Equal(3L, await Q.Scalar<long>(super, null, $"select count(*) from app.entries where account_id = '{everyday}'"));
    }

    [Fact]
    public async Task Without_the_plugin_everything_else_works()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var a = api.As(await api.UserAsync("ana"));
        Assert.False((await a.GetJsonAsync("/api/bank")).GetProperty("there").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, (await a.PostAsJsonAsync("/api/bank/key", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.As(null).GetAsync("/api/bank")).StatusCode);
        await a.PostJsonAsync("/api/accounts", new { name = "By hand" });
        Assert.Equal(JsonValueKind.Null, (await a.GetJsonAsync("/api/accounts"))[0].GetProperty("bank").ValueKind);
    }
}
