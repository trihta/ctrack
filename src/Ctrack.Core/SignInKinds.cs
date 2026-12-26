using System.Text.Json;
using System.Text.RegularExpressions;

namespace Ctrack.Core;

/// <summary>One setting of a sign-in method. The console makes its form from these.</summary>
/// <param name="Secret">Written once, sealed, and never shown again.</param>
/// <param name="Options">What can be chosen: the value and what it says.</param>
/// <param name="Fixed">Can't be changed later, because it says who vouches for people: another one is another method.</param>
/// <param name="Check">What is wrong with a value that isn't empty, or null.</param>
public sealed record MethodField(string Id, string Label, string Help, bool Required = false, bool Secret = false,
    IReadOnlyList<(string Value, string Text)>? Options = null, string Default = "", bool Fixed = false, Func<string, string?>? Check = null);

/// <summary>
/// A way to sign in. The console's page, the checks and the sign-in page are made from <see cref="All"/>: a new kind is one more
/// class here (and, when it isn't OpenID Connect, its own way to sign in in the API). Passkeys would be one.
/// </summary>
public abstract class SignInKind
{
    public abstract string Id { get; }
    /// <summary>What the button and the card are called until somebody chooses another name.</summary>
    public abstract string Name { get; }
    public abstract string What { get; }
    /// <summary>How to set it up, in steps. {callback} becomes the address to register at the provider.</summary>
    public abstract IReadOnlyList<string> Guide { get; }
    public abstract IReadOnlyList<MethodField> Fields { get; }
    /// <summary>More than one may be set up, with different settings.</summary>
    public virtual bool Several => false;
    /// <summary>Where it stands on the sign-in page until somebody moves it.</summary>
    public abstract int Position { get; }

    /// <summary>
    /// Who vouches for the people who come this way, as it is stored with them (app.user_identities.provider). It never depends on
    /// what the console calls the method. Null: can't be said without its settings.
    /// </summary>
    public abstract string? Provider(IReadOnlyDictionary<string, string> settings);

    /// <summary>What is wrong with these settings, or null. Whether a secret is there is for the caller to know.</summary>
    public string? Problem(IReadOnlyDictionary<string, string> settings, bool hasSecret)
    {
        foreach (var f in Fields)
        {
            if (f.Secret)
            {
                if (f.Required && !hasSecret) return $"{f.Label} is missing.";
                continue;
            }
            var value = settings.GetValueOrDefault(f.Id, "");
            if (value.Length == 0) { if (f.Required) return $"{f.Label} is missing."; continue; }
            if (value.Length > 1000 || value.Any(char.IsControl)) return $"{f.Label}: the value is not valid.";
            if (f.Options is not null && f.Options.All(o => o.Value != value)) return $"{f.Label}: select a value from the list.";
            if (f.Check?.Invoke(value) is { } wrong) return wrong;
        }
        return null;
    }

    public static readonly IReadOnlyList<SignInKind> All = [new GoogleKind(), new EntraKind(), new OidcKind(), new LocalKind()];
    public static SignInKind? Find(string? id) => All.FirstOrDefault(k => k.Id == id);

    public static Dictionary<string, string> Read(string json) => JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? [];
}

/// <summary>Everything that speaks OpenID Connect. The API signs all of them in with the same handler of ASP.NET.</summary>
public abstract partial class OpenIdKind : SignInKind
{
    /// <summary>The address whose /.well-known/openid-configuration is read.</summary>
    public abstract string Authority(IReadOnlyDictionary<string, string> settings);
    /// <summary>
    /// Where the secret may be sent, as part of what it is sealed for. A sealed secret stops working when this or the client id changes,
    /// so nobody can have it sent to a server of their own.
    /// </summary>
    protected abstract string SecretGoesTo(IReadOnlyDictionary<string, string> settings);
    public string SecretPurpose(IReadOnlyDictionary<string, string> settings) => $"{Id}\n{SecretGoesTo(settings)}\n{settings.GetValueOrDefault("clientId", "")}";

    /// <summary>
    /// Whom a token is about. The issuer is the one the API has checked in the token itself. Null: this method doesn't take such a
    /// token. Two people are the same only when provider and subject are.
    /// </summary>
    public abstract (string Provider, string Subject)? Person(IReadOnlyDictionary<string, string> settings, string issuer, Func<string, string?> claim);

    /// <summary>The provider's address was typed in the console, so requests to it are kept out of the server's own network.</summary>
    public virtual bool TypedAddress => false;
    /// <summary>Asks people who they are again, as far as this provider can.</summary>
    public virtual string AskAgain => "login";

