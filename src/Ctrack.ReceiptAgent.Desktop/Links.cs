using System.ComponentModel;
using System.Diagnostics;

namespace Ctrack.ReceiptAgent.Desktop;

/// <summary>Opens folders and web pages with the system's own programs.</summary>
public static class Links
{
    /// <summary>Null, or what to tell the person. The address comes from agent.json, so only a server address is opened.</summary>
    public static string? Open(string? url) => url is null || ServerAddress.Problem(url) is not null ? "There is no address to open." : Start(url);

    public static string? OpenFolder(string path) => Directory.Exists(path) ? Start(path) : "There are no log files yet.";

    private static string? Start(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose();
            return null;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { return $"This could not be opened: {target}"; }
    }
}
