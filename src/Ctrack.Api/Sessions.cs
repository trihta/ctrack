using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using Ctrack.Core;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;
using Npgsql;
using NpgsqlTypes;

namespace Ctrack.Api;

/// <summary>
/// Where people are signed in. The cookie holds a random id, the database its hash: ending a session there ends it for whoever has the
/// cookie. A good answer is kept for <see cref="CacheFor"/>, but what this server ends itself ends at once. Only one API runs
/// (docs/deployment.md), so nobody else keeps answers.
/// </summary>
public sealed class Sessions(NpgsqlDataSource data, IMemoryCache cache)
{
    public const string SessionClaim = "ctrack_sid";
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(30);
    /// <summary>How long after signing in, or confirming it, people may change how they sign in.</summary>
    public static readonly TimeSpan Fresh = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<Guid, int> _rounds = new();

    public static byte[]? HashOf(ClaimsPrincipal? user) => user?.FindFirst(SessionClaim)?.Value is { Length: > 0 } id ? PairingCode.Hash(id) : null;

    /// <summary>What is known about this person's sessions doesn't count any more: some of them have been ended.</summary>
    public void Forget(Guid user) => _rounds.AddOrUpdate(user, 1, (_, n) => n + 1);

    /// <summary>Signs a person in, always with a new id. A session this browser had before ends.</summary>
    public async Task StartAsync(HttpContext ctx, Guid user, string method, string? name = null)
    {
        var token = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        await using (var start = data.CreateCommand("select app.session_start(@u, @h, @m, @d)"))
        {
            start.P("u", user, NpgsqlDbType.Uuid).P("h", PairingCode.Hash(token), NpgsqlDbType.Bytea).P("m", method, NpgsqlDbType.Text).P("d", Device(ctx.Request.Headers.UserAgent), NpgsqlDbType.Text);
            await start.ExecuteNonQueryAsync();
        }
        var before = await ctx.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        if (HashOf(before.Principal) is { } old) await EndAsync(old, before.Principal!);

        var (email, known) = await new Db(data).AsUserAsync(user, async (c, t) =>
        {
            await using var cmd = Sql.Cmd(c, t, "select email, display_name from app.users where id = @u").P("u", user, NpgsqlDbType.Uuid);
            await using var r = await cmd.ExecuteReaderAsync();
            await r.ReadAsync();
            return (r.GetString(0), r.GetString(1));
        });
        await ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(SignIn.UserIdClaim, user.ToString()), new Claim(SessionClaim, token), new Claim("name", string.IsNullOrEmpty(name) ? known : name), new Claim("email", email)],
            CookieAuthenticationDefaults.AuthenticationScheme, "name", null)));
    }

    /// <summary>Whoever is signed in in this browser now, with a session that is still good. Null: nobody.</summary>
    public static async Task<ClaimsPrincipal?> WhoAsync(HttpContext ctx) =>
        await ctx.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme) is { Succeeded: true, Principal: { } p } && HashOf(p) is not null ? p : null;

    public async Task EndAsync(byte[] hash, ClaimsPrincipal who)
    {
        await using var end = data.CreateCommand("select app.session_end(@h)");
        await end.P("h", hash, NpgsqlDbType.Bytea).ExecuteNonQueryAsync();
        Forget(who.UserId());
    }

    /// <summary>
    /// For every request with the cookie. A cookie from before there were sessions has no id and doesn't count: nobody could end it, so
    /// people sign in once more after the update.
    /// </summary>
    public async Task ValidateAsync(CookieValidatePrincipalContext ctx)
    {
        if (HashOf(ctx.Principal) is { } hash && Guid.TryParse(ctx.Principal?.FindFirst(SignIn.UserIdClaim)?.Value, out var user))
        {
            var good = await cache.GetOrCreateAsync($"session:{user}:{_rounds.GetValueOrDefault(user)}:{Convert.ToHexString(hash)}", async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = CacheFor;
                await using var cmd = data.CreateCommand("select app.session_use(@h, @u)");
                cmd.P("h", hash, NpgsqlDbType.Bytea).P("u", user, NpgsqlDbType.Uuid);
                return await cmd.ExecuteScalarAsync(ctx.HttpContext.RequestAborted) is true;
            });
            if (good) return;
        }
        ctx.RejectPrincipal();
        await ctx.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    }

    /// <summary>Its number, and until when changes are allowed. Asked of the database every time.</summary>
    public async Task<(Guid Id, DateTime FreshUntil)?> CurrentAsync(ClaimsPrincipal user)
    {
        if (HashOf(user) is not { } hash) return null;
        await using var cmd = data.CreateCommand("select id, proved_at from app.session_of(@h) where user_id = @u");
        cmd.P("h", hash, NpgsqlDbType.Bytea).P("u", user.UserId(), NpgsqlDbType.Uuid);
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? (r.GetGuid(0), r.GetDateTime(1) + Fresh) : null;
    }

    /// <summary>"Firefox on Windows": enough to recognise a device, and nothing more is kept.</summary>
    public static string Device(string? agent)
    {
        var a = agent ?? "";
        bool Has(string s) => a.Contains(s, StringComparison.Ordinal);
        var browser = Has("Edg") ? "Edge" : Has("OPR/") ? "Opera" : Has("SamsungBrowser") ? "Samsung Internet" : Has("Firefox/") || Has("FxiOS") ? "Firefox"
            : Has("Chrome/") || Has("CriOS") ? "Chrome" : Has("Safari/") ? "Safari" : null;
        var system = Has("iPhone") ? "iPhone" : Has("iPad") ? "iPad" : Has("Android") ? "Android" : Has("Windows") ? "Windows" : Has("Macintosh") ? "Mac" : Has("CrOS") ? "Chromebook" : Has("Linux") ? "Linux" : null;
        return (browser, system) switch { (null, null) => "Unknown device", (null, _) => system!, (_, null) => browser, _ => $"{browser} on {system}" };
    }
}
