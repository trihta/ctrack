using System.Security.Claims;

namespace Ctrack.Api;

/// <summary>What the rest of the API needs to know about signing in. How it works: docs/auth.md.</summary>
public static class SignIn
{
    public const string UserIdClaim = "ctrack_uid";

    public static Guid UserId(this ClaimsPrincipal user) =>
        Guid.Parse(user.FindFirst(UserIdClaim)?.Value ?? throw new InvalidOperationException("Not signed in"));

    /// <summary>
    /// Where to go after signing in: only a path on this site, otherwise the start page. Browsers read a backslash as a slash and leave
    /// out tabs and line breaks, so an address with any of them is refused as a whole.
    /// </summary>
    public static string LocalAddress(string? address) =>
        address is ['/', ..] && address is not ['/', '/', ..] && address.Length <= 2000 && !address.Any(ch => ch == '\\' || char.IsControl(ch)) ? address : "/";

    internal static List<string> Split(string? value) =>
        (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
}
