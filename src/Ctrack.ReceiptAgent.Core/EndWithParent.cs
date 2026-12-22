using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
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
    private const int ExtendedLimitInformation = 9;
    private const uint KillOnJobClose = 0x2000;
    private static readonly Lazy<IntPtr> Job = new(Create); // never closed: Windows does that with the process

    /// <summary>False when Windows refused, or the job object couldn't be made. A process that has ended needs no protection.</summary>
    public static bool Add(Process process)
    {
        try { return Job.Value != IntPtr.Zero && AssignProcessToJobObject(Job.Value, process.Handle) || process.HasExited; }
        catch (InvalidOperationException) { return true; } // it has ended already
        catch (Win32Exception) { return false; }
    }

    private static IntPtr Create()
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        var limits = new ExtendedLimits { Basic = { LimitFlags = KillOnJobClose } };
        return job != IntPtr.Zero && SetInformationJobObject(job, ExtendedLimitInformation, in limits, (uint)Marshal.SizeOf<ExtendedLimits>())
            ? job : IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObjectW(IntPtr attributes, string? name);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr job, int kind, in ExtendedLimits limits, uint size);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
}
