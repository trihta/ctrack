using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ctrack.Admin;
using Ctrack.Api;
using Ctrack.Core;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Ctrack.Tests;

/// <summary>Sign-in providers in the test's memory: settings, keys and tokens for any issuer. What a token says is for the test to choose.</summary>
public sealed class FakeProviders : HttpMessageHandler
{
    private readonly RSA _key = RSA.Create(2048);
    private readonly Dictionary<string, Dictionary<string, object>> _codes = [];
    /// <summary>Another address to sign in at than the provider's own.</summary>
    public Dictionary<string, string> Pages { get; } = [];
    /// <summary>The issuer that the settings at an address state, when it isn't the address.</summary>
    public Dictionary<string, string> States { get; } = [];
    public string Secret { get; set; } = "client-secret";

    public string Code(Dictionary<string, object> claims)
    {
        var code = Guid.NewGuid().ToString("N");
        lock (_codes) _codes[code] = claims;
        return code;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        const string settings = "/.well-known/openid-configuration";
        var url = request.RequestUri!.AbsoluteUri;
        if (url.EndsWith(settings, StringComparison.Ordinal))
        {
            var at = url[..^settings.Length];
            return Json(new { issuer = States.GetValueOrDefault(at, at), authorization_endpoint = Pages.GetValueOrDefault(at, at + "/authorize"), token_endpoint = at + "/token", jwks_uri = at + "/keys" });
        }
        if (url.EndsWith("/keys", StringComparison.Ordinal))
        {
            var p = _key.ExportParameters(false);
            return Json(new { keys = new[] { new { kty = "RSA", use = "sig", kid = "k", alg = "RS256", n = WebEncoders.Base64UrlEncode(p.Modulus!), e = WebEncoders.Base64UrlEncode(p.Exponent!) } } });
        }
        var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(ct));
        if (form["client_secret"] != Secret) return Json(new { error = "invalid_client" }, HttpStatusCode.Unauthorized);
        lock (_codes)
            return _codes.Remove(form["code"].ToString(), out var claims)
                ? Json(new { access_token = "a", token_type = "Bearer", expires_in = 60, id_token = Token(claims) }) : Json(new { error = "invalid_grant" }, HttpStatusCode.BadRequest);
    }

    public string Token(Dictionary<string, object> claims)
    {
        static string Part(object o) => WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(o));
        var text = Part(new { alg = "RS256", kid = "k", typ = "JWT" }) + "." + Part(claims);
        return text + "." + WebEncoders.Base64UrlEncode(_key.SignData(Encoding.ASCII.GetBytes(text), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }

    private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = JsonContent.Create(body) };
}

/// <summary>The real API with its real cookies and providers that live in the test.</summary>
public sealed class SignInFactory(TestDatabase db, IReadOnlyDictionary<string, string?>? settings = null) : WebApplicationFactory<CsrfHeaderMiddleware>
{
    public static readonly (string Private, string Public) Pair = NewPair();
    public TestDatabase Db => db;
    public FakeProviders Providers { get; } = new();
    public string App => db.ConnectionString("ctrack_app");
    public string Super => db.ConnectionString("super");

    private static (string, string) NewPair()
    {
        using var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        return (Convert.ToBase64String(key.ExportPkcs8PrivateKey()), Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()));
    }

    private sealed class Fake(IConfiguration config, HttpMessageHandler handler) : ProviderClient(config)
    {
        private readonly HttpClient _client = Limit(handler);
        public override HttpClient For(OpenIdKind kind) => _client;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration(c =>
        {
            c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:App"] = App, ["Auth:SignInKey"] = Pair.Private, ["Auth:PasswordKey"] = Convert.ToBase64String(new byte[32]), ["Auth:Domain"] = "budget.example.com",
                ["Auth:Google:ClientId"] = "google-client", ["Auth:Google:ClientSecret"] = "client-secret", ["Auth:AllowedEmails"] = "ana@example.com", ["RateLimit:RequestsPerMinute"] = "100000",
            });
            if (settings is not null) c.AddInMemoryCollection(settings);
        });
        builder.ConfigureTestServices(s => s.AddSingleton<ProviderClient>(sp => new Fake(sp.GetRequiredService<IConfiguration>(), Providers)));
    }

    public static async Task<SignInFactory> StartAsync(IReadOnlyDictionary<string, string?>? settings = null, string? local = "optional")
    {
        var f = new SignInFactory(await TestDatabase.CreateAsync(), settings);
        if (local is not null) await f.LocalAsync(local);
        return f;
    }

    /// <summary>A browser of its own.</summary>
    /// <param name="from">The network it comes from, as Caddy would say it.</param>
    public HttpClient Browser(bool csrf = true, string? from = null)
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true, BaseAddress = new Uri("https://localhost") });
        if (csrf) client.DefaultRequestHeaders.Add(CsrfHeaderMiddleware.HeaderName, "1");
        if (from is not null) client.DefaultRequestHeaders.Add("X-Forwarded-For", from);
        return client;
    }

    /// <summary>What the console does, with the console's rights.</summary>
    public AdminData Console() => new(NpgsqlDataSource.Create(db.ConnectionString("ctrack_admin")));
    public Task ReloadAsync() => Services.GetRequiredService<SignInMethods>().ReloadAsync();

    public async Task LocalAsync(string factor)
    {
        var console = Console();
        await console.SaveMethodAsync((await console.MethodsAsync()).FirstOrDefault(m => m.Kind is LocalKind)?.Id, SignInKind.Find("local")!, "Password", 100, true, new() { ["secondFactor"] = factor }, null, false, "root");
        await ReloadAsync();
    }

    public async Task<string> OidcAsync(string issuer, string secret = "client-secret", string name = "Home")
    {
        var console = Console();
        var kind = (OpenIdKind)SignInKind.Find("oidc")!;
        var s = new Dictionary<string, string> { ["issuer"] = issuer, ["clientId"] = "ctrack" };
        await console.SaveMethodAsync(null, kind, name, 50, true, s, SealedBox.Seal(Pair.Public, secret, kind.SecretPurpose(s)), false, "root");
        await ReloadAsync();
        return $"oidc-{(await console.MethodsAsync()).Single(m => m.Settings.GetValueOrDefault("issuer") == issuer).Id:N}";
    }

    public async Task<string> InviteAsync(string email, string name = "Ana Novak")
    {
        var token = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        Assert.True(await Console().InviteAsync(PairingCode.Hash(token), email, name, "root"));
        return token;
    }

    public const string Password = "marmelada 9 luna";

    /// <summary>Somebody new with a local account: signed in in the browser given back.</summary>
    public async Task<(HttpClient Browser, Guid Id, string[] Codes)> JoinAsync(string email = "ana@example.com")
    {
        var browser = Browser();
        var made = await browser.PostJsonAsync("/auth/local/link/accept", new { token = await InviteAsync(email), name = "Ana Novak", password = Password });
        Assert.Equal("done", made.GetProperty("next").GetString());
        return (browser, (await browser.GetJsonAsync("/api/me")).Id(), Strings(made.GetProperty("codes")));
    }

    public static string[] Strings(JsonElement list) => [.. list.EnumerateArray().Select(e => e.GetString()!)];
    public static Task<HttpResponseMessage> SignInAsync(HttpClient b, string email = "ana@example.com", string password = Password) => b.PostAsJsonAsync("/auth/local/sign-in", new { email, password });
}

/// <summary>Signing in, from the attacker's side: every rule in docs/auth.md.</summary>
public class SignInTests
{
    private static bool Off => TestDatabase.SuperConnectionString is null;

    // ---------- what is calculated ----------

    [Fact]
    public void Argon2id_as_in_RFC_9106()
    {
        static byte[] Of(byte b, int n) => [.. Enumerable.Repeat(b, n)];
        var tag = Passwords.Argon2id(Of(1, 32), Of(2, 16), 32, 3, 4, 32, Of(3, 8), Of(4, 12));
        Assert.Equal("0d640df58d78766c08c037a34a8b53c9d01ef0452d75b65eb52520e96b01e659", Convert.ToHexStringLower(tag));
    }

    [Fact]
    public void Codes_as_in_RFC_6238()
    {
        var secret = Encoding.ASCII.GetBytes("12345678901234567890");
        Assert.Equal("287082", OneTimeCode.At(secret, 59 / 30));
        Assert.Equal("081804", OneTimeCode.At(secret, 1111111109 / 30));
        Assert.Equal("353130", OneTimeCode.At(secret, 20000000000 / 30));
        var now = DateTimeOffset.FromUnixTimeSeconds(1111111109);
        var step = 1111111109 / 30;
        foreach (var (by, good) in new[] { (-2, false), (-1, true), (0, true), (1, true), (2, false) }) Assert.Equal(good, OneTimeCode.Step(secret, OneTimeCode.At(secret, step + by), now) is not null);
        Assert.Equal(Totp.Code(OneTimeCode.ToBase32(secret), now), OneTimeCode.At(secret, step));
    }

