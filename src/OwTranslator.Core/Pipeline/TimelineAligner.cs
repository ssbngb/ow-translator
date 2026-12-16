using OwTranslator.Core.Models;
using OwTranslator.Core.Parsing;
using static OwTranslator.Core.Pipeline.RowAlignment;
using static OwTranslator.Core.Pipeline.HistoryGapDetector;

namespace OwTranslator.Core.Pipeline;

/// <summary>The authoritative, ordered history. All changes share the consensus commit lock.</summary>
public sealed class TimelineAligner
{
    public const int Capacity = 40;
    private const int ObservationWindow = 3;
    private const long IsolatedReplayWindowMs = 3000;
    internal sealed record Entry(ChatMessage Message, MatchRow Row, string FirstSpelling)
    {
        public long? ScrolledOffAtMs { get; set; }
    }
    private sealed record VisibleView(MatchRow[] Rows, int PrefixLength);

    private readonly List<Entry> history = [];
    private readonly Queue<VisibleView> recentViews = new(ObservationWindow);
    private long epoch;
    private long lastSeq;
    private long firstSeqInView;
    private VisibleView? previousView;
    private long previousFirstSeq;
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
            recentViews.Clear();
            previousView = null;
            firstSeqInView = 0;
            ambiguous = false;
            EpochChanged?.Invoke();
        }
    }

    internal int FindNewRows(IReadOnlyList<ParsedMessage> visible, long capturedAtMs,
        out Dictionary<int, long>? restorations)
    {
        restorations = null;
        if (visible.Count == 0)
        {
            // OW2 can hide the chat box and later show the same backlog.
            ambiguous = false;
            return 0;
        }

        var lastView = recentViews.LastOrDefault();
        int historyStart = history.FindIndex(entry => entry.Message.Seq >= firstSeqInView);
        int committedCount = historyStart < 0 ? 0 : history.Count - historyStart;
        MatchRow[] currentRows = visible.Select(row => new MatchRow(row)).ToArray();
        MatchRow[] activeHistory = committedCount == 0 ? [] : history.Skip(historyStart).Select(entry => entry.Row).ToArray();
        int[]? residualMatches = null;
        if (activeHistory.Any(row => !row.Value.ClosingBracketResidualAnchor.IsEmpty) ||
            currentRows.Any(row => !row.Value.ClosingBracketResidualAnchor.IsEmpty))
            residualMatches = FindClosingBracketMatches(activeHistory, currentRows);

        int exactPrefix = 0;
        var best = FindOverlap(activeHistory, MatchesHistory);
        // A previously replayed first line can match the last observation while
        // the rest of its original block is still outside the active history.
        if (best.End == 0 && historyStart > 0)
            best = FindReplayedPrefix();
        if (historyStart > 0 && best.End < visible.Count)
        {
            // A restored chat can span several disjoint views with OCR dropouts or sender jitter.
            // Consume each retained occurrence at most once, leaving repeats below it new.
            int matched = 0, exact = 0, end = 0, previous = -1;
            for (int j = 0; j < currentRows.Length; j++)
            {
                int index = history.FindIndex(previous + 1, entry => MatchesHistoryEntry(entry, currentRows[j]));
                bool isExact = index >= 0;
                if (index < 0 && matched > 0)
                {
                    index = history.FindIndex(previous + 1, entry =>
                    {
                        bool stationary = OcrRowMatch.SameHistorySlot(entry.Row.Value, currentRows[j].Value);
                        return CompatibleColor(entry.Row, currentRows[j]) &&
                            (entry.Row.IsVariantOf(currentRows[j], stationary) ||
                             entry.Row.IsSameBodySenderVariantOf(currentRows[j], stationary));
                    });
                }
                if (matched == 0 && (index < 0 || index >= historyStart)) break;
                if (index < 0) continue;
                previous = index;
                end = j + 1;
                matched++;
                if (isExact) exact++;
            }
            if (matched >= 2 && exact >= 1 && end > best.End && previous >= historyStart)
                best = new(matched, exact, end);
        }
        // An already-confirmed row can scroll away while an earlier row holds up
        // publication. In that case the observed suffix differs from the Seq suffix.
        if (lastView != null)
        {
            var observed = FindOverlap(lastView.Rows, (i, j) => ExactHistoryText(lastView.Rows[i], currentRows[j]));
            if (observed.Length > best.Length) best = observed;
        }
        Alignment exactScroll = default;
        Alignment gappedScroll = default;
        if (TryRecoverPreviousView(currentRows, activeHistory) is { Length: > 0 } recovered)
            Consider(recovered);

        if (best.Length < visible.Count)
        {
            foreach (var view in recentViews.Reverse())
                ConsiderView(view.Rows);
            if (committedCount != 0 && best.Length < visible.Count)
                ConsiderView(activeHistory, residualMatches);
        }
        if (exactScroll.Length != 0 && exactScroll.Exact >= best.Exact && best.Exact < best.Length &&
            exactScroll.End >= exactPrefix && exactScroll.End < best.End)
            best = exactScroll;
        if (gappedScroll.Length != 0 && best.End > best.Length &&
            gappedScroll.End >= exactPrefix && gappedScroll.End < best.End)
            best = gappedScroll;
        if (best.End == 1 && committedCount > 1 && IsIsolatedRepeat())
            best = default;
        if (best.End > 0 && committedCount > 1)
            TrackScrolledRows(best.End);
        if (currentRows.Length == 1 && best.End == 1 && activeHistory.Length > 0 &&
            OcrRowMatch.SamePlayerSlot(activeHistory[^1].Value, currentRows[0].Value) &&
            activeHistory[^1].SameSender(currentRows[0]) &&
            activeHistory[^1].IsVariantOf(currentRows[0], stationary: true) &&
            !string.Equals(activeHistory[^1].Body, currentRows[0].Body, StringComparison.OrdinalIgnoreCase))
        {
            long seq = history[^1].Message.Seq;
            string spelling = currentRows[0].Body;
            int frames = weak is { } old && old.Seq == seq && old.Body == spelling ? old.Frames + 1 : 1;
            weak = (seq, spelling, frames);
            if (frames == 2) ambiguousEditCount++;
        }
        else weak = null;
        ambiguous = committedCount != 0 && best.End == 0;
        if (residualMatches != null)
        {
            for (int j = 0; j < best.End; j++)
            {
                int i = residualMatches[j];
                if (i < 0 || Array.IndexOf(residualMatches, i) != Array.LastIndexOf(residualMatches, i)) continue;
                var entry = history[historyStart + i];
                if (CanRestore(entry, currentRows[j])) (restorations ??= []).Add(j, entry.Message.Seq);
            }
        }
        return best.End;

        bool IsIsolatedRepeat()
        {
            for (int i = history.Count - 1; i >= historyStart; i--)
            {
                var entry = history[i];
                if (!MatchesHistoryEntry(entry, currentRows[0])) continue;
                // A desaturated Unknown-channel match of a previously colored player row is a fading replay, not a fresh repeat.
                if (currentRows[0].Value.Channel == ChatChannel.Unknown && entry.Row.Value.Channel != ChatChannel.Unknown)
                    return false;
                return entry.ScrolledOffAtMs is long since && capturedAtMs - since >= IsolatedReplayWindowMs;
            }
            return false;
        }

        void TrackScrolledRows(int known)
        {
            // Only a later, still visible message proves that an earlier one
            // has scrolled away. Blank frames alone must never age out chat.
            // Count OCR-variant and sender-jitter matches as still visible so a jittering row is never aged out.
            bool laterVisible = false;
            for (int i = history.Count - 1; i >= historyStart; i--)
            {
                var entry = history[i];
                int j = 0;
                while (j < known && !StillVisibleMatch(entry, currentRows[j])) j++;
                if (j < known)
                {
                    entry.ScrolledOffAtMs = null;
                    laterVisible = true;
                }
                else if (laterVisible)
                    entry.ScrolledOffAtMs ??= capturedAtMs;
            }

            static bool StillVisibleMatch(Entry entry, MatchRow current)
            {
                if (MatchesHistoryEntry(entry, current)) return true;
                bool stationary = OcrRowMatch.SameHistorySlot(entry.Row.Value, current.Value);
                return entry.Row.IsVariantOf(current, stationary) ||
                    entry.Row.IsSameBodySenderVariantOf(current, stationary);
            }
        }

        void ConsiderView(MatchRow[] prior, int[]? residuals = null)
        {
            Consider(AlignRecentRows(prior, currentRows, 0, residuals));
            double offset = FindVerticalOffset(prior, currentRows);
            if (offset != 0)
            {
                Consider(AlignRecentRows(prior, currentRows, offset));
                if (offset < 0 && prior.Length > 1 && currentRows.Length > prior.Length &&
                    OcrRowMatch.SameHistorySlot(prior[^1].Value, currentRows[^1].Value))
                {
                    // A shifted first row and an unchanged bottom slot can
                    // bound new messages that fill the gap after a scroll.
                    var shifted = AlignRecentRows(prior, currentRows, offset, allowShiftedTop: true);
                    if (shifted.Length == shifted.Exact && shifted.End == shifted.Length && shifted.Length > gappedScroll.Length)
                        gappedScroll = shifted;
                }
            }

            if (visible.Count <= 1) return;
            // Identical rows can make a scroll anchor non-unique. Check the
            // retained tail at the top, where it lands as the box grows, or at any interior exact match.
            ConsiderTailScroll(0);
            for (int index = 1; index < visible.Count - 1; index++)
                if (index == prior.Length - 1 && visible.Count > prior.Length ||
                    SamePlayerHistoryText(prior[^1], currentRows[index]))
                    ConsiderTailScroll(index);

            void ConsiderTailScroll(int index)
            {
                var current = currentRows[index];
                double scroll = VerticalOffset(prior[^1], current);
                if (scroll >= 0 || !CanAnchorTailScroll(prior[^1], current, currentRows[^1])) return;
                var aligned = AlignRecentRows(prior, currentRows, scroll);
                if (scroll != offset) Consider(aligned);
                // At the old bottom slot a repeat can masquerade as the
                // old tail, while a fuzzy match fills the vacated top slot.
                if (aligned.Length != 0 && aligned.Exact == aligned.Length &&
                    SamePlayerHistoryText(prior[^1], current) &&
                    OcrRowMatch.SameHistorySlot(prior[^1].Value, currentRows[^1].Value) &&
                    (aligned.Exact > exactScroll.Exact || aligned.Exact == exactScroll.Exact && aligned.End < exactScroll.End))
                    exactScroll = aligned;
            }
        }

        void Consider(Alignment aligned)
        {
            if (aligned.End < exactPrefix) return;
            if (aligned.Length > best.Length || aligned.Length == best.Length &&
                (aligned.End < best.End || aligned.End == best.End && aligned.Exact > best.Exact))
                best = aligned;
        }

        bool MatchesHistory(int i, int j)
        {
            Entry entry = history[historyStart + i];
            return MatchesHistoryEntry(entry, currentRows[j]);
        }

        Alignment FindReplayedPrefix()
        {
            // OCR may omit interior rows. Two ordered matches in the same
            // previous view are sufficient, even if they weren't adjacent.
            int longest = 0, bestExact = 0;
            if (previousView != null && currentRows.Length > 1)
            {
                int matched = 0;
                foreach (var row in previousView.Rows)
                {
                    if (!ExactHistoryText(row, currentRows[matched])) continue;
                    if (++matched == currentRows.Length) break;
                }
                if (matched >= 2) longest = bestExact = matched;
            }
            // A disjoint view breaks the old scroll sequence. Only a short
            // transition or multiple consecutive rows still identify a replay.
            for (int i = 0; i < historyStart - longest; i++)
            {
                int length = 0, exact = 0;
                while (length < currentRows.Length && i + length < historyStart)
                {
                    var old = history[i + length];
                    var current = currentRows[length];
                    if (MatchesHistoryEntry(old, current)) { exact++; length++; }
                    else if ((old.Row.IsVariantOf(current, stationary: false) ||
                        old.Row.IsSameBodySenderVariantOf(current, stationary: false)) &&
                        CompatibleColor(old.Row, current)) length++;
                    else break;
                }
                if (exact == 0) continue;
                if (length == 1 && (!CompatibleColor(history[i].Row, currentRows[0]) ||
                    capturedAtMs - history[historyStart].Message.FirstObservedAtMs >= IsolatedReplayWindowMs))
                    continue;
                if (length > longest || length == longest && exact > bestExact)
                {
                    longest = length;
                    bestExact = exact;
                }
                if (longest == currentRows.Length && bestExact == longest) break;
            }
            Alignment result = new(longest, bestExact, longest);
            if (longest < 2 && currentRows.Length >= 2)
            {
                for (int offset = 1; offset <= currentRows.Length - 2; offset++)
                {
                    for (int i = 0; i < historyStart - 1; i++)
                    {
                        int length = 0, exact = 0;
                        while (offset + length < currentRows.Length && i + length < historyStart)
                        {
                            var old = history[i + length];
                            var current = currentRows[offset + length];
                            if (MatchesHistoryEntry(old, current)) { exact++; length++; }
                            else if ((old.Row.IsVariantOf(current, stationary: false) ||
                                old.Row.IsSameBodySenderVariantOf(current, stationary: false)) &&
                                CompatibleColor(old.Row, current)) length++;
                            else break;
                        }
                        if (length >= 2 && exact >= 1 && (length > result.Length || length == result.Length && offset + length < result.End))
                            result = new(length, exact, offset + length);
                    }
                }
            }
            return result;
        }

        Alignment FindOverlap(MatchRow[] prior, Func<int, int, bool> matches)
        {
            int count = prior.Length;
            int preferredOffset = (lastView?.PrefixLength ?? 0) - count;
            for (int length = Math.Min(count, visible.Count); length > 0; length--)
            {
                // A wide view can retain an already observed prefix outside the history.
                if (length >= 2 && length == count && preferredOffset > 0 && preferredOffset <= visible.Count - length &&
                    (prior[0].Value.PlayerRowAnchor.IsEmpty ||
                        OcrRowMatch.SameHistorySlot(prior[0].Value, currentRows[preferredOffset].Value)) &&
                    MatchesSuffix(preferredOffset, 0, length, matches))
                {
                    exactPrefix = preferredOffset + length;
                    return new(length, length, exactPrefix);
                }
                if ((length >= 2 || CompatibleColor(prior[^1], currentRows[0])) &&
                    MatchesSuffix(0, count - length, length, matches))
                    return new(length, length, length);
                // A single interior occurrence ([A] -> [B,A]) could be a genuinely
                // new A. Two ordered rows are needed to anchor a newly revealed crop.
                if (length < 2) break;
                for (int offset = 1; offset <= visible.Count - length; offset++)
                    if (MatchesSuffix(offset, count - length, length, matches))
                        return new(length, length, offset + length);
            }
            return default;
        }
    }

    internal Dictionary<int, long>? FindMissingRows(IReadOnlyList<ParsedMessage> visible, int prefix) =>
        HistoryGapDetector.FindMissingRows(history, visible, prefix);

    internal bool CouldResumeOlderBlock(ParsedMessage message)
    {
        var row = new MatchRow(message);
        if (previousView is { Rows.Length: > 1 } && ExactHistoryText(previousView.Rows[^1], row))
            return true;
        for (int i = 0; i + 1 < history.Count && history[i + 1].Message.Seq < firstSeqInView; i++)
            if (MatchesHistoryEntry(history[i], row)) return true;
        return false;
    }

    private Alignment TryRecoverPreviousView(MatchRow[] visible, MatchRow[] active)
    {
        if (previousView is not { } snapshot || active.Length == 0) return default;
        if (history[0].Message.Seq >= firstSeqInView)
        {
            previousView = null;
            return default;
        }
        var prior = snapshot.Rows;
        for (int length = Math.Min(prior.Length, visible.Length - 1); length > 0; length--)
        {
            if (!ExactHistoryText(active[0], visible[length])) continue;
            if (!MatchesSuffix(0, prior.Length - length, length, (i, j) => ExactHistoryText(prior[i], visible[j])))
                continue;

            int end = length + 1;
            while (end < visible.Length && end - length < active.Length &&
                ExactHistoryText(active[end - length], visible[end])) end++;
            firstSeqInView = previousFirstSeq;
            previousView = null;
            return new(end, end, end);
        }
        return default;
    }

    internal void RememberVisiblePrefix(IReadOnlyList<ParsedMessage> visible, int length, int newViewPublishedCount)
    {
        if (length <= 0) return;
        if (newViewPublishedCount > 0)
        {
            // A confirmed, disjoint view starts a new alignment range. A blank
            // or an unconfirmed observation provides no such evidence.
            previousView = recentViews.LastOrDefault();
            previousFirstSeq = firstSeqInView;
            firstSeqInView = lastSeq - newViewPublishedCount + 1;
            recentViews.Clear();
        }
        int start = Math.Max(0, length - Capacity);
        if (recentViews.Count == ObservationWindow) recentViews.Dequeue();
        recentViews.Enqueue(new(visible.Skip(start).Take(length - start).Select(row => new MatchRow(row)).ToArray(), length));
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

    // Called under the same timeline lock as FindNewRows and Append.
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
            history.RemoveAt(0);
        // Keep OCR matching in visual order. Seq remains the immutable commit ID.
        int before = beforeSeq.HasValue ? history.FindIndex(entry => entry.Message.Seq == beforeSeq) : -1;
        if (before >= 0)
        {
            decimal right = history[before].Message.DisplayOrder.Position;
            decimal left = before > 0 ? history[before - 1].Message.DisplayOrder.Position : right - 1;
            message = message with { RecoveredPosition = (left + right) / 2 };
        }
        var result = echo.ApplyCommitted(message, settings, firstSpelling);
        history.Insert(before < 0 ? history.Count : before, new(result.Message, new(confirmed), firstSpelling));
        return before < 0 ? result : result with { SuppressAutoTargetLangUpdate = true };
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
