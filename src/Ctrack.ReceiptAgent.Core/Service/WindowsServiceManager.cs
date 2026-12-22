using System.Text.RegularExpressions;

namespace Ctrack.ReceiptAgent;

/// <summary>
/// The Windows service <c>ctrack-agent</c>, under its own virtual account (never LocalSystem: it decodes untrusted
/// photos). That account may read the agent folder and write only the logs and a few named files in it.
/// </summary>
public sealed class WindowsServiceManager(Func<ServiceCommand, ServiceResult>? run = null, string? systemDirectory = null) : IServiceManager
{
    public const string Account = @"NT SERVICE\" + ServiceManager.Name;
    /// <summary>sc.exe exit codes that mean there is nothing left to do.</summary>
    public const int AlreadyRunning = 1056, NotRunning = 1062;
    private const int NoSuchService = 1060;
    private readonly Func<ServiceCommand, ServiceResult> _run = run ?? ServiceManager.Run;

    public bool NeedsElevation => true;

    public ServiceState Query()
    {
        var result = _run(Sc("query", ServiceManager.Name));
        if (result.ExitCode == NoSuchService) return ServiceState.NotInstalled;
        var state = Regex.Match(result.Output, @"STATE\s*:\s*(\d+)");
        return (result.ExitCode, state.Groups[1].Value) switch
        {
            (0, "1") => ServiceState.Stopped,
            (0, "4") => ServiceState.Running,
            _ => ServiceState.Unknown,
        };
    }

    public IReadOnlyList<ServiceCommand> InstallCommands(string agentExe, string agentDir)
    {
        var dir = agentDir.TrimEnd('\\');
        // The agent can't create files in its folder, so those it writes are made now and never deleted or replaced
        // (which would drop the permission): see AgentStatusFile and InstanceLock.
        ServiceCommand Grant(string path, string rights, string? create = null) =>
            new("icacls", [path, "/grant", $"{Account}:{rights}"], create);
        ServiceCommand Writable(string file) => Grant($@"{dir}\{file}", "M", $@"{dir}\{file}");
        return
        [
            Sc("create", ServiceManager.Name, "binPath=", $"\"{agentExe}\" run --service", "start=", "auto",
                "obj=", Account, "DisplayName=", "ctrack receipt agent"),
            Sc("description", ServiceManager.Name, "Reads receipt photos for ctrack with a local model."),
            Sc("failure", ServiceManager.Name, "reset=", "86400", "actions=", "restart/60000/restart/60000/restart/300000"),
            Grant(dir, "(OI)(CI)RX"),
            Grant($@"{dir}\logs", "(OI)(CI)M", $@"{dir}\logs\.keep"),
            Grant($@"{dir}\agent.json", "M"), // ships with the bundle; never created empty
            Writable(AgentStatusFile.FileName),
            Writable(InstanceLock.FileName),
        ];
    }

    public IReadOnlyList<ServiceCommand> UninstallCommands() => [Stop(), Sc("delete", ServiceManager.Name)];
    public ServiceCommand Start() => Sc("start", ServiceManager.Name);
    public ServiceCommand Stop() => Sc("stop", ServiceManager.Name);

    private static ServiceCommand Sc(params string[] arguments) => new("sc.exe", arguments);
}