    [Fact]
    public void A_sealed_secret_opens_for_its_purpose_only()
    {
        var kind = (OpenIdKind)SignInKind.Find("oidc")!;
        Dictionary<string, string> right = new() { ["issuer"] = "https://a.example", ["clientId"] = "c" }, elsewhere = new(right) { ["issuer"] = "https://evil.example" };
        var box = SealedBox.Seal(SignInFactory.Pair.Public, "secret", kind.SecretPurpose(right));
        using var key = SealedBox.ReadPrivate(SignInFactory.Pair.Private);
        Assert.Equal("secret", SealedBox.Open(key, box, kind.SecretPurpose(right)));
        Assert.Throws<SealBrokenException>(() => SealedBox.Open(key, box, kind.SecretPurpose(elsewhere)));
        Assert.DoesNotContain("secret", Encoding.UTF8.GetString(box));
        box[^1] ^= 1;
        Assert.Throws<SealBrokenException>(() => SealedBox.Open(key, box, kind.SecretPurpose(right)));
    }

    [Theory]
    [InlineData("8.8.8.8", true, true)]
    [InlineData("2606:4700::1111", true, true)]
    [InlineData("10.0.0.5", false, true)]
    [InlineData("172.20.0.3", false, true)]
    [InlineData("fd12::1", false, true)]
    [InlineData("127.0.0.1", false, false)]
    [InlineData("::1", false, false)]
    [InlineData("::ffff:127.0.0.1", false, false)]
    [InlineData("::ffff:10.0.0.5", false, true)]
    [InlineData("169.254.169.254", false, false)]
    [InlineData("100.100.100.200", false, false)]
    [InlineData("fd00:ec2::254", false, false)]
    [InlineData("fe80::1", false, false)]
    [InlineData("64:ff9b::a00:5", false, false)]
    [InlineData("2002:7f00:1::", false, false)]
    [InlineData("0.0.0.0", false, false)]
    public void The_servers_own_network_is_out_of_reach(string address, bool open, bool allowedByName)
    {
        Assert.Equal(open, ProviderClient.Allowed(IPAddress.Parse(address), atHome: false));
        Assert.Equal(allowedByName, ProviderClient.Allowed(IPAddress.Parse(address), atHome: true));
    }

    [Fact]
    public async Task The_address_is_checked_when_connecting()
    {
        using var client = new ProviderClient(new ConfigurationBuilder().Build());
        var http = client.For((OpenIdKind)SignInKind.Find("oidc")!)!;
        foreach (var url in new[] { "https://localhost/", "https://127.0.0.1/", "https://169.254.169.254/", "http://example.com/" })
        {
            var e = await Assert.ThrowsAnyAsync<Exception>(() => http.GetAsync(url));
            Assert.True(e is AddressRefusedException || e.InnerException is AddressRefusedException, $"{url}: {e}");
        }
    }

    [Theory]
    [InlineData("short", false)]
    [InlineData("qwertyuiop123", false)]
    [InlineData("QwertyUiop123", false)]
    [InlineData("i like ctrack a lot", false)]
    [InlineData("i like Talerino a lot", false)]
    [InlineData("my name is novak ok", false)]
    [InlineData("marmelada 9 luna", true)]
    [InlineData("čebela gre v čopič", true)]
    public void Passwords_are_long_and_not_common(string password, bool good) => Assert.Equal(good, PasswordRules.Problem(password, "Ana Novak", "ana@example.com") is null);

    [Fact]
    public async Task Only_a_few_passwords_are_calculated_at_once()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Auth:PasswordKey"] = Convert.ToBase64String(new byte[32]) }).Build();
        var passwords = new Passwords(new SignInKeys(config, NullLogger<SignInKeys>.Instance), NullLogger<Passwords>.Instance);
        var many = Enumerable.Range(0, 60).Select(_ => Task.Run(() => passwords.HashAsync("x", default))).ToArray();
        try { await Task.WhenAll(many); } catch (TooBusyException) { }
        Assert.Contains(many, t => t.Exception?.InnerException is TooBusyException);
        Assert.Contains(many, t => t.IsCompletedSuccessfully);

