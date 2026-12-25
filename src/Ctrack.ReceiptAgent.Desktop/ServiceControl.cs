using System.ComponentModel;
using System.Diagnostics;

namespace Ctrack.ReceiptAgent.Desktop;

/// <summary>Runs <c>ctrack-agent service …</c> with administrator rights; this app itself never has them.</summary>
public static class ServiceControl
{
    private const int PkexecDismissed = 126, PkexecNotAuthorized = 127;

    /// <summary>Null when it worked, otherwise what to tell the person.</summary>
    public static Task<string?> RunAsync(string action) => Task.Run(() => Run(action));

    public static ProcessStartInfo Elevated(string action, string agentExe, bool windows)
    {
        var info = windows
            ? new ProcessStartInfo(agentExe) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden }
            : new ProcessStartInfo("/usr/bin/pkexec") { UseShellExecute = false, RedirectStandardError = true };
        if (!windows) info.ArgumentList.Add(agentExe);
        info.ArgumentList.Add("service");
        info.ArgumentList.Add(action);
        return info;
    }

    private static string? Run(string action)
    {
        var windows = OperatingSystem.IsWindows();
        var exe = Path.Combine(AppContext.BaseDirectory, windows ? "ctrack-agent.exe" : "ctrack-agent");
        if (!File.Exists(exe)) return $"{Path.GetFileName(exe)} is not in the folder of this program. Is the bundle complete?";
        var declined = $"Administrator rights are needed for this. You can also run {ServiceManager.Hint(action)}.";
        try
        {
            using var process = Process.Start(Elevated(action, exe, windows))!;
            var error = windows ? "" : process.StandardError.ReadToEnd().Trim();
            process.WaitForExit();
            return process.ExitCode switch
            {
                0 => null,
                PkexecDismissed or PkexecNotAuthorized when !windows => declined,
                // An elevated program's output can't be read on Windows.
                _ when error.Length == 0 => $"That did not work (exit code {process.ExitCode}). Run {ServiceManager.Hint(action)} to see why.",
                _ => error,
            };
        }
        catch (Win32Exception) { return declined; } // the question was answered with no, or there is no pkexec
    }
}
