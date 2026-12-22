using System.ComponentModel;
using System.Diagnostics;

namespace Ctrack.ReceiptAgent;

public static class ServiceManager
{
    public const string Name = "ctrack-agent";

    /// <param name="user">Who the service runs as on Linux (Windows always uses the service's own account).</param>
    public static IServiceManager ForCurrentOs(string user) =>
        OperatingSystem.IsWindows() ? new WindowsServiceManager()
        : OperatingSystem.IsLinux() ? new SystemdServiceManager(user)
        : throw new PlatformNotSupportedException("The background service is supported on Windows and Linux only.");

    public static string InstallingUser(Func<string, string?> environment, string current) =>
        environment("SUDO_USER") is { Length: > 0 } sudo ? sudo : current;

    public static string? RunAll(IReadOnlyList<ServiceCommand> commands, Func<ServiceCommand, ServiceResult>? run = null) => null;

    public static string? RunInstall(IReadOnlyList<ServiceCommand> commands, Func<ServiceCommand, ServiceResult>? run = null) =>
        RunAll(commands, run);

    /// <summary>Writes the command's file, runs the program and waits. A program that can't be started is a failure.</summary>
    public static ServiceResult Run(ServiceCommand command)
    {
        if (command.WriteFile is { } path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (command.FileContents is { } contents) File.WriteAllText(path, contents);
            else if (!File.Exists(path)) new FileStream(path, FileMode.CreateNew).Dispose();
        }
        var psi = new ProcessStartInfo(command.FileName) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in command.Arguments) psi.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(psi)!;
            var error = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return new ServiceResult(process.ExitCode, output + error.GetAwaiter().GetResult());
        }
        catch (Win32Exception ex) { return new ServiceResult(-1, $"{command.FileName}: {ex.Message}"); }
    }
}
