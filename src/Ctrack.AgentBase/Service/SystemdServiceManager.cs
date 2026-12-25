using System.Text.RegularExpressions;

namespace Ctrack.ReceiptAgent;

/// <summary>
/// The systemd unit <c>ctrack-agent.service</c>, running as the user who installs it. The file system is read-only
/// for it except the agent folder, and there the programs, the model and agent.json (which names the program to run)
/// are read-only too: it decodes untrusted photos and must not be able to change what is later run with sudo.
/// </summary>
public sealed class SystemdServiceManager(string user, Func<ServiceCommand, ServiceResult>? run = null,
    string? unitPath = null, ServiceSpec? spec = null, string? alsoWritable = null) : IServiceManager
{
    private readonly ServiceSpec _spec = spec ?? ServiceSpec.Receipts;
    private readonly string unitPath = unitPath ?? $"/etc/systemd/system/{(spec ?? ServiceSpec.Receipts).Name}.service";
    private readonly Func<ServiceCommand, ServiceResult> _run = run ?? ServiceManager.Run;

    public bool NeedsElevation => true;

    public ServiceState Query()
    {
        if (!File.Exists(unitPath)) return ServiceState.NotInstalled;
        return _run(Systemctl("is-active", _spec.Name)).Output.Trim() switch
        {
            "active" or "reloading" => ServiceState.Running,
            "inactive" or "failed" => ServiceState.Stopped,
            _ => ServiceState.Unknown,
        };
    }

    public string? InstalledIn()
    {
        string unit;
        try { unit = File.ReadAllText(unitPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        // The reverse of Quote.
        var program = Regex.Match(unit, @"^ExecStart=""((?:[^""\\]|\\.)*)""", RegexOptions.Multiline);
        var path = Regex.Replace(program.Groups[1].Value, @"\\(.)|%(%)", "$1$2");
        return path.LastIndexOf('/') is > 0 and var end ? path[..end] : null;
    }

    public IReadOnlyList<ServiceCommand> InstallCommands(string agentExe, string agentDir) =>
    [
        .. OwnFolder(),
        Systemctl("daemon-reload") with { WriteFile = unitPath, FileContents = Unit(agentExe, agentDir) },
        Systemctl("enable", "--now", _spec.Name),
    ];

    public IReadOnlyList<ServiceCommand> AllowCommands(string agentExe, string agentDir) => alsoWritable is null ? [] :
    [
        .. OwnFolder(),
        Systemctl("daemon-reload") with { WriteFile = unitPath, FileContents = Unit(agentExe, agentDir) },
        Systemctl("restart", _spec.Name),
    ];

    /// <summary>
    /// Made as the person, although this runs with sudo: root would follow a link that somebody put there, and hand over what it
    /// points to. Closed to others; one that exists is left as it is.
    /// </summary>
    private ServiceCommand[] OwnFolder() => alsoWritable is null ? []
        : [new(File.Exists("/usr/sbin/runuser") ? "/usr/sbin/runuser" : "/sbin/runuser", ["-u", user, "--", Program("mkdir"), "-p", "-m", "700", "--", alsoWritable])];

    public IReadOnlyList<ServiceCommand> UninstallCommands() =>
    [
        Systemctl("disable", "--now", _spec.Name),
        new(Program("rm"), ["-f", unitPath]),
        Systemctl("daemon-reload"),
    ];

    public ServiceCommand Start() => Systemctl("start", _spec.Name);
    public ServiceCommand Stop() => Systemctl("stop", _spec.Name);

    private static ServiceCommand Systemctl(params string[] arguments) => new(Program("systemctl"), arguments);

    // Full paths: under sudo a bare name would be looked for in the program's folder and the current one first.
    private static string Program(string name) => File.Exists($"/usr/bin/{name}") ? $"/usr/bin/{name}" : $"/bin/{name}";

    // DOTNET_BUNDLE_EXTRACT_BASE_DIR: the single-file program may have to unpack parts of itself, by default under
    // the home folder, which the service can't write to.
    private string Unit(string agentExe, string agentDir) => user is "" or "root" or "0"
        // As root the program that decodes untrusted photos could do anything.
        ? throw new InvalidOperationException("The service does not run as root. Install it with sudo from the account that should own it: sudo ./" + _spec.Name + " service install")
        : string.Join('\n', (string[])[
        "[Unit]",
        $"Description={_spec.Title}",
        "Wants=network-online.target",
        "After=network-online.target",
        "",
        "[Service]",
        $"User={Plain(user)}",
        $"ExecStart={Quote(agentExe)} run --service",
        $"Environment={Quote($"DOTNET_BUNDLE_EXTRACT_BASE_DIR={agentDir.TrimEnd('/')}/.net")}",
        "Restart=always",
        "RestartSec=60",
        "RestartPreventExitStatus=2 3", // not paired, or the token refused: starting again can't help
        "NoNewPrivileges=true",
        "ProtectSystem=strict",
        // "strict" leaves the home folders writable; found by installing the service for real (tests/backup-service).
        "ProtectHome=read-only",
        $"ReadWritePaths={Quote(agentDir)}",
        .. alsoWritable is null ? (string[])[] : [$"ReadWritePaths={Quote("-" + alsoWritable)}"],
        // "-": a missing one is no reason not to start.
        "ReadOnlyPaths=" + string.Join(' ', new[] { agentExe }
            .Concat(_spec.Protected.Select(name => $"{agentDir.TrimEnd('/')}/{name}"))
            .Select(path => Quote("-" + path))),
        "",
        "[Install]",
        "WantedBy=multi-user.target",
        ""]);

    /// <summary>One word for systemd: quoted (it splits at spaces), with its escapes and the % specifiers.</summary>
    private static string Quote(string value) =>
        "\"" + Plain(value).Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("%", "%%") + "\"";

    /// <summary>A line break would add lines of its own to the unit.</summary>
    private static string Plain(string value) => value.Any(char.IsControl)
        ? throw new InvalidOperationException("The service cannot be installed: a path or user name holds a control character.")
        : value;
}
