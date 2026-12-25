using System.Net;
using System.Text.Json;
using Ctrack.Core;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Npgsql;
using NpgsqlTypes;

namespace Ctrack.Api;

/// <summary>A method people can sign in with now.</summary>
/// <param name="Scheme">Its name in addresses: google, entra, local, or oidc-(id). Its callback address is made of it, so every provider has its own.</param>
/// <param name="Secret">Opened. Never log a method.</param>
public sealed record SignInMethod(string Scheme, SignInKind Kind, string Name, IReadOnlyDictionary<string, string> Settings, string? Secret)
{
    /// <summary>As it stands with the people who came this way (app.user_identities.provider).</summary>
    public string? Provider => Kind.Provider(Settings);
    /// <summary>Whose page comes next, when its address was typed in the console: people see it beside the name, which could say anything.</summary>
    public string? Host => Kind is OpenIdKind { TypedAddress: true } k ? new Uri(k.Authority(Settings)).Host : null;
    public bool SameAs(SignInMethod o) => Scheme == o.Scheme && Name == o.Name && Secret == o.Secret && Settings.Count == o.Settings.Count && Settings.All(s => o.Settings.GetValueOrDefault(s.Key) == s.Value);
    public override string ToString() => Scheme;
}

/// <summary>Who may join by themselves.</summary>
public sealed record Registration(bool Open, IReadOnlyList<string> Addresses);

