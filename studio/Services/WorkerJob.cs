using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ManeuverStudio;

// The desktop holds the only handle. Windows terminates the worker if the
// desktop exits without running its normal stop path.
internal static class WorkerJob
{
    private const int ExtendedLimitInformation = 9;
    private const uint KillOnJobClose = 0x2000;

    [StructLayout(LayoutKind.Sequential)]
    private struct Limits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint MinWorkingSet, MaxWorkingSet;
        public uint ActiveProcesses;
        public nuint Affinity;
        public uint Priority, Scheduling;
        public ulong Reads, Writes, Other, BytesRead, BytesWritten, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle CreateJobObjectW(nint attributes, nint name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref Limits limits, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    internal static SafeFileHandle Create()
    {
        var job = CreateJobObjectW(0, 0);
        var limits = new Limits { Flags = KillOnJobClose };
        if (!job.IsInvalid && SetInformationJobObject(job, ExtendedLimitInformation, ref limits, Marshal.SizeOf<Limits>()))
            return job;
        var error = new Win32Exception();
        job.Dispose();
        throw error;
    }

    internal static void Attach(SafeFileHandle job, Process process)
    {
        if (AssignProcessToJobObject(job, process.SafeHandle)) return;
        var error = new Win32Exception();
        if (!process.HasExited) throw error;
    }
}
