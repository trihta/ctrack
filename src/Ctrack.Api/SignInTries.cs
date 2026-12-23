using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Npgsql;

namespace Ctrack.Api;

/// <summary>
/// Slows down guessing. Tries are counted per account and per network, and after a few the pause doubles, up to some minutes. There is
/// no lock: when somebody else keeps trying a person's address, a browser that has signed in to this account before has a count of
/// its own (a cookie says so), and other methods aren't touched at all.
/// </summary>
public sealed class SignInTries(NpgsqlDataSource data, SignInKeys keys, IDataProtectionProvider protection)
{
    public const string DeviceCookie = "ctrack_device";
    public const int FreePerAccount = 5, FreePerNetwork = 30, MostSeconds = 300, MostForCodes = 900;
    private readonly IDataProtector _device = protection.CreateProtector("ctrack.known-device.v1");

    private sealed record Known(string Id, string[] Accounts);

    /// <param name="what">"password" or "code", which are counted apart.</param>
    /// <param name="account">The address, or who it is.</param>
    public async Task<(int Wait, Func<Task> Right)> BeginAsync(HttpContext ctx, string what, string account)
    {
        var device = ReadDevice(ctx);
        var mark = Mark(account);
        // A browser that was signed in to this account before counts by itself, so nobody else can use up its tries.
        var own = keys.TryKey(device?.Accounts.Contains(mark) == true ? $"{what}\ndevice\n{device.Id}\n{account}" : $"{what}\n{account}");
        var network = keys.TryKey($"network\n{Network(ctx.Connection.RemoteIpAddress)}");
        var wait = await SignInSql.TryAsync(data, [own, network], [FreePerAccount, FreePerNetwork], [what == "code" ? MostForCodes : MostSeconds, MostSeconds]);
        return (wait, () => SignInSql.RightAsync(data, [own], [network]));
    }

    /// <summary>Only the network: for links, whose secret nobody can guess.</summary>
    public Task<int> NetworkAsync(HttpContext ctx) => SignInSql.TryAsync(data, [keys.TryKey($"links\n{Network(ctx.Connection.RemoteIpAddress)}")], [FreePerNetwork], [MostSeconds]);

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

    /// <summary>An IPv6 customer has a whole /64, so that counts as one.</summary>
    public static string Network(IPAddress? address)
    {
        if (address is null) return "unknown";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return address.AddressFamily == AddressFamily.InterNetworkV6 ? Convert.ToHexString(address.GetAddressBytes().AsSpan(0, 8)) : address.ToString();
    }
}
