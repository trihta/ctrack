using System.Security;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Ctrack.ReceiptAgent;

/// <summary>
/// The Windows service <c>ctrack-agent</c>, under its own virtual account (never LocalSystem: it decodes untrusted
/// photos). That account may read the agent folder and write only the logs and a few named files in it.
/// </summary>
public sealed class WindowsServiceManager(Func<ServiceCommand, ServiceResult>? run = null, string? systemDirectory = null,
    Func<string?>? commandLine = null, ServiceSpec? spec = null, string? alsoWritable = null) : IServiceManager
{
    private readonly ServiceSpec _spec = spec ?? ServiceSpec.Receipts;
    private string Account => @"NT SERVICE\" + _spec.Name;
    /// <summary>sc.exe exit codes that mean there is nothing left to do.</summary>
    public const int AlreadyRunning = 1056, NotRunning = 1062;
    private const int NoSuchService = 1060;
    private readonly Func<ServiceCommand, ServiceResult> _run = run ?? ServiceManager.Run;

    // Full paths: a bare name is looked for in the program's folder and the current one before the system's.
    private readonly string _system = (systemDirectory ?? Environment.SystemDirectory).TrimEnd('\\');

    public bool NeedsElevation => true;

    public ServiceState Query()
    {
        var result = _run(Sc("query", _spec.Name));
        if (result.ExitCode == NoSuchService) return ServiceState.NotInstalled;
        var state = Regex.Match(result.Output, @"STATE\s*:\s*(\d+)");
        return (result.ExitCode, state.Groups[1].Value) switch
        {
            (0, "1") => ServiceState.Stopped,
            (0, "4") => ServiceState.Running,
            _ => ServiceState.Unknown,
        };
    }

    /// <summary>From the registry: `sc qc` prints in the console's old character set, which has no č.</summary>
    public string? InstalledIn()
    {
        var program = Regex.Match((commandLine ?? (() => InstalledCommandLine(_spec.Name)))() ?? "", @"^\s*(?:""([^""]+)""|(\S+))");
        var path = program.Groups[1].Value + program.Groups[2].Value;
        return path.LastIndexOf('\\') is > 0 and var end ? path[..end] : null;
    }

    private static string? InstalledCommandLine(string name)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try { return Registry.GetValue($@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\{name}", "ImagePath", null) as string; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException) { return null; }
    }

    public IReadOnlyList<ServiceCommand> InstallCommands(string agentExe, string agentDir)
    {
        var dir = agentDir.TrimEnd('\\');
        // A drive root would be granted to the service as a whole ("C:" even means the current folder on C).
        if (dir is [_, ':'])
            throw new InvalidOperationException("The service cannot be installed in the root of a drive: move the agent to a folder of its own.");
        // The agent can't create files in its folder, so those it writes are made now and never deleted or replaced
        // (which would drop the permission): see AgentStatusFile and InstanceLock.
        ServiceCommand Writable(string file) => Grant($@"{dir}\{file}", "M", $@"{dir}\{file}");
        return
        [
            Sc("create", _spec.Name, "binPath=", $"\"{agentExe}\" run --service", "start=", "auto",
                "obj=", Account, "DisplayName=", _spec.Title),
            Sc("description", _spec.Name, _spec.Description),
            Sc("failure", _spec.Name, "reset=", "86400", "actions=", "restart/60000/restart/60000/restart/300000"),
            Grant(dir, "(OI)(CI)RX"),
            Grant($@"{dir}\logs", "(OI)(CI)M", $@"{dir}\logs\.keep"),
            // No right to write agent.json: it names the llama-server program, and the service only reads it.
            .. _spec.Writable.Select(Writable),
            .. AllowCommands(agentExe, agentDir),
        ];
    }

    public IReadOnlyList<ServiceCommand> AllowCommands(string agentExe, string agentDir) =>
        alsoWritable is null ? [] : [Grant(alsoWritable, "(OI)(CI)M", $@"{alsoWritable}\.ctrack")];

    private ServiceCommand Grant(string path, string rights, string? create = null) =>
        new($@"{_system}\icacls.exe", [path, "/grant", $"{Account}:{rights}"], create);

    public IReadOnlyList<ServiceCommand> UninstallCommands() => [Stop(), Sc("delete", _spec.Name)];
    public ServiceCommand Start() => Sc("start", _spec.Name);
    public ServiceCommand Stop() => Sc("stop", _spec.Name);

    private ServiceCommand Sc(params string[] arguments) => new($@"{_system}\sc.exe", arguments);
}
