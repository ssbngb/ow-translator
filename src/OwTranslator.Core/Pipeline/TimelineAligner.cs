using System.Text;
using OwTranslator.Core.Models;
using OwTranslator.Core.Parsing;

namespace OwTranslator.Core.Pipeline;

/// <summary>The authoritative, ordered history. All changes share the consensus commit lock.</summary>
public sealed class TimelineAligner
{
    public const int Capacity = 40;
    private const int ObservationWindow = 3;
    private const long IsolatedReplayWindowMs = 3000;
    private sealed record Entry(ChatMessage Message, MatchRow Row, string FirstSpelling)
    {
        public long? ScrolledOffAtMs { get; set; }
    }
    private sealed record VisibleView(MatchRow[] Rows, int PrefixLength);
    private readonly record struct Alignment(int Length, int Exact, int End);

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
            recentViews.Clear();
            previousView = null;
            firstSeqInView = 0;
            ambiguous = false;
            EpochChanged?.Invoke();
        }
    }

    internal int FindNewRows(IReadOnlyList<ParsedMessage> visible, long capturedAtMs)
    {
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
            residualMatches = FindClosingBracketMatches(activeHistory, currentRows, lastView?.Rows);

        int exactPrefix = 0;
        var best = FindOverlap(activeHistory, MatchesHistory);
        // A previously replayed first line can match the last observation while
        // the rest of its original block is still outside the active history.
        if (best.End == 0 && historyStart > 0)
            best = FindReplayedPrefix();
        if (historyStart > 0 && best.End < visible.Count)
        {
            // A restored chat can span several disjoint views with OCR dropouts.
            // Consume each retained occurrence at most once, leaving repeats below it new.
            int matched = 0, end = 0, previous = -1;
            for (int j = 0; j < currentRows.Length; j++)
            {
                int index = history.FindIndex(previous + 1, entry => MatchesHistoryEntry(entry, currentRows[j]));
                if (matched == 0 && (index < 0 || index >= historyStart)) break;
                if (index < 0) continue;
                previous = index;
                end = j + 1;
                matched++;
            }
            if (matched >= 2 && end > best.End && previous >= historyStart)
                best = new(matched, matched, end);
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
        ambiguous = committedCount != 0 && best.End == 0;
        return best.End;

        bool IsIsolatedRepeat()
        {
            for (int i = history.Count - 1; i >= historyStart; i--)
            {
                var entry = history[i];
                if (!MatchesHistoryEntry(entry, currentRows[0])) continue;
                return entry.ScrolledOffAtMs is long since && capturedAtMs - since >= IsolatedReplayWindowMs;
            }
            return false;
        }

        void TrackScrolledRows(int known)
        {
            // Only a later, still visible message proves that an earlier one
            // has scrolled away. Blank frames alone must never age out chat.
            bool laterVisible = false;
            for (int i = history.Count - 1; i >= historyStart; i--)
            {
                var entry = history[i];
                int j = 0;
                while (j < known && !MatchesHistoryEntry(entry, currentRows[j])) j++;
                if (j < known)
                {
                    entry.ScrolledOffAtMs = null;
                    laterVisible = true;
                }
                else if (laterVisible)
                    entry.ScrolledOffAtMs ??= capturedAtMs;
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
            // retained tail at the top, or where it would land as the box grows.
            ConsiderTailScroll(0);
            if (prior.Length > 1 && visible.Count > prior.Length)
                ConsiderTailScroll(prior.Length - 1);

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
            int longest = 0;
            if (previousView != null && currentRows.Length > 1)
            {
                int matched = 0;
                foreach (var row in previousView.Rows)
                {
                    if (!ExactHistoryText(row, currentRows[matched])) continue;
                    if (++matched == currentRows.Length) break;
                }
                if (matched >= 2) longest = matched;
            }
            // A disjoint view breaks the old scroll sequence. Only a short
            // transition or multiple consecutive rows still identify a replay.
            for (int i = 0; i < historyStart - longest; i++)
            {
                int length = 0;
                while (length < currentRows.Length && i + length < historyStart &&
                    MatchesHistoryEntry(history[i + length], currentRows[length]))
                    length++;
                if (length == 1 && (history[i].Row.Value.Channel != currentRows[0].Value.Channel ||
                    capturedAtMs - history[historyStart].Message.FirstObservedAtMs >= IsolatedReplayWindowMs))
                    continue;
                longest = Math.Max(longest, length);
                if (longest == currentRows.Length) break;
            }
            return new(longest, longest, longest);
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

    // Prefix alignment may bridge rows that OCR missed when both neighbors were
    // committed. Do not treat an unseen player row inside that gap as history.
    internal Dictionary<int, long>? FindMissingRows(IReadOnlyList<ParsedMessage> visible, int prefix)
    {
        if (prefix < 3 || prefix > Capacity) return null;
        Dictionary<int, long>? missing = null;
        int previous = -1;
        int previousIndex = -1;
        for (int i = 0; i < prefix; i++)
        {
            var row = new MatchRow(visible[i]);
            int match = history.FindIndex(previous + 1, entry => MatchesHistoryEntry(entry, row));
            if (match < 0) continue;
            if (previous >= 0)
            {
                for (int j = previousIndex + 1; j < i; j++)
                {
                    if (visible[j].Status != MessageStatus.Pending || visible[j].SenderName == null) continue;
                    var gap = new MatchRow(visible[j]);
                    // Only the unmatched interval between the two anchors can
                    // explain this row. Earlier copies have already been consumed.
                    if (history.FindIndex(previous + 1, match - previous - 1, entry =>
                        MatchesHistoryEntry(entry, gap) || entry.Row.IsVariantOf(gap,
                            OcrRowMatch.SameHistorySlot(entry.Row.Value, gap.Value))) >= 0) continue;
                    (missing ??= []).Add(j, history[match].Message.Seq);
                }
            }
            previous = match;
            previousIndex = i;
        }
        return missing;
    }

    internal bool CouldResumeOlderBlock(ParsedMessage message)
    {
        var row = new MatchRow(message);
        if (previousView is { Rows.Length: > 1 } && ExactHistoryText(previousView.Rows[^1], row))
            return true;
        for (int i = 0; i + 1 < history.Count && history[i + 1].Message.Seq < firstSeqInView; i++)
            if (MatchesHistoryEntry(history[i], row)) return true;
        return false;
    }

    private static bool MatchesHistoryEntry(Entry entry, MatchRow row) =>
        ExactHistoryText(entry.Row, row) ||
        entry.Row.Value.Status == row.Value.Status && entry.Row.Sender == row.Sender &&
        entry.FirstSpelling == row.Value.Body &&
        (entry.Row.Value.Channel == row.Value.Channel || CanIgnoreHistoryColor(entry.Row, row));

    // Only a recognized player prefix supplies an anchor. Color can change
    // between observations of that same chat row.
    private static bool CompatibleColor(MatchRow old, MatchRow current) =>
        old.Value.Channel == current.Value.Channel ||
        OcrRowMatch.IsKnownPlayerChannelAndUnknown(old.Value.Channel, current.Value.Channel);

    private static bool CanIgnoreHistoryColor(MatchRow old, MatchRow current) =>
        !old.Value.PlayerRowAnchor.IsEmpty && !current.Value.PlayerRowAnchor.IsEmpty &&
        old.Value.Channel != ChatChannel.SystemAlert && current.Value.Channel != ChatChannel.SystemAlert;

    private static bool ExactHistoryText(MatchRow old, MatchRow current) =>
        old.Value.Status == current.Value.Status &&
        (OcrRowMatch.Exact(old.Value, current.Value) || SamePlayerHistoryText(old, current));

    private static bool SamePlayerHistoryText(MatchRow old, MatchRow current) =>
        old.Value.Status == current.Value.Status && CanIgnoreHistoryColor(old, current) &&
        (old.Value.SenderName == current.Value.SenderName || old.Sender == current.Sender) &&
        (old.Value.Body == current.Value.Body || old.Body == current.Body);

    private static double FindVerticalOffset(MatchRow[] prior, MatchRow[] visible)
    {
        // A unique unchanged row anchors chat movement or bottom-up growth.
        for (int j = 0; j < visible.Length; j++)
        {
            var current = visible[j];
            if (current.Value.PlayerRowAnchor.IsEmpty) continue;
            int index = -1;
            for (int i = 0; i < prior.Length; i++)
            {
                if (!SamePlayerHistoryText(prior[i], current)) continue;
                if (index >= 0) { index = -1; break; }
                index = i;
            }
            if (index < 0) continue;
            bool unique = true;
            for (int k = 0; k < visible.Length && unique; k++)
                if (k != j && SamePlayerHistoryText(visible[k], current)) unique = false;
            if (!unique) continue;
            double offset = VerticalOffset(prior[index], current);
            if (offset != 0) return offset;
        }
        return 0;
    }

    private static double VerticalOffset(MatchRow old, MatchRow current)
    {
        double offset = current.Value.PlayerRowAnchor.Top - old.Value.PlayerRowAnchor.Top;
        return !OcrRowMatch.SameHistorySlot(old.Value, current.Value) &&
            OcrRowMatch.SameHistorySlot(old.Value, current.Value, offset) ? offset : 0;
    }

    private static bool CanAnchorTailScroll(MatchRow old, MatchRow shifted, MatchRow bottom) =>
        SamePlayerHistoryText(old, shifted) ||
        OcrRowMatch.SameHistorySlot(old.Value, bottom.Value) && old.Sender == shifted.Sender &&
            old.IsVariantOf(shifted, stationary: false);

    private static bool IsUnanchoredLocal(MatchRow row) =>
        row.Value.Status == MessageStatus.SkippedLocal && row.Value.PlayerRowAnchor.IsEmpty;

    private static Alignment AlignRecentRows(MatchRow[] prior, MatchRow[] visible, double yOffset, int[]? residuals = null,
        bool allowShiftedTop = false)
    {
        if (prior.Length == 0) return default;
        // Ordered one-to-one matches can cross an OCR dropout. Prefer the earliest
        // end for equal coverage so an identical copy below the old rows stays new.
        Span<Alignment> alignments = stackalloc Alignment[prior.Length + 1];
        alignments.Clear();
        int anchoredRowCount = 0;
        for (int k = 0; k < visible.Length; k++)
            if (!IsUnanchoredLocal(visible[k])) anchoredRowCount++;
        bool precedingOnlyUnanchored = true;
        Alignment best = default;
        for (int j = 0; j < visible.Length; j++)
        {
            Alignment diagonal = default;
            var current = visible[j];
            bool currentUnanchoredLocal = IsUnanchoredLocal(current);
            bool soleAnchoredRow = anchoredRowCount == 1 && !currentUnanchoredLocal;
            for (int i = 0; i < prior.Length; i++)
            {
                var old = prior[i];
                bool sameSlot = OcrRowMatch.SameHistorySlot(old.Value, current.Value, yOffset);
                bool samePlayerText = SamePlayerHistoryText(old, current);
                bool singleCompatible = CompatibleColor(old, current) && old.Sender == current.Sender;
                bool soleJamoEquivalent = soleAnchoredRow && old.Value.Status == current.Value.Status &&
                    singleCompatible && OcrRowMatch.SameHangulJamoSkeleton(old.Body, current.Body);
                bool residual = residuals != null && residuals[j] == i;
                bool exact = samePlayerText || old.Value.Status == current.Value.Status && OcrRowMatch.Exact(old.Value, current.Value);
                Alignment matched = (exact && (yOffset == 0 || sameSlot) || residual ||
                        sameSlot && old.IsVariantOf(current, yOffset == 0) || soleJamoEquivalent)
                    ? new(diagonal.Length + 1, diagonal.Exact + (exact || residual ? 1 : 0), j + 1)
                    : default;
                diagonal = alignments[i + 1];
                alignments[i + 1] = Stronger(matched, Stronger(diagonal, alignments[i]));
                // A sole surviving player row can come from anywhere in the active view,
                // even when an unanchored Ambiguous/SkippedLocal line sits above it.
                // With multiple player rows, keep the stronger interior-anchor requirement.
                bool anchored = matched.Length >= 2 || residual && precedingOnlyUnanchored ||
                    soleAnchoredRow && singleCompatible && (samePlayerText || soleJamoEquivalent) ||
                    precedingOnlyUnanchored && (yOffset == 0
                        ? singleCompatible && (sameSlot || exact && visible.Length == 1 && i == 0 && current.Value.PlayerRowAnchor.IsEmpty)
                        : sameSlot && (allowShiftedTop && singleCompatible && samePlayerText ||
                            i == prior.Length - 1 && visible.Length > 1 && CanAnchorTailScroll(old, current, visible[^1])));
                if (anchored && (matched.Length > best.Length || matched.Length == best.Length &&
                    (matched.End < best.End || matched.End == best.End && matched.Exact > best.Exact)))
                    best = matched;
            }
            if (!currentUnanchoredLocal) precedingOnlyUnanchored = false;
        }
        return best;

        static Alignment Stronger(Alignment a, Alignment b) =>
            b.Length > a.Length || b.Length == a.Length &&
            (b.Exact > a.Exact || b.Exact == a.Exact && b.End < a.End) ? b : a;
    }

    private static bool MatchesSuffix(int visibleStart, int priorStart, int length, Func<int, int, bool> matches)
    {
        for (int i = 0; i < length; i++)
            if (!matches(priorStart + i, visibleStart + i)) return false;
        return true;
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

    private static int[] FindClosingBracketMatches(MatchRow[] prior, MatchRow[] visible, MatchRow[]? lastView)
    {
        int[] matches = new int[visible.Length];
        Array.Fill(matches, -1);
        for (int j = 0; j < visible.Length; j++)
        {
            var current = visible[j];
            // A nameless history row supplies no identity when the last
            // recognized sender at that slot was a different player.
            if (!current.Value.PlayerRowAnchor.IsEmpty && lastView != null && lastView.Any(old =>
                OcrRowMatch.SameHistorySlot(old.Value, current.Value) && old.Body == current.Body &&
                (old.Sender != current.Sender || !CompatibleColor(old, current)))) continue;
            for (int i = 0; i < prior.Length; i++)
            {
                if (!SameClosingBracketSlot(prior[i], current)) continue;
                if (matches[j] >= 0)
                {
                    matches[j] = -1;
                    break;
                }
                matches[j] = i;
            }
        }
        return matches;

        static bool SameClosingBracketSlot(MatchRow old, MatchRow current)
        {
            var a = old.Value;
            var b = current.Value;
            if (!a.ClosingBracketResidualAnchor.IsEmpty)
                return SameResidualAndPlayer(old, current);
            return !b.ClosingBracketResidualAnchor.IsEmpty && SameResidualAndPlayer(current, old);
        }

        static bool SameResidualAndPlayer(MatchRow residual, MatchRow player) =>
            residual.Value.Status == player.Value.Status && CompatibleColor(residual, player) &&
            OcrRowMatch.SameHistorySlot(residual.Value.ClosingBracketResidualAnchor, player.Value.PlayerRowAnchor) &&
            residual.Body == player.Body;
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

    internal CommitResult Append(ParsedMessage confirmed, string firstSpelling, long observedAt,
        SelfEchoFilter echo, FilterSettings settings, long? beforeSeq = null)
    {
        var message = new ChatMessage(++lastSeq, confirmed.SenderName, confirmed.Body, confirmed.Channel,
            confirmed.SourceLang, observedAt, epoch, confirmed.Status, null)
            { IsAiContextEligible = confirmed.IsAiContextEligible };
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
        var result = echo.ApplyCommitted(message, settings);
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

    private sealed class MatchRow(ParsedMessage row)
    {
        private EditText? senderEdit;
        private EditText? bodyEdit;
        private string? sender;
        private string? body;

        internal ParsedMessage Value { get; } = row;
        internal string? Sender => Value.SenderName is { } name ? sender ??= OcrRowMatch.Normalize(name) : null;
        internal string Body => body ??= OcrRowMatch.Normalize(Value.Body);
        private EditText SenderEdit => senderEdit ??= new(Sender!);
        private EditText BodyEdit
        {
            get
            {
                if (bodyEdit != null) return bodyEdit;
                var trimmed = Body.AsSpan().Trim(" .,!…'\"。、‘’“”");
                return bodyEdit = new(trimmed.Length == Body.Length ? Body : trimmed.ToString());
            }
        }

        internal bool IsVariantOf(MatchRow other, bool stationary)
        {
            if (Value.Status != other.Value.Status || Value.SenderName == null || other.Value.SenderName == null ||
                !CanIgnoreHistoryColor(this, other)) return false;

            var a = BodyEdit;
            var b = other.BodyEdit;
            if (Sender != other.Sender)
                return a.Text == b.Text && SenderEdit.IsOneEditFrom(other.SenderEdit, sender: true);
            return a.Text == b.Text || Value.HasWrappedBody && StartsWithCompleteWords(a.Text, b.Text) ||
                other.Value.HasWrappedBody && StartsWithCompleteWords(b.Text, a.Text) ||
                OcrRowMatch.SameHangulJamoSkeleton(a.Text, b.Text) ||
                stationary && OcrRowMatch.IsStationaryHangulJamoDrop(a.Text, b.Text) ||
                a.IsOneEditFrom(b);
        }

        private static bool StartsWithCompleteWords(string full, string prefix) =>
            prefix.Length != 0 && full.Length > prefix.Length && full[prefix.Length] == ' ' &&
            full.StartsWith(prefix, StringComparison.Ordinal);
    }

    private sealed class EditText(string text)
    {
        private Rune[]? composed;
        private Rune[]? decomposed;
        private bool? enoughLetters;

        internal string Text { get; } = text;
        private Rune[] Composed => composed ??= Text.EnumerateRunes().ToArray();
        private Rune[] Decomposed => decomposed ??= Text.IsNormalized(NormalizationForm.FormD)
            ? Composed : Text.Normalize(NormalizationForm.FormD).EnumerateRunes().ToArray();
        private bool EnoughLetters => enoughLetters ??= OcrRowMatch.HasEnoughLetters(Text);

        internal bool IsOneEditFrom(EditText other, bool sender = false)
        {
            var a = Decomposed;
            var b = other.Decomposed;
            bool shortBodyEdit = !sender && EnoughLetters && other.EnoughLetters;
            if (shortBodyEdit && OcrRowMatch.IsSingleEdit(Composed, other.Composed, letterEdit: true, glyphSwap: true))
                return true;
            int minLength = Math.Min(a.Length, b.Length);
            bool longEnough = minLength >= (sender ? 4 : 8);
            return OcrRowMatch.IsSingleEdit(a, b, longEnough || shortBodyEdit, sender ? longEnough : minLength >= 2);
        }
    }
}

internal static class OcrRowMatch
{
    internal static bool Exact(ParsedMessage first, ParsedMessage second) =>
        first.Channel == second.Channel && SameText(first, second);

    internal static bool SameText(ParsedMessage first, ParsedMessage second) =>
        first.SenderName == second.SenderName && first.Body == second.Body;

    internal static bool IsKnownPlayerChannelAndUnknown(ChatChannel a, ChatChannel b) =>
        a == ChatChannel.Unknown && b is ChatChannel.Team or ChatChannel.All or ChatChannel.Group or ChatChannel.Whisper ||
        b == ChatChannel.Unknown && a is ChatChannel.Team or ChatChannel.All or ChatChannel.Group or ChatChannel.Whisper;

    internal static bool SamePlayerSlot(ParsedMessage first, ParsedMessage second)
    {
        var a = first.PlayerRowAnchor;
        var b = second.PlayerRowAnchor;
        double height = Math.Min(a.Height, b.Height);
        return !a.IsEmpty && !b.IsEmpty && Math.Abs(a.Top - b.Top) <= height * 0.35 &&
            Math.Abs(a.Left - b.Left) <= height * 0.75;
    }

    internal static bool SameHistorySlot(ParsedMessage first, ParsedMessage second, double yOffset = 0) =>
        SameHistorySlot(first.PlayerRowAnchor, second.PlayerRowAnchor, yOffset);

    internal static bool SameHistorySlot(RectD a, RectD b, double yOffset = 0)
    {
        double height = Math.Min(a.Height, b.Height);
        double centerDifference = a.Top + a.Height / 2 + yOffset - (b.Top + b.Height / 2);
        // OCR may include the channel icon in one bounding box.
        return !a.IsEmpty && !b.IsEmpty && Math.Abs(centerDifference) <= height * 0.5 &&
            Math.Abs(a.Left - b.Left) <= height * 1.5;
    }

    internal static string Normalize(string text)
    {
        if (text.Any(c => c is >= '\uff01' and <= '\uff5e'))
            text = string.Create(text.Length, text, static (folded, input) =>
            {
                for (int i = 0; i < input.Length; i++)
                    folded[i] = input[i] is >= '\uff01' and <= '\uff5e' ? (char)(input[i] - 0xfee0) : input[i];
            });
        return string.Join(' ', text.Normalize().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    // For new candidates, compare individual Hangul Jamo and keep digits and punctuation distinct.
    internal static bool IsOneLetterEdit(string first, string second)
    {
        Rune[] a = first.Normalize(NormalizationForm.FormD).EnumerateRunes().ToArray();
        Rune[] b = second.Normalize(NormalizationForm.FormD).EnumerateRunes().ToArray();
        return IsSingleEdit(a, b, Math.Min(a.Length, b.Length) >= 8, glyphSwap: false);
    }

    internal static bool IsSingleEdit(Rune[] a, Rune[] b, bool letterEdit, bool glyphSwap)
    {
        if (a.AsSpan().SequenceEqual(b)) return true;
        if ((!letterEdit && !glyphSwap) || Math.Abs(a.Length - b.Length) > 1) return false;
        if (a.Length > b.Length) (a, b) = (b, a);
        int i = 0;
        while (i < a.Length && a[i] == b[i]) i++;
        if (a.Length < b.Length) return letterEdit && Rune.IsLetter(b[i]) && a.AsSpan(i).SequenceEqual(b.AsSpan(i + 1));
        return (letterEdit && Rune.IsLetter(a[i]) && Rune.IsLetter(b[i]) || glyphSwap && AreSimilarGlyphs(a[i], b[i])) &&
            a.AsSpan(i + 1).SequenceEqual(b.AsSpan(i + 1));
    }

    internal static bool HasEnoughLetters(string text)
    {
        int letters = 0, cjk = 0;
        foreach (Rune rune in text.EnumerateRunes())
        {
            int c = rune.Value;
            if (LanguageDetector.IsHan(c) || LanguageDetector.IsKana(c) || LanguageDetector.IsHangul(c)) cjk++;
            if (Rune.IsLetter(rune)) letters++;
        }
        return letters >= 5 || cjk >= 3;
    }

    private static bool AreSimilarGlyphs(Rune a, Rune b) =>
        a.Value is '0' or 'O' or 'o' && b.Value is '0' or 'O' or 'o' ||
        a.Value is '1' or 'I' or 'l' && b.Value is '1' or 'I' or 'l';

    internal static bool SameHangulJamoSkeleton(string first, string second)
    {
        Span<int> a = stackalloc int[16];
        Span<int> b = stackalloc int[16];
        return TryFoldHangulConsonants(first, a, out int countA) &&
            TryFoldHangulConsonants(second, b, out int countB) &&
            countA >= 2 && countA == countB && a[..countA].SequenceEqual(b[..countB]);
    }

    internal static bool IsStationaryHangulJamoDrop(string first, string second)
    {
        Span<int> a = stackalloc int[16];
        Span<int> b = stackalloc int[16];
        if (!TryFoldHangulConsonants(first, a, out int countA) ||
            !TryFoldHangulConsonants(second, b, out int countB) ||
            Math.Min(countA, countB) < 1 || Math.Abs(countA - countB) != 1)
            return false;
        var shorter = countA < countB ? a[..countA] : b[..countB];
        var longer = countA < countB ? b[..countB] : a[..countA];
        return longer[..shorter.Length].SequenceEqual(shorter) || longer[1..].SequenceEqual(shorter);
    }

    private static bool TryFoldHangulConsonants(string text, Span<int> buffer, out int count)
    {
        count = 0;
        if (string.IsNullOrEmpty(text)) return false;
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (count >= buffer.Length || !TryFoldBareHangulConsonant(rune.Value, out int choseong))
                return false;
            buffer[count++] = choseong;
        }
        return count > 0;
    }

    private static bool TryFoldBareHangulConsonant(int cp, out int choseong)
    {
        if (cp is >= 0x1100 and <= 0x1112)
        {
            choseong = cp - 0x1100;
            return true;
        }
        if (cp is >= 0xAC00 and <= 0xD7A3)
        {
            int offset = cp - 0xAC00;
            // Open neutral-vowel 'ㅡ' syllables (e.g., 즈/스/그) are common OCR reads for bare jamo (ㅈ/ㅅ/ㄱ).
            if ((offset % 588) / 28 == 18 && offset % 28 == 0)
            {
                choseong = offset / 588;
                return true;
            }
            choseong = -1;
            return false;
        }
        choseong = cp switch
        {
            0x3131 => 0, 0x3132 => 1, 0x3134 => 2, 0x3137 => 3, 0x3138 => 4,
            0x3139 => 5, 0x3141 => 6, 0x3142 => 7, 0x3143 => 8, 0x3145 => 9,
            0x3146 => 10, 0x3147 => 11, 0x3148 => 12, 0x3149 => 13, 0x314A => 14,
            0x314B => 15, 0x314C => 16, 0x314D => 17, 0x314E => 18,
            _ => -1
        };
        return choseong >= 0;
    }
}