/// <summary>
/// The methods as the console has set them up, or as .env says for Google and Microsoft until somebody saves them there. Read again
/// every few seconds, so a change takes effect without a restart. Until they could be read once nobody can sign in: the server can't
/// know then what the console has switched off.
/// </summary>
public sealed class SignInMethods(NpgsqlDataSource data, IConfiguration config, SignInKeys keys, ProviderClient client,
    IAuthenticationSchemeProvider schemes, IOptionsMonitorCache<OpenIdConnectOptions> options, ILogger<SignInMethods> log) : BackgroundService
{
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(5);
    private readonly SemaphoreSlim _one = new(1, 1);
    private volatile IReadOnlyList<SignInMethod> _now = [];
    private volatile Registration _registration = new(false, []);
    private readonly HashSet<string> _told = [];
    private bool _serverKnown;

    public IReadOnlyList<SignInMethod> Now => _now;
    public Registration Registration => _registration;
    public SignInMethod? Find(string? scheme) => _now.FirstOrDefault(m => m.Scheme == scheme);
    public SignInMethod? Local => Find("local");
    /// <summary>Passwords were stored with a key that isn't in .env now, so none of them can be right. Everybody is told that, not that their password is wrong.</summary>
    public bool OtherPasswordKey { get; private set; }
    public string[] Providers => [.. _now.Select(m => m.Provider).OfType<string>()];

    public override async Task StartAsync(CancellationToken ct)
    {
        await TryReloadAsync(ct);
        await base.StartAsync(ct);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(Every);
        try { while (await timer.WaitForNextTickAsync(ct)) await TryReloadAsync(ct); }
        catch (OperationCanceledException) { }
    }

    private async Task TryReloadAsync(CancellationToken ct)
    {
        try { await ReloadAsync(ct); await TestAsync(ct); }
        // Whatever it is, the methods stay as they were and the server goes on.
        catch (Exception e) when (e is not OperationCanceledException) { Tell("database", $"The sign-in methods cannot be read ({e.GetType().Name})"); }
    }

    private sealed record Row(Guid Id, string Kind, string Name, int Position, bool Enabled, string Settings, byte[]? Secret);

    public async Task ReloadAsync(CancellationToken ct = default)
    {
        await _one.WaitAsync(ct);
        try
        {
            if (!_serverKnown)
            {
                await SignInSql.KnowServerAsync(data, [.. SignInKind.All.OfType<OpenIdKind>().Where(k => FromServer(config, k.Id) is { Secret: not null }).Select(k => (k.Id, FromServer(config, k.Id)!.Value.Settings["clientId"]))]);
                _serverKnown = true;
            }
            var stored = await SignInSql.PasswordKeysAsync(data);
            OtherPasswordKey = keys.CanKeepPasswords && stored.Length > 0 && !stored.Any(keys.HasPasswordKey);
            if (stored.Any(k => !keys.HasPasswordKey(k))) Tell("password key", "Passwords were stored with another key than CTRACK_PASSWORD_KEY in .env. Put the old one back, before the new one with a comma between them (docs/operations.md)");
            var rows = new List<Row>();
            await using (var cmd = data.CreateCommand("select id, kind, name, position, enabled, settings::text, secret_sealed from app.sign_in_methods"))
            await using (var r = await cmd.ExecuteReaderAsync(ct))
                while (await r.ReadAsync(ct)) rows.Add(new Row(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetBoolean(4), r.GetString(5), r.IsDBNull(6) ? null : r.GetFieldValue<byte[]>(6)));
            await using (var cmd = data.CreateCommand("select open_registration, allowed_emails from app.sign_in_settings"))
            await using (var r = await cmd.ExecuteReaderAsync(ct))
                if (await r.ReadAsync(ct))
                    _registration = new Registration(r.IsDBNull(0) ? config.GetValue<bool>("Auth:OpenRegistration") : r.GetBoolean(0),
                        r.IsDBNull(1) ? SignIn.Split(config["Auth:AllowedEmails"]) : r.GetFieldValue<string[]>(1));

            var list = new List<(int Position, SignInMethod Method)>();
            foreach (var row in rows.Where(r => r.Enabled))
                if (Ready(row) is { } m) list.Add((row.Position, m));
            foreach (var kind in SignInKind.All.OfType<OpenIdKind>())
                if (rows.All(r => r.Kind != kind.Id) && FromServer(config, kind.Id) is { } env && kind.Problem(env.Settings, env.Secret is not null) is null)
                    list.Add((kind.Position, new SignInMethod(kind.Id, kind, kind.Name, env.Settings, env.Secret)));
            Apply([.. list.OrderBy(m => m.Position).ThenBy(m => m.Method.Name, StringComparer.Ordinal).Select(m => m.Method)]);
        }
        finally { _one.Release(); }
    }

    private SignInMethod? Ready(Row row)
    {
        var kind = SignInKind.Find(row.Kind);
        if (kind is null) return null;
        Dictionary<string, string> settings;
        try { settings = SignInKind.Read(row.Settings); }
        catch (JsonException) { return null; }
        string? secret = null;
        if (kind is OpenIdKind open)
        {
            if (row.Secret is not null)
            {
                try { secret = keys.Open(row.Secret, open.SecretPurpose(settings)); }
                catch (SealBrokenException e) { Tell(row.Id.ToString(), $"The secret of a sign-in method ({row.Kind}) cannot be opened: {e.Message}"); return null; }
            }
            // Saved in the console without typing the secret again: the one in .env, as long as it is for the same client.
            else if (FromServer(config, kind.Id) is { } env && env.Settings["clientId"] == settings.GetValueOrDefault("clientId")) secret = env.Secret;
        }
        else if (!keys.CanKeepPasswords) { Tell("keys", "Local accounts are turned on, but CTRACK_SIGNIN_KEY or CTRACK_PASSWORD_KEY is missing in .env"); return null; }
        if (kind.Problem(settings, secret is not null) is not null) return null;
        return new SignInMethod(kind.Several ? $"{kind.Id}-{row.Id:N}" : kind.Id, kind, row.Name, settings, secret);
    }

    /// <summary>Google and Microsoft as .env has them. Null: not set there.</summary>
    public static (Dictionary<string, string> Settings, string? Secret)? FromServer(IConfiguration config, string kind)
    {
        var s = config.GetSection(kind switch { "google" => "Auth:Google", "entra" => "Auth:Entra", _ => "Auth:None" });
        if (string.IsNullOrWhiteSpace(s["ClientId"])) return null;
        var settings = new Dictionary<string, string> { ["clientId"] = s["ClientId"]!.Trim() };
        if (kind == "entra")
        {
            settings["tenant"] = string.IsNullOrWhiteSpace(s["TenantId"]) ? "common" : s["TenantId"]!.Trim();
            settings["tenants"] = string.Join(',', SignIn.Split(s["AllowedTenantIds"]));
        }
        return (settings, string.IsNullOrWhiteSpace(s["ClientSecret"]) ? null : s["ClientSecret"]);
    }

    private void Apply(IReadOnlyList<SignInMethod> next)
    {
        var before = _now;
        // The list first: the options are made from it when a scheme is asked for.
        _now = next;
        foreach (var old in before.Where(m => m.Kind is OpenIdKind))
        {
            if (next.FirstOrDefault(m => m.Scheme == old.Scheme) is { } same && same.SameAs(old)) continue;
            if (next.All(m => m.Scheme != old.Scheme)) schemes.RemoveScheme(old.Scheme);
            options.TryRemove(old.Scheme);
        }
        foreach (var m in next.Where(m => m.Kind is OpenIdKind))
            schemes.TryAddScheme(new AuthenticationScheme(m.Scheme, m.Name, typeof(OpenIdConnectHandler)));
    }

    /// <summary>Once each, not every five seconds.</summary>
    private void Tell(string about, string what)
    {
        lock (_told) if (!_told.Add(about + what)) return;
        log.LogError("{Problem}", what);
    }

    // ---------- "Test" in the console ----------

    private async Task TestAsync(CancellationToken ct)
    {
        var asked = new List<Row>();
        await using (var cmd = data.CreateCommand("""
            select id, kind, name, position, enabled, settings::text, secret_sealed from app.sign_in_methods
            where test_requested_at is not null and (tested_at is null or tested_at < test_requested_at) order by test_requested_at limit 3
            """))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) asked.Add(new Row(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetBoolean(4), r.GetString(5), r.IsDBNull(6) ? null : r.GetFieldValue<byte[]>(6)));
        foreach (var row in asked)
        {
            var results = await TestAsync(row, ct);
            await using var save = data.CreateCommand("update app.sign_in_methods set tested_at = now(), test_result = @r where id = @id");
            save.Parameters.Add(new NpgsqlParameter("r", NpgsqlDbType.Jsonb) { Value = JsonSerializer.Serialize(results.Select(x => new { ok = x.Ok, text = x.Text })) });
            save.Parameters.AddWithValue("id", row.Id);
            await save.ExecuteNonQueryAsync(ct);
        }
    }

    /// <summary>What can be found out without a person. Ok null: couldn't be checked.</summary>
    private async Task<List<(bool? Ok, string Text)>> TestAsync(Row row, CancellationToken ct)
    {
        if (Ready(row) is not { } method) return [(false, "The settings are incomplete, or the secret belongs to different settings. Enter the secret again.")];
        if (method.Kind is not OpenIdKind kind) return OtherPasswordKey ? [(false, "Existing passwords were stored with a different key than the current one (CTRACK_PASSWORD_KEY in .env). Restore the previous key.")] : [(true, "The server's keys for passwords are available. Sign-in itself can be tested only by a user.")];
        var results = new List<(bool?, string)>();
        var http = client.For(kind) ?? ProviderClient.Limit(new HttpClientHandler { AllowAutoRedirect = false });
        try
        {
            OpenIdConnectConfiguration found;
            using (var answer = await http.GetAsync(OpenIdSignIn.Discovery(kind.Authority(method.Settings)), ct))
            {
                if (!answer.IsSuccessStatusCode)
                {
                    results.Add((false, $"The provider responds, but does not return its configuration (status {(int)answer.StatusCode}). Check the issuer."));
                    return results;
                }
                found = OpenIdConnectConfiguration.Create(await answer.Content.ReadAsStringAsync(ct));
            }
            results.Add((true, "The provider responds."));
            var issuer = found.Issuer ?? "";
            var right = kind.TypedAddress ? issuer == kind.Authority(method.Settings) : issuer.StartsWith(new Uri(kind.Authority(method.Settings)).GetLeftPart(UriPartial.Authority), StringComparison.Ordinal);
            results.Add(right ? (true, "The issuer is correct.") : (false, $"The provider identifies itself as {(issuer.Length > 200 ? issuer[..200] : issuer)}. The issuer entered here must be identical."));
            if (right) results.Add(await SecretAsync(http, found.TokenEndpoint, method, ct));
        }
        catch (Exception e) when (e is AddressRefusedException || e.InnerException is AddressRefusedException)
        {
            results.Add((false, "This address is in the server's own network or does not use https. The provider must be allowed in the server's .env (CTRACK_SIGNIN_PRIVATE_HOSTS)."));
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            results.Add((false, "The provider is not reachable, or its response is not valid."));
        }
        results.Add((null, "Sign-in and the registered callback address can be verified only by an actual sign-in."));
        return results;
    }

    /// <summary>
    /// Asks for a token with a code that can't be right. A provider that knows the client says that the code is wrong; one that doesn't, that the client is.
    /// </summary>
    private static async Task<(bool?, string)> SecretAsync(HttpClient http, string? endpoint, SignInMethod method, CancellationToken ct)
    {
        const string unknown = "The client ID and the secret cannot be verified with this provider.";
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var address) || address.Scheme != "https") return (null, unknown);
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["code"] = "ctrack-test", ["redirect_uri"] = "https://localhost/",
            ["client_id"] = method.Settings["clientId"], ["client_secret"] = method.Secret ?? "", ["code_verifier"] = new string('a', 43),
        });
        using var answer = await http.PostAsync(address, form, ct);
        if (answer.StatusCode is not (HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)) return (null, unknown);
        string? error = null;
        try
        {
            using var json = JsonDocument.Parse(await answer.Content.ReadAsStringAsync(ct));
            if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String) error = e.GetString();
        }
        catch (JsonException) { }
        return error switch
        {
            "invalid_client" or "unauthorized_client" => (false, "The provider does not accept the client ID or the secret."),
            "invalid_grant" or "redirect_uri_mismatch" => (true, "The provider accepts the client ID and the secret."),
            _ => (null, unknown),
        };
    }
}
