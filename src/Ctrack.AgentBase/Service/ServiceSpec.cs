namespace Ctrack.ReceiptAgent;

/// <summary>One of Talerino's programs as a background service.</summary>
/// <param name="Name">Of the service, and of the program and its suggested folder.</param>
/// <param name="Writable">Files in its folder that the Windows service may write, besides the logs.</param>
/// <param name="Protected">Files and folders there that the Linux service may only read, besides the program itself.</param>
public sealed record ServiceSpec(string Name, string Title, string Description, IReadOnlyList<string> Writable, IReadOnlyList<string> Protected)
{
    public static readonly ServiceSpec Receipts = new("ctrack-agent", "ctrack receipt agent", "Reads receipt photos for ctrack with a local model.",
        ["status.json", InstanceLock.FileName], ["agent.json", "ctrack-agent-gui", "llama", "model"]);

    public static readonly ServiceSpec Backup = new("ctrack-backup", "ctrack backup", "Saves copies of your ctrack data on this computer.",
        ["state.json", "backup.lock"], ["backup.json"]);
}
