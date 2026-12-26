using System.Security.Claims;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Ctrack.Admin;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;

// The admin console is a separate app on a separate port, reachable only over the VPN.
// Local accounts only (password + authenticator); no Google/Entra, no link to the user app's cookies.
var isCli = args.Length > 0 && args[0] == "create-admin";
var builder = WebApplication.CreateBuilder(isCli ? Array.Empty<string>() : args);

builder.Services.AddDbContext<AdminIdentityDb>((sp, o) =>
    o.UseNpgsql(sp.GetRequiredService<IConfiguration>().GetConnectionString("AdminIdentity")
                ?? throw new InvalidOperationException("ConnectionStrings:AdminIdentity is not set")));

builder.Services.AddIdentity<IdentityUser, IdentityRole>(o =>
    {
        o.Password.RequiredLength = 14;
        o.Password.RequireNonAlphanumeric = false;
        o.Password.RequireUppercase = false;
        o.Lockout.MaxFailedAccessAttempts = 5;
        o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
        o.Lockout.AllowedForNewUsers = true;
        o.SignIn.RequireConfirmedAccount = false;
    })
    .AddEntityFrameworkStores<AdminIdentityDb>()
    .AddDefaultTokenProviders();

// A changed password or a removed admin ends the sessions there are within a minute, not after half an hour.
builder.Services.Configure<SecurityStampValidatorOptions>(o =>
{
    o.ValidationInterval = TimeSpan.FromMinutes(1);
    // The check makes the session anew from the account, which doesn't know that the authenticator's code was given. Without this,
    // everyone would be signed out after that minute.
    o.OnRefreshingPrincipal = c =>
    {
        if (c.NewPrincipal?.Identity is ClaimsIdentity renewed && c.CurrentPrincipal is { } before) renewed.AddClaims(before.FindAll("amr").Select(x => new Claim(x.Type, x.Value)));
        return Task.CompletedTask;
    };
});

builder.Services.ConfigureApplicationCookie(o =>
{
    o.Cookie.Name = "ctrack_admin";
    o.Cookie.HttpOnly = true;
    o.Cookie.SameSite = SameSiteMode.Strict;
    // Over a VPN it may be plain HTTP inside the tunnel; through Caddy (IP allowlist) it is HTTPS and the cookie is Secure.
    o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
    o.LoginPath = "/Login";
    o.AccessDeniedPath = "/Login";
    o.ExpireTimeSpan = TimeSpan.FromMinutes(30);
    o.SlidingExpiration = true;
});

// Signing in with a password alone is never enough: pages require the "mfa" claim
// that ASP.NET Core Identity adds after the authenticator code.
builder.Services.AddAuthorizationBuilder()
    .AddPolicy("Mfa", p => p.RequireAuthenticatedUser().RequireClaim("amr", "mfa"));

builder.Services.AddRazorPages(o =>
{
    o.Conventions.AuthorizeFolder("/", "Mfa");
    o.Conventions.AllowAnonymousToPage("/Login");
    o.Conventions.AllowAnonymousToPage("/LoginWith2fa");
});

builder.Services.AddSingleton(sp => new AdminData(NpgsqlDataSource.Create(
    sp.GetRequiredService<IConfiguration>().GetConnectionString("AppDirectory")
    ?? throw new InvalidOperationException("ConnectionStrings:AppDirectory is not set"))));

// The way to Docker: a service of its own that offers three things (docs/security-privacy.md). A restart may take a while.
builder.Services.AddHttpClient(DockerClient.ClientName, c => c.Timeout = TimeSpan.FromSeconds(65)).RemoveAllLoggers(); // the page of logs would fill the log
builder.Services.AddSingleton<DockerClient>();

// Keys that protect sign-in cookies. Persisted (Docker volume) so a redeploy does not sign everyone out.
var keysPath = builder.Configuration["DataProtection:KeysPath"];
var dataProtection = builder.Services.AddDataProtection().SetApplicationName("ctrack-admin");
if (!string.IsNullOrWhiteSpace(keysPath)) dataProtection.PersistKeysToFileSystem(new DirectoryInfo(keysPath));

// Behind Caddy (admin by IP allowlist, docs/server-hardening.md): trust its X-Forwarded-* headers so the
// app sees HTTPS and the client's address. Only Caddy can reach the container then (no published port).
var behindProxy = bool.TryParse(builder.Configuration["Admin:TrustProxyHeaders"], out var trust) && trust; // empty = false
if (behindProxy)
{
    builder.Services.Configure<ForwardedHeadersOptions>(o =>
    {
        o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        o.KnownIPNetworks.Clear();
        o.KnownProxies.Clear();
    });
}

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    // Admin identity tables live in their own database; create them on first start.
    await scope.ServiceProvider.GetRequiredService<AdminIdentityDb>().Database.EnsureCreatedAsync();
}

if (isCli)
{
    if (args.Length < 2) { Console.Error.WriteLine("Usage: create-admin <name>"); return 2; }
    return await AdminCli.CreateAdminAsync(app.Services, args[1]);
}

if (behindProxy) app.UseForwardedHeaders();
app.UseStaticFiles();
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
app.MapRazorPages();
app.MapGet("/health", () => Results.Ok(new { status = "ok" })).AllowAnonymous();

await app.RunAsync();
return 0;