    protected static readonly MethodField ClientId = new("clientId", "Client ID", "From the provider's page for this application. If it is changed later, existing users can sign in only after the server command approve-client has been run (docs/operations.md).", Required: true,
        Check: v => v.Length > 300 || v.Any(char.IsWhiteSpace) ? "The client ID must not contain spaces." : null);
    protected static readonly MethodField ClientSecret = new("clientSecret", "Client secret", "Stored encrypted. It can be replaced but not displayed.", Required: true, Secret: true);

    [GeneratedRegex("^https://login\\.microsoftonline\\.com/([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})/v2\\.0$")]
    protected static partial Regex EntraIssuer();
}

public sealed class GoogleKind : OpenIdKind
{
    private const string Issuer = "https://accounts.google.com";
    public override string Id => "google";
    public override string Name => "Google";
    public override string What => "Users sign in with their Google account.";
    public override int Position => 10;
    public override IReadOnlyList<string> Guide =>
    [
        "Open console.cloud.google.com, create a project, and set up Google Auth Platform (the consent screen) with the user type External.",
        "Under Clients, create one of the type Web application. Enter {callback} as the authorised redirect URI",
        "Copy the client ID and the client secret into the fields here.",
        "While the app is in testing at Google, add all users as test users, or publish the app.",
    ];
    public override IReadOnlyList<MethodField> Fields { get; } = [ClientId, ClientSecret];
    public override string AskAgain => "select_account"; // Google doesn't know "login"
    public override string Provider(IReadOnlyDictionary<string, string> settings) => "google";
    public override string Authority(IReadOnlyDictionary<string, string> settings) => Issuer;
    protected override string SecretGoesTo(IReadOnlyDictionary<string, string> settings) => Issuer;
    // Google gives a person the same subject for every client. So who somebody is stays when the client changes, and that is also why a
    // changed client has to be approved before known people get in with it (app.sign_in_clients, docs/auth.md).
    public override (string, string)? Person(IReadOnlyDictionary<string, string> settings, string issuer, Func<string, string?> claim) =>
        issuer is Issuer or "accounts.google.com" && claim("sub") is { Length: > 0 } sub ? ("google", sub) : null;
}

public sealed partial class EntraKind : OpenIdKind
{
    private const string Host = "https://login.microsoftonline.com";
    public static readonly IReadOnlyList<string> Many = ["common", "organizations"];

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9.-]{1,200}$")]
    private static partial Regex TenantName();

    public override string Id => "entra";
    public override string Name => "Microsoft";
    public override string What => "Users sign in with a Microsoft account of an organisation (Entra) or a personal account.";
    public override int Position => 20;
    public override IReadOnlyList<string> Guide =>
    [
        "Open portal.azure.com, Microsoft Entra ID, App registrations, New registration.",
        "For the redirect URI, select the platform Web and enter {callback}",
        "Under Certificates & secrets, create a client secret and copy its value, not its ID. Note its expiry date.",
        "Copy the application (client) ID and the directory (tenant) ID from the overview into the fields here.",
        "Microsoft addresses are accepted as verified only for the directories listed in the server settings (docs/auth.md). Users from other directories can sign in, but cannot register through the address list.",
    ];
    public override IReadOnlyList<MethodField> Fields { get; } =
    [
        ClientId, ClientSecret,
        new("tenant", "Directory (tenant) ID", "The ID of your organisation, or: common for all Microsoft accounts, organizations for all organisations, consumers for personal accounts.",
            Required: true, Check: v => TenantName().IsMatch(v) ? null : "Enter a directory ID, a name such as example.com, or one of the three keywords."),
        new("tenants", "Only these directories", "For common or organizations: the IDs of the permitted directories, separated by commas. Leave empty to allow all.",
            Check: v => v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).All(t => Guid.TryParse(t, out _)) ? null : "Enter directory IDs such as 9188040d-6c67-4c5b-b112-36a304b66dad, separated by commas."),
    ];
    public override string Provider(IReadOnlyDictionary<string, string> settings) => "entra";
    public override string Authority(IReadOnlyDictionary<string, string> settings) => $"{Host}/{Tenant(settings)}/v2.0";
    protected override string SecretGoesTo(IReadOnlyDictionary<string, string> settings) => Host;

    public static string Tenant(IReadOnlyDictionary<string, string> settings) =>
        settings.GetValueOrDefault("tenant") is { Length: > 0 } t && TenantName().IsMatch(t) ? t : "common";

    /// <summary>Microsoft signs for the directory in the issuer. Changing the settings can let in people of other directories, never as somebody known.</summary>
    public override (string, string)? Person(IReadOnlyDictionary<string, string> settings, string issuer, Func<string, string?> claim)
    {
        if (EntraIssuer().Match(issuer) is not { Success: true } m || !string.Equals(m.Groups[1].Value, claim("tid"), StringComparison.OrdinalIgnoreCase)) return null;
        var only = (settings.GetValueOrDefault("tenants") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (Many.Contains(Tenant(settings)) && only.Length > 0 && !only.Contains(claim("tid"), StringComparer.OrdinalIgnoreCase)) return null;
        // Object and tenant id: the same for a person in every application of Microsoft's.
        return (claim("oid") ?? claim("sub")) is { Length: > 0 } id ? ("entra", $"{claim("tid")}:{id}") : null;
    }
}

