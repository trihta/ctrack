namespace Ctrack.Api;

/// <summary>
/// Who may create a ctrack account, and when an identity provider's email address is trusted.
/// An email is trusted only when the provider vouches for it: Google with <c>email_verified</c>, Microsoft
/// Entra only for tenants the operator trusts (the configured tenant, or <c>Auth:Entra:AllowedTenantIds</c>),
/// because any Entra tenant's admin can put any address in a user's email claim. Trusted emails are used
/// for the sign-up allowlist, email invitations and adding people to accounts; they never merge accounts.
/// </summary>
public static class SignInPolicy
{
    private const string EntraHost = "https://login.microsoftonline.com/";

    /// <summary>Tenants whose email claims are trusted: AllowedTenantIds plus TenantId when it names one tenant.</summary>
    public static IReadOnlySet<string> TrustedEntraTenants(IConfiguration config)
    {
        var set = new HashSet<string>(SignIn.Split(config["Auth:Entra:AllowedTenantIds"]), StringComparer.OrdinalIgnoreCase);
        if (Guid.TryParse(config["Auth:Entra:TenantId"], out var single)) set.Add(single.ToString());
        return set;
    }

    public static bool EmailVerified(string scheme, string? emailVerifiedClaim, string? tenantId, IConfiguration config) => scheme switch
    {
        "google" => string.Equals(emailVerifiedClaim, "true", StringComparison.OrdinalIgnoreCase),
        "entra" => tenantId is not null && TrustedEntraTenants(config).Contains(tenantId),
        _ => false,
    };

    /// <summary>Why a person who has never signed in may not create an account; null when they may.</summary>
    public static string? RegistrationRefusal(string scheme, bool emailVerified, string email, IConfiguration config)
    {
        if (config.GetValue<bool>("Auth:OpenRegistration")) return null;
        if (!emailVerified)
            return scheme == "entra"
                ? "Registration is closed: this Microsoft directory is not trusted by this server (Auth:Entra:AllowedTenantIds)"
                : "Registration is closed: the email address is not verified";
        var allowed = SignIn.Split(config["Auth:AllowedEmails"]);
        return allowed.Contains(email, StringComparer.OrdinalIgnoreCase) ? null : "Registration is closed";
    }

    /// <summary>Exact tenant match on a v2.0 issuer (https://login.microsoftonline.com/{tenant}/v2.0).</summary>
    public static bool EntraIssuerAllowed(string issuer, IReadOnlyCollection<string> allowedTenants)
    {
        if (!issuer.StartsWith(EntraHost, StringComparison.Ordinal) || !issuer.EndsWith("/v2.0", StringComparison.Ordinal)) return false;
        var tenant = issuer[EntraHost.Length..^"/v2.0".Length];
        if (!Guid.TryParse(tenant, out _)) return false;
        return allowedTenants.Count == 0 || allowedTenants.Contains(tenant, StringComparer.OrdinalIgnoreCase);
    }
}
