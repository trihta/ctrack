using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Ctrack.Banking;
using Ctrack.Api;
using Ctrack.Core;
using Ctrack.Plugins;
using Ctrack.Worker;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Ctrack.Tests;

/// <summary>A made-up Enable Banking. It checks every token with the certificate that was "uploaded", as the real one does.</summary>
public sealed class FakeEnableBanking : HttpMessageHandler
{
    public const string ApplicationId = "0f0e0d0c-1111-2222-3333-444455556666", ReturnTo = "https://budget.example.com/p/bank/main";
    public string Certificate = "", State = "", Url = "https://tilisy.enablebanking.com/welcome?sessionid=1";
    public List<string> Asked { get; } = [];
    public List<object> Lines { get; } = [];
    public (HttpStatusCode Status, string Error)? Fails;
    public string[] Returns = [ReturnTo];
    public bool Active = true;
    public int Session;
    public string Balance = "1000.00";
    /// <summary>The kinds of balance it gives; the booked one is <see cref="Balance"/>, the others are 1.00.</summary>
    public string[] Balances = ["ITAV", "ITBD"];
    public string? BalanceOn;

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
                return Json(new { balances = Balances.Select(b => new { balance_type = b, balance_amount = new { amount = b is "CLBD" or "ITBD" ? Balance : "1.00", currency = "EUR" }, reference_date = b == "CLBD" ? BalanceOn : null }) });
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

/// <summary>The bank plugin with a made-up bank service behind it; every question and answer goes over the wire and through the check, as in life.</summary>
public sealed class BankHost
{
    public const string Returns = FakeEnableBanking.ReturnTo;
    public static Plugin About => Plugin.Find("bank")!;
    public string Folder { get; } = Directory.CreateTempSubdirectory("ctrack-bank").FullName;
    public byte[] Key { get; } = RandomNumberGenerator.GetBytes(32);
    public StringBuilder Log { get; } = new();
    public FakeEnableBanking Bank { get; } = new();
    public BankPlugin It { get; }

    public BankHost() => It = new(new Vault(Folder, Key), new EnableBanking(new HttpClient(Bank), TimeProvider.System, t => Log.AppendLine(t)), TimeProvider.System, a => a.Storage);

    public static Storage NewSeat() => new(Guid.NewGuid(), RandomNumberGenerator.GetBytes(32));
    public string FileOf(Storage at) => Path.Combine(Folder, at.Box.ToString("N"));

    public static async Task<Answer> OverTheWireAsync(IPlugin plugin, Ask ask)
    {
        var asked = JsonSerializer.Deserialize<Ask>(JsonSerializer.Serialize(ask, Wire.Json), Wire.Json)!;
        var answer = JsonSerializer.Deserialize<Answer>(JsonSerializer.Serialize(await plugin.AnswerAsync(asked, default), Wire.Json), Wire.Json)!;
        Assert.Null(Check.Problem(About, ask, answer));
        return answer;
    }

    public static Ask Look(Storage? at) => new("main", "en", new DateOnly(2027, 1, 1), true, [], Address: Returns, Storage: at);
    public Task<Answer> PressAsync(Storage at, string what, params (string, string)[] values) => OverTheWireAsync(It, Look(at) with { Do = what, Values = values.ToDictionary(v => v.Item1, v => v.Item2) });
    public async Task<string> ProblemAsync(Storage at, string what, params (string, string)[] values) => (await PressAsync(at, what, values)).Problem ?? "";
    public async Task<PageView> PageAsync(Storage at) => (await OverTheWireAsync(It, Look(at))).Page!;
    public Task<Answer> ReadAsync(Storage at, string source = "hash-a") => OverTheWireAsync(It, Look(at) with { Read = new ReadAsk(source, new DateOnly(2026, 11, 1)) });
    public static string CertificateOf(PageView page) => page.Blocks.SelectMany(b => b.Steps ?? []).SelectMany(b => b).Single(b => b.Kind == "file").Text!;

    /// <summary>A box as far as the application ID.</summary>
    public async Task<Storage> ReadyAsync()
    {
        var at = NewSeat();
        await PressAsync(at, "make");
        Bank.Certificate = CertificateOf(await PageAsync(at));
        Assert.Null((await PressAsync(at, "application", ("id", FakeEnableBanking.ApplicationId))).Problem);
        return at;
    }

    /// <summary>And with the approval at the bank.</summary>
    public async Task<Storage> LinkedAsync()
    {
        var at = await ReadyAsync();
        Assert.Equal(Bank.Url, (await PressAsync(at, "start", ("bank", "Test Bank"))).Go);
        Assert.Equal(2, (await PressAsync(at, "back", ("code", "good"), ("state", Bank.State))).Sources!.Count);
        return at;
    }

    /// <summary>The way to a plugin without a network.</summary>
    public sealed class Way(IPlugin plugin) : HttpMessageHandler
    {
        public List<string> Heard { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var text = await request.Content!.ReadAsStringAsync(ct);
            lock (Heard) Heard.Add(request.RequestUri + "\n" + request.Headers + text);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(await plugin.AnswerAsync(JsonSerializer.Deserialize<Ask>(text, Wire.Json)!, ct), options: Wire.Json) };
        }
    }
}

