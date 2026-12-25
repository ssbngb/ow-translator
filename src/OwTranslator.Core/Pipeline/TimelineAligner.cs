using OwTranslator.Core.Models;
using OwTranslator.Core.Parsing;
using static OwTranslator.Core.Pipeline.RowAlignment;

namespace OwTranslator.Core.Pipeline;

/// <summary>The authoritative, ordered history. All changes share the consensus commit lock.</summary>
public sealed class TimelineAligner
{
    public const int Capacity = 40;
    internal sealed record Entry(ChatMessage Message, MatchRow Row, string FirstSpelling)
    {
        public MatchRow Observation { get; set; } = Row;
    }
    internal enum RowKind { New, History, HistoricalExpansion, Restore }
    internal readonly record struct RowDecision(RowKind Kind, long? MatchedSeq = null, long? BeforeSeq = null);
    private readonly List<Entry> history = [];
    private long epoch;
    private long lastSeq;
    private bool ambiguous;

    internal object SyncRoot { get; } = new();
    internal event Action? EpochChanged;

    internal sealed record RecordedEntry(ChatMessage Message, FieldRecording.RecordedRow Row,
        FieldRecording.RecordedRow Observation, string FirstSpelling);
    internal sealed record RecordingState(long LastSeq, RecordedEntry[] Entries);
    internal RecordingState ExportRecordingState()
    {
        lock (SyncRoot) return new(lastSeq, history.Select(e => new RecordedEntry(
            e.Message with { TranslatedText = null }, FieldRecording.RecordedRow.From(e.Row.Value),
            FieldRecording.RecordedRow.From(e.Observation.Value), e.FirstSpelling)).ToArray());
    }
    internal void ImportRecordingState(RecordingState state)
    {
        lock (SyncRoot)
        {
            lastSeq = state.LastSeq;
            history.Clear();
            history.AddRange(state.Entries.Select(e => new Entry(e.Message, new(e.Row.Restore()), e.FirstSpelling)
                { Observation = new(e.Observation.Restore()) }));
        }
    }

    public TimelineAligner(long initialTimelineEpoch = 0) => epoch = initialTimelineEpoch;

    public long TimelineEpoch
    {
        get { lock (SyncRoot) return epoch; }
    }

    public IReadOnlyList<ChatMessage> Messages
    {
        get { lock (SyncRoot) return history.Select(entry => entry.Message).ToArray(); }
    }

