using System.Diagnostics.CodeAnalysis;

namespace OwTranslator.Core.Translation;

public sealed class LruCache<TKey, TValue> where TKey : notnull
{
    private readonly object sync = new();
    private readonly int capacity;
    private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>> index = [];
    private readonly LinkedList<(TKey Key, TValue Value)> order = [];

    public LruCache(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        this.capacity = capacity;
    }

    public bool TryGet(TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        lock (sync)
        {
            if (!index.TryGetValue(key, out var node))
            {
                value = default;
                return false;
            }
            order.Remove(node);
            order.AddFirst(node);
            value = node.Value.Value;
            return true;
        }
    }

    internal TValue[] Values { get { lock (sync) return order.Select(pair => pair.Value).ToArray(); } }

    public void Set(TKey key, TValue value)
    {
        lock (sync)
        {
            if (index.Remove(key, out var previous)) order.Remove(previous);
            index[key] = order.AddFirst((key, value));
            if (order.Count <= capacity) return;
            index.Remove(order.Last!.Value.Key);
            order.RemoveLast();
        }
    }
}
