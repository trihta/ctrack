namespace Ctrack.ReceiptAgent;

/// <summary>The one rule for the address of a ctrack server, for the CLI and the desktop app.</summary>
public static class ServerAddress
{
    /// <summary>Null for https://…, or http://localhost… for development; otherwise what to tell the person.</summary>
    public static string? Problem(string address) =>
        Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri) && uri.Host.Length > 0
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp && uri.Host == "localhost")
            ? null
            : "Use the https:// address of your ctrack server.";

    /// <summary>As it is stored: no spaces around it and no slash at the end.</summary>
    public static string Clean(string address) => address.Trim().TrimEnd('/');
}
