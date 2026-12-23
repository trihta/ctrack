using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using Ctrack.Api;
using Ctrack.Versions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Ctrack.Tests;

/// <summary>
/// Hosts the real API in memory against a fresh test database. Google/Entra sign-in is replaced by a
/// test scheme that trusts an X-Test-User header carrying a ctrack user id; everything else
/// (CSRF check, rate limiting, row-level security) is the production code path.
/// </summary>
public sealed class ApiFactory(TestDatabase db, IReadOnlyDictionary<string, string?>? settings = null, Compatibility? rules = null) : WebApplicationFactory<CsrfHeaderMiddleware>
{
    public TestDatabase Db => db;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration(c =>
        {
            c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:App"] = db.ConnectionString("ctrack_app"),
            });
            if (settings is not null) c.AddInMemoryCollection(settings);
        });
        builder.ConfigureTestServices(services =>
        {
            if (rules is not null) services.AddSingleton(rules);
            services.AddAuthentication(o =>
                {
                    o.DefaultScheme = TestAuthHandler.SchemeName;
                    o.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                    o.DefaultChallengeScheme = TestAuthHandler.SchemeName;
                })
                .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
        });
    }

    /// <summary>A client signed in as the given user, sending the CSRF header like the real frontend.</summary>
    public HttpClient As(Guid? user, bool csrf = true)
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        if (user is { } id) client.DefaultRequestHeaders.Add(TestAuthHandler.Header, id.ToString());
        if (csrf) client.DefaultRequestHeaders.Add(CsrfHeaderMiddleware.HeaderName, "1");
        return client;
    }

    /// <summary>Creates a user the same way sign-in does.</summary>
    public Task<Guid> UserAsync(string name) =>
        Q.Scalar<Guid>(db.ConnectionString("ctrack_app"), null,
            $"select app.resolve_user('google', '{name}', '{name}@example.com', '{name}', true)");
}

public sealed class TestAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "Test";
    public const string Header = "X-Test-User";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(Header, out var value) || !Guid.TryParse(value.ToString(), out var id))
            return Task.FromResult(AuthenticateResult.NoResult());
        var identity = new ClaimsIdentity(
            [new Claim(SignIn.UserIdClaim, id.ToString()), new Claim("name", "Test user"), new Claim("email", "test@example.com")],
            SchemeName, "name", null);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }
}

public static class HttpJson
{
    public static async Task<JsonElement> JsonAsync(this HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {response.RequestMessage?.Method} {response.RequestMessage?.RequestUri}: {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    public static async Task<JsonElement> PostJsonAsync(this HttpClient client, string url, object body) =>
        await (await client.PostAsJsonAsync(url, body)).JsonAsync();

    public static async Task<JsonElement> GetJsonAsync(this HttpClient client, string url) =>
        await (await client.GetAsync(url)).JsonAsync();

    public static Guid Id(this JsonElement e) => e.GetProperty("id").GetGuid();
}

/// <summary>RFC 6238 time-based one-time password, as an authenticator app computes it.</summary>
public static class Totp
{
    public static string Code(string base32Key, DateTimeOffset? at = null)
    {
        var key = Base32(base32Key);
        var counter = (at ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds() / 30;
        var message = BitConverter.GetBytes(counter);
        if (BitConverter.IsLittleEndian) Array.Reverse(message);
        var hash = HMACSHA1.HashData(key, message);
        var offset = hash[^1] & 0x0F;
        var binary = ((hash[offset] & 0x7F) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
        return (binary % 1_000_000).ToString("D6");
    }

    private static byte[] Base32(string input)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var clean = input.Trim().TrimEnd('=').ToUpperInvariant().Replace(" ", "");
        var output = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (var ch in clean)
        {
            buffer = (buffer << 5) | alphabet.IndexOf(ch);
            bits += 5;
            if (bits >= 8) { output.Add((byte)(buffer >> (bits - 8))); bits -= 8; }
        }
        return [.. output];
    }
}
