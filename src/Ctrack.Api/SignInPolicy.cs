namespace Ctrack.Api;

/// <summary>
/// Who may create a ctrack account, and when an identity provider's email address is trusted.
/// What makes an address trusted stands in .env only: whoever could change it in the console could let a directory of their own claim
/// anybody's address, and with it take an invitation to a household.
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

    /// <summary>Why a person who has never signed in may not create an account, as one word for the sign-in page; null when they may.</summary>
    public static string? RegistrationRefusal(string scheme, bool emailVerified, string email, Registration registration)
    {
        if (registration.Open) return null;
        if (!emailVerified) return scheme == "google" ? "unconfirmed" : "untrusted";
        return registration.Addresses.Contains(email, StringComparer.OrdinalIgnoreCase) ? null : "closed";
    }

    public const string WrongDirectory = "Directory not allowed";

    /// <summary>
    /// One word that the sign-in page has a text for (web/src/signIn.ts). It stands in the address, so it is never a text of its own:
    /// otherwise a link could put any message on the sign-in page.
    /// </summary>
    public static string FailureReason(Exception? failure)
    {
        for (var e = failure; e is not null; e = e.InnerException)
        {
            if (e.Message.Contains(WrongDirectory, StringComparison.Ordinal)) return "directory";
            if (e.Message.Contains("Correlation failed", StringComparison.OrdinalIgnoreCase)) return "late";
            if (e.Message.Contains("access_denied", StringComparison.Ordinal)) return "cancelled";
        }
        return "failed";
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
