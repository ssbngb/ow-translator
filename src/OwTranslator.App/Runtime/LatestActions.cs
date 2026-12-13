namespace OwTranslator.App.Runtime;

// Only replaceable projections use this queue. User actions and acceptance events stay ordered.
internal sealed class LatestActions(Action<Action> schedule)
{
    private readonly Dictionary<string, Action> pending = new();

    internal void Post(string key, Action action)
    {
        lock (pending)
        {
            if (!pending.TryAdd(key, action))
            {
                pending[key] = action;
                return;
            }
        }
        schedule(() =>
        {
            Action current;
            lock (pending)
            {
                current = pending[key];
                pending.Remove(key);
            }
            current();
        });
    }
}
