namespace OwTranslator.App.Runtime;

// Tasks retain their own buffers and handles after the caller's wait budget expires.
internal sealed class ShutdownBarrier
{
    private readonly object gate = new();
    private readonly HashSet<Task> active = [];
    private readonly TaskCompletionSource<bool> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task<bool> Completion => completion.Task;

    internal void Track(Task operation)
    {
        if (operation.IsCompletedSuccessfully) return;
        lock (gate) active.Add(operation);
        _ = ObserveAsync(operation);
    }

    private async Task ObserveAsync(Task operation)
    {
        try { await operation.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception) { System.Diagnostics.Trace.TraceWarning("Background operation failed."); }
        finally { lock (gate) active.Remove(operation); }
    }

    internal async Task DrainAsync()
    {
        Task pending;
        lock (gate) pending = Task.WhenAll(active);
        try
        {
            await pending.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            completion.TrySetResult(true);
        }
        catch (OperationCanceledException) { completion.TrySetResult(true); }
        catch (Exception)
        {
            System.Diagnostics.Trace.TraceWarning("Shutdown incomplete.");
            completion.TrySetResult(false);
        }
    }
}