public sealed class BankPluginTests
{
    [Fact]
    public async Task A_box_opens_only_with_the_server_key_and_the_persons_part_and_nothing_readable_is_stored()
    {
        var host = new BankHost();
        var (a, b) = (await host.LinkedAsync(), await host.LinkedAsync());
        async Task<string> TroubleAsync(Storage at) => (await host.ReadAsync(at)).Trouble ?? "";

        // Another part, somebody else's part, somebody else's file in the place of one's own, one byte changed: always the same answer.
        foreach (var wrong in new[] { a with { Part = b.Part }, a with { Part = [] }, a with { Box = Guid.NewGuid() } }) Assert.Equal("gone", await TroubleAsync(wrong));
        await BankHost.OverTheWireAsync(host.It, BankHost.Look(a with { Part = b.Part }) with { End = true });
        Assert.True(File.Exists(host.FileOf(a)));
        // Nor is it written over by making a new key.
        await host.PressAsync(a with { Part = b.Part }, "make");
        var (mine, theirs) = (await File.ReadAllBytesAsync(host.FileOf(a)), await File.ReadAllBytesAsync(host.FileOf(b)));
        await File.WriteAllBytesAsync(host.FileOf(a), theirs);
        Assert.Equal("gone", await TroubleAsync(a with { Part = b.Part }));
        foreach (var at in new[] { 0, 5, 40, 60, mine.Length - 1 })
        {
            var broken = mine.ToArray();
            broken[at] ^= 1;
            await File.WriteAllBytesAsync(host.FileOf(a), broken);
            Assert.Equal("gone", await TroubleAsync(a));
        }
        Assert.Contains("no longer accessible", (await host.PageAsync(a)).Blocks.Single().Text);
        await File.WriteAllBytesAsync(host.FileOf(a), mine);
        host.Bank.Certificate = await new Vault(host.Folder, host.Key).UseAsync(a.Box, a.Part, c => Task.FromResult((c.Certificate, false)));
        Assert.DoesNotContain((await host.PageAsync(a)).Blocks, x => x.Tone == "bad");

        var stored = Encoding.Latin1.GetString(mine);
        foreach (var word in new[] { "PrivateKey", "BEGIN", "SI56", "Test Bank", FakeEnableBanking.ApplicationId }) Assert.DoesNotContain(word, stored);
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(host.FileOf(a)));
        // Every write has a key and a nonce of its own.
        await host.PressAsync(a, "start", ("bank", "Test Bank"));
        Assert.NotEqual(mine[1..45], (await File.ReadAllBytesAsync(host.FileOf(a)))[1..45]);

