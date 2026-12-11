using OwTranslator.Core.Models;
using OwTranslator.Core.Parsing;

namespace OwTranslator.Core.Pipeline;

/// <summary>The authoritative, ordered history. All changes share the consensus commit lock.</summary>
public sealed class TimelineAligner
{
    public const int Capacity = 40;
    private sealed record Entry(ChatMessage Message, string FirstSpelling);

    private readonly List<Entry> history = [];
    private long epoch;
    private long lastSeq;
    private ParsedMessage[] lastVisibleSuffix = [];
    private int lastVisiblePrefixLength;
    private bool ambiguous;

    internal object SyncRoot { get; } = new();
    internal event Action? EpochChanged;

    public TimelineAligner(long initialTimelineEpoch = 0) => epoch = initialTimelineEpoch;

    public long TimelineEpoch
    {
        get { lock (SyncRoot) return epoch; }
    }

    public IReadOnlyList<ChatMessage> Messages
    {
        get { lock (SyncRoot) return history.Select(entry => entry.Message).ToArray(); }
    }

    public bool LastObservationAmbiguous
    {
        get { lock (SyncRoot) return ambiguous; }
    }

    public void Reset(long newTimelineEpoch)
    {
        lock (SyncRoot)
        {
            if (newTimelineEpoch <= epoch)
                throw new ArgumentOutOfRangeException(nameof(newTimelineEpoch), "Timeline epochs must strictly increase.");
            epoch = newTimelineEpoch;
            history.Clear();
            lastVisibleSuffix = [];
            lastVisiblePrefixLength = 0;
            ambiguous = false;
            EpochChanged?.Invoke();
        }
    }

    // Match rows by position, including repeated copies. Only spellings actually
    // observed for a committed row are eligible, so a new near-match stays new.
    internal int FindNewRows(IReadOnlyList<ParsedMessage> visible)
    {
        var committed = FindOverlap(history.Count, MatchesHistory);
        // An already-confirmed row can scroll away while an earlier row holds up
        // publication. In that case the observed suffix differs from the Seq suffix.
        var observed = FindOverlap(lastVisibleSuffix.Length, MatchesLastView);
        int matchedEnd = observed.Length > committed.Length ? observed.End : committed.End;
        ambiguous = history.Count != 0 && visible.Count != 0 && matchedEnd == 0;
        return matchedEnd;

        bool MatchesHistory(int index, ParsedMessage row)
        {
            Entry entry = history[index];
            return entry.Message.SenderName == row.SenderName && entry.Message.Channel == row.Channel &&
                (entry.Message.Body == row.Body || entry.FirstSpelling == row.Body);
        }

        bool MatchesLastView(int index, ParsedMessage row)
        {
            ParsedMessage old = lastVisibleSuffix[index];
            return old.SenderName == row.SenderName && old.Channel == row.Channel && old.Body == row.Body;
        }

        (int Length, int End) FindOverlap(int count, Func<int, ParsedMessage, bool> matches)
        {
            int preferredOffset = lastVisiblePrefixLength - count;
            for (int length = Math.Min(count, visible.Count); length > 0; length--)
            {
                // A wide view can retain an already observed prefix outside the history.
                if (length >= 2 && length == count && preferredOffset > 0 && preferredOffset <= visible.Count - length &&
                    MatchesSuffix(visible, preferredOffset, count - length, length, matches))
                    return (length, preferredOffset + length);
                if (MatchesSuffix(visible, 0, count - length, length, matches)) return (length, length);
                // A single interior occurrence ([A] -> [B,A]) could be a genuinely
                // new A. Two ordered rows are needed to anchor a newly revealed crop.
                if (length < 2) break;
                for (int offset = 1; offset <= visible.Count - length; offset++)
                    if (MatchesSuffix(visible, offset, count - length, length, matches))
                        return (length, offset + length);
            }
            return (0, 0);
        }
    }

    private static bool MatchesSuffix(IReadOnlyList<ParsedMessage> visible, int visibleStart, int priorStart,
        int length, Func<int, ParsedMessage, bool> matches)
    {
        for (int i = 0; i < length; i++)
            if (!matches(priorStart + i, visible[visibleStart + i])) return false;
        return true;
    }

    internal void RememberVisiblePrefix(IReadOnlyList<ParsedMessage> visible, int length)
    {
        lastVisiblePrefixLength = length;
        int start = Math.Max(0, length - Capacity);
        lastVisibleSuffix = visible.Skip(start).Take(length - start).ToArray();
    }

    internal CommitResult Append(ParsedMessage confirmed, string firstSpelling, long observedAt,
        SelfEchoFilter echo, FilterSettings settings)
    {
        var message = new ChatMessage(++lastSeq, confirmed.SenderName, confirmed.Body, confirmed.Channel,
            confirmed.SourceLang, observedAt, epoch, confirmed.Status, null)
            { IsAiContextEligible = confirmed.IsAiContextEligible };
        if (history.Count == Capacity)
            history.RemoveAt(0);
        history.Add(new Entry(message, firstSpelling));
        CommitResult result = echo.ApplyCommitted(message, settings);
        history[^1] = history[^1] with { Message = result.Message };
        return result;
    }

    internal void SetTerminalMessage(ChatMessage message)
    {
        lock (SyncRoot)
        {
            if (epoch != message.TimelineEpoch) return;
            int index = history.FindIndex(entry => entry.Message.Seq == message.Seq);
            if (index >= 0 && history[index].Message.Status == MessageStatus.Pending)
                history[index] = history[index] with { Message = message };
        }
    }
}
