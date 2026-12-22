namespace Ctrack.ReceiptAgent;

public enum ServiceState { NotInstalled, Stopped, Running, Unknown }

/// <summary>
/// One step of managing the service, as data. When <paramref name="WriteFile"/> is set, that file is written before
/// the program runs; without <paramref name="FileContents"/> it is only created if missing.
/// </summary>
public sealed record ServiceCommand(string FileName, IReadOnlyList<string> Arguments, string? WriteFile = null, string? FileContents = null);

public sealed record ServiceResult(int ExitCode, string Output);

/// <summary>The agent as a background service of this operating system (runs <c>ctrack-agent run --service</c>).</summary>
public interface IServiceManager
{
    ServiceState Query();
    /// <summary>The folder of the program the installed service runs; null when there is none or it can't be told.</summary>
    string? InstalledIn();
    IReadOnlyList<ServiceCommand> InstallCommands(string agentExe, string agentDir);
    /// <summary>Lets the installed service write to the folder outside its own that this was made with.</summary>
    IReadOnlyList<ServiceCommand> AllowCommands(string agentExe, string agentDir) => [];
    IReadOnlyList<ServiceCommand> UninstallCommands();
    ServiceCommand Start();
    ServiceCommand Stop();
    /// <summary>Install, uninstall, start and stop need administrator (root) rights.</summary>
    bool NeedsElevation { get; }
}