public sealed class OidcKind : OpenIdKind
{
    public override string Id => "oidc";
    public override string Name => "OpenID Connect";
    public override string What => "Any other provider that supports OpenID Connect: Keycloak, Authentik, Authelia, Zitadel, Auth0 and others.";
    public override bool Several => true;
    public override bool TypedAddress => true;
    public override int Position => 50;
    public override IReadOnlyList<string> Guide =>
    [
        "At the provider, create a confidential client (web application) for the authorization code flow.",
        "Enter {callback} as the redirect URI (available after the method has been saved)",
        "Copy the issuer exactly as the provider writes it, with or without a slash at the end, then the client ID and the secret.",
        "The issuer cannot be changed later because it identifies the provider. A different issuer is a separate method, and users must connect their accounts again.",
        "A provider in your own network is refused unless its name is in CTRACK_SIGNIN_PRIVATE_HOSTS in the server's .env (docs/auth.md).",
    ];
    public override IReadOnlyList<MethodField> Fields { get; } =
    [
        new("issuer", "Issuer", "Like https://login.example.com/realms/home", Required: true, Fixed: true, Check: WrongIssuer),
        ClientId, ClientSecret,
    ];

    public static string? WrongIssuer(string v)
    {
        if (v.Length > 250 || !Uri.TryCreate(v, UriKind.Absolute, out var u) || u.Scheme != "https" || !v.StartsWith("https://", StringComparison.Ordinal) || u.UserInfo.Length > 0
            || u.Query.Length > 0 || u.Fragment.Length > 0 || v.Any(ch => ch is <= ' ' or > '~' or '?' or '#' or '\\')) return "The issuer must be an address that begins with https:// and does not contain ? or #.";
        return u.Host is "accounts.google.com" or "login.microsoftonline.com" ? "For Google and Microsoft, use the dedicated methods." : null;
    }

    public override string? Provider(IReadOnlyDictionary<string, string> settings) => settings.GetValueOrDefault("issuer") is { Length: > 0 } issuer ? "oidc:" + issuer : null;
    public override string Authority(IReadOnlyDictionary<string, string> settings) => settings.GetValueOrDefault("issuer", "");
    protected override string SecretGoesTo(IReadOnlyDictionary<string, string> settings) => Authority(settings);
    public override (string, string)? Person(IReadOnlyDictionary<string, string> settings, string issuer, Func<string, string?> claim) =>
        issuer.Length > 0 && issuer == Authority(settings) && claim("sub") is { Length: > 0 and <= 500 } sub ? ("oidc:" + issuer, sub) : null;
}

/// <summary>An address and a password, kept by Talerino itself.</summary>
public sealed class LocalKind : SignInKind
{
    public override string Id => "local";
    public override string Name => "Password";
    public override string What => "Users sign in with an email address and a password. Registration requires an invitation, created below.";
    public override int Position => 100;
    public override IReadOnlyList<string> Guide =>
    [
        "Turn on the method, create an invitation below and send the link to the user. The user sets the password.",
        "Passwords and second factors cannot be displayed, set or reset here. For users who have lost all their methods, create a link with the server command (docs/operations.md).",
    ];
    public override IReadOnlyList<MethodField> Fields { get; } =
    [
        new("secondFactor", "Second factor (codes from an app)", "Users who have set one up always need it, regardless of this setting.", Default: "optional", Options:
        [
            ("off", "Not offered"), ("optional", "Optional for each user"), ("required", "Required: set up at the next sign-in"),
        ]),
    ];
    public override string Provider(IReadOnlyDictionary<string, string> settings) => "local";
}
