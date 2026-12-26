using Microsoft.AspNetCore.DataProtection;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Ctrack.Api;
using Ctrack.Core;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.HttpOverrides;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = BodyLimit.Default); // uploads say how much they take

// Resolved lazily so configuration added by hosts and tests is honoured.
builder.Services.AddSingleton(sp => NpgsqlDataSource.Create(
    sp.GetRequiredService<IConfiguration>().GetConnectionString("App")
    ?? throw new InvalidOperationException("ConnectionStrings:App is not set")));
builder.Services.AddSingleton<Db>();
builder.Services.AddSingleton(Ctrack.Versions.Compatibility.Current);
builder.Services.AddSingleton(sp =>
{
    var files = sp.GetRequiredService<IConfiguration>().GetSection("Files");
    return new FileVault(new DiskFileStore(files["Path"] ?? "/data/files", files.GetValue("KeepFreeMegabytes", 1024L) << 20), files["Key"]);
});
builder.Services.AddSingleton(sp => new PluginClient(PluginClient.Way(), sp.GetRequiredService<IConfiguration>()["Plugins:Address"], new PluginRelay(sp.GetRequiredService<Db>()), sp.GetRequiredService<ILogger<PluginClient>>()));
builder.Services.AddSingleton<FileTidying>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<FileTidying>());

builder.Services
    .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o =>
    {
        o.Cookie.Name = "ctrack";
        o.Cookie.HttpOnly = true;
        o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        o.Cookie.SameSite = SameSiteMode.Lax;
        o.ExpireTimeSpan = TimeSpan.FromHours(8);
        o.SlidingExpiration = true;
        // The session behind the cookie is asked for too (docs/auth.md): it can be ended on the server.
        o.Events.OnValidatePrincipal = ctx => ctx.HttpContext.RequestServices.GetRequiredService<Sessions>().ValidateAsync(ctx);
        // An API answers 401/403 instead of redirecting.
        o.Events.OnRedirectToLogin = ctx => { ctx.Response.StatusCode = StatusCodes.Status401Unauthorized; return Task.CompletedTask; };
        o.Events.OnRedirectToAccessDenied = ctx => { ctx.Response.StatusCode = StatusCodes.Status403Forbidden; return Task.CompletedTask; };
    });
OpenIdSignIn.Add(builder.Services);
builder.Services.AddHostedService<DemoClearing>();
builder.Services.AddSingleton<Sessions>();
builder.Services.AddSingleton<Passwords>();
builder.Services.AddSingleton<SignInTries>();
builder.Services.AddSingleton<SignInEndpoints.LocalSignIn>();
builder.Services.AddAuthorization();

builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    var requestsPerMinute = builder.Configuration.GetValue("RateLimit:RequestsPerMinute", 300);
    o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
        RateLimitPartition.GetFixedWindowLimiter(
            ctx.User.FindFirstValue(SignIn.UserIdClaim) ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = requestsPerMinute, Window = TimeSpan.FromMinutes(1) }));
    // Receipt uploads are large; a stricter limit per user on top of the global one.
    var uploadsPerHour = builder.Configuration.GetValue("Receipts:UploadsPerHour", 100);
    o.AddPolicy(ReceiptScanEndpoints.UploadPolicy, ctx =>
        RateLimitPartition.GetFixedWindowLimiter(
            ctx.User.FindFirstValue(SignIn.UserIdClaim) ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = uploadsPerHour, Window = TimeSpan.FromHours(1) }));
    var documentsPerHour = builder.Configuration.GetValue("Files:UploadsPerHour", 300);
    o.AddPolicy(DocumentEndpoints.UploadPolicy, ctx =>
        RateLimitPartition.GetFixedWindowLimiter(
            ctx.User.FindFirstValue(SignIn.UserIdClaim) ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = documentsPerHour, Window = TimeSpan.FromHours(1) }));
    o.AddPolicy(DocumentEndpoints.SearchPolicy, ctx =>
        RateLimitPartition.GetFixedWindowLimiter(
            ctx.User.FindFirstValue(SignIn.UserIdClaim) ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 60, Window = TimeSpan.FromMinutes(1) }));
    o.AddPolicy(ImportExportEndpoints.RatePolicy, ctx =>
        RateLimitPartition.GetFixedWindowLimiter(
            ctx.User.FindFirstValue(SignIn.UserIdClaim) ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 120, Window = TimeSpan.FromMinutes(5) }));
    o.AddPolicy(DemoEndpoints.StartPolicy, ctx =>
        RateLimitPartition.GetFixedWindowLimiter(
            ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromHours(1) }));
    // An export reads everything a user has, photos included.
    // A backup program is known by its token: several computers behind one router must not share the ten.
    o.AddPolicy(ExportEndpoints.RatePolicy, ctx =>
        RateLimitPartition.GetFixedWindowLimiter(
            ctx.User.FindFirstValue(SignIn.UserIdClaim)
                ?? (ctx.Request.Headers.Authorization.ToString() is { Length: > 0 and < 200 } token ? Convert.ToHexString(AgentEndpoints.Hash(token)) : null) ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromHours(1) }));
});

builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    // Caddy is the only thing that can reach the API (internal Docker network).
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.KnownIPNetworks.Clear();
    o.KnownProxies.Clear();
});

// Receipt photos are uploaded as multipart forms (max 10 MB, checked in the endpoint).
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(o => o.MultipartBodyLengthLimit = 11 * 1024 * 1024);

builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase);

// Keys that protect sign-in cookies. Persisted (Docker volume) so a redeploy does not sign everyone out.
var keysPath = builder.Configuration["DataProtection:KeysPath"];
var dataProtection = builder.Services.AddDataProtection().SetApplicationName("ctrack-api");
if (!string.IsNullOrWhiteSpace(keysPath)) dataProtection.PersistKeysToFileSystem(new DirectoryInfo(keysPath));

builder.Services.AddMemoryCache();

var app = builder.Build();

app.UseForwardedHeaders();
app.UseAuthentication();
app.UseMiddleware<ActiveUserMiddleware>();
app.UseRateLimiter();
app.UseAuthorization();
app.UseMiddleware<CsrfHeaderMiddleware>();
app.UseMiddleware<DemoMiddleware>();
app.UseMiddleware<BodyLimitMiddleware>();
app.UseMiddleware<TimeZoneMiddleware>();

app.MapCtrackEndpoints();

app.Run();

public partial class Program;
