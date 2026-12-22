using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Ctrack.ReceiptAgent;

/// <summary>Windows job objects: limits for the processes in them.</summary>
[SupportedOSPlatform("windows")]
internal static class WindowsJob
{
    private const int ExtendedLimitInformation = 9;
    private const uint ProcessTime = 0x2, ProcessMemory = 0x100, KillOnJobClose = 0x2000;

    /// <summary>A job whose processes end when this process, which holds the only handle, does. Zero when that didn't work.</summary>
    public static IntPtr CreateKillOnClose() => Create(new ExtendedLimits { Basic = { LimitFlags = KillOnJobClose } });

    public static bool Add(IntPtr job, Process process) => AssignProcessToJobObject(job, process.Handle);

    /// <summary>Asking for more memory then fails, and using more computing time ends the process. False when that couldn't be set.</summary>
    public static bool LimitThisProcess(ulong memory, TimeSpan computing)
    {
        var job = Create(new ExtendedLimits
        {
            Basic = { LimitFlags = ProcessMemory | ProcessTime, PerProcessUserTimeLimit = computing.Ticks }, // both count in 100 ns
            ProcessMemoryLimit = (nuint)memory,
        });
        return job != IntPtr.Zero && AssignProcessToJobObject(job, GetCurrentProcess()); // the job stays as long as the process
    }

    private static IntPtr Create(ExtendedLimits limits)
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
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

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();
}
