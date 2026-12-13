using OwTranslator.Core.Models;
using OwTranslator.Ocr;
using OwTranslator.Ocr.Capture;

namespace OwTranslator.App.Runtime;

// Start, Stop and engine leases are serialized by the host lock.
internal sealed class MonitoringSession(object sync, TimeProvider clock, TimeSpan interval)
{
    private CancellationTokenSource? current;
    private readonly HashSet<IOcrEngine> engines = new(ReferenceEqualityComparer.Instance);
    internal bool Running => current != null;
    internal bool IsBusy(IOcrEngine engine) => engines.Contains(engine);
    internal bool TryAcquire(IOcrEngine engine) => engines.Add(engine);
    internal void Release(IOcrEngine engine) => engines.Remove(engine);

    internal Task Start(Func<Action?> tick, Action? stopped = null)
    {
        var run = current = new CancellationTokenSource();
        return Task.Run(async () =>
        {
            try
            {
                using var timer = new PeriodicTimer(interval, clock);
                do
                {
                    Action? after;
                    lock (sync)
                    {
                        if (run != current) return;
                        after = tick();
                    }
                    after?.Invoke();
                } while (await timer.WaitForNextTickAsync(run.Token).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (run.IsCancellationRequested) { }
            finally
            {
                lock (sync)
                {
                    run.Dispose();
                    if (run == current)
                    {
                        current = null;
                        stopped?.Invoke();
                    }
                }
            }
        });
    }

    internal void Stop()
    {
        current?.Cancel();
        current = null;
    }

    internal static (MonitoringState State, CaptureStatus? Block) Decide(bool demo, GameWindowInfo? game,
        CaptureAnchor? anchor, bool replyBlocked, ForegroundState foreground)
    {
        var state = !demo && game == null ? MonitoringState.WaitingForGame :
            anchor == null ? MonitoringState.WaitingForSelection : MonitoringState.Monitoring;
        CaptureStatus? block = !demo && game?.IsMinimized == true ? CaptureStatus.GameMinimized :
            replyBlocked ? CaptureStatus.ReplyBarIntersects :
            !demo && foreground == ForegroundState.ExternalForeground ? CaptureStatus.ExternalForeground : null;
        return (state, block);
    }
}
