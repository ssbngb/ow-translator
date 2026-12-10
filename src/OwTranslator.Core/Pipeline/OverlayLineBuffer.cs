using OwTranslator.Core.Models;

namespace OwTranslator.Core.Pipeline;

public sealed class OverlayLineBuffer
{
    private readonly SortedList<long, ChatMessage> lines = new();
    private int capacity;

    public OverlayLineBuffer(int maxVisibleLines = 5) => SetCapacity(maxVisibleLines);

    public IReadOnlyList<ChatMessage> Visible
    {
        get { lock (lines) return lines.Values.ToArray(); }
    }

    public void SetCapacity(int maxVisibleLines)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxVisibleLines);
        lock (lines)
        {
            capacity = maxVisibleLines;
            while (lines.Count > capacity) lines.RemoveAt(0);
        }
    }

    public void Add(ChatMessage message)
    {
        if (message.Status != MessageStatus.Translated || string.IsNullOrWhiteSpace(message.TranslatedText)) return;
        lock (lines)
        {
            if (lines.Count == capacity && message.Seq < lines.Keys[0]) return;
            lines[message.Seq] = message;
            if (lines.Count > capacity) lines.RemoveAt(0);
        }
    }

    public void Clear() { lock (lines) lines.Clear(); }
}
