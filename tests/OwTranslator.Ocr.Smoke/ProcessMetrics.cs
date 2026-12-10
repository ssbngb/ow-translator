using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace OwTranslator.Ocr.Smoke;

internal static class ProcessMetrics
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryCountersEx2
    {
        public uint Size, PageFaultCount;
        public nuint PeakWorkingSet, WorkingSet, PeakPagedPool, PagedPool, PeakNonPagedPool, NonPagedPool;
        public nuint PagefileUsage, PeakPagefileUsage, PrivateUsage, PrivateWorkingSet;
        public ulong SharedCommitUsage;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool K32GetProcessMemoryInfo(SafeProcessHandle process, ref MemoryCountersEx2 counters, uint size);

    internal static double PrivateWorkingSetMiB(Process process)
    {
        var counters = new MemoryCountersEx2 { Size = (uint)Marshal.SizeOf<MemoryCountersEx2>() };
        if (!K32GetProcessMemoryInfo(process.SafeHandle, ref counters, counters.Size))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if (counters.PrivateWorkingSet == 0) throw new PlatformNotSupportedException("PrivateWorkingSetSize unavailable.");
        return counters.PrivateWorkingSet / 1048576.0;
    }
}
