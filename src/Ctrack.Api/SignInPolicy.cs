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

    /// <summary>A short reason for the sign-in page. Our own refusals are passed on as they are; anything
    /// else becomes a generic message (library errors can be long and aren't meant for users).</summary>
    public static string FailureReason(Exception? failure)
    {
        var message = failure?.Message ?? "";
        if (message.StartsWith("Registration is closed", StringComparison.Ordinal) || message == "Account disabled")
            return message;
        if (message.Contains("Correlation failed", StringComparison.OrdinalIgnoreCase))
            return "The sign-in took too long or was opened in another tab. Please try again.";
        return "Sign-in failed. Please try again; if it keeps failing, ask the server's admin to check the API log.";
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
