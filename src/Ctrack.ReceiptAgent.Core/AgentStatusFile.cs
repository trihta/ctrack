using System.Text.Json;

namespace Ctrack.ReceiptAgent;

/// <summary>
/// What a running agent reports to other processes on this computer (the desktop app), in status.json in the
/// agent folder. Like the log, it never holds stores, items or amounts. Times are UTC.
/// </summary>
/// <param name="Connection">connecting, connected, or offline.</param>
/// <param name="RunMode">cli, app or service.</param>
public sealed record AgentStatus(
    string Connection, string State, int Read, int Failed, double? LastSeconds, string? LastError, DateTime? NextRetryAt,
    string Model, int? PollSeconds, int? Threads, int? ContextSize, bool Paused, string Version, string RunMode,
    int ProcessId, DateTime UpdatedAt);

public static class AgentStatusFile
{
    public const string FileName = "status.json";
    /// <summary>The <see cref="AgentStatus.State"/> of the last status an agent writes when it stops.</summary>
    public const string Stopped = "stopped";
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(2);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>
    /// Replaces the file in one step, so a reader never sees half of it. Where no file may be made next to it (the
    /// Windows service), it is written in place. A file that can't be written at all is ignored.
    /// </summary>
    public static void Write(string agentDir, AgentStatus s)
    {
        var path = Path.Combine(agentDir, FileName);
        var temp = path + ".tmp";
        var json = JsonSerializer.Serialize(s, Json);
        try
        {
            try
            {
                File.WriteAllText(temp, json);
                // Replace keeps the permissions of the old file (the Windows service's right to write it); Move doesn't.
                if (OperatingSystem.IsWindows() && File.Exists(path)) File.Replace(temp, path, null, ignoreMetadataErrors: true);
                else File.Move(temp, path, overwrite: true);
            }
            catch (UnauthorizedAccessException) { File.WriteAllText(path, json); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the next write tries again */ }
    }

    /// <summary>The last status written, or null when there is none or it can't be read.</summary>
    public static AgentStatus? Read(string agentDir)
    {
        try
        {
            // Sharing everything: reading must not get in the way of the agent replacing the file (Windows).
            using var stream = new FileStream(Path.Combine(agentDir, FileName), FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<AgentStatus>(stream, Json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>After pairing: "refused" was about the token before.</summary>
    public static void ForgetRefusal(string agentDir)
    {
        if (Read(agentDir) is { LastError: AgentRunner.TokenRefused } old) Write(agentDir, old with { LastError = null });
    }

    /// <summary>
    /// False when the agent said it stopped, or is gone: killed, crashed or hung, whatever the file still says.
    /// </summary>
    public static bool IsLive(AgentStatus s, DateTime nowUtc, Func<int, bool> processAlive) =>
        s.State != Stopped && nowUtc - s.UpdatedAt <= StaleAfter && processAlive(s.ProcessId);
}
