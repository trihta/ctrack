using System.ComponentModel;
using System.Diagnostics;

namespace Ctrack.ReceiptAgent;

public static class ServiceManager
{
    public const string Name = "ctrack-agent";

    /// <param name="user">Who the service runs as on Linux (Windows always uses the service's own account).</param>
    /// <param name="alsoWritable">A folder outside its own that the service may write (backups).</param>
    public static IServiceManager ForCurrentOs(string user, ServiceSpec? spec = null, string? alsoWritable = null) =>
        OperatingSystem.IsWindows() ? new WindowsServiceManager(spec: spec, alsoWritable: alsoWritable)
        : OperatingSystem.IsLinux() ? new SystemdServiceManager(user, spec: spec, alsoWritable: alsoWritable)
        : throw new PlatformNotSupportedException("The background service is supported on Windows and Linux only.");

    /// <summary>
    /// On Linux the installing user: with sudo, doas or pkexec (the desktop app) that is not the user this process runs as
    /// (root). pkexec gives a number only.
    /// </summary>
    public static string InstallingUser(Func<string, string?> environment, string current, Func<string, string?>? userName = null) =>
        environment("SUDO_USER") is { Length: > 0 } sudo ? sudo
        : environment("DOAS_USER") is { Length: > 0 } doas ? doas
        : environment("PKEXEC_UID") is { Length: > 0 } uid ? (userName ?? UserName)(uid) ?? uid
        : current;

    /// <summary>The name of a user number on Linux, or null.</summary>
    public static string? UserName(string uid) =>
        uid.All(char.IsAsciiDigit) && Run(new ServiceCommand("/usr/bin/id", ["-nu", uid])) is { ExitCode: 0 } found ? found.Output.Trim() : null;

    /// <summary>How to run a service command that needs administrator (root) rights, for messages.</summary>
    public static string Hint(string action, bool? windows = null, string program = Name) => windows ?? OperatingSystem.IsWindows()
        ? $@"`.\{program} service {action}` in an administrator terminal"
        : $"`sudo ./{program} service {action}`";

    /// <summary>Runs the steps in order and stops at the first that fails: null, or what to tell the person.</summary>
    public static string? RunAll(IReadOnlyList<ServiceCommand> commands, Func<ServiceCommand, ServiceResult>? run = null)
    {
        foreach (var command in commands)
        {
            var result = (run ?? Run)(command);
            if (result.ExitCode == 0) continue;
            // Already in the wanted state (also the stop before a removal).
            if (command.FileName.EndsWith(@"\sc.exe", StringComparison.OrdinalIgnoreCase)
                && result.ExitCode is WindowsServiceManager.AlreadyRunning or WindowsServiceManager.NotRunning) continue;
            return $"{command.FileName} {string.Join(' ', command.Arguments)} failed ({result.ExitCode}):{Environment.NewLine}{result.Output.Trim()}";
        }
        return null;
    }

    /// <summary><see cref="RunAll"/> for an installation, which can fail with part of it already done.</summary>
    public static string? RunInstall(IReadOnlyList<ServiceCommand> commands, Func<ServiceCommand, ServiceResult>? run = null, string program = Name) =>
        RunAll(commands, run) is { } error
            ? $"{error}{Environment.NewLine}Run {Hint("uninstall", program: program)} before trying again."
            : null;

    /// <summary>
    /// Removes the service and returns when it has really stopped and is gone: Windows answers before that, and an
    /// installation right afterwards would fail. <paramref name="pause"/> waits between two looks (tests).
    /// </summary>
    public static string? RunUninstall(IServiceManager manager, Func<ServiceCommand, ServiceResult>? run = null, Action? pause = null)
    {
        const int looks = 120; // a minute: a receipt being read is given up at once, the model needs a moment
        bool Becomes(params ServiceState[] wanted)
        {
            for (var i = 0; i < looks; i++)
            {
                if (wanted.Contains(manager.Query())) return true;
                if (pause is null) Thread.Sleep(500); else pause();
            }
            return false;
        }

        var commands = manager.UninstallCommands(); // the first one stops it
        if (RunAll([commands[0]], run) is { } notStopped) return notStopped;
        if (!Becomes(ServiceState.Stopped, ServiceState.NotInstalled)) return "The service did not stop within a minute, so it was not removed. Try again.";
        if (RunAll([.. commands.Skip(1)], run) is { } notRemoved) return notRemoved;
        return Becomes(ServiceState.NotInstalled) ? null
            : "The service is marked for removal and goes when no program looks at it any more. Close the Services window, or restart the computer.";
    }

    /// <summary>
    /// Writes the command's file, runs the program and waits. A file that can't be written or a program that can't be
    /// started is a failure.
    /// </summary>
    public static ServiceResult Run(ServiceCommand command)
    {
        var psi = HiddenProgram.Info(command.FileName, command.Arguments);
        try
        {
            if (command.WriteFile is { } path)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (command.FileContents is { } contents) File.WriteAllText(path, contents);
                else if (!File.Exists(path)) new FileStream(path, FileMode.CreateNew).Dispose();
            }
            using var process = Process.Start(psi)!;
            var error = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return new ServiceResult(process.ExitCode, output + error.GetAwaiter().GetResult());
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException)
        {
            return new ServiceResult(-1, ex.Message);
        }
    }
}
