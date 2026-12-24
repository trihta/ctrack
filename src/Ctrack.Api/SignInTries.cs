using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Npgsql;

namespace Ctrack.Api;

/// <summary>
/// Slows down guessing. Tries are counted per account and network together, and per network; after a few the pause doubles. What is tried
/// on an account from everywhere is counted too, but only makes the others stricter: nobody can keep a person out by guessing from
/// somewhere else, because a network without failures always gets a few tries. A browser that has signed in to the account before has a
/// count of its own (a cookie says so), and other methods aren't touched at all.
/// </summary>
public sealed class SignInTries(NpgsqlDataSource data, SignInKeys keys, IDataProtectionProvider protection)
{
    public const string DeviceCookie = "ctrack_device";
    public const int FreePerAccount = 5, FreePerNetwork = 30, FreePerLargeNetwork = 100, ManyPerAccount = 100, MostSeconds = 300, MostForCodes = 900;
    private readonly IDataProtector _device = protection.CreateProtector("ctrack.known-device.v1");

    private sealed record Known(string Id, string[] Accounts);

    /// <param name="what">"password" or "code", which are counted apart.</param>
    /// <param name="account">The address, or who it is.</param>
    /// <param name="afterPassword">Only somebody with the right password comes this far. Then all browsers that aren't known share one count, wherever they
    /// are: six digits could be guessed from many networks, and a stranger can't keep anybody out with it.</param>
    public async Task<(int Wait, Func<Task> Right, bool Known)> BeginAsync(HttpContext ctx, string what, string account, bool afterPassword = false)
    {
        var device = ReadDevice(ctx);
        var mark = Mark(account);
        var known = device?.Accounts.Contains(mark) == true;
        var (small, large) = Networks(ctx.Connection.RemoteIpAddress);
        var own = keys.TryKey(known ? $"{what}\ndevice\n{device!.Id}\n{account}" : afterPassword ? $"{what}\nafter password\n{account}" : $"{what}\n{large}\n{account}");
        var everywhere = keys.TryKey($"{what}\neverywhere\n{account}");
        byte[][] networks = [.. NetworkKeys("sign-in", small, large)];
        var most = what == "code" ? MostForCodes : MostSeconds;
        // The first is the one that gets stricter; a known browser's own count doesn't.
        var wait = await SignInSql.TryAsync(data, [own, .. networks], [FreePerAccount, .. FreeFor(networks)], [most, .. networks.Select(_ => MostSeconds)], known || afterPassword ? null : everywhere, ManyPerAccount);
        return (wait, () => SignInSql.RightAsync(data, [own], known || afterPassword ? networks : [.. networks, everywhere]), known);
    }

    /// <summary>Only the network: for links, whose secret nobody can guess.</summary>
    public Task<int> NetworkAsync(HttpContext ctx)
    {
        var (small, large) = Networks(ctx.Connection.RemoteIpAddress);
        byte[][] networks = [.. NetworkKeys("links", small, large)];
        return SignInSql.TryAsync(data, networks, FreeFor(networks), [.. networks.Select(_ => MostSeconds)], null, 0);
    }

    /// <summary>For links that somebody signed in tries.</summary>
    public Task<int> PersonAsync(Guid user) => SignInSql.TryAsync(data, [keys.TryKey($"person\n{user}")], [FreePerNetwork], [MostSeconds], null, 0);

    private IEnumerable<byte[]> NetworkKeys(string what, string small, string large) =>
        small == large ? [keys.TryKey($"{what}\nnetwork\n{small}")] : [keys.TryKey($"{what}\nnetwork\n{small}"), keys.TryKey($"{what}\nnetwork\n{large}")];
    private static int[] FreeFor(byte[][] networks) => networks.Length == 1 ? [FreePerNetwork] : [FreePerNetwork, FreePerLargeNetwork];

    /// <summary>After signing in completely, second factor included.</summary>
    public void Remember(HttpContext ctx, params ReadOnlySpan<string> accounts)
    {
        var before = ReadDevice(ctx);
        var marks = (before?.Accounts ?? []).ToList();
        foreach (var a in accounts) { marks.Remove(Mark(a)); marks.Insert(0, Mark(a)); }
        var known = new Known(before?.Id ?? WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(16)), [.. marks.Take(10)]);
        ctx.Response.Cookies.Append(DeviceCookie, _device.Protect(JsonSerializer.Serialize(known)),
            new CookieOptions { HttpOnly = true, Secure = true, SameSite = SameSiteMode.Lax, Path = "/", MaxAge = TimeSpan.FromDays(365), IsEssential = true });
    }

    private string Mark(string account) => Convert.ToHexString(keys.TryKey("known\n" + account))[..16];

    private Known? ReadDevice(HttpContext ctx)
    {
        try { return ctx.Request.Cookies[DeviceCookie] is { Length: > 0 } c ? JsonSerializer.Deserialize<Known>(_device.Unprotect(c)) : null; }
        catch (Exception e) when (e is CryptographicException or JsonException) { return null; }
    }

    /// <summary>The network somebody comes from, and the larger one around it. A customer with IPv6 has a whole /64, and easily gets a /48.</summary>
    public static (string Small, string Large) Networks(IPAddress? address)
    {
        if (address is null) return ("unknown", "unknown");
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return (address.ToString(), address.ToString());
        var b = address.GetAddressBytes();
        return (Convert.ToHexString(b, 0, 8), Convert.ToHexString(b, 0, 6));
    }
}