    private (long Seq, string Body, int Frames)? weak;
    private long ambiguousEditCount;
    public long AmbiguousEditCount
    {
        get { lock (SyncRoot) return ambiguousEditCount; }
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
            weak = null;
            ambiguousEditCount = 0;
            ambiguous = false;
            EpochChanged?.Invoke();
        }
    }

    internal RowDecision[] AlignRows(IReadOnlyList<ParsedMessage> visible)
    {
        MatchRow[] current = visible.Select(row => new MatchRow(row)).ToArray();
        int[] mapping = Align(history.Select(e => e.Row).ToArray(), history.Select(e => e.Observation).ToArray(),
            current, history.Select(e => e.FirstSpelling).ToArray());
        int matches = mapping.Count(i => i >= 0);
        int last = Array.FindLastIndex(mapping, i => i >= 0);
        // A slow upper row can finish recognition after its lower neighbor. Keep the
        // neighbor if it stayed in place or both rows scrolled up together.
        long? beforeSeq = null;
        if (matches == 1 && last == 1 && current[0].Value.SenderName != null)
        {
            var anchor = history[mapping[1]];
            var previous = anchor.Observation.Value.PlayerRowAnchor;
            var bottom = visible[1].PlayerRowAnchor;
            var top = visible[0].PlayerRowAnchor;
            if (mapping[1] == history.Count - 1 && OcrRowMatch.HasEnoughLetters(anchor.Row.Body) &&
                !top.IsEmpty && !bottom.IsEmpty && !previous.IsEmpty &&
                top.Bottom <= bottom.Top && bottom.Top <= previous.Top + previous.Height * 0.5 &&
                bottom.Top >= previous.Top - previous.Height * 2 && ExactHistoryText(anchor.Row, current[1]))
                beforeSeq = anchor.Message.Seq;
            else
            {
                mapping[1] = -1;
                last = -1;
            }
        }
        ambiguous = history.Count > 0 && visible.Count > 0 && last < 0;
        RowDecision[] decisions = new RowDecision[current.Length];
        for (int j = 0; j < current.Length; j++)
        {
            int i = mapping[j];
            if (i < 0)
            {
                decisions[j] = j == 0 && beforeSeq.HasValue ? new(RowKind.New, BeforeSeq: beforeSeq) :
                    new(j < last ? RowKind.HistoricalExpansion : RowKind.New);
                continue;
            }
            var entry = history[i];
            bool restore = CanRestore(entry, current[j]);
            decisions[j] = new(restore ? RowKind.Restore : RowKind.History, entry.Message.Seq);
            // Keep canonical spelling and original residual identity immutable.
            if (!restore && entry.Row.Value.ClosingBracketResidualAnchor.IsEmpty)
                entry.Observation = PreserveFullRow(entry.Observation, current[j]);
        }
        if (current.Length == 1 && mapping[0] is >= 0 and var index &&
            OcrRowMatch.SamePlayerSlot(history[index].Row.Value, current[0].Value) &&
            history[index].Row.SameSender(current[0]) &&
            history[index].Row.IsVariantOf(current[0], stationary: true) &&
            !string.Equals(history[index].Row.Body, current[0].Body, StringComparison.OrdinalIgnoreCase))
        {
            long seq = history[index].Message.Seq;
            string spelling = current[0].Body;
            int frames = weak is { } old && old.Seq == seq && old.Body == spelling ? old.Frames + 1 : 1;
            weak = (seq, spelling, frames);
            if (frames == 2) ambiguousEditCount++;
        }
        else weak = null;
        return decisions;
    }

    private ChatMessage CreateMessage(long seq, ParsedMessage confirmed, long observedAt)
    {
        // The match row retains its parsed status so it can align in either direction.
        var status = !confirmed.ClosingBracketResidualAnchor.IsEmpty && !confirmed.MayTranslateRemotely
            ? MessageStatus.SkippedLocal : confirmed.Status;
        return new ChatMessage(seq, confirmed.SenderName, confirmed.Body, confirmed.Channel,
            confirmed.SourceLang, observedAt, epoch, status, null)
            { PrimaryLanguage = confirmed.PrimaryLanguage, IsAiContextEligible = confirmed.MayUseAsContext, MayTranslateRemotely = confirmed.MayTranslateRemotely };
    }

    private static bool CanRestore(Entry entry, MatchRow player) =>
        entry.Message is { Status: MessageStatus.SkippedLocal, SenderName: null, MayTranslateRemotely: false } &&
        player.Value is { Status: MessageStatus.Pending, SenderName.Length: > 0, MayTranslateRemotely: true } &&
        entry.Message.Channel == player.Value.Channel && SameResidualAndPlayer(entry.Row, player);

    internal bool ContainsSequence(long seq) => history.Exists(entry => entry.Message.Seq == seq);

    // Called under the same timeline lock as AlignRows and Append.
    internal CommitResult? TryRestore(long seq, ParsedMessage confirmed, string firstSpelling,
        SelfEchoFilter echo, FilterSettings settings)
    {
        int index = history.FindIndex(entry => entry.Message.Seq == seq);
        var row = new MatchRow(confirmed);
        if (index < 0 || !CanRestore(history[index], row)) return null;
        var original = history[index].Message;
        bool hasLaterRows = index < history.Count - 1;
        var message = CreateMessage(seq, confirmed, original.FirstObservedAtMs) with
        {
            RecoveredPosition = original.RecoveredPosition,
            IsAiContextEligible = !hasLaterRows && confirmed.MayUseAsContext
        };
        var result = echo.ApplyCommitted(message, settings, firstSpelling);
        history[index] = new(result.Message, row, firstSpelling);
        return hasLaterRows ? result with { SuppressAutoTargetLangUpdate = true } : result;
    }

    internal CommitResult Append(ParsedMessage confirmed, string firstSpelling, long observedAt,
        SelfEchoFilter echo, FilterSettings settings, long? beforeSeq = null)
    {
        var message = CreateMessage(++lastSeq, confirmed, observedAt);
        if (history.Count == Capacity)
        {
            // Input hints and partial drafts can otherwise evict a still-visible player.
            // Keep bracket residuals eligible for restoration.
            static bool IsLocalHint(ParsedMessage row) =>
                row is { SenderName: null, Status: MessageStatus.SkippedLocal, ClosingBracketResidualAnchor.IsEmpty: true };
            int index = IsLocalHint(confirmed) ? history.FindIndex(e => IsLocalHint(e.Row.Value)) : 0;
            history.RemoveAt(Math.Max(0, index));
        }
        int before = beforeSeq.HasValue ? history.FindIndex(e => e.Message.Seq == beforeSeq) : -1;
        if (before >= 0)
        {
            decimal end = history[before].Message.DisplayOrder.Position;
            decimal start = before == 0 ? end - 1 : history[before - 1].Message.DisplayOrder.Position;
            message = message with { RecoveredPosition = (start + end) / 2, IsAiContextEligible = false };
        }
        var result = echo.ApplyCommitted(message, settings, firstSpelling);
        history.Insert(before >= 0 ? before : history.Count, new(result.Message, new(confirmed), firstSpelling));
        return before >= 0 ? result with { SuppressAutoTargetLangUpdate = true } : result;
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
