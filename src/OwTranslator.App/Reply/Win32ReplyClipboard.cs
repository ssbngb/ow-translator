using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Windows.Threading;
using DataFormats = System.Windows.Forms.DataFormats;
using DataObject = System.Windows.Forms.DataObject;

namespace OwTranslator.App.Reply;

public enum ClipboardWriteResult { Success, Busy, Failed, Cancelled }

public interface IReplyClipboard
{
    ClipboardWriteResult TrySetText(nint owner, string text);

    Task<ClipboardWriteResult> TrySetTextAsync(nint owner, string text, Func<bool> canCommit, Action? onAccepted = null)
    {
        if (!canCommit()) return Task.FromResult(ClipboardWriteResult.Cancelled);
        var result = TrySetText(owner, text);
        if (result == ClipboardWriteResult.Success) onAccepted?.Invoke();
        return Task.FromResult(result);
    }

    Task<ClipboardWriteResult> TrySetTextOrderedAsync(nint owner, string text, object commitLock, Func<bool> canCommit)
    {
        lock (commitLock)
            return Task.FromResult(canCommit() ? TrySetText(owner, text) : ClipboardWriteResult.Cancelled);
    }
}

public sealed class Win32ReplyClipboard : IReplyClipboard, IDisposable
{
    private const int ClipboardCannotOpen = unchecked((int)0x800401D0);
    internal const string ExcludeFromMonitoring = "ExcludeClipboardContentFromMonitorProcessing";
    internal const string IncludeInHistory = "CanIncludeInClipboardHistory";
    internal const string UploadToCloud = "CanUploadToCloudClipboard";
    internal const string AlternateCloudFormat = "CanUploadClipboardDataToCloud";
    private readonly Lazy<Task<Dispatcher>> dispatcher;
    private readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Func<Task>? afterAccepted, beforeCommit;
    private readonly Func<int> flush = OleFlushClipboard;
    private int disposed;
    // Accessed only on the clipboard STA.
    private int pending;
    private int recoveryAttempts;
    private const int MaxRecoveryAttempts = 75;
    private const int MaxShutdownRecoveryAttempts = 5;
    private DataObject? current;
    private DispatcherTimer? recovery;

    public Win32ReplyClipboard() => dispatcher = new(StartDispatcher);

    internal Win32ReplyClipboard(Func<Task> afterAccepted, Func<int> flush, Func<Task>? beforeCommit = null) : this()
    {
        this.afterAccepted = afterAccepted;
        this.flush = flush;
        this.beforeCommit = beforeCommit;
    }

    public ClipboardWriteResult TrySetText(nint owner, string text) =>
        TrySetTextAsync(owner, text, () => true).GetAwaiter().GetResult();

    internal Task ShutdownCompletion => dispatcher.IsValueCreated ? stopped.Task : Task.CompletedTask;

    public Task<ClipboardWriteResult> TrySetTextAsync(nint owner, string text, Func<bool> canCommit, Action? onAccepted = null)
        => QueueWrite(text, canCommit, onAccepted, null);

    public Task<ClipboardWriteResult> TrySetTextOrderedAsync(nint owner, string text, object commitLock, Func<bool> canCommit)
        => QueueWrite(text, canCommit, null, commitLock);

    private async Task<ClipboardWriteResult> QueueWrite(string text, Func<bool> canCommit, Action? onAccepted, object? commitLock)
    {
        if (Volatile.Read(ref disposed) != 0) return ClipboardWriteResult.Cancelled;
        var sta = await dispatcher.Value.ConfigureAwait(false);
        return await sta.InvokeAsync(() => SetTextAsync(text, canCommit, onAccepted, commitLock)).Task.Unwrap().ConfigureAwait(false);
    }

