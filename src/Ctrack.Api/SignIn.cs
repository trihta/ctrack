using System.Security.Claims;
using Ctrack.Core;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Npgsql;

namespace Ctrack.Api;

/// <summary>Google and Microsoft Entra sign-in. Tokens never reach the browser: after the
/// OpenID Connect code flow the user gets one HttpOnly cookie holding only the ctrack user id.</summary>
public static class SignIn
{
    public const string UserIdClaim = "ctrack_uid";

    public static Guid UserId(this ClaimsPrincipal user) =>
        Guid.Parse(user.FindFirst(UserIdClaim)?.Value ?? throw new InvalidOperationException("Not signed in"));

    public static void AddProviders(AuthenticationBuilder auth, IConfiguration config)
    {
        AddProvider(auth, config, "google", config.GetSection("Auth:Google"), "https://accounts.google.com");
        var entra = config.GetSection("Auth:Entra");
        var tenant = string.IsNullOrWhiteSpace(entra["TenantId"]) ? "common" : entra["TenantId"]!;
        AddProvider(auth, config, "entra", entra, $"https://login.microsoftonline.com/{tenant}/v2.0");
    }

    private static void AddProvider(AuthenticationBuilder auth, IConfiguration config, string scheme, IConfigurationSection section, string authority)
    {
        if (string.IsNullOrWhiteSpace(section["ClientId"])) return;

        auth.AddOpenIdConnect(scheme, o =>
        {
            o.Authority = authority;
            o.ClientId = section["ClientId"];
            o.ClientSecret = section["ClientSecret"];
            o.ResponseType = "code";
            o.UsePkce = true;
            o.CallbackPath = $"/auth/callback/{scheme}";
            o.SignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            o.SaveTokens = false;
            o.MapInboundClaims = false;
            o.Scope.Clear();
            o.Scope.Add("openid");
            o.Scope.Add("profile");
            o.Scope.Add("email");

            var allowedTenants = Split(section["AllowedTenantIds"]);
            if (scheme == "entra" && (authority.Contains("/common/", StringComparison.Ordinal) || authority.Contains("/organizations/", StringComparison.Ordinal)))
            {
                // Multi-tenant (common/organizations): each tenant has its own issuer. Accept only listed tenants
                // (or any, if none listed: then only already-known people and open registration get in, see SignInPolicy).
                o.TokenValidationParameters.IssuerValidator = (issuer, _, _) =>
                    SignInPolicy.EntraIssuerAllowed(issuer, allowedTenants)
                        ? issuer
                        : throw new Microsoft.IdentityModel.Tokens.SecurityTokenInvalidIssuerException("Tenant not allowed");
            }

            o.Events.OnTokenValidated = ctx => OnTokenValidated(ctx, scheme, config);
            // A refused or broken sign-in (registration closed, disabled account, expired sign-in cookie,
            // provider error) goes back to the sign-in page with a reason instead of an HTTP 500.
            o.Events.OnRemoteFailure = ctx =>
            {
                var reason = SignInPolicy.FailureReason(ctx.Failure);
                ctx.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("SignIn")
                    .LogWarning("Sign-in with {Provider} refused: {Reason}", scheme, reason);
                ctx.Response.Redirect("/?signin_error=" + Uri.EscapeDataString(reason));
                ctx.HandleResponse();
                return Task.CompletedTask;
            };
        });
    }

    private static async Task OnTokenValidated(TokenValidatedContext ctx, string scheme, IConfiguration config)
    {
        var p = ctx.Principal!;
        // Entra: object id + tenant id is the stable person id. Google: sub.
        var subject = scheme == "entra"
            ? $"{p.FindFirst("tid")?.Value}:{p.FindFirst("oid")?.Value ?? p.FindFirst("sub")?.Value}"
            : p.FindFirst("sub")?.Value;
        if (string.IsNullOrEmpty(subject)) { ctx.Fail("No subject"); return; }

        var email = p.FindFirst("email")?.Value ?? p.FindFirst("preferred_username")?.Value ?? "";
        var name = p.FindFirst("name")?.Value ?? "";
        if (name.Length > 300) name = name[..300]; // as much as the database takes
        var emailVerified = SignInPolicy.EmailVerified(scheme, p.FindFirst("email_verified")?.Value, p.FindFirst("tid")?.Value, config);

        var data = ctx.HttpContext.RequestServices.GetRequiredService<NpgsqlDataSource>();

        await using (var check = data.CreateCommand("select app.identity_exists(@p, @s)"))
        {
            check.Parameters.AddWithValue("p", scheme);
            check.Parameters.AddWithValue("s", subject);
            var known = (bool)(await check.ExecuteScalarAsync())!;
            if (!known && SignInPolicy.RegistrationRefusal(scheme, emailVerified, email, config) is { } refusal)
            {
                ctx.Fail(refusal);
                return;
            }
        }

        try
        {
            await using var cmd = data.CreateCommand("select app.resolve_user(@p, @s, @e, @n, @v)");
            cmd.Parameters.AddWithValue("p", scheme);
            cmd.Parameters.AddWithValue("s", subject);
            cmd.Parameters.AddWithValue("e", email);
            cmd.Parameters.AddWithValue("n", name);
            cmd.Parameters.AddWithValue("v", emailVerified);
            var uid = (Guid)(await cmd.ExecuteScalarAsync())!;

            ctx.Principal = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(UserIdClaim, uid.ToString()), new Claim("name", name), new Claim("email", email)],
                CookieAuthenticationDefaults.AuthenticationScheme, "name", null));
        }
        catch (PostgresException e) when (e.SqlState == PgErrors.InvalidAuthorization)
        {
            ctx.Fail("Account disabled");
        }
    }

    /// <summary>
    /// Where to go after signing in: only a path on this site, otherwise the start page. Browsers read a backslash as a slash and leave
    /// out tabs and line breaks, so an address with any of them is refused as a whole.
    /// </summary>
    public static string LocalAddress(string? address) =>
        address is ['/', ..] && address is not ['/', '/', ..] && address.Length <= 2000 && !address.Any(ch => ch == '\\' || char.IsControl(ch)) ? address : "/";

    internal static List<string> Split(string? value) =>
        (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
}