        // An older key and older parameters still count, and ask to be made anew.
        var stored = await passwords.HashAsync("right", default);
        var newer = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Auth:PasswordKey"] = $"{Convert.ToBase64String(new byte[32])},{Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))}" }).Build();
        var later = new Passwords(new SignInKeys(newer, NullLogger<SignInKeys>.Instance), NullLogger<Passwords>.Instance);
        Assert.Equal((true, true), await later.CheckAsync(stored, "right", true, default));
        Assert.Equal((true, false), await passwords.CheckAsync(stored, "right", true, default));
        Assert.False((await passwords.CheckAsync(stored, "wrong", true, default)).Right);
        Assert.False((await passwords.CheckAsync(null, "right", true, default)).Right);
    }

    // ---------- what the console can't do ----------

    [Fact]
    public async Task The_consoles_role_reaches_nobodys_way_in()
    {
        if (Off) return;
        await using var f = await SignInFactory.StartAsync();
        var (_, ana, _) = await f.JoinAsync();
        var admin = f.Db.ConnectionString("ctrack_admin");
        foreach (var sql in new[]
        {
            "select count(*) from app.local_accounts", "select count(*) from app.recovery_codes", "select count(*) from app.sessions", "select count(*) from app.sign_in_links", "select count(*) from app.sign_in_tries",
            "select secret_sealed from app.sign_in_methods", "insert into app.sign_in_clients (provider, client_id) values ('google', 'mine')", "update app.sign_in_settings set server_kinds = '{google}'", "select subject from app.user_identities", "select label from app.user_identities", "select email_from from app.users",
            $"update app.local_accounts set password_hash = 'x' where user_id = '{ana}'", $"update app.local_accounts set totp_sealed = null", $"delete from app.recovery_codes", "delete from app.sessions",
            $"insert into app.user_identities (provider, subject, user_id) values ('google', 'evil', '{ana}')", $"update app.user_identities set subject = 'evil'",
            $"insert into app.sign_in_links (token_hash, kind, email, user_id) values (sha256('x'), 'reset', 'ana@example.com', '{ana}')",
            $"insert into app.sessions (token_hash, user_id, method) values (sha256('x'), '{ana}', 'x')", $"update app.users set email_verified = true",
            $"select app.resolve_user('google', 'x', 'x', 'x', true)", $"select app.password_set('{ana}', 'x', null)", $"select app.totp_off('{ana}', null)", $"select app.session_start('{ana}', sha256('x'), 'x', 'x')",
            $"select app.identity_connect('{ana}', '{ana}', 'google', 'evil', '', false, 'x')", "select app.link_accept(sha256('x'), 'x', 'x', '{}')", "select * from app.local_find('ana@example.com', null)", "select app.link_find(sha256('x'))",
            "update app.sign_in_methods set tested_at = now()",
        })
        {
            var e = await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(admin, null, sql));
            Assert.True(e.SqlState == "42501", $"{sql}: {e.SqlState}");
        }
        // The worker has nothing to do with it at all.
        foreach (var table in new[] { "local_accounts", "recovery_codes", "sessions", "sign_in_links", "sign_in_tries", "sign_in_methods", "sign_in_settings", "sign_in_clients" })
            Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(f.Db.ConnectionString("ctrack_worker"), null, $"select count(*) from app.{table}"))).SqlState);
        // An invitation for somebody who has an account is refused, and the console learns only whether one was used.
        Assert.False(await f.Console().InviteAsync(PairingCode.Hash("x"), "ANA@example.com", "", "root"));
        Assert.Equal("used", Assert.Single(await f.Console().InvitationsAsync()).State);
    }

    [Fact]
    public async Task People_see_their_own_rows_only_and_no_hashes()
    {
        if (Off) return;
        await using var f = await SignInFactory.StartAsync();
        var (_, ana, _) = await f.JoinAsync();
        var (_, bor, _) = await f.JoinAsync("bor@example.com");
        foreach (var (table, own) in new[] { ("local_accounts", 1L), ("sessions", 1L), ("recovery_codes", 10L), ("user_identities", 1L) })
        {
            Assert.Equal(own, await Q.Scalar<long>(f.App, ana, $"select count(user_id) from app.{table}"));
            Assert.Equal(0L, await Q.Scalar<long>(f.App, ana, $"select count(user_id) from app.{table} where user_id = '{bor}'"));
            Assert.Equal(0L, await Q.Scalar<long>(f.App, null, $"select count(user_id) from app.{table}"));
        }
        foreach (var sql in new[] { "select password_hash from app.local_accounts", "select totp_sealed from app.local_accounts", "select code_hash from app.recovery_codes", "select token_hash from app.sessions", "select 1 from app.sign_in_links",
            "select 1 from app.sign_in_tries", "update app.sign_in_methods set enabled = true", "update app.sign_in_settings set open_registration = true", $"insert into app.user_identities (provider, subject, user_id) values ('x', 'x', '{ana}')" })
            Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(f.App, ana, sql))).SqlState);
        // Nothing readable is stored.
        var stored = await Q.Scalar<string>(f.Super, null, "select string_agg(l::text, ' ') from app.local_accounts l");
        Assert.DoesNotContain(SignInFactory.Password, stored);
        Assert.Matches(@"argon2id\$k=[0-9a-f]{8}\$m=32768,t=3,p=1\$", stored);
    }

    // ---------- local accounts ----------

    [Fact]
    public async Task An_invitation_works_once_and_signing_out_ends_the_session_on_the_server()
    {
        if (Off) return;
        await using var f = await SignInFactory.StartAsync();
        var token = await f.InviteAsync("ana@example.com");
        // Many at the same moment: one account.
        var tries = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => f.Browser().PostAsJsonAsync("/auth/local/link/accept", new { token, name = "Ana", password = SignInFactory.Password })));
        Assert.Equal(1, tries.Count(t => t.IsSuccessStatusCode));
        Assert.Equal(1L, await Q.Scalar<long>(f.Super, null, "select count(*) from app.users"));
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Browser().PostAsJsonAsync("/auth/local/link", new { token })).StatusCode);
        // The address is no proof: it opens no invitation to a household.
        Assert.False(await Q.Scalar<bool>(f.Super, null, "select email_verified from app.users"));

        // Expired, withdrawn, made up.
        var late = await f.InviteAsync("late@example.com");
        await Q.Exec(f.Super, null, "update app.sign_in_links set expires_at = now() where email = 'late@example.com'");
        var back = await f.InviteAsync("back@example.com");
        await f.Console().WithdrawAsync((await f.Console().InvitationsAsync()).Single(i => i.Email == "back@example.com").Id, "root");
        foreach (var bad in new[] { late, back, new string('a', 43), "", "x' or 1=1" })
            Assert.Equal(HttpStatusCode.BadRequest, (await f.Browser().PostAsJsonAsync("/auth/local/link/accept", new { token = bad, name = "Eve", password = SignInFactory.Password })).StatusCode);

        var browser = f.Browser();
        var signedIn = await SignInFactory.SignInAsync(browser);
        Assert.Equal("done", (await signedIn.JsonAsync()).GetProperty("next").GetString());
        var cookie = signedIn.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("ctrack=", StringComparison.Ordinal));
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        var thief = f.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, BaseAddress = new Uri("https://localhost") });
        thief.DefaultRequestHeaders.Add("Cookie", cookie.Split(';')[0]);
        Assert.Equal(HttpStatusCode.OK, (await thief.GetAsync("/api/me")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await browser.PostAsync("/api/logout", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await thief.GetAsync("/api/me")).StatusCode);
    }

    [Fact]
    public async Task A_cookie_without_a_session_does_not_count_and_sessions_run_out()
    {
        if (Off) return;
        await using var f = await SignInFactory.StartAsync();
        var (browser, ana, _) = await f.JoinAsync();
        // As before the update: signed by the server, but nobody could end it.
        var options = f.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(CookieAuthenticationDefaults.AuthenticationScheme);
        var old = new ClaimsPrincipal(new ClaimsIdentity([new Claim(SignIn.UserIdClaim, ana.ToString())], CookieAuthenticationDefaults.AuthenticationScheme));
        var ticket = options.TicketDataFormat.Protect(new AuthenticationTicket(old, new AuthenticationProperties { IssuedUtc = DateTimeOffset.UtcNow, ExpiresUtc = DateTimeOffset.UtcNow.AddHours(1) }, CookieAuthenticationDefaults.AuthenticationScheme));
        var client = f.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.Add("Cookie", "ctrack=" + ticket);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/me")).StatusCode);

        foreach (var change in new[] { "last_used_at = now() - interval '9 hours'", "last_used_at = now(), created_at = now() - interval '31 days'" })
        {
            await Q.Exec(f.Super, null, $"update app.sessions set {change}");
            f.Services.GetRequiredService<Sessions>().Forget(ana);
            Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/me")).StatusCode);
            browser = f.Browser();
            Assert.True((await SignInFactory.SignInAsync(browser)).IsSuccessStatusCode);
            Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/me")).StatusCode);
        }
    }

    [Fact]
    public async Task The_answer_tells_nothing_about_who_has_an_account()
    {
        if (Off) return;
        await using var f = await SignInFactory.StartAsync();
        await f.JoinAsync();
        var (_, bor, _) = await f.JoinAsync("bor@example.com");
        await Q.Exec(f.Super, null, $"update app.users set status = 'disabled' where id = '{bor}'");
        var answers = new List<(HttpStatusCode, string)>();
        var times = new List<double>();
        foreach (var (email, password) in new[] { ("ana@example.com", "wrong password"), ("nobody@example.com", SignInFactory.Password), ("bor@example.com", SignInFactory.Password) })
        {
            var clock = Stopwatch.StartNew();
            for (var i = 0; i < 3; i++)
            {
                var r = await SignInFactory.SignInAsync(f.Browser(), email, password);
                answers.Add((r.StatusCode, await r.Content.ReadAsStringAsync()));
            }
            times.Add(clock.Elapsed.TotalMilliseconds);
        }
        var only = Assert.Single(answers.Distinct());
        Assert.Equal(HttpStatusCode.BadRequest, only.Item1);
        Assert.Contains("is incorrect", only.Item2);
        Assert.True(times.Min() > times.Max() / 5, string.Join(", ", times)); // all of them calculate; machines in CI are uneven
        // Forgotten: the same.
        async Task<string> Recover(string email) => await (await f.Browser().PostAsJsonAsync("/auth/local/recover", new { email, code = "ABCD-ABCD-ABCD-ABCD", password = "another good one 7" })).Content.ReadAsStringAsync();
        Assert.Equal(await Recover("ana@example.com"), await Recover("nobody@example.com"));
    }

    [Fact]
    public async Task Guessing_gets_slower_and_shuts_nobody_out()
    {
        if (Off) return;
        await using var f = await SignInFactory.StartAsync();
        var (ana, _, _) = await f.JoinAsync(); // her browser has signed in before
        var tries = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => SignInFactory.SignInAsync(f.Browser(), password: "wrong password " + i)));
        Assert.InRange(tries.Count(t => t.StatusCode == HttpStatusCode.BadRequest), 1, SignInTries.FreePerAccount + 1);
        var slow = tries.First(t => t.StatusCode == HttpStatusCode.TooManyRequests);
        Assert.True(slow.Headers.RetryAfter?.Delta > TimeSpan.Zero);
        await Q.Exec(f.Super, null, "update app.sign_in_tries set next_at = now() + interval '1 minute' where next_at is not null");
        // Not even the right password from there.
        Assert.Equal(HttpStatusCode.TooManyRequests, (await SignInFactory.SignInAsync(f.Browser())).StatusCode);
        // Her own browser has a count of its own.
        await ana.PostAsync("/api/logout", null);
        Assert.Equal(HttpStatusCode.OK, (await SignInFactory.SignInAsync(ana)).StatusCode);
        // No address and no network can be read from what is stored.
        Assert.Equal(32, await Q.Scalar<int>(f.Super, null, "select max(octet_length(key)) from app.sign_in_tries"));
        // The pause ends by itself, however often somebody asked meanwhile.
        Assert.True(await Q.Scalar<int>(f.Super, null, "select coalesce(max(extract(epoch from next_at - now())), 0)::int from app.sign_in_tries") <= SignInTries.MostSeconds);
    }

    private static async Task<(string Secret, string[] Codes)> FactorOnAsync(HttpClient browser)
    {
        var secret = (await browser.PostJsonAsync("/api/sign-in/factor", new { })).GetProperty("secret").GetString()!;
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsJsonAsync("/api/sign-in/factor/confirm", new { code = "000000x" })).StatusCode);
        return (secret, SignInFactory.Strings((await browser.PostJsonAsync("/api/sign-in/factor/confirm", new { code = Totp.Code(secret) })).GetProperty("codes")));
    }

    /// <summary>As if the last code had been used long ago, so that a test doesn't wait half a minute for a new one.</summary>
    private static Task ForgetStepAsync(SignInFactory f) => Q.Exec(f.Super, null, "update app.local_accounts set totp_last_step = 0; delete from app.sign_in_tries;");

    [Fact]
    public async Task A_second_factor_is_always_asked_for_and_every_code_works_once()
    {
        if (Off) return;
        await using var f = await SignInFactory.StartAsync();
        var (browser, _, first) = await f.JoinAsync();
        var other = f.Browser();
        await SignInFactory.SignInAsync(other);
        var (secret, codes) = await FactorOnAsync(browser);
        Assert.Equal(HttpStatusCode.Unauthorized, (await other.GetAsync("/api/me")).StatusCode); // the other sessions have ended
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/me")).StatusCode);

        // Also when the console says that none is offered.
        await f.LocalAsync("off");
        async Task<HttpClient> HalfAsync()
        {
            var b = f.Browser();
            Assert.Equal("code", (await (await SignInFactory.SignInAsync(b)).JsonAsync()).GetProperty("next").GetString());
            Assert.Equal(HttpStatusCode.Unauthorized, (await b.GetAsync("/api/me")).StatusCode);
            return b;
        }
        // The one that set it up has been used.
        Assert.Equal(HttpStatusCode.BadRequest, (await (await HalfAsync()).PostAsJsonAsync("/auth/local/code", new { code = Totp.Code(secret) })).StatusCode);
        // Setting up another one instead isn't possible from here.
        Assert.Equal(HttpStatusCode.BadRequest, (await (await HalfAsync()).PostAsync("/auth/local/set-up", null)).StatusCode);
        await ForgetStepAsync(f);
        var three = await Task.WhenAll(HalfAsync(), HalfAsync(), HalfAsync());
        var code = Totp.Code(secret);
        Assert.Equal(1, (await Task.WhenAll(three.Select(b => b.PostAsJsonAsync("/auth/local/code", new { code })))).Count(r => r.IsSuccessStatusCode));
        await ForgetStepAsync(f);
        three = await Task.WhenAll(HalfAsync(), HalfAsync(), HalfAsync());
        Assert.Equal(1, (await Task.WhenAll(three.Select(b => b.PostAsJsonAsync("/auth/local/code", new { code = codes[0].ToLowerInvariant().Replace('-', ' ') })))).Count(r => r.IsSuccessStatusCode));
        await ForgetStepAsync(f);
        // Codes from before are over.
        Assert.Equal(HttpStatusCode.BadRequest, (await (await HalfAsync()).PostAsJsonAsync("/auth/local/code", new { code = first[0] })).StatusCode);
        // Without the first step there is no second.
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Browser().PostAsJsonAsync("/auth/local/code", new { code = codes[1] })).StatusCode);
        // Guessing codes gets slower too.
        await ForgetStepAsync(f);
        var half = await HalfAsync();
        HttpStatusCode last = default;
        for (var i = 0; i < SignInTries.FreePerAccount + 2; i++) last = (await half.PostAsJsonAsync("/auth/local/code", new { code = "00000" + i })).StatusCode;
        Assert.Equal(HttpStatusCode.TooManyRequests, last);
        // Also when somebody with the password tries from a different network each time.
        await ForgetStepAsync(f);
        await Q.Exec(f.Super, null, "delete from app.sign_in_tries");
        for (var i = 0; i < SignInTries.FreePerAccount + 2; i++)
        {
            var elsewhere = f.Browser(from: $"198.51.100.{i + 1}");
            Assert.True((await SignInFactory.SignInAsync(elsewhere)).IsSuccessStatusCode);
            last = (await elsewhere.PostAsJsonAsync("/auth/local/code", new { code = "10000" + i })).StatusCode;
        }
        Assert.Equal(HttpStatusCode.TooManyRequests, last);
    }

    [Fact]
    public async Task When_required_it_is_set_up_before_anything_else()
    {
        if (Off) return;
        await using var f = await SignInFactory.StartAsync();
        await f.JoinAsync();
        await f.LocalAsync("required");
        var browser = f.Browser();
        Assert.Equal("set-up", (await (await SignInFactory.SignInAsync(browser)).JsonAsync()).GetProperty("next").GetString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/me")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsJsonAsync("/auth/local/code", new { code = "123456" })).StatusCode);
        var secret = (await browser.PostJsonAsync("/auth/local/set-up", new { })).GetProperty("secret").GetString()!;
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/me")).StatusCode);
        await browser.PostJsonAsync("/auth/local/set-up/confirm", new { code = Totp.Code(secret) });
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/me")).StatusCode);
    }

    [Fact]
    public async Task A_forgotten_password_takes_a_recovery_code_and_keeps_the_second_factor()
    {
        if (Off) return;
        await using var f = await SignInFactory.StartAsync();
        var (browser, _, _) = await f.JoinAsync();
        var (_, codes) = await FactorOnAsync(browser);
        const string next = "another good one 7";
        Task<HttpResponseMessage> Recover(string code, string password = next) => f.Browser().PostAsJsonAsync("/auth/local/recover", new { email = "ana@example.com", code, password });
        Assert.Equal(HttpStatusCode.BadRequest, (await Recover("ABCD-ABCD-ABCD-ABCD")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Recover(codes[0], "novak novak novak")).StatusCode); // her name; the code isn't used up
        Assert.Equal(HttpStatusCode.NoContent, (await Recover(codes[0])).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Recover(codes[0])).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/me")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SignInFactory.SignInAsync(f.Browser())).StatusCode);
        Assert.Equal("code", (await (await SignInFactory.SignInAsync(f.Browser(), password: next)).JsonAsync()).GetProperty("next").GetString());
    }

    [Fact]
    public async Task Changes_need_a_fresh_proof_and_end_the_other_sessions()
    {
        if (Off) return;
        await using var f = await SignInFactory.StartAsync();
        var (browser, ana, _) = await f.JoinAsync();
        var other = f.Browser();
        await SignInFactory.SignInAsync(other);
        await Q.Exec(f.Super, null, "update app.sessions set proved_at = now() - interval '6 minutes'");
        foreach (var (url, body) in new (string, object)[] { ("password", new { password = "another good one 7" }), ("factor", new { }), ("factor/confirm", new { code = "1" }), ("factor/off", new { }), ("recovery-codes", new { }), ("disconnect", new { provider = "local" }), ("reset-data", new { confirm = "RESET" }), ("delete-account", new { confirm = "DELETE" }), ("connect/google", new { }) })
            Assert.Equal(HttpStatusCode.Forbidden, (await browser.PostAsJsonAsync("/api/sign-in/" + url, body)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsJsonAsync("/api/sign-in/confirm", new { password = "wrong password" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await browser.PostAsJsonAsync("/api/sign-in/confirm", new { password = SignInFactory.Password })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.PostAsJsonAsync("/api/sign-in/recovery-codes", new { })).StatusCode); // only that session
        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsJsonAsync("/api/sign-in/password", new { password = "another good one 7" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await other.GetAsync("/api/me")).StatusCode);
        // The only way in stays.
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsJsonAsync("/api/sign-in/disconnect", new { provider = "local" })).StatusCode);
        // The audit log says what, not more.
        Assert.Equal("{}", await Q.Scalar<string>(f.Super, null, $"select string_agg(distinct meta::text, ',') from app.audit_log where actor = '{ana}' and action like 'sign_in.%'"));
        Assert.Equal(1L, await Q.Scalar<long>(f.Super, null, $"select count(*) from app.audit_log where actor = '{ana}' and action = 'sign_in.password'"));

        // Ending one session, from the list; and never somebody else's.
        await SignInFactory.SignInAsync(other, password: "another good one 7");
        var (bor, _, _) = await f.JoinAsync("bor@example.com");
        var list = (await browser.GetJsonAsync("/api/sign-in")).GetProperty("sessions").EnumerateArray().ToList();
        Assert.Equal(2, list.Count);
        var id = list.Single(s => !s.GetProperty("current").GetBoolean()).Id();
        await bor.PostAsJsonAsync("/api/sign-in/sessions/end", new { id });
        Assert.Equal(HttpStatusCode.OK, (await other.GetAsync("/api/me")).StatusCode);
        await browser.PostAsJsonAsync("/api/sign-in/sessions/end", new { id });
        Assert.Equal(HttpStatusCode.Unauthorized, (await other.GetAsync("/api/me")).StatusCode);
    }

    [Fact]
    public async Task Requests_from_other_sites_sign_nobody_in()
    {
        if (Off) return;
        await using var f = await SignInFactory.StartAsync();
        var (_, _, _) = await f.JoinAsync();
        var foreign = f.Browser(csrf: false);
        Assert.Equal(HttpStatusCode.Forbidden, (await SignInFactory.SignInAsync(foreign)).StatusCode);
        foreach (var url in new[] { "/auth/local/code", "/auth/local/recover", "/auth/local/link/accept", "/api/sign-in/connect/google", "/api/sign-in/confirm/google" })
            Assert.Equal(HttpStatusCode.Forbidden, (await foreign.PostAsJsonAsync(url, new { })).StatusCode is var s && s == HttpStatusCode.Unauthorized ? HttpStatusCode.Forbidden : s);
        // Not as a link either.
        Assert.NotEqual(HttpStatusCode.Redirect, (await f.Browser().GetAsync("/api/sign-in/connect/google")).StatusCode);
        // Development's way in doesn't exist here.
        Assert.Equal(HttpStatusCode.NotFound, (await f.Browser().GetAsync("/auth/dev?email=ana@example.com")).StatusCode);
    }

    // ---------- providers ----------

    private const string Google = "https://accounts.google.com";

    private sealed record Asked(string Callback, string State, string Nonce, string Client);

    private static Asked Read(string address)
    {
        var q = QueryHelpers.ParseQuery(new Uri(address).Query);
        Assert.Equal("S256", q["code_challenge_method"].ToString());
        return new Asked(new Uri(q["redirect_uri"]!).AbsolutePath, q["state"]!, q["nonce"]!, q["client_id"]!);
    }

    private static async Task<Asked> AskAsync(HttpClient browser, string method)
    {
        var r = await browser.GetAsync($"/auth/login/{method}?returnUrl=/ledger");
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        return Read(r.Headers.Location!.OriginalString);
    }

    private static Dictionary<string, object> Claims(string issuer, Asked asked, string sub, string email, params (string Key, object Value)[] more)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var claims = new Dictionary<string, object> { ["iss"] = issuer, ["aud"] = asked.Client, ["sub"] = sub, ["email"] = email, ["email_verified"] = true, ["name"] = "Name", ["nonce"] = asked.Nonce, ["iat"] = now, ["exp"] = now + 300 };
        foreach (var (k, v) in more) claims[k] = v;
        return claims;
    }

    /// <summary>The provider's answer arrives in this browser. Where it leads.</summary>
    private static async Task<string> AnswerAsync(SignInFactory f, HttpClient browser, Asked asked, Dictionary<string, object> claims, string? callback = null)
    {
        var r = await browser.PostAsync(callback ?? asked.Callback, new FormUrlEncodedContent(new Dictionary<string, string> { ["code"] = f.Providers.Code(claims), ["state"] = asked.State }));
        return r.StatusCode == HttpStatusCode.Redirect ? r.Headers.Location!.OriginalString : r.StatusCode.ToString();
    }

    private static async Task<string> GoogleAsync(SignInFactory f, HttpClient browser, string sub, string email)
    {
        var asked = await AskAsync(browser, "google");
        return await AnswerAsync(f, browser, asked, Claims(Google, asked, sub, email));
    }

    [Fact]
    public async Task Whoever_signs_in_with_Google_and_Microsoft_today_goes_on()
    {
        if (Off) return;
        const string tenant = "11111111-1111-1111-1111-111111111111", issuer = $"https://login.microsoftonline.com/{tenant}/v2.0";
        var db = await TestDatabase.CreateAsync(before: "0033");
        var app = db.ConnectionString("ctrack_app");
        var ana = await Q.Scalar<Guid>(app, null, "select app.resolve_user('google', 'g-1', 'ana@example.com', 'Ana', true)");
        var bor = await Q.Scalar<Guid>(app, null, $"select app.resolve_user('entra', '{tenant}:o-1', 'bor@example.com', 'Bor', true)");
        await db.UpgradeAsync();
        await using var f = new SignInFactory(db, new Dictionary<string, string?> { ["Auth:Entra:ClientId"] = "entra-client", ["Auth:Entra:ClientSecret"] = "client-secret", ["Auth:Entra:TenantId"] = tenant });
        // Nothing in the console yet: both from .env, no password.
        var ways = await f.Browser().GetJsonAsync("/auth/methods");
        Assert.Equal(["google", "entra"], ways.GetProperty("methods").EnumerateArray().Select(m => m.GetProperty("id").GetString()!));
        Assert.Equal(JsonValueKind.Null, ways.GetProperty("password").ValueKind);
        Assert.Equal(HttpStatusCode.NotFound, (await SignInFactory.SignInAsync(f.Browser())).StatusCode);

        var a = f.Browser();
        Assert.Equal("/ledger", await GoogleAsync(f, a, "g-1", "new-address@example.com"));
        var me = await a.GetJsonAsync("/api/me");
        Assert.Equal(ana, me.Id());
        Assert.Equal("new-address@example.com", me.GetProperty("email").GetString()); // the provider that vouched for the address may change it
        var b = f.Browser();
        var asked = await AskAsync(b, "entra");
        Assert.Equal("/auth/callback/entra", asked.Callback);
        Assert.Equal("/ledger", await AnswerAsync(f, b, asked, Claims(issuer, asked, "pairwise", "bor@example.com", ("tid", tenant), ("oid", "o-1"))));
        Assert.Equal(bor, (await b.GetJsonAsync("/api/me")).Id());
        // Somebody not on the list doesn't get in.
        Assert.Equal("/?signin_error=closed", await GoogleAsync(f, f.Browser(), "g-2", "eve@example.com"));
        // A token of one directory that names another one.
        asked = await AskAsync(b = f.Browser(), "entra");
        Assert.StartsWith("/?signin_error=", await AnswerAsync(f, b, asked, Claims(issuer, asked, "x", "x@example.com", ("tid", "22222222-2222-2222-2222-222222222222"), ("oid", "o-1"))));
    }

    [Fact]
    public async Task An_added_or_changed_method_opens_nobodys_account()
    {
        if (Off) return;
        await using var f = await SignInFactory.StartAsync();
        var ana = f.Browser();
        Assert.Equal("/ledger", await GoogleAsync(f, ana, "g-1", "ana@example.com"));
        var id = (await ana.GetJsonAsync("/api/me")).Id();
        await f.Console().SaveJoinAsync(new JoinSettings(true, []), "root");

        // The same subject and address from an issuer of the attacker's: somebody new, whose address counts for nothing.
        const string evil = "https://evil.example";
        var method = await f.OidcAsync(evil);
        var eve = f.Browser();
        var asked = await AskAsync(eve, method);
        Assert.Equal($"/auth/callback/{method}", asked.Callback);
        Assert.Equal("/ledger", await AnswerAsync(f, eve, asked, Claims(evil, asked, "g-1", "ana@example.com")));
        var stranger = (await eve.GetJsonAsync("/api/me")).Id();
        Assert.NotEqual(id, stranger);
        Assert.False(await Q.Scalar<bool>(f.Super, null, $"select email_verified from app.users where id = '{stranger}'"));
        Assert.Null(await Q.Scalar<string?>(f.App, stranger, "select app.my_email()"));
        Assert.Equal(id, await Q.Scalar<Guid>(f.App, null, "select app.find_user_by_email('ana@example.com')"));
        // With only the list open, such an address opens nothing.
        await f.Console().SaveJoinAsync(new JoinSettings(false, ["ana@example.com"]), "root");
        await f.ReloadAsync();
        asked = await AskAsync(eve = f.Browser(), method);
        Assert.Equal("/?signin_error=untrusted", await AnswerAsync(f, eve, asked, Claims(evil, asked, "g-9", "ana@example.com")));

        // A provider that says it is Google, in the token or in its settings.
        asked = await AskAsync(eve = f.Browser(), method);
        Assert.StartsWith("/?signin_error=", await AnswerAsync(f, eve, asked, Claims(Google, asked, "g-1", "ana@example.com")));
        const string liar = "https://liar.example";
        f.Providers.States[liar] = Google;
        var second = await f.OidcAsync(liar);
        asked = await AskAsync(eve = f.Browser(), second);
        Assert.StartsWith("/?signin_error=", await AnswerAsync(f, eve, asked, Claims(Google, asked, "g-1", "ana@example.com")));

        // A provider that wants to run something in the page instead of showing its own.
        const string script = "https://script.example";
        f.Providers.Pages[script] = "javascript:alert(1)//";
        Assert.Equal("/?signin_error=unreachable", (await f.Browser().GetAsync($"/auth/login/{await f.OidcAsync(script)}")).Headers.Location!.OriginalString);
        Assert.Contains((await f.Browser().GetJsonAsync("/auth/methods")).GetProperty("methods").EnumerateArray(), m => m.GetProperty("host").GetString() == "evil.example");

        // Another issuer is another method, for the database too.
        var row = (await f.Console().MethodsAsync()).Single(m => m.Settings.GetValueOrDefault("issuer") == evil);
        Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => f.Console().SaveMethodAsync(row.Id, row.Kind, "x", 1, true, new() { ["issuer"] = "https://other.example", ["clientId"] = "ctrack" }, null, true, "root"))).SqlState);
        // Another client gets the old secret nowhere: the method stops until a new one is entered.
        await f.Console().SaveMethodAsync(row.Id, row.Kind, "x", 1, true, new() { ["issuer"] = evil, ["clientId"] = "other" }, null, true, "root");
        // Rubbish in a row harms nobody else.
        await Q.Exec(f.Db.ConnectionString("ctrack_admin"), null, "insert into app.sign_in_methods (kind, name, enabled, settings) values ('oidc', 'x', true, '{\"issuer\": 5}')");
        await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(f.Db.ConnectionString("ctrack_admin"), null, "insert into app.sign_in_methods (kind, name, enabled) values ('nonsense', 'x', true)"));
        await f.ReloadAsync();
        var left = (await f.Browser().GetJsonAsync("/auth/methods")).GetProperty("methods").EnumerateArray().Select(m => m.GetProperty("id").GetString()!).ToList();
        Assert.Contains("google", left);
        Assert.DoesNotContain(method, left);
        Assert.Equal(HttpStatusCode.NotFound, (await f.Browser().GetAsync($"/auth/login/{method}")).StatusCode);
    }

    [Fact]
    public async Task A_directory_that_the_console_lets_in_can_claim_no_address()
    {
        if (Off) return;
        const string theirs = "22222222-2222-2222-2222-222222222222";
        await using var f = await SignInFactory.StartAsync();
        var kind = (OpenIdKind)SignInKind.Find("entra")!;
        var s = new Dictionary<string, string> { ["clientId"] = "c", ["tenant"] = "common", ["tenants"] = theirs };
        await f.Console().SaveMethodAsync(null, kind, "Microsoft", 20, true, s, SealedBox.Seal(SignInFactory.Pair.Public, "client-secret", kind.SecretPurpose(s)), false, "root");
        await f.Console().SaveJoinAsync(new JoinSettings(true, []), "root");
        f.Providers.States["https://login.microsoftonline.com/common/v2.0"] = "https://login.microsoftonline.com/{tenantid}/v2.0";
        await f.ReloadAsync();
        var eve = f.Browser();
        var asked = await AskAsync(eve, "entra");
        Assert.Equal("/ledger", await AnswerAsync(f, eve, asked, Claims($"https://login.microsoftonline.com/{theirs}/v2.0", asked, "x", "ana@example.com", ("tid", theirs), ("oid", "o"))));
        Assert.Null(await Q.Scalar<string?>(f.App, (await eve.GetJsonAsync("/api/me")).Id(), "select app.my_email()"));
        // Nor does a directory that isn't on the method's list.
        const string other = "33333333-3333-3333-3333-333333333333";
        asked = await AskAsync(eve = f.Browser(), "entra");
        Assert.Equal("/?signin_error=directory", await AnswerAsync(f, eve, asked, Claims($"https://login.microsoftonline.com/{other}/v2.0", asked, "x", "ana@example.com", ("tid", other), ("oid", "o"))));
    }

    [Fact]
    public async Task Answers_count_only_where_they_were_asked_for()
    {
        if (Off) return;
        await using var f = await SignInFactory.StartAsync();
        var home = await f.OidcAsync("https://home.example");
        await f.Console().SaveJoinAsync(new JoinSettings(true, []), "root");
        await f.ReloadAsync();
        // In another browser than the one that asked (a link somebody sends, login CSRF).
        var asked = await AskAsync(f.Browser(), "google");
        Assert.Equal("/?signin_error=late", await AnswerAsync(f, f.Browser(), asked, Claims(Google, asked, "g-1", "ana@example.com")));
        // At another provider's address (mix-up).
        var b = f.Browser();
        asked = await AskAsync(b, home);
        Assert.StartsWith("/?signin_error=", await AnswerAsync(f, b, asked, Claims("https://home.example", asked, "s", "x@example.com"), "/auth/callback/google"));
        // From a provider that says it is another one.
        asked = await AskAsync(b = f.Browser(), home);
        var mixed = await b.PostAsync(asked.Callback, new FormUrlEncodedContent(new Dictionary<string, string> { ["code"] = f.Providers.Code(Claims("https://home.example", asked, "s", "x@example.com")), ["state"] = asked.State, ["iss"] = Google }));
        Assert.StartsWith("/?signin_error=", mixed.Headers.Location!.OriginalString);
        // With another nonce, for another client, too old, without a state.
        foreach (var (key, value) in new (string, object)[] { ("nonce", "other"), ("aud", "other"), ("exp", DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds()) })
        {
            asked = await AskAsync(b = f.Browser(), home);
            Assert.StartsWith("/?signin_error=", await AnswerAsync(f, b, asked, Claims("https://home.example", asked, "s", "x@example.com", (key, value))));
            Assert.Equal(HttpStatusCode.Unauthorized, (await b.GetAsync("/api/me")).StatusCode);
        }
        Assert.Equal(0L, await Q.Scalar<long>(f.Super, null, "select count(*) from app.users"));
        // Twice with the same answer.
        asked = await AskAsync(b = f.Browser(), home);
        Assert.Equal("/ledger", await AnswerAsync(f, b, asked, Claims("https://home.example", asked, "s", "x@example.com")));
        Assert.Equal("/?signin_error=late", await AnswerAsync(f, b, asked, Claims("https://home.example", asked, "s", "x@example.com")));
        // Switched off while the person was at the provider.
        asked = await AskAsync(b = f.Browser(), home);
        await f.Console().SwitchMethodAsync(Guid.ParseExact(home[5..], "N"), false, "root");
        await f.ReloadAsync();
        await AnswerAsync(f, b, asked, Claims("https://home.example", asked, "s", "x@example.com"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await b.GetAsync("/api/me")).StatusCode);
    }

    private static async Task<string> ConnectAsync(SignInFactory f, HttpClient browser, string method, string issuer, string sub, string email, HttpClient? answeredIn = null)
    {
        var asked = Read((await browser.PostJsonAsync($"/api/sign-in/connect/{method}", new { })).GetProperty("url").GetString()!);
        return await AnswerAsync(f, answeredIn ?? browser, asked, Claims(issuer, asked, sub, email));
    }

    [Fact]
    public async Task Connecting_is_for_the_person_and_never_joins_accounts()
    {
        if (Off) return;
        await using var f = await SignInFactory.StartAsync();
        var (ana, id, _) = await f.JoinAsync();
        // The same address at Google: another account, until she connects it herself.
        var google = f.Browser();
        await GoogleAsync(f, google, "g-1", "ana@example.com");
        Assert.NotEqual(id, (await google.GetJsonAsync("/api/me")).Id());
        Assert.Equal("/profile?signin=taken", await ConnectAsync(f, ana, "google", Google, "g-1", "ana@example.com"));

        // Somebody has her answer to their question: it counts only in the browser that asked.
        Assert.DoesNotContain("connected", await ConnectAsync(f, ana, "google", Google, "g-2", "other@example.com", answeredIn: f.Browser()));
        var other = f.Browser();
        await SignInFactory.SignInAsync(other);
        Assert.Equal("/profile?signin=connected", await ConnectAsync(f, ana, "google", Google, "g-2", "other@example.com"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await other.GetAsync("/api/me")).StatusCode);
        Assert.Equal("/profile?signin=other", await ConnectAsync(f, ana, "google", Google, "g-3", "third@example.com"));
        var again = f.Browser();
        Assert.Equal("/ledger", await GoogleAsync(f, again, "g-2", "other@example.com"));
        Assert.Equal(id, (await again.GetJsonAsync("/api/me")).Id());
        // Google vouched for that address, so it counts now, and not any longer than she is connected.
        Assert.Equal("other@example.com", await Q.Scalar<string>(f.App, id, "select app.my_email()"));

        // Confirming with the provider: only as the same person.
        await Q.Exec(f.Super, null, "update app.sessions set proved_at = now() - interval '1 hour'");
        async Task<string> Confirm(string sub, params (string, object)[] more)
        {
            var asked = Read((await again.PostJsonAsync("/api/sign-in/confirm/google", new { })).GetProperty("url").GetString()!);
            return await AnswerAsync(f, again, asked, Claims(Google, asked, sub, "x@example.com", more));
        }
        Assert.Equal("/profile?signin=other_person", await Confirm("g-1"));
        Assert.Equal("/profile?signin=old", await Confirm("g-2", ("auth_time", DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeSeconds())));
        Assert.Equal(HttpStatusCode.Forbidden, (await again.PostAsJsonAsync("/api/sign-in/recovery-codes", new { })).StatusCode);
        Assert.Equal("/profile?signin=confirmed", await Confirm("g-2"));

        // Both at the same moment: one stays.
        var both = await Task.WhenAll(new[] { "google", "local" }.Select(p => again.PostAsJsonAsync("/api/sign-in/disconnect", new { provider = p })));
        Assert.Equal(1, both.Count(r => r.StatusCode == HttpStatusCode.NoContent));
        Assert.Equal(1L, await Q.Scalar<long>(f.Super, null, $"select count(*) from app.user_identities where user_id = '{id}'"));
    }

    [Fact]
    public async Task The_last_way_in_must_be_one_that_works()
    {
        if (Off) return;
        await using var f = await SignInFactory.StartAsync();
        var (ana, id, _) = await f.JoinAsync();
        Assert.Equal("/profile?signin=connected", await ConnectAsync(f, ana, "google", Google, "g-2", "other@example.com"));
        await f.Console().SaveMethodAsync(null, SignInKind.Find("google")!, "Google", 10, false, new() { ["clientId"] = "google-client" }, null, false, "root"); // switched off
        await f.ReloadAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await ana.PostAsJsonAsync("/api/sign-in/disconnect", new { provider = "local" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await ana.PostAsJsonAsync("/api/sign-in/disconnect", new { provider = "google" })).StatusCode);
        Assert.Null(await Q.Scalar<string?>(f.App, id, "select app.my_email()"));
    }

    [Fact]
    public async Task A_password_is_added_only_for_ones_own_address()
    {
        if (Off) return;
        await using var f = await SignInFactory.StartAsync();
        var google = f.Browser();
        await GoogleAsync(f, google, "g-1", "ana@example.com");
        var made = await google.PostJsonAsync("/api/sign-in/password", new { password = SignInFactory.Password, email = "bor@example.com" });
        Assert.Equal(10, made.GetProperty("codes").GetArrayLength());
        var b = f.Browser();
        Assert.True((await SignInFactory.SignInAsync(b)).IsSuccessStatusCode);
        Assert.Equal((await google.GetJsonAsync("/api/me")).Id(), (await b.GetJsonAsync("/api/me")).Id());
        Assert.Equal(0L, await Q.Scalar<long>(f.Super, null, "select count(*) from app.local_accounts where email <> 'ana@example.com'"));
    }

    [Fact]
    public async Task Test_in_the_console_says_what_is_wrong()
    {
        if (Off) return;
        await using var f = await SignInFactory.StartAsync();
        await f.OidcAsync("https://right.example");
        await f.OidcAsync("https://wrong.example", secret: "not-this");
        f.Providers.States["https://renamed.example"] = "https://renamed.example/";
        await f.OidcAsync("https://renamed.example");
        var console = f.Console();
        foreach (var m in (await console.MethodsAsync()).Where(m => m.Kind is OidcKind)) await console.TestMethodAsync(m.Id, "root");
        Dictionary<string, string> said = [];
        for (var i = 0; i < 60 && said.Count < 3; i++)
        {
            await Task.Delay(500);
            said = (await console.MethodsAsync()).Where(m => m.Kind is OidcKind && !m.Testing && m.TestedAt is not null).ToDictionary(m => m.Settings["issuer"], m => string.Join("|", m.Results.Select(r => $"{r.Ok}:{r.Text}")));
        }
        Assert.Contains("True:The provider accepts", said["https://right.example"]);
        Assert.Contains("False:The provider does not accept", said["https://wrong.example"]);
        Assert.Contains("False:The provider identifies itself as https://renamed.example/", said["https://renamed.example"]);
        Assert.DoesNotContain("not-this", string.Join("", said.Values));
    }

    // ---------- the server's own command ----------

    [Fact]
    public async Task The_servers_command_gives_a_way_back_in_and_the_person_learns_of_it()
    {
        if (Off) return;
        await using var f = await SignInFactory.StartAsync();
        var (browser, id, codes) = await f.JoinAsync();
        await FactorOnAsync(browser);
        async Task<(int Code, string Said)> Run(params string[] args)
        {
            var say = new StringWriter();
            var code = await Ctrack.Migrator.SignInLinks.RunAsync(f.Super, "budget.example.com", args, say, say);
            return (code, say.ToString());
        }
        static string Token(string said) => said.Split("https://budget.example.com/welcome#")[1].Split('\n')[0].Trim();
        Assert.Equal(1, (await Run("reset-password", "nobody@example.com")).Code);
        Assert.Equal(2, (await Run("reset-password")).Code);
        // An address that somebody only claims leads to nobody by itself, and never away from its owner.
        await Q.Exec(f.Super, null, "insert into app.users (email, display_name, email_verified) values ('claimed@example.com', 'Eve', false)");
        var (no, list) = await Run("reset-password", "claimed@example.com");
        Assert.Equal(1, no);
        Assert.Contains("NOT verified", list);
        await Q.Exec(f.Super, null, "insert into app.users (email, display_name, email_verified) values ('claimed@example.com', 'Real', true)");
        (no, list) = await Run("reset-password", "claimed@example.com");
        Assert.Equal(1, no);
        foreach (var part in new[] { "Eve", "Real", "NOT verified", "confirmed by the provider" }) Assert.Contains(part, list);
        Assert.DoesNotContain("/welcome#", list);

        var (code, said) = await Run("reset-password", "ANA@example.com");
        Assert.Equal(0, code);
        const string next = "another good one 7";
        var b = f.Browser();
        Assert.Equal("reset", (await b.PostJsonAsync("/auth/local/link", new { token = Token(said) })).GetProperty("kind").GetString());
        Assert.Equal("code", (await b.PostJsonAsync("/auth/local/link/accept", new { token = Token(said), password = next })).GetProperty("next").GetString()); // the second factor stays
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/me")).StatusCode);

        (_, said) = await Run("reset-password", id.ToString(), "--also-second-factor");
        b = f.Browser();
        Assert.Equal("done", (await b.PostJsonAsync("/auth/local/link/accept", new { token = Token(said), password = next })).GetProperty("next").GetString());
        Assert.NotEqual(JsonValueKind.Null, (await b.GetJsonAsync("/api/sign-in")).GetProperty("account").GetProperty("resetAt").ValueKind);
        Assert.Equal(2L, await Q.Scalar<long>(f.Super, null, $"select count(*) from app.audit_log where action = 'sign_in.reset_link' and target = '{id}'"));
        // The console doesn't see such links.
        Assert.DoesNotContain(await f.Console().InvitationsAsync(), i => i.State == "open");

        (code, said) = await Run("invite", "vanessa@example.com", "Vanessa");
        Assert.Equal(0, code);
        Assert.True((await f.Browser().PostAsJsonAsync("/auth/local/link/accept", new { token = Token(said), name = "Vanessa", password = next })).IsSuccessStatusCode);
        Assert.Equal(1, (await Run("invite", "vanessa@example.com")).Code);
    }

    // ---------- findings of the independent review ----------

    [Fact]
    public async Task A_token_that_comes_with_the_answer_is_refused()
    {
        if (Off) return;
        await using var f = await SignInFactory.StartAsync();
        var ana = f.Browser();
        await GoogleAsync(f, ana, "g-1", "ana@example.com");
        // Somebody has a real token about her, made for the same client, and brings it himself.
        async Task<string> Bring(HttpClient b, Asked asked, Func<string, Dictionary<string, string>> fields)
        {
            var form = fields(f.Providers.Token(Claims(Google, asked, "g-1", "ana@example.com")));
            form["state"] = asked.State;
            return (await b.PostAsync(asked.Callback, new FormUrlEncodedContent(form))).Headers.Location!.OriginalString;
        }
        foreach (var fields in new Func<string, Dictionary<string, string>>[]
        {
            t => new() { ["id_token"] = t }, t => new() { ["id_token"] = t, ["access_token"] = "a" }, t => new() { ["access_token"] = t },
            t => new() { ["id_token"] = t, ["code"] = "made-up" }, _ => new() { ["code"] = "" },
        })
        {
            var eve = f.Browser();
            Assert.Equal("/?signin_error=failed", await Bring(eve, await AskAsync(eve, "google"), fields));
            Assert.Equal(HttpStatusCode.Unauthorized, (await eve.GetAsync("/api/me")).StatusCode);
        }
        // Also with a good code of one's own beside it.
        var mixed = f.Browser();
        var own = await AskAsync(mixed, "google");
        Assert.Equal("/?signin_error=failed", await Bring(mixed, own, t => new() { ["id_token"] = t, ["code"] = f.Providers.Code(Claims(Google, own, "g-7", "ana@example.com")) }));
        // Nor for connecting and confirming.
        var (bor, _, _) = await f.JoinAsync("bor@example.com");
        foreach (var what in new[] { "connect", "confirm" })
        {
            var asked = Read((await bor.PostJsonAsync($"/api/sign-in/{what}/google", new { })).GetProperty("url").GetString()!);
            Assert.Equal("/?signin_error=failed", await Bring(bor, asked, t => new() { ["id_token"] = t }));
        }
        Assert.Equal(0L, await Q.Scalar<long>(f.Super, null, "select count(*) from app.user_identities where provider = 'google' and subject <> 'g-1'"));
    }

    private static async Task GoogleClientAsync(SignInFactory f, string client)
    {
        var kind = (OpenIdKind)SignInKind.Find("google")!;
        var s = new Dictionary<string, string> { ["clientId"] = client };
        var id = (await f.Console().MethodsAsync()).FirstOrDefault(m => m.Kind is GoogleKind)?.Id;
        await f.Console().SaveMethodAsync(id, kind, "Google", 10, true, s, SealedBox.Seal(SignInFactory.Pair.Public, "client-secret", kind.SecretPurpose(s)), false, "root");
        await f.ReloadAsync();
    }

    [Fact]
    public async Task Another_client_opens_known_accounts_only_when_the_server_approves_it()
    {
        if (Off) return;
        await using var f = await SignInFactory.StartAsync();
        await f.Console().SaveJoinAsync(new JoinSettings(true, []), "root");
        await f.ReloadAsync();
        var ana = f.Browser();
        await GoogleAsync(f, ana, "g-1", "ana@example.com");
        await GoogleClientAsync(f, "attackers-own");
        Assert.Equal("/?signin_error=client", await GoogleAsync(f, f.Browser(), "g-1", "ana@example.com"));
        Assert.Equal("/ledger", await GoogleAsync(f, f.Browser(), "g-2", "new@example.com"));     // somebody new is nobody's account
        Assert.Equal("/ledger", await GoogleAsync(f, f.Browser(), "g-2", "new@example.com"));
        await GoogleClientAsync(f, "google-client");                                              // the one from .env is known
        Assert.Equal("/ledger", await GoogleAsync(f, f.Browser(), "g-1", "ana@example.com"));
        Assert.Equal("/ledger", await GoogleAsync(f, f.Browser(), "g-2", "new@example.com"));
        await GoogleClientAsync(f, "new-one");
        Assert.Equal("/?signin_error=client", await GoogleAsync(f, f.Browser(), "g-1", "ana@example.com"));
        var say = new StringWriter();
        Assert.Equal(2, await Ctrack.Migrator.SignInLinks.RunAsync(f.Super, "x", ["approve-client", "evil", "new-one"], say, say));
        Assert.Equal(0, await Ctrack.Migrator.SignInLinks.RunAsync(f.Super, "x", ["approve-client", "google", "new-one"], say, say));
        Assert.Equal("/ledger", await GoogleAsync(f, f.Browser(), "g-1", "ana@example.com"));
    }

    [Fact]
    public async Task Nobody_is_kept_out_by_guessing_from_somewhere_else()
    {
        if (Off) return;
        await using var f = await SignInFactory.StartAsync();
        await f.JoinAsync();
        HttpStatusCode last = default;
        for (var i = 0; i < SignInTries.FreePerAccount + 2; i++) last = (await SignInFactory.SignInAsync(f.Browser(from: "198.51.100.7"), password: "wrong password")).StatusCode;
        Assert.Equal(HttpStatusCode.TooManyRequests, last);
        // Her new telephone, elsewhere.
        Assert.Equal(HttpStatusCode.OK, (await SignInFactory.SignInAsync(f.Browser(from: "203.0.113.9"))).StatusCode);
        // Another /64 of the same /48 is no other network.
        for (var i = 0; i < SignInTries.FreePerAccount + 2; i++) last = (await SignInFactory.SignInAsync(f.Browser(from: $"2001:db8:1:{i}::1"), password: "wrong password")).StatusCode;
        Assert.Equal(HttpStatusCode.TooManyRequests, last);

        // From everywhere at once: everybody becomes stricter, nobody new has to wait.
        Task<int> Try(string net) => Q.Scalar<int>(f.App, null, $"select app.sign_in_try(array[sha256('p{net}'), sha256('n{net}')], array[5, 30], array[300, 300], sha256('all'), 100)");
        for (var i = 0; i < 101; i++) Assert.Equal(0, await Try("x" + i));
        Assert.Equal([true, true, true, false], new[] { await Try("home"), await Try("home"), await Try("home"), await Try("home") }.Select(w => w == 0));
    }

    [Fact]
    public async Task Nobody_sits_on_an_address_that_is_not_theirs()
    {
        if (Off) return;
        await using var f = await SignInFactory.StartAsync();
        await f.Console().SaveJoinAsync(new JoinSettings(true, []), "root");
        var evil = await f.OidcAsync("https://evil.example");
        var eve = f.Browser();
        var asked = await AskAsync(eve, evil);
        Assert.Equal("/ledger", await AnswerAsync(f, eve, asked, Claims("https://evil.example", asked, "e", "ana@example.com")));
        Assert.False((await eve.GetJsonAsync("/api/sign-in")).GetProperty("canAddPassword").GetBoolean());
        Assert.Equal(HttpStatusCode.BadRequest, (await eve.PostAsJsonAsync("/api/sign-in/password", new { password = SignInFactory.Password })).StatusCode);
        Assert.Equal(0L, await Q.Scalar<long>(f.Super, null, "select count(*) from app.local_accounts"));
        Assert.True(await f.Console().InviteAsync(PairingCode.Hash("x"), "ana@example.com", "", "root"));
    }

    [Fact]
    public async Task Another_key_is_said_and_not_taken_for_a_wrong_password()
    {
        if (Off) return;
        await using var f = await SignInFactory.StartAsync();
        var (browser, _, _) = await f.JoinAsync();
        await FactorOnAsync(browser);
        await using var other = new SignInFactory(f.Db, new Dictionary<string, string?> { ["Auth:PasswordKey"] = Convert.ToBase64String(Enumerable.Repeat((byte)9, 32).ToArray()) });
        foreach (var email in new[] { "ana@example.com", "nobody@example.com" }) // whoever asks: it tells nothing about who has an account
        {
            var r = await SignInFactory.SignInAsync(other.Browser(), email);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
            Assert.Contains("Your password is not affected", await r.Content.ReadAsStringAsync());
        }
        using var pair = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        await using var third = new SignInFactory(f.Db, new Dictionary<string, string?> { ["Auth:SignInKey"] = Convert.ToBase64String(pair.ExportPkcs8PrivateKey()) });
        var half = third.Browser();
        Assert.Equal(HttpStatusCode.OK, (await SignInFactory.SignInAsync(half)).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await half.PostAsJsonAsync("/auth/local/code", new { code = "123456" })).StatusCode);
    }

    [Fact]
    public async Task A_link_ends_an_hour_after_it_was_opened()
    {
        if (Off) return;
        await using var f = await SignInFactory.StartAsync();
        var token = await f.InviteAsync("ana@example.com");
        await f.Browser().PostJsonAsync("/auth/local/link", new { token });
        await f.Browser().PostJsonAsync("/auth/local/link", new { token }); // within the hour as often as one likes; the first time counts
        await Q.Exec(f.Super, null, "update app.sign_in_links set opened_at = opened_at - interval '61 minutes'");
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Browser().PostAsJsonAsync("/auth/local/link", new { token })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Browser().PostAsJsonAsync("/auth/local/link/accept", new { token, name = "Ana", password = SignInFactory.Password })).StatusCode);
    }

    [Fact]
    public async Task Nobody_is_replaced_without_being_asked()
    {
        if (Off) return;
        await using var f = await SignInFactory.StartAsync();
        var (bor, _, _) = await f.JoinAsync("bor@example.com");
        await f.JoinAsync();
        var me = (await bor.GetJsonAsync("/api/me")).Id();
        Assert.Equal("/ledger", (await bor.GetAsync("/auth/login/google?returnUrl=/ledger")).Headers.Location!.OriginalString); // a link somebody sent
        Assert.Equal(HttpStatusCode.Conflict, (await SignInFactory.SignInAsync(bor)).StatusCode);
        var token = await f.InviteAsync("vanessa@example.com");
        Assert.Equal("Ana Novak", (await bor.PostJsonAsync("/auth/local/link", new { token })).GetProperty("signedInAs").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await bor.PostAsJsonAsync("/auth/local/link/accept", new { token, name = "Vanessa", password = SignInFactory.Password })).StatusCode);
        Assert.Equal(me, (await bor.GetJsonAsync("/api/me")).Id());
        Assert.Equal(HttpStatusCode.OK, (await bor.PostAsJsonAsync("/auth/local/link/accept", new { token, name = "Vanessa", password = SignInFactory.Password, replace = true })).StatusCode);
        Assert.NotEqual(me, (await bor.GetJsonAsync("/api/me")).Id());
    }

    [Fact]
    public async Task Disabling_ends_sessions_and_the_last_method_stays()
    {
        if (Off) return;
        await using var f = await SignInFactory.StartAsync();
        var (_, ana, _) = await f.JoinAsync();
        await f.Console().SetUserStatusAsync(ana, "disabled", "root");
        Assert.Equal(0L, await Q.Scalar<long>(f.Super, null, "select count(*) from app.sessions"));
        await f.Console().SetUserStatusAsync(ana, "active", "root");

        // Google from .env, a password and another provider: all switched off at the same moment, past the console's page. One stays.
        var home = Guid.ParseExact((await f.OidcAsync("https://home.example"))[5..], "N");
        var local = (await f.Console().MethodsAsync()).Single(m => m.Kind is LocalKind).Id;
        var admin = f.Db.ConnectionString("ctrack_admin");
        var all = await Task.WhenAll(new[]
        {
            $"update app.sign_in_methods set enabled = false where id = '{home}'", $"update app.sign_in_methods set enabled = false where id = '{local}'",
            "insert into app.sign_in_methods (kind, name, enabled) values ('google', 'Google', false)",
        }.Select(async sql => { try { await Q.Exec(admin, null, sql); return 1; } catch (PostgresException e) when (e.ConstraintName == "sign_in_methods_last") { return 0; } }));
        Assert.Equal(2, all.Sum());
    }

    [Fact]
    public async Task What_a_provider_writes_reaches_no_log_and_strangers_take_one_place()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Auth:PasswordKey"] = Convert.ToBase64String(new byte[32]) }).Build();
        var passwords = new Passwords(new SignInKeys(config, NullLogger<SignInKeys>.Instance), NullLogger<Passwords>.Instance);
        var strangers = Enumerable.Range(0, 40).Select(_ => Task.Run(() => passwords.CheckAsync(null, "x", false, default))).ToArray();
        await Task.Delay(200);
        await passwords.CheckAsync(null, "x", true, default); // somebody known doesn't stand in that line
        Assert.Contains(strangers, s => !s.IsCompleted || s.IsFaulted);
        try { await Task.WhenAll(strangers); } catch (TooBusyException) { }

        Assert.Equal(("20010DB800010002", "20010DB80001"), SignInTries.Networks(IPAddress.Parse("2001:db8:1:2:3::4")));
        Assert.Equal(("198.51.100.7", "198.51.100.7"), SignInTries.Networks(IPAddress.Parse("::ffff:198.51.100.7")));
        if (Off) return;
        await using var f = await SignInFactory.StartAsync();
        var logs = f.Services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>();
        Assert.False(logs.CreateLogger("Microsoft.AspNetCore.Authentication.OpenIdConnect.OpenIdConnectHandler").IsEnabled(Microsoft.Extensions.Logging.LogLevel.Critical));
        Assert.True(logs.CreateLogger(typeof(OpenIdSignIn).FullName!).IsEnabled(Microsoft.Extensions.Logging.LogLevel.Warning));
    }
}