    private Task<Dispatcher> StartDispatcher()
    {
        var completion = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            int result = OleInitialize(0);
            if (result < 0)
            {
                completion.SetException(Marshal.GetExceptionForHR(result)!);
                stopped.TrySetResult();
                return;
            }
            try
            {
                completion.SetResult(Dispatcher.CurrentDispatcher);
                Dispatcher.Run();
            }
            finally
            {
                OleUninitialize();
                stopped.TrySetResult();
            }
        }) { IsBackground = true, Name = "OW Translator clipboard" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private async Task<ClipboardWriteResult> SetTextAsync(string text, Func<bool> canCommit, Action? onAccepted, object? commitLock)
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            MaybeShutdown();
            return ClipboardWriteResult.Cancelled;
        }
        if (text.Contains('\0')) return ClipboardWriteResult.Failed;
        var data = new DataObject();
        foreach (string format in new[] { ExcludeFromMonitoring, IncludeInHistory, UploadToCloud, AlternateCloudFormat })
        {
            if (RegisterClipboardFormat(format) == 0) return ClipboardWriteResult.Failed;
            data.SetData(format, false, new MemoryStream(new byte[sizeof(uint)], writable: false));
        }
        data.SetData(DataFormats.UnicodeText, false, text);
        if (beforeCommit != null) await beforeCommit();
        ClipboardWriteResult Commit()
        {
            if (!canCommit() || Volatile.Read(ref disposed) != 0) return ClipboardWriteResult.Cancelled;
            return OleSetClipboard((IDataObject)data) switch
            {
                0 => ClipboardWriteResult.Success,
                ClipboardCannotOpen => ClipboardWriteResult.Busy,
                _ => ClipboardWriteResult.Failed
            };
        }

        ClipboardWriteResult accepted;
        if (commitLock == null) accepted = Commit();
        else lock (commitLock) accepted = Commit();
        if (accepted != ClipboardWriteResult.Success) return accepted;

        // OLE accepted the object. Esc can close the session, but persistence now
        // belongs to the message-pumping STA that owns the delayed-render object.
        current = data;
        recovery?.Stop();
        pending++;
        try
        {
            onAccepted?.Invoke();
            if (afterAccepted != null) await afterAccepted();
            for (int attempt = 0; attempt < 4; attempt++)
            {
                if (TryPersist(data) is { } finished) return finished;
                if (attempt < 3) await Task.Delay(20);
            }
            return ClipboardWriteResult.Failed;
        }
        finally
        {
            pending--;
            if (ReferenceEquals(current, data)) ScheduleRecovery();
            MaybeShutdown();
        }
    }

    private ClipboardWriteResult? TryPersist(DataObject data)
    {
        if (!ReferenceEquals(current, data)) return ClipboardWriteResult.Failed;
        uint sequence = GetClipboardSequenceNumber();
        int ownership = OleIsCurrentClipboard((IDataObject)data);
        if (ownership == 1)
        {
            current = null;
            return ClipboardWriteResult.Failed;
        }
        if (ownership != 0 || sequence != GetClipboardSequenceNumber() || flush() != 0) return null;
        current = null;
        return ClipboardWriteResult.Success;
    }

    private void ScheduleRecovery()
    {
        recoveryAttempts = 0;
        if (recovery == null)
        {
            recovery = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            recovery.Tick += (_, _) =>
            {
                recoveryAttempts++;
                int limit = Volatile.Read(ref disposed) != 0 ? MaxShutdownRecoveryAttempts : MaxRecoveryAttempts;
                if (current is { } data && TryPersist(data) == null && recoveryAttempts < limit) return;
                if (recoveryAttempts >= limit) current = null;
                recovery.Stop();
                MaybeShutdown();
            };
        }
        recovery.Start();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0 && dispatcher.IsValueCreated) _ = RequestShutdownAsync();
    }

    private async Task RequestShutdownAsync()
    {
        try
        {
            var sta = await dispatcher.Value.ConfigureAwait(false);
            await sta.InvokeAsync(MaybeShutdown).Task.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceInformation("Clipboard STA shutdown settled ({0}).", ex.GetType().Name);
        }
    }

    private void MaybeShutdown()
    {
        if (Volatile.Read(ref disposed) != 0 && pending == 0 && current == null)
            Dispatcher.CurrentDispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormat(string format);

    [DllImport("ole32.dll")]
    private static extern int OleFlushClipboard();
    [DllImport("ole32.dll")]
    private static extern int OleInitialize(nint reserved);
    [DllImport("ole32.dll")]
    private static extern void OleUninitialize();
    [DllImport("ole32.dll")]
    private static extern int OleSetClipboard([MarshalAs(UnmanagedType.Interface)] IDataObject data);
    [DllImport("ole32.dll")]
    private static extern int OleIsCurrentClipboard([MarshalAs(UnmanagedType.Interface)] IDataObject data);
    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();
}
