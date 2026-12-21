using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Caching.Memory;
using Npgsql;

namespace Ctrack.Api;

/// <summary>
/// Refuses signed-in requests from users who have been disabled since they signed in, and ends their
/// session. The answer is cached per user for <see cref="CacheFor"/>, so disabling takes effect within
/// that time without a database query on every request.
/// </summary>
public sealed class ActiveUserMiddleware(RequestDelegate next, NpgsqlDataSource data, IMemoryCache cache)
{
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(30);

    public async Task InvokeAsync(HttpContext ctx)
    {
        if (ctx.User.FindFirst(SignIn.UserIdClaim)?.Value is { } raw && Guid.TryParse(raw, out var userId))
        {
            var active = await cache.GetOrCreateAsync($"active:{userId}", async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = CacheFor;
                await using var cmd = data.CreateCommand("select app.session_user_active(@u)");
                cmd.Parameters.AddWithValue("u", userId);
                return (bool)(await cmd.ExecuteScalarAsync(ctx.RequestAborted))!;
            });
            if (!active)
            {
                if (ctx.User.Identity?.AuthenticationType == CookieAuthenticationDefaults.AuthenticationScheme)
                    await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await ctx.Response.WriteAsync("This account is disabled");
                return;
            }
        }
        await next(ctx);
    }

    /// <summary>Forget a cached answer (used when an admin action is known to this process, and by tests).</summary>
    public static void Forget(IMemoryCache cache, Guid userId) => cache.Remove($"active:{userId}");
}
