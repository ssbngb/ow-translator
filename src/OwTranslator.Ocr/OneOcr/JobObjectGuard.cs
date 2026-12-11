using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace OwTranslator.Ocr.OneOcr;

internal sealed class JobObjectGuard : IDisposable
{
    private readonly SafeFileHandle job;
    private sealed class ProcessWaitHandle : WaitHandle
    {
        internal ProcessWaitHandle(nint handle) => SafeWaitHandle = new SafeWaitHandle(handle, ownsHandle: true);
    }

    private readonly WaitHandle process;
    private readonly object registrationSync = new();
    private readonly RegisteredWaitHandle exitRegistration;
    private readonly TaskCompletionSource<int> exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal int ProcessId { get; }

    private JobObjectGuard(SafeFileHandle job, ProcessInfo info)
    {
        this.job = job;
        ProcessId = info.ProcessId;
        process = new ProcessWaitHandle(info.Process);
        try
        {
            lock (registrationSync)
                exitRegistration = ThreadPool.RegisterWaitForSingleObject(process, (_, _) => PublishExit(),
                    null, Timeout.Infinite, executeOnlyOnce: true);
        }
        catch { process.Dispose(); throw; }
    }

    private void PublishExit()
    {
        int exitCode = -1;
        try
        {
            if (GetExitCodeProcess(process.SafeWaitHandle, out int code)) exitCode = code;
        }
        finally
        {
            lock (registrationSync) exitRegistration.Unregister(null);
            process.Dispose();
            exited.TrySetResult(exitCode);
        }
    }

    internal Task<int> WaitForExitAsync(CancellationToken ct) => exited.Task.WaitAsync(ct);

    internal static JobObjectGuard Start(string appExe, string arguments)
    {
        var job = CreateJobObjectW(0, null);
        if (job.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
        try
        {
            var limits = new ExtendedLimits { Basic = new BasicLimits { Flags = 0x2000 } };
            if (!SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<ExtendedLimits>()))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            return new(job, LaunchInJob(job, Path.GetFullPath(appExe), arguments));
        }
        catch
        {
            job.Dispose();
            throw;
        }
    }

    // The OS assigns the job atomically while creating the process. Even sudden parent exit
    // between CreateProcess and the first pipe connection cannot leave an orphan worker.
    private static ProcessInfo LaunchInJob(SafeFileHandle job, string path, string arguments)
    {
        nuint size = 0;
        InitializeProcThreadAttributeList(0, 1, 0, ref size);
        nint list = Marshal.AllocHGlobal(checked((int)size));
        nint jobValue = Marshal.AllocHGlobal(IntPtr.Size);
        bool initialized = false;
        try
        {
            initialized = InitializeProcThreadAttributeList(list, 1, 0, ref size);
            if (!initialized) throw new Win32Exception(Marshal.GetLastPInvokeError());
            Marshal.WriteIntPtr(jobValue, job.DangerousGetHandle());
            const int jobListAttribute = 0x2000d;
            if (!UpdateProcThreadAttribute(list, 0, jobListAttribute, jobValue, (nuint)IntPtr.Size, 0, 0))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            var startup = new StartupInfoEx { Size = Marshal.SizeOf<StartupInfoEx>(), Attributes = list };
            var command = new StringBuilder($"\"{path}\" {arguments}");
            const uint flags = 0x00080000 | 0x08000000; // EXTENDED_STARTUPINFO_PRESENT | CREATE_NO_WINDOW
            if (!CreateProcessW(path, command, 0, 0, false, flags, 0, null, ref startup, out var info))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            using var threadHandle = new SafeFileHandle(info.Thread, true);
            return info;
        }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(list);
            Marshal.FreeHGlobal(jobValue);
            Marshal.FreeHGlobal(list);
            GC.KeepAlive(job);
        }
    }

    public void Dispose()
    {
        job.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XCount, YCount, Fill, Flags;
        public ushort Show, ReservedSize;
        public nint ReservedBytes, StdInput, StdOutput, StdError, Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public nint Process, Thread;
        public int ProcessId, ThreadId;
    }

    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObjectW(nint attributes, string? name);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref ExtendedLimits info, int size);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool GetExitCodeProcess(SafeWaitHandle process, out int exitCode);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nuint size);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(nint list, int flags, nuint attribute, nint value, nuint size,
        nint previous, nint returnSize);
    [DllImport("kernel32")]
    private static extern void DeleteProcThreadAttributeList(nint list);
    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string appName, StringBuilder command, nint processAttributes,
        nint threadAttributes, bool inherit, uint flags, nint environment, string? directory,
        ref StartupInfoEx startup, out ProcessInfo process);
}