        // With another server key the same files are noise.
        Assert.Throws<InvalidOperationException>(() => new Vault(host.Folder, new byte[16]));
        await Assert.ThrowsAsync<NoBoxException>(() => new Vault(host.Folder, RandomNumberGenerator.GetBytes(32)).UseAsync(a.Box, a.Part, c => Task.FromResult((true, false))));
        await BankHost.OverTheWireAsync(host.It, BankHost.Look(a) with { End = true });
        Assert.False(File.Exists(host.FileOf(a)));
        Assert.Contains(host.Bank.Asked, x => x.StartsWith("DELETE /sessions/"));
    }

    [Fact]
    public async Task No_page_and_no_log_has_the_key_or_what_the_bank_said()
    {
        var host = new BankHost();
        var fresh = BankHost.NewSeat();
        await host.PressAsync(fresh, "make");
        var at = await host.LinkedAsync();
        host.Bank.Lines.Add(FakeEnableBanking.Line("r1", "2026-12-01", "12.50", "DBIT", "Secret Shop"));
        Assert.Single((await host.ReadAsync(at)).Lines!);
        host.Bank.Fails = (HttpStatusCode.BadRequest, "ASPSP_ERROR");
        Assert.Equal("unreachable", (await host.ReadAsync(at)).Trouble);

        var pages = JsonSerializer.Serialize(await host.PageAsync(fresh), Wire.Json) + JsonSerializer.Serialize(await host.PageAsync(at), Wire.Json);
        Assert.Contains("BEGIN CERTIFICATE", pages);
        foreach (var hidden in new[] { "PRIVATE", "privateKey", "SI56000000000001234", "u1a", "\"s1\"" }) Assert.DoesNotContain(hidden, pages);
        var log = host.Log.ToString();
        foreach (var hidden in new[] { "Secret Shop", "12.50", "Ana Novak", Convert.ToBase64String(at.Part), "good", host.Bank.State, "hash-a" }) Assert.DoesNotContain(hidden, log);
        // Nothing asked for a payment, and nothing went anywhere else (FakeEnableBanking checks the host).
        Assert.DoesNotContain(host.Bank.Asked, a => a.Contains("payment"));
    }

    [Fact]
    public async Task An_approval_works_once_and_only_for_whom_it_was_started()
    {
        var host = new BankHost();
        var bank = host.Bank;
        var a = await host.LinkedAsync();
        var hers = bank.Certificate;
        var b = await host.LinkedAsync();
        const string Old = "has expired or was not started here", Refused = "rejected the request";
        Assert.Contains(Old, await host.ProblemAsync(a, "back", ("code", "good"), ("state", bank.State)));   // b's, and used
        bank.Certificate = hers;
        await host.PressAsync(a, "start", ("bank", "Test Bank"));
        Assert.Contains(Old, await host.ProblemAsync(b, "back", ("code", "good"), ("state", bank.State)));
        Assert.Contains(Old, await host.ProblemAsync(a, "back", ("code", "good")));
        Assert.Contains(Refused, await host.ProblemAsync(a, "back", ("code", "bad"), ("state", bank.State)));
        Assert.Contains(Old, await host.ProblemAsync(a, "back", ("code", "good"), ("state", bank.State)));   // it counted
        await host.PressAsync(a, "start", ("bank", "Test Bank"));
        Assert.Contains("did not grant access", await host.ProblemAsync(a, "back", ("error", "access_denied"), ("state", bank.State)));
        // The browser is sent to the service's own address only.
        foreach (var url in new[] { "http://tilisy.enablebanking.com/x", "https://enablebanking.com.evil.example/x", "https://evilenablebanking.com/x", "https://a@evil.example/", "javascript:alert(1)", "" })
        {
            bank.Url = url;
            Assert.Contains(Refused, await host.ProblemAsync(a, "start", ("bank", "Test Bank")));
        }
        Assert.Equal("Select a bank", await host.ProblemAsync(a, "start", ("bank", "No Such Bank")));
        // An application that isn't right is not kept.
        bank.Returns = ["https://elsewhere.example.com/"];
        Assert.Contains("redirect address", await host.ProblemAsync(a, "application", ("id", FakeEnableBanking.ApplicationId)));
        (bank.Returns, bank.Active) = ([BankHost.Returns], false);
        Assert.Contains("not active yet", await host.ProblemAsync(a, "application", ("id", FakeEnableBanking.ApplicationId)));
        Assert.Contains("does not recognise this application ID", await host.ProblemAsync(a, "application", ("id", Guid.NewGuid().ToString())));
        Assert.Contains("not a valid application ID", await host.ProblemAsync(a, "application", ("id", "no")));
        // The right one still signs: otherwise this would be "gone". (The made-up service knows only the accounts of the last approval, b's.)
        Assert.Equal("refused", (await host.ReadAsync(a)).Trouble);
    }

    [Fact]
    public async Task Lines_are_read_whole_with_names_that_stay_the_same()
    {
        var host = new BankHost();
        var at = await host.LinkedAsync();
        host.Bank.Lines.AddRange([
            FakeEnableBanking.Line("r1", "2026-12-01", "12.50", "DBIT", "Shop", "Card 1"), FakeEnableBanking.Line("r1", "2026-12-01", "0.30", "DBIT", null, "Fee"),
            FakeEnableBanking.Line(null, "2026-12-02", "2.00", "DBIT", "Kiosk"), FakeEnableBanking.Line(null, "2026-12-02", "2.00", "DBIT", "Kiosk"),
            FakeEnableBanking.Line("r2", "2026-12-03", "-1500", "CRDT", "Work"), FakeEnableBanking.Line("r3", "2026-12-04", "9.99", "DBIT", "Later", status: "PDNG"),
            FakeEnableBanking.Line("r4", "2026-10-01", "7", "DBIT", "Too old"), FakeEnableBanking.Line("r5", "2026-12-04", "abc", "DBIT", "Broken"), FakeEnableBanking.Line("r6", "2026-12-04", "0.00", "DBIT", "Nothing")]);
        var read = await host.ReadAsync(at);
        Assert.Equal(["Shop 1250 out", " 30 out", "Kiosk 200 out", "Kiosk 200 out", "Work 150000 in"], read.Lines!.Select(l => $"{l.Name} {l.Minor} {(l.In ? "in" : "out")}"));
        Assert.Equal((100_000L, "EUR"), (read.Balance!.Minor, read.Balance.Currency));
        // The names don't depend on the order, nor on what else came along.
        host.Bank.Lines.Reverse();
        Assert.Equal(read.Lines!.Select(l => $"{l.Id} {l.Minor}").Order(), (await host.ReadAsync(at)).Lines!.Select(l => $"{l.Id} {l.Minor}").Order());
        host.Bank.Lines.Reverse();
        // A balance is only what is booked, with its day.
        (host.Bank.Balances, host.Bank.BalanceOn) = (["CLBD", "ITAV"], "2026-12-03");
        Assert.Equal(new DateOnly(2026, 12, 3), (await host.ReadAsync(at)).Balance!.On);
        host.Bank.Balances = ["ITAV", "XPCD", "CLAV"];
        Assert.Null((await host.ReadAsync(at)).Balance);
        Assert.Equal(5, read.Lines!.Select(l => l.Id).Distinct().Count());
        Assert.Equal(read.Lines!.Select(l => l.Id), (await host.ReadAsync(at)).Lines!.Select(l => l.Id));
        Assert.Equal("expired", (await host.ReadAsync(at, "hash-x")).Trouble);
        foreach (var (error, says) in new[] { ("EXPIRED_SESSION", "expired"), ("ASPSP_RATE_LIMIT_EXCEEDED", "busy"), ("ASPSP_TIMEOUT", "unreachable"), ("WRONG_REQUEST_PARAMETERS", "refused") })
        {
            host.Bank.Fails = (HttpStatusCode.BadRequest, error);
            Assert.Equal(says, (await host.ReadAsync(at)).Trouble);
        }
        // More decimals than are kept: nothing is taken, rather than something rounded or left out.
        host.Bank.Fails = null;
        foreach (var amount in new[] { "1.235", "-0.004" })
        {
            host.Bank.Lines.Add(FakeEnableBanking.Line("r-odd", "2026-12-03", amount, "DBIT", "Shop", currency: "KWD"));
            Assert.Equal(("amounts", null), ((await host.ReadAsync(at)) is var odd ? (odd.Trouble, odd.Lines) : default));
            host.Bank.Lines.RemoveAt(host.Bank.Lines.Count - 1);
        }
        host.Bank.Lines.Add(FakeEnableBanking.Line("r-even", "2026-12-03", "1.250", "DBIT", "Shop"));
        Assert.Contains((await host.ReadAsync(at)).Lines!, l => l.Minor == 125);
    }

    [Fact]
    public async Task Two_requests_for_a_key_make_one_and_a_deleted_box_stays_deleted()
    {
        var host = new BankHost();
        var at = BankHost.NewSeat();
        var made = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => host.PressAsync(at, "make")));
        Assert.All(made, m => Assert.Null(m.Problem));
        var first = BankHost.CertificateOf(await host.PageAsync(at));
        await host.PressAsync(at, "make");
        Assert.Equal(first, BankHost.CertificateOf(await host.PageAsync(at)));
        var vault = new Vault(host.Folder, host.Key);
        var writing = new TaskCompletionSource();
        var write = vault.UseAsync(at.Box, at.Part, async c => { await writing.Task; return (true, true); });
        var delete = vault.DeleteAsync(at.Box, at.Part);
        Assert.False(delete.IsCompleted);
        writing.SetResult();
        await Task.WhenAll(write, delete);
        Assert.Empty(Directory.GetFiles(host.Folder));
    }

    /// <summary>One account that is bound, and the worker behind it, for what the bank brings in.</summary>
    private sealed class Bound(BankHost plugin, ApiFactory api, NpgsqlDataSource data, HttpClient a, Guid account, Guid source, PluginClient client) : IAsyncDisposable
    {
        public HttpClient A => a;
        public Guid Account => account;
        public Guid Source => source;
        public FakeEnableBanking Bank => plugin.Bank;
        public string Super => api.Db.ConnectionString("super");
        public static readonly DateOnly Day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-10);
        public static string On(int days = 0) => $"{Day.AddDays(days):yyyy-MM-dd}";

        public static async Task<Bound> StartAsync(bool match = false, long opening = 0)
        {
            var plugin = new BankHost();
            var api = new ApiFactory(await TestDatabase.CreateAsync(), new Dictionary<string, string?> { ["Auth:Domain"] = "budget.example.com" });
            var data = NpgsqlDataSource.Create(api.Db.ConnectionString("ctrack_worker"));
            var client = new PluginClient(new HttpClient(new BankHost.Way(plugin.It)), null, new PluginRelay(new Db(data)), NullLogger<PluginClient>.Instance);
            var host = api.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton(client)));
            var ana = await api.UserAsync("ana");
            var a = host.CreateClient();
            a.DefaultRequestHeaders.Add(TestAuthHandler.Header, ana.ToString());
            a.DefaultRequestHeaders.Add(CsrfHeaderMiddleware.HeaderName, "1");
            await Q.Exec(api.Db.ConnectionString("super"), null, "insert into app.plugins (id) values ('bank')");
            await a.PutAsJsonAsync("/api/plugins/bank", new { allow = new[] { "add:entries" }, runs = "server" });
            const string Page = "/api/plugins/bank/pages/main";
            await a.PostAsJsonAsync($"{Page}/make", new { });
            plugin.Bank.Certificate = BankHost.CertificateOf(JsonSerializer.Deserialize<PageView>(await a.GetStringAsync(Page), Wire.Json)!);
            await a.PostAsJsonAsync($"{Page}/application", new { values = new { id = FakeEnableBanking.ApplicationId } });
            await a.PostAsJsonAsync($"{Page}/start", new { values = new { bank = "Test Bank" } });
            await a.PostAsJsonAsync($"{Page}/back", new { values = new { code = "good", state = plugin.Bank.State } });
            var account = (await a.PostJsonAsync("/api/accounts", new { name = "Everyday", currency = "EUR", openingMinor = opening })).Id();
            var source = (await a.GetJsonAsync("/api/sources")).EnumerateArray().Single(x => x.GetProperty("currency").GetString() == "EUR").Id();
            Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync($"/api/sources/{source}/account", new { accountId = account, from = On(-5), matchBalance = match })).StatusCode);
            return new(plugin, api, data, a, account, source, client);
        }

        public async Task ReadAsync()
        {
            await Q.Exec(Super, null, "update app.integration_connections set next_sync_at = now() where account_id is not null");
            Assert.Equal(1, await new SourceSchedule(data, NullLogger<SourceSchedule>.Instance).RunOnceAsync(default));
            await new IntegrationSyncJob(data, new Db(data), [new PluginSourceProvider(BankHost.About, new Db(data), client)], new CredentialProtector(new ConfigurationBuilder().Build()), NullLogger<IntegrationSyncJob>.Instance)
                .HandleAsync(JsonSerializer.SerializeToElement(new { connectionId = source }), default);
        }
        public void Books(string reference, int day, string amount, string? who, string kind = "DBIT", string currency = "EUR") => Bank.Lines.Add(FakeEnableBanking.Line(reference, On(day), amount, kind, who, currency: currency));
        public async Task<Guid> TypeAsync(int day, long minor, string? payee, string kind = "expense", Guid? on = null)
        {
            var id = Guid.NewGuid();
            await a.PostJsonAsync("/api/entries", new { id, accountId = on ?? account, kind, occurredOn = On(day), amountMinor = minor, payee });
            return id;
        }
        public async Task<List<JsonElement>> WaitingAsync() => [.. (await a.GetJsonAsync("/api/sources/lines")).EnumerateArray()];
        public async Task<HttpStatusCode> DecideAsync(JsonElement line, object what) => (await a.PostAsJsonAsync($"/api/sources/lines/{line.GetProperty("id").GetInt64()}", what)).StatusCode;
        public Task<long> SpentAsync() => Q.Scalar<long>(Super, null, $"select coalesce(sum(case kind when 'income' then -amount_minor else amount_minor end), 0)::bigint from app.entries where account_id = '{account}' and kind <> 'transfer'");
        public async Task<JsonElement> StateAsync() => (await a.GetJsonAsync("/api/sources")).EnumerateArray().Single(x => x.Id() == source);
        public async Task<long> BalanceAsync() => (await a.GetJsonAsync("/api/accounts")).EnumerateArray().Single(x => x.Id() == account).GetProperty("balanceMinor").GetInt64();
        public async ValueTask DisposeAsync() { await data.DisposeAsync(); await api.DisposeAsync(); }
    }

    [Fact]
    public async Task Equal_payments_are_two_also_when_they_come_one_after_the_other()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var b = await Bound.StartAsync();
        b.Books("c1", 0, "5.00", "Cafe");
        await b.ReadAsync();
        b.Books("c2", 0, "5.00", "Cafe");
        await b.ReadAsync();
        await b.ReadAsync();
        Assert.Equal(1_000, await b.SpentAsync());
        Assert.Empty(await b.WaitingAsync());
    }

    [Fact]
    public async Task What_could_be_meant_in_two_ways_waits_for_the_person_and_is_entered_once()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var b = await Bound.StartAsync();
        var groceries = await b.TypeAsync(0, 2_500, "Supermarket");
        var tyres = await b.TypeAsync(-4, 10_000, "Tyres");
        await b.TypeAsync(1, 700, "Rožič");
        b.Books("p", 0, "25.00", "Petrol station");       // somebody else, the same amount and day
        b.Books("t", 0, "100.00", "Tyres");               // booked four days later
        b.Books("r", 1, "7.00", "PEKARNA ROZIC 0042 LJUBLJANA"); // plainly the same
        b.Books("x", 2, "30.00", "Shop abroad", currency: "USD");
        await b.ReadAsync();
        Assert.Equal(2_500 + 10_000 + 700, await b.SpentAsync()); // nothing twice, nothing guessed
        var waiting = await b.WaitingAsync();
        Assert.Equal(["currency Shop abroad", "same Petrol station", "same Tyres"], waiting.Select(w => $"{w.GetProperty("reason").GetString()} {w.GetProperty("payee").GetString()}").Order());
        Assert.Equal(3, (await b.StateAsync()).GetProperty("waiting").GetInt32());
        JsonElement Of(string payee) => waiting.Single(w => w.GetProperty("payee").GetString() == payee);
        Assert.Equal((groceries, "Supermarket"), (Of("Petrol station").GetProperty("entryId").GetGuid(), Of("Petrol station").GetProperty("entryPayee").GetString()));

        // Nonsense changes nothing; each is decided once; reading again brings none of them back.
        foreach (var wrong in new object[] { new { action = "same" }, new { action = "pay" }, new { action = "new", entryId = groceries }, new { } }) Assert.Equal(HttpStatusCode.BadRequest, await b.DecideAsync(Of("Petrol station"), wrong));
        Assert.Equal(HttpStatusCode.BadRequest, await b.DecideAsync(Of("Shop abroad"), new { action = "new" }));
        Assert.Equal(HttpStatusCode.NoContent, await b.DecideAsync(Of("Petrol station"), new { action = "new" }));
        Assert.Equal(HttpStatusCode.NoContent, await b.DecideAsync(Of("Tyres"), new { action = "same", entryId = tyres }));
        Assert.Equal(HttpStatusCode.NoContent, await b.DecideAsync(Of("Shop abroad"), new { action = "new", amountMinor = 2_760 }));
        Assert.Equal(HttpStatusCode.NotFound, await b.DecideAsync(Of("Tyres"), new { action = "new" }));
        await b.ReadAsync();
        Assert.Equal(2_500 + 2_500 + 10_000 + 700 + 2_760, await b.SpentAsync());
        Assert.Empty(await b.WaitingAsync());
        Assert.Equal(0L, await Q.Scalar<long>(b.Super, null, "select count(payload) from app.import_staging"));

        // Money that arrived from another own account: a transfer only if the person says so.
        var savings = (await b.A.PostJsonAsync("/api/accounts", new { name = "Savings", currency = "EUR" })).Id();
        var half = await b.TypeAsync(3, 40_000, "To everyday", on: savings);
        b.Books("s", 3, "400.00", "Ana", "CRDT");
        await b.ReadAsync();
        var transfer = Assert.Single(await b.WaitingAsync());
        Assert.Equal(("transfer", half, "Savings"), (transfer.GetProperty("reason").GetString(), transfer.GetProperty("entryId").GetGuid(), transfer.GetProperty("entryAccount").GetString()));
        Assert.Equal(HttpStatusCode.NoContent, await b.DecideAsync(transfer, new { action = "transfer", entryId = half }));
        Assert.Equal("transfer", await Q.Scalar<string>(b.Super, null, $"select kind from app.entries where id = '{half}'"));
    }

    /// <summary>Amount and day alone don't say that it is the same: with nobody looking, half of what was spent would be missing.</summary>
    [Fact]
    public async Task Without_a_name_that_says_so_nothing_is_taken_for_the_same()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var b = await Bound.StartAsync();
        await b.TypeAsync(0, 5_000, null);              // money from a machine
        await b.TypeAsync(1, 300, "Ok");
        await b.TypeAsync(2, 900, "Kmetija Novak");
        await b.TypeAsync(3, 800, "Lipa");
        b.Books("card", 0, "50.00", "Shoe shop");
        b.Books("short", 1, "3.00", "Cafe");
        b.Books("first", 2, "9.00", "Kmetija Kos");
        b.Books("lipa", 3, "8.00", "LIPA 12 LJUBLJANA"); // this one does
        b.Books("none", 4, "4.00", null);                // nothing like it is there
        await b.ReadAsync();
        await b.ReadAsync();
        var waiting = await b.WaitingAsync();
        Assert.Equal(["Cafe", "Kmetija Kos", "Shoe shop"], waiting.Select(w => w.GetProperty("payee").GetString()!).Order());
        Assert.Equal(5_000 + 300 + 900 + 800 + 400, await b.SpentAsync());
        foreach (var line in waiting) Assert.Equal(HttpStatusCode.NoContent, await b.DecideAsync(line, new { action = "new" }));
        await b.ReadAsync();
        Assert.Empty(await b.WaitingAsync());
        Assert.Equal(2 * (5_000 + 300 + 900) + 800 + 400, await b.SpentAsync());
        Assert.Equal(5L, await Q.Scalar<long>(b.Super, null, "select count(distinct entry_id) from app.bank_refs"));
    }

    [Fact]
    public async Task The_opening_balance_follows_only_what_is_booked_up_to_its_day_and_never_while_something_waits()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var b = await Bound.StartAsync(match: true, opening: 50_000);
        // Only an available amount, which has a card payment in it that isn't booked yet: nothing is moved.
        b.Bank.Balances = ["ITAV"];
        b.Books("a", 0, "10.00", "Shop");
        await b.ReadAsync();
        Assert.Equal(49_000, await b.BalanceAsync());
        Assert.Equal(JsonValueKind.Null, (await b.StateAsync()).GetProperty("balanceMinor").ValueKind);

        // A closing balance that doesn't say of which day: it could be yesterday's, so nothing is moved either.
        (b.Bank.Balances, b.Bank.BalanceOn, b.Bank.Balance) = (["CLBD"], null, "300.00");
        await b.ReadAsync();
        Assert.Equal(49_000, await b.BalanceAsync());
        Assert.Equal(JsonValueKind.Null, (await b.StateAsync()).GetProperty("balanceMinor").ValueKind);

        // A closing balance of day 1: what was booked later isn't in it.
        await b.TypeAsync(2, 2_500, "Supermarket");
        (b.Bank.Balances, b.Bank.BalanceOn, b.Bank.Balance) = (["CLBD", "ITAV"], Bound.On(1), "300.00");
        b.Books("w", 2, "25.00", "Petrol station");
        await b.ReadAsync();
        Assert.Equal(46_500, await b.BalanceAsync()); // one waits
        Assert.Equal(HttpStatusCode.Conflict, (await b.A.PostAsJsonAsync($"/api/sources/{b.Source}/match", new { })).StatusCode);
        await b.DecideAsync(Assert.Single(await b.WaitingAsync()), new { action = "new" });
        await b.ReadAsync();
        Assert.Equal(30_000 - 2_500 - 2_500, await b.BalanceAsync());
        var state = await b.StateAsync();
        Assert.Equal((30_000L, 30_000L), (state.GetProperty("balanceMinor").GetInt64(), state.GetProperty("hereMinor").GetInt64()));
        await b.ReadAsync();
        Assert.Equal(25_000, await b.BalanceAsync()); // once
    }

    [Fact]
    public async Task A_payment_is_recognised_when_whoever_imported_it_is_gone()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var b = await Bound.StartAsync();
        b.Books("a", 0, "10.00", "Shop");
        await b.ReadAsync();
        var bor = await Q.Scalar<Guid>(b.Super, null, "insert into app.users (email, display_name) values ('bor@example.com', 'Bor') returning id");
        await Q.Exec(b.Super, null, $"update app.bank_refs set created_by = '{bor}'; delete from app.users where id = '{bor}'");
        Assert.Equal(1L, await Q.Scalar<long>(b.Super, null, "select count(*) from app.bank_refs where created_by is null"));
    }

    [Fact]
    public async Task A_real_account_is_bound_to_one_here_and_its_payments_arrive()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var plugin = new BankHost();
        var bank = plugin.Bank;
        var way = new BankHost.Way(plugin.It);
        await using var api = new ApiFactory(await TestDatabase.CreateAsync(), new Dictionary<string, string?> { ["Auth:Domain"] = "budget.example.com" });
        await using var data = NpgsqlDataSource.Create(api.Db.ConnectionString("ctrack_worker"));
        var client = new PluginClient(new HttpClient(way), null, new PluginRelay(new Db(data)), NullLogger<PluginClient>.Instance);
        var host = api.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton(client)));
        HttpClient As(Guid user) { var c = host.CreateClient(); c.DefaultRequestHeaders.Add(TestAuthHandler.Header, user.ToString()); c.DefaultRequestHeaders.Add(CsrfHeaderMiddleware.HeaderName, "1"); return c; }
        var (ana, bor) = (await api.UserAsync("ana"), await api.UserAsync("bor"));
        var (a, b) = (As(ana), As(bor));
        var super = api.Db.ConnectionString("super");
        async Task<HttpStatusCode> PostAsync(HttpClient c, string url, object? body = null) => (await c.PostAsJsonAsync(url, body ?? new { })).StatusCode;
        const string Page = "/api/plugins/bank/pages/main";
        Task<HttpResponseMessage> PressAsync(string what, object? values = null) => a.PostAsJsonAsync($"{Page}/{what}?language=en", new { values = values ?? new { } });
        async Task<HttpStatusCode> SwitchOnAsync(HttpClient c, string? runs) => (await c.PutAsJsonAsync("/api/plugins/bank", new { allow = new[] { "add:entries" }, runs })).StatusCode;

        await Q.Exec(super, null, "insert into app.plugins (id) values ('bank')");
        Assert.Equal(HttpStatusCode.BadRequest, await SwitchOnAsync(a, null)); // where it runs is the person's choice
        Assert.Equal(HttpStatusCode.NoContent, await SwitchOnAsync(a, "server"));
        Assert.Equal("Bank", (await a.GetJsonAsync(Page)).GetProperty("title").GetString());
        Assert.Equal(HttpStatusCode.OK, (await PressAsync("make")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PressAsync("make")).StatusCode); // twice makes one
        Assert.Single(Directory.GetFiles(plugin.Folder));
        Assert.Equal(HttpStatusCode.Conflict, await SwitchOnAsync(a, "computer")); // a key can't be moved
        bank.Certificate = BankHost.CertificateOf(JsonSerializer.Deserialize<PageView>(await a.GetStringAsync(Page), Wire.Json)!);
        Assert.Equal(HttpStatusCode.OK, (await PressAsync("application", new { id = FakeEnableBanking.ApplicationId })).StatusCode);
        async Task ApproveAsync()
        {
            Assert.Equal(bank.Url, (await (await PressAsync("start", new { bank = "Test Bank" })).JsonAsync()).GetProperty("go").GetString());
            Assert.Equal(HttpStatusCode.OK, (await PressAsync("back", new { code = "good", state = bank.State })).StatusCode);
        }
        await ApproveAsync();
        async Task<JsonElement> SourceAsync(string name = "Everyday") => (await a.GetJsonAsync("/api/sources")).EnumerateArray().Single(x => x.GetProperty("number").GetString()!.StartsWith(name));
        Assert.Equal("Everyday, SI56 … 1234", (await SourceAsync()).GetProperty("number").GetString());

        // One real account, one here; same currency; only where one may enter something; not somebody else's.
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-10);
        var everyday = (await a.PostJsonAsync("/api/accounts", new { name = "Everyday", currency = "EUR" })).Id();
        var other = (await a.PostJsonAsync("/api/accounts", new { name = "Other", currency = "EUR" })).Id();
        var bors = (await b.PostJsonAsync("/api/accounts", new { name = "Bor's", currency = "EUR" })).Id();
        var (connection, dollars) = ((await SourceAsync()).Id(), (await SourceAsync("Dollars")).Id());
        async Task<HttpStatusCode> BindAsync(HttpClient c, Guid source, Guid account) => (await c.PutAsJsonAsync($"/api/sources/{source}/account", new { accountId = account, from = $"{day:yyyy-MM-dd}", matchBalance = true })).StatusCode;
        Assert.Equal(HttpStatusCode.NotFound, await BindAsync(a, connection, bors));
        Assert.Equal(HttpStatusCode.NotFound, await BindAsync(b, connection, bors));
        Assert.Equal(HttpStatusCode.NotFound, await BindAsync(a, Guid.NewGuid(), everyday));
        Assert.Equal(HttpStatusCode.BadRequest, await BindAsync(a, dollars, everyday));
        Assert.Equal(HttpStatusCode.NoContent, await BindAsync(a, connection, everyday));
        Assert.Equal(HttpStatusCode.Conflict, await BindAsync(a, connection, other));

        // Typed by hand before the bank knew it: recognised, not entered twice.
        await a.PostJsonAsync("/api/entries", new { accountId = everyday, kind = "expense", occurredOn = $"{day.AddDays(1):yyyy-MM-dd}", amountMinor = 1250, payee = "Shop" });
        bank.Lines.AddRange([FakeEnableBanking.Line("r1", $"{day.AddDays(2):yyyy-MM-dd}", "12.50", "DBIT", "Shop"), FakeEnableBanking.Line("r2", $"{day.AddDays(3):yyyy-MM-dd}", "100.00", "CRDT", "Work")]);
        async Task<int> WorkAsync()
        {
            var due = await new SourceSchedule(data, NullLogger<SourceSchedule>.Instance).RunOnceAsync(default);
            if (due > 0) await new IntegrationSyncJob(data, new Db(data), [new PluginSourceProvider(BankHost.About, new Db(data), client)], new CredentialProtector(new ConfigurationBuilder().Build()), NullLogger<IntegrationSyncJob>.Instance)
                .HandleAsync(JsonSerializer.SerializeToElement(new { connectionId = connection }), default);
            return due;
        }
        async Task<JsonElement> AccountAsync(HttpClient c, Guid id) => (await c.GetJsonAsync("/api/accounts")).EnumerateArray().Single(x => x.Id() == id);

        Assert.Equal(1, await WorkAsync());
        Assert.Equal(0, await WorkAsync()); // not again for twelve hours
        var here = await AccountAsync(a, everyday);
        Assert.Equal((100_000L, "mine"), (here.GetProperty("balanceMinor").GetInt64(), here.GetProperty("source").GetString())); // set to the bank's, once
        Assert.Equal(100_000 - 10_000 + 1250, here.GetProperty("openingMinor").GetInt64());
        Assert.Equal(2L, await Q.Scalar<long>(super, null, $"select count(*) from app.entries where account_id = '{everyday}'"));
        Assert.Equal(0L, await Q.Scalar<long>(super, null, "select count(payload) from app.import_staging"));
        Assert.Equal(HttpStatusCode.Conflict, await PostAsync(a, $"/api/sources/{connection}/read")); // read a moment ago

        // Read again with a new line and another balance: the difference shows, nothing is moved by itself.
        async Task AgainAsync() { await Q.Exec(super, null, "update app.integration_connections set next_sync_at = now(), last_sync_at = now() - interval '1 day' where account_id is not null"); await WorkAsync(); }
        bank.Lines.Add(FakeEnableBanking.Line("r3", $"{day.AddDays(4):yyyy-MM-dd}", "20.00", "DBIT", "Cafe"));
        bank.Balance = "985.00";
        await AgainAsync();
        Assert.Equal(98_000, (await AccountAsync(a, everyday)).GetProperty("balanceMinor").GetInt64());
        Assert.Equal(98_500, (await SourceAsync()).GetProperty("balanceMinor").GetInt64());
        Assert.Equal(HttpStatusCode.NotFound, await PostAsync(b, $"/api/sources/{connection}/match"));
        Assert.Equal(HttpStatusCode.NoContent, await PostAsync(a, $"/api/sources/{connection}/match"));
        Assert.Equal(98_500, (await AccountAsync(a, everyday)).GetProperty("balanceMinor").GetInt64());

        // The bank is busy: later, without five tries. The access ended: nothing until it is approved again, then it goes on.
        bank.Fails = (HttpStatusCode.TooManyRequests, "ASPSP_RATE_LIMIT_EXCEEDED");
        await AgainAsync();
        Assert.Equal(("active", "busy"), ((await SourceAsync()).GetProperty("status").GetString(), (await SourceAsync()).GetProperty("problem").GetString()));
        bank.Fails = (HttpStatusCode.Unauthorized, "EXPIRED_SESSION");
        await AgainAsync();
        Assert.Equal("expired", (await SourceAsync()).GetProperty("status").GetString());
        await Q.Exec(super, null, "update app.integration_connections set next_sync_at = now()");
        Assert.Equal(0, await WorkAsync());
        bank.Fails = null;
        await ApproveAsync();
        Assert.Equal((connection, "active"), ((await SourceAsync()).Id(), (await SourceAsync()).GetProperty("status").GetString()));
        Assert.Equal(1, await WorkAsync());
        Assert.Equal(3L, await Q.Scalar<long>(super, null, $"select count(*) from app.entries where account_id = '{everyday}'"));

        // Others: see on a shared account that something feeds it, can't bind it a second time, and nothing else.
        await a.PostJsonAsync($"/api/accounts/{everyday}/members", new { email = "bor@example.com", role = "contributor" });
        Assert.Equal("other", (await AccountAsync(b, everyday)).GetProperty("source").GetString());
        Assert.Equal(0, (await b.GetJsonAsync("/api/sources")).GetArrayLength());
        foreach (var url in new[] { $"/api/sources/{connection}", $"/api/sources/{connection}/account" }) Assert.Equal(HttpStatusCode.NotFound, (await b.DeleteAsync(url)).StatusCode);
        foreach (var (role, sql) in new[] { ("ctrack_admin", "select part from app.plugin_boxes"), ("ctrack_admin", "select source_name from app.integration_connections"), ("ctrack_worker", "delete from app.plugin_boxes") })
            Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(api.Db.ConnectionString(role), null, sql))).SqlState);
        Assert.Equal(0L, await Q.Scalar<long>(api.Db.ConnectionString("ctrack_app"), bor, "select count(*) from app.plugin_boxes"));
        var end = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(180);
        Assert.Contains((await a.GetJsonAsync($"/api/calendar?from={end.AddDays(-2):yyyy-MM-dd}&to={end.AddDays(2):yyyy-MM-dd}")).EnumerateArray(), x => x.GetProperty("kind").GetString() == "source");
        Assert.All(way.Heard, x => { Assert.DoesNotContain(ana.ToString(), x); Assert.DoesNotContain("ana@", x); });

        // Switched off, by the person or for everybody, or with the account disabled: it waits.
        foreach (var (no, yes) in new[] { ($"update app.users set status = 'disabled' where id = '{ana}'", $"update app.users set status = 'active' where id = '{ana}'"),
            ("update app.plugins set state = 'off'", "update app.plugins set state = 'on'"), ("update app.plugin_people set allowed = '{}'", "update app.plugin_people set allowed = '{add:entries}'") })
        {
            await Q.Exec(super, null, "update app.integration_connections set next_sync_at = now() where account_id is not null; " + no);
            Assert.Equal(0, await WorkAsync());
            await Q.Exec(super, null, yes);
        }
        Assert.Equal(HttpStatusCode.NoContent, (await a.DeleteAsync("/api/plugins/bank")).StatusCode);
        Assert.Equal(0, await WorkAsync());
        Assert.Equal(HttpStatusCode.NoContent, await SwitchOnAsync(a, null)); // where its key is, is known
        Assert.Equal(1, await WorkAsync());

        // Unbound and bound again to the same account: nothing arrives twice. Then all of it is removed: entries stay, the key is gone.
        Assert.Equal(HttpStatusCode.NoContent, (await a.DeleteAsync($"/api/sources/{connection}/account")).StatusCode);
        Assert.Equal(JsonValueKind.Null, (await AccountAsync(a, everyday)).GetProperty("source").ValueKind);
        connection = (await SourceAsync()).Id();
        Assert.Equal(HttpStatusCode.NoContent, await BindAsync(a, connection, everyday));
        Assert.Equal(1, await WorkAsync());
        Assert.Equal(3L, await Q.Scalar<long>(super, null, $"select count(*) from app.entries where account_id = '{everyday}'"));
        Assert.Equal(HttpStatusCode.NoContent, (await a.DeleteAsync($"/api/sources/{dollars}")).StatusCode);
        Assert.Single((await a.GetJsonAsync("/api/sources")).EnumerateArray());
        Assert.Equal(HttpStatusCode.OK, (await a.DeleteAsync("/api/plugins/bank/data")).StatusCode);
        Assert.Empty(Directory.GetFiles(plugin.Folder));
        Assert.Equal(0L, await Q.Scalar<long>(super, null, "select (select count(*) from app.plugin_boxes) + (select count(*) from app.integration_connections) + (select count(*) from app.plugin_people)"));
        Assert.Equal(3L, await Q.Scalar<long>(super, null, $"select count(*) from app.entries where account_id = '{everyday}'"));

        // And the page is there to start again on.
        await SwitchOnAsync(a, "server");
        Assert.Contains("create your own key", await a.GetStringAsync(Page));
    }
}
