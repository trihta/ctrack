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
                // Multi-tenant (common/organizations): each tenant has its own issuer. Accept only listed tenants (or any, if none listed).
                o.TokenValidationParameters.IssuerValidator = (issuer, _, _) =>
                {
                    var ok = issuer.StartsWith("https://login.microsoftonline.com/", StringComparison.Ordinal)
                             && (allowedTenants.Count == 0 || allowedTenants.Any(t => issuer.Contains(t, StringComparison.OrdinalIgnoreCase)));
                    return ok ? issuer : throw new Microsoft.IdentityModel.Tokens.SecurityTokenInvalidIssuerException("Tenant not allowed");
                };
            }

            o.Events.OnTokenValidated = ctx => OnTokenValidated(ctx, scheme, config);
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
        // Only Google vouches for the email address; Entra's email claim is not verified.
        var emailVerified = scheme == "google" && p.FindFirst("email_verified")?.Value == "true";

        var data = ctx.HttpContext.RequestServices.GetRequiredService<NpgsqlDataSource>();

        if (!config.GetValue<bool>("Auth:OpenRegistration"))
        {
            var allowed = Split(config["Auth:AllowedEmails"]);
            await using var check = data.CreateCommand("select app.identity_exists(@p, @s)");
            check.Parameters.AddWithValue("p", scheme);
            check.Parameters.AddWithValue("s", subject);
            var known = (bool)(await check.ExecuteScalarAsync())!;
            if (!known && !allowed.Contains(email, StringComparer.OrdinalIgnoreCase))
            {
                ctx.Fail("Registration is closed");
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

    private static List<string> Split(string? value) =>
        (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
}
