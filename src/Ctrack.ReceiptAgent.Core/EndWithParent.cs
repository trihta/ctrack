using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;

namespace Ctrack.ReceiptAgent;

/// <summary>
/// Windows ends the programs added here when this one ends, however that happens (also when it is killed): they are in a
/// job object whose only handle this process holds until its end. Linux has no such thing that .NET could set from the
/// outside: the parent-death signal has to be set by the child itself, which would take a helper program. There a killed
/// agent can leave llama-server behind, unless it runs as the systemd service, which ends everything it started.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class EndWithParent
{
    private static readonly Lazy<IntPtr> Job = new(WindowsJob.CreateKillOnClose); // never closed: Windows does that with the process

    /// <summary>False when Windows refused, or the job object couldn't be made. A process that has ended needs no protection.</summary>
    public static bool Add(Process process)
    {
        try { return Job.Value != IntPtr.Zero && WindowsJob.Add(Job.Value, process) || process.HasExited; }
        catch (InvalidOperationException) { return true; } // it has ended already
        catch (Win32Exception) { return false; }
    }
}
