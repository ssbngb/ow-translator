using System.Threading.Channels;

namespace OwTranslator.App.Runtime;

internal sealed class UiPublisher
{
    private readonly Channel<Action> notifications = Channel.CreateUnbounded<Action>(
        new UnboundedChannelOptions { SingleReader = true, AllowSynchronousContinuations = false });
    private readonly LatestActions latest;
    private volatile bool stopped;

    internal UiPublisher() => latest = new(Enqueue);
    internal void Enqueue(Action action) => notifications.Writer.TryWrite(action);
    internal void Post(string kind, Action action) => latest.Post(kind, action);

    internal void Stop()
    {
        stopped = true;
        notifications.Writer.TryComplete();
    }

    // Subscribers receive ordered notifications off the WPF thread. Never execute them under a host/pipeline lock.
    internal async Task DeliverNotificationsAsync()
    {
        await foreach (var notify in notifications.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (stopped) return;
            try { notify(); }
            catch (Exception error) { System.Diagnostics.Trace.TraceError("Runtime subscriber failed ({0}).", error.GetType().Name); }
        }
    }
}
