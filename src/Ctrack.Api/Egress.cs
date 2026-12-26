using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using Ctrack.Core;

namespace Ctrack.Api;

/// <summary>The address that was asked for lies in a network this server doesn't go to.</summary>
public sealed class AddressRefusedException() : IOException("The address is in the server's own network");

/// <summary>
/// Requests to a sign-in provider whose address somebody typed in the console. Whoever has the console must not reach the server's own
/// network through the API: the address is checked after the name has been looked up and is the one that is connected to, so a name
/// that changes in between doesn't help. HTTPS only, no redirects, no proxy, little time and little data.
/// A provider at home is allowed by its name in .env (CTRACK_SIGNIN_PRIVATE_HOSTS), which the console can't change.
/// </summary>
public class ProviderClient : IDisposable
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private const long MostBytes = 512 * 1024;
    private readonly HttpClient _guarded;

    public ProviderClient(IConfiguration config)
    {
        var atHome = SignIn.Split(config["Auth:PrivateHosts"]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _guarded = Limit(new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(5), MaxResponseHeadersLength = 32,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = async (ctx, ct) =>
            {
                var found = await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, ct);
                var allowed = found.Where(a => Allowed(a, atHome.Contains(ctx.DnsEndPoint.Host))).ToArray();
                if (allowed.Length == 0) throw new AddressRefusedException();
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try { await socket.ConnectAsync(allowed, ctx.DnsEndPoint.Port, ct); return new NetworkStream(socket, ownsSocket: true); }
                catch { socket.Dispose(); throw; }
            },
        });
    }

    /// <summary>Null: ASP.NET's own client. Google's and Microsoft's addresses are in the code, so nobody can turn them elsewhere.</summary>
    public virtual HttpClient? For(OpenIdKind kind) => kind.TypedAddress ? _guarded : null;

    public static HttpClient Limit(HttpMessageHandler handler)
    {
        var client = new HttpClient(new HttpsOnly { InnerHandler = handler }) { Timeout = Timeout, MaxResponseContentBufferSize = MostBytes };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Talerino", null));
        return client;
    }

    private sealed class HttpsOnly : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            request.RequestUri?.Scheme == "https" ? base.SendAsync(request, ct) : throw new AddressRefusedException();
    }

    private static readonly IPNetwork[] AtHome = [.. new[] { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "100.64.0.0/10", "fc00::/7" }.Select(n => IPNetwork.Parse(n))];
    // Also where clouds tell a server its own secrets: 169.254.169.254, 100.100.100.200, 192.0.0.192, fd00:ec2::254.
    private static readonly IPNetwork[] Never = [.. new[]
    {
        "0.0.0.0/8", "127.0.0.0/8", "169.254.0.0/16", "192.0.0.0/24", "192.0.2.0/24", "192.88.99.0/24", "198.18.0.0/15", "198.51.100.0/24", "203.0.113.0/24", "224.0.0.0/3",
        "100.100.100.200/32", "fd00:ec2::/32", "2001::/23", "2001:db8::/32", "3fff::/20",
    }.Select(n => IPNetwork.Parse(n))];

    public static bool Allowed(IPAddress address, bool atHome)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = address.GetAddressBytes();
            // An IPv4 address inside: NAT64 (64:ff9b::/96) and 6to4 (2002::/16) lead to it.
            if (b.AsSpan(0, 12).SequenceEqual((ReadOnlySpan<byte>)[0, 0x64, 0xff, 0x9b, 0, 0, 0, 0, 0, 0, 0, 0])) return Allowed(new IPAddress(b[12..]), false);
            if (b[0] == 0x20 && b[1] == 0x02) return Allowed(new IPAddress(b[2..6]), false);
            // Only what is given out to the internet; everything else is loopback, link-local, multicast or unknown.
            if ((b[0] & 0xE0) != 0x20 && !(atHome && (b[0] & 0xFE) == 0xFC)) return false;
        }
        if (Never.Any(n => n.Contains(address))) return false;
        return atHome || !AtHome.Any(n => n.Contains(address));
    }

    public void Dispose() { _guarded.Dispose(); GC.SuppressFinalize(this); }
}
