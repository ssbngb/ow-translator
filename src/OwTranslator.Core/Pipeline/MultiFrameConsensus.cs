using OwTranslator.Core.Models;
using OwTranslator.Core.Parsing;

namespace OwTranslator.Core.Pipeline;

/// <summary>Call BeginFrame before dispatching OCR, then CompleteFrame or CancelFrame with that same frame.</summary>
public sealed class MultiFrameConsensus
{
    private const long ConfirmationDeadlineMs = 450;
    private sealed record Candidate(ParsedMessage Evidence, long FirstObservedAtMs, long CaptureGeneration, long TimelineEpoch,
        ParsedMessage? Confirmed = null, FilterSettings? ConfirmationSettings = null, int? VisibleIndex = null,
        long? ReplayCheckAtMs = null, long? BeforeSeq = null, long? RetryReadyAtMs = null,
        long? BlockedSince = null, string? Alternate = null)
    {
        internal EvidenceKey Key { get; } = new(Evidence.Body);
    }

    private sealed class EvidenceKey(string body)
    {
        private string? normalized;
        private System.Text.Rune[]? decomposed;
        internal string Normalized => normalized ??= OcrRowMatch.NormalizeForMatch(body);
        private System.Text.Rune[] Runes => decomposed ??=
            body.Normalize(System.Text.NormalizationForm.FormD).EnumerateRunes().ToArray();

        internal bool Near(EvidenceKey other) => OcrRowMatch.IsSingleEdit(Runes, other.Runes,
            Math.Min(Runes.Length, other.Runes.Length) >= 8, glyphSwap: false);
    }

    private readonly Func<long> clock;
    private long generation;
    private long? lastCapturedAt;
    private CaptureFrame? inFlight;
    private bool retryingExpiredFrame;
    private List<Candidate> pending = [];
    private ParsedMessage[]? deferredObservation;
    internal bool ConfirmationExpired { get; private set; }

    public MultiFrameConsensus(Func<long>? clock = null, long initialTimelineEpoch = 0, long initialCaptureGeneration = 0)
    {
        this.clock = clock ?? (() => Environment.TickCount64);
        generation = initialCaptureGeneration;
        Timeline = new TimelineAligner(initialTimelineEpoch);
        Timeline.EpochChanged += () =>
        {
            SelfEchoFilter.Reset();
            OnCaptureGenerationChanged();
        };
    }

    public TimelineAligner Timeline { get; }
    public SelfEchoFilter SelfEchoFilter { get; } = new();
    public long CaptureGeneration
    {
        get { lock (Timeline.SyncRoot) return generation; }
    }

    public bool HasPendingCandidates
    {
        get
        {
            lock (Timeline.SyncRoot)
            {
                ExpireUnreservedCandidates();
                return pending.Count > 0;
            }
        }
    }

    public void Reset(long newTimelineEpoch) => Timeline.Reset(newTimelineEpoch);

    public void OnCaptureGenerationChanged()
    {
        lock (Timeline.SyncRoot)
        {
            generation++;
            inFlight = null;
            lastCapturedAt = null;
            pending.Clear();
            ConfirmationExpired = false;
            deferredObservation = null;
        }
    }

    public bool BeginFrame(CaptureFrame frame)
    {
        lock (Timeline.SyncRoot)
        {
            if (inFlight != null || !IsCurrent(frame) || frame.CapturedAtMs <= lastCapturedAt)
                return false;
            ExpireUnreservedCandidates();
            retryingExpiredFrame = ConfirmationExpired;
            ConfirmationExpired = false;
            lastCapturedAt = frame.CapturedAtMs;
            inFlight = frame;
            return true;
        }
    }

    public IReadOnlyList<CommitResult> CheckDeadline(FilterSettings? settings = null)
    {
        lock (Timeline.SyncRoot)
        {
            if (inFlight != null) return [];
            ExpireUnreservedCandidates();
            return PublishDeferred(settings);
        }
    }

    private void ExpireUnreservedCandidates()
    {
        if (inFlight != null || pending.Count == 0)
            return;
        long now = clock();
        if (pending.RemoveAll(candidate => candidate.Confirmed == null &&
            now - (candidate.ReplayCheckAtMs ?? candidate.RetryReadyAtMs ?? candidate.FirstObservedAtMs) >= ConfirmationDeadlineMs) > 0)
            ConfirmationExpired = true;
    }

    public IReadOnlyList<CommitResult> CancelFrame(CaptureFrame frame, FilterSettings? settings = null)
    {
        lock (Timeline.SyncRoot)
        {
            if (!ReferenceEquals(inFlight, frame)) return [];
            inFlight = null;
            pending.RemoveAll(candidate => candidate.Confirmed == null);
            return PublishDeferred(settings);
        }
    }

    public IReadOnlyList<CommitResult> CompleteFrame(CaptureFrame frame, IReadOnlyList<ParsedMessage> visible,
        FilterSettings settings)
    {
        lock (Timeline.SyncRoot)
        {
            if (!ReferenceEquals(frame, inFlight) || !IsCurrent(frame))
                return [];
            inFlight = null;
            int known = Timeline.FindNewRows(visible, frame.CapturedAtMs);
            var missing = Timeline.FindMissingRows(visible, known);
            int previousIndex = 0;
            int firstUnmatched = missing?.Keys.Min() ?? known;
            // Slow OCR can consume the whole confirmation window. For the retry,
            // start its confirmation clock on return while retaining the capture age.
            long? retryReady = retryingExpiredFrame ? clock() : null;
            List<Candidate> next = [];
            for (int i = firstUnmatched; i < visible.Count; i++)
            {
                if (i < known && missing?.ContainsKey(i) != true) continue;
                ParsedMessage row = visible[i];
                int match = FindEvidence(row, previousIndex, visible);
                if (match < 0) continue;
                AddBetweenAnchors(match, i);
                Candidate candidate = pending[match];
                if (candidate.Confirmed == null && candidate.Evidence.Body != row.Body &&
                    OcrRowMatch.SameHangulJamoSkeleton(candidate.Evidence.Body, row.Body) &&
                    candidate.Alternate != row.Body)
                {
                    next.Add(candidate with { Alternate = row.Body, RetryReadyAtMs = frame.CapturedAtMs });
                    previousIndex = match + 1;
                    firstUnmatched = i + 1;
                    continue;
                }
                // Give a gradually returning block one more frame to reveal its second row.
                if (visible.Count == 1 && candidate.Confirmed == null && candidate.ReplayCheckAtMs == null &&
                    Timeline.CouldResumeOlderBlock(row))
                {
                    next.Add(candidate with { ReplayCheckAtMs = frame.CapturedAtMs });
                    previousIndex = match + 1;
                    firstUnmatched = i + 1;
                    continue;
                }
                next.Add(candidate with
                {
                    Confirmed = candidate.Confirmed ?? Confirm(row, candidate.Evidence),
                    ConfirmationSettings = settings,
                    VisibleIndex = i,
                    BeforeSeq = i < known ? missing![i] : null
                });
                previousIndex = match + 1;
                firstUnmatched = i + 1;
            }
            AddBetweenAnchors(pending.Count, visible.Count);
            pending = next;
            var results = PublishConfirmedPrefix(settings, out int lastPublishedEnd);
            bool hasAnchoredNewView = results.Any(c =>
                c.Message.Status != MessageStatus.SkippedLocal || !string.IsNullOrEmpty(c.Message.SenderName));
            Timeline.RememberVisiblePrefix(visible, Math.Max(known, lastPublishedEnd),
                known == 0 && hasAnchoredNewView ? results.Count : 0);
            deferredObservation = pending.Any(c => c.Confirmed != null) ? visible.ToArray() : null;
            return results;

            // Preserve previously confirmed rows that scrolled away while an
            // earlier row was pending. New evidence follows them up to the next
            // shared anchor. Unconfirmed rows missing in this frame disappear.
            void AddBetweenAnchors(int priorEnd, int currentEnd)
            {
                for (int j = previousIndex; j < priorEnd; j++)
                    if (pending[j].Confirmed != null)
                        next.Add(pending[j] with { VisibleIndex = null });
                for (int j = firstUnmatched; j < currentEnd; j++)
                    if (j >= known || missing?.ContainsKey(j) == true)
                        next.Add(new(visible[j], frame.CapturedAtMs, frame.CaptureGeneration, frame.TimelineEpoch,
                            RetryReadyAtMs: retryReady));
            }
        }
    }

    private IReadOnlyList<CommitResult> PublishDeferred(FilterSettings? settings)
    {
        var results = PublishConfirmedPrefix(settings, out int lastPublishedEnd);
        if (lastPublishedEnd > 0 && deferredObservation != null)
            Timeline.RememberVisiblePrefix(deferredObservation, lastPublishedEnd,
                Timeline.LastObservationAmbiguous ? results.Count : 0);
        if (pending.Count == 0) deferredObservation = null;
        return results;
    }

    private List<CommitResult> PublishConfirmedPrefix(FilterSettings? settings, out int lastPublishedEnd)
    {
        lastPublishedEnd = 0;
        List<CommitResult> results = [];
        // Only a completed or cancelled frame may retire a blocker. Never steal an in-flight confirmation.
        int blocked = pending.FindIndex(c => c.Confirmed == null);
        if (blocked >= 0)
        {
            long now = clock();
            int releaseThrough = -1;
            for (int i = blocked + 1; i < pending.Count; i++)
            {
                var item = pending[i];
                if (item.Confirmed == null) continue;
                long since = item.BlockedSince ?? now;
                if (item.BlockedSince == null) pending[i] = item with { BlockedSince = since };
                if (now - since >= ConfirmationDeadlineMs) releaseThrough = i;
            }
            for (int i = releaseThrough - 1; i >= blocked; i--)
                if (pending[i].Confirmed == null) pending.RemoveAt(i);
        }
        int count = 0;
        foreach (Candidate candidate in pending)
        {
            if (candidate.Confirmed is not { } row) break;
            count++;
            if (candidate.CaptureGeneration != generation || candidate.TimelineEpoch != Timeline.TimelineEpoch)
                continue;
            results.Add(Timeline.Append(row, candidate.Evidence.Body, candidate.FirstObservedAtMs,
                SelfEchoFilter, settings ?? candidate.ConfirmationSettings!, candidate.BeforeSeq));
            if (candidate.VisibleIndex is int index) lastPublishedEnd = index + 1;
        }
        pending.RemoveRange(0, count);
        return results;
    }

    private bool IsCurrent(CaptureFrame frame) =>
        frame.CaptureGeneration == generation && frame.TimelineEpoch == Timeline.TimelineEpoch;

    private static ParsedMessage Confirm(ParsedMessage row, ParsedMessage earlier)
    {
        string? sender = SelectConfirmedSender(row.SenderName, earlier.SenderName);
        var channel = row.Channel == earlier.Channel
            ? row.Channel
            : row.Channel == ChatChannel.Unknown ? earlier.Channel
            : row.Channel == ChatChannel.SystemAlert && earlier.Channel == ChatChannel.All ? earlier.Channel
            : row.Channel;
        bool sameChannel = row.Channel == earlier.Channel;
        if (sameChannel && sender == row.SenderName) return row;
        return row with
        {
            SenderName = sender,
            Channel = channel,
            IsAiContextEligible = sameChannel && row.IsAiContextEligible
        };
    }

    private static string? SelectConfirmedSender(string? current, string? earlier)
    {
        if (current == earlier || string.IsNullOrEmpty(earlier)) return current;
        if (string.IsNullOrEmpty(current)) return earlier;
        int currentGarbage = CountSenderGarbage(current);
        int earlierGarbage = CountSenderGarbage(earlier);
        if (earlierGarbage != currentGarbage)
            return earlierGarbage < currentGarbage ? earlier : current;
        // When OCR oscillates between an East Asian sender name (e.g. "てんい") and an ASCII Latin
        // misread ("Thl") at the same slot with the same body, prefer the East Asian reading.
        bool currentEastAsian = OcrRowMatch.HasEastAsianScript(current);
        bool earlierEastAsian = OcrRowMatch.HasEastAsianScript(earlier);
        if (earlierEastAsian != currentEastAsian)
            return earlierEastAsian ? earlier : current;
        // Prefer the reading without phantom CJK OCR spaces (e.g. "てんい" over "てん い").
        int currentExtraSpaces = current.Length - OcrRowMatch.NormalizeSender(current).Length;
        int earlierExtraSpaces = earlier.Length - OcrRowMatch.NormalizeSender(earlier).Length;
        return earlierExtraSpaces < currentExtraSpaces ? earlier : current;
    }

    private static int CountSenderGarbage(string text)
    {
        int count = 0;
        foreach (var rune in text.EnumerateRunes())
            if (rune.Value is '\\' or '`' or '{' or '}' or '|' or '§' or '¦' or '¬' or 0xFFFD)
                count++;
        return count;
    }

    private static bool AreChannelsCompatible(ParsedMessage a, ParsedMessage b) =>
        a.Channel == b.Channel ||
        OcrRowMatch.IsKnownPlayerChannelAndUnknown(a.Channel, b.Channel) ||
        !a.PlayerRowAnchor.IsEmpty && !b.PlayerRowAnchor.IsEmpty &&
        (a.Channel == ChatChannel.All && b.Channel == ChatChannel.SystemAlert ||
         a.Channel == ChatChannel.SystemAlert && b.Channel == ChatChannel.All);

    private static bool SameNormalizedSender(string? a, string? b)
    {
        if (a == b) return true;
        if (a == null || b == null) return false;
        return string.Equals(OcrRowMatch.NormalizeSender(a), OcrRowMatch.NormalizeSender(b), StringComparison.OrdinalIgnoreCase);
    }

    private int FindEvidence(ParsedMessage row, int start, IReadOnlyList<ParsedMessage> visible)
    {
        int sameSlotMatch = -1, nearMatch = -1, senderJitterMatch = -1;
        var key = new EvidenceKey(row.Body);
        for (int i = start; i < pending.Count; i++)
        {
            ParsedMessage earlier = pending[i].Evidence;
            if (earlier.Status != row.Status) continue;
            var confirmed = pending[i].Confirmed;
            bool sameSender = SameNormalizedSender(earlier.SenderName, row.SenderName) ||
                confirmed != null && SameNormalizedSender(confirmed.SenderName, row.SenderName);
            bool channelCompat = AreChannelsCompatible(earlier, row) ||
                confirmed != null && AreChannelsCompatible(confirmed, row);
            if (!sameSender)
            {
                if (senderJitterMatch < 0 &&
                    earlier.SenderName != null && row.SenderName != null &&
                    channelCompat &&
                    (OcrRowMatch.SamePlayerSlot(earlier, row) || confirmed != null && OcrRowMatch.SamePlayerSlot(confirmed, row)) &&
                    (string.Equals(pending[i].Key.Normalized, key.Normalized, StringComparison.OrdinalIgnoreCase) ||
                     confirmed == null && pending[i].Key.Near(key)) &&
                    visible.Count(other => string.Equals(OcrRowMatch.NormalizeForMatch(other.Body), key.Normalized, StringComparison.OrdinalIgnoreCase)) == 1 &&
                    pending.Count(other => string.Equals(other.Key.Normalized, pending[i].Key.Normalized, StringComparison.OrdinalIgnoreCase)) == 1)
                    senderJitterMatch = i;
                continue;
            }
            if (OcrRowMatch.Exact(earlier, row) || confirmed != null && OcrRowMatch.Exact(confirmed, row)) return i;
            if (earlier.Channel == row.Channel && confirmed == null && nearMatch < 0 &&
                OcrRowMatch.SamePlayerSlot(earlier, row) && OcrRowMatch.SameHangulJamoSkeleton(earlier.Body, row.Body))
                nearMatch = i;
            if (sameSlotMatch < 0 && channelCompat && (OcrRowMatch.SamePlayerSlot(earlier, row) ||
                confirmed != null && OcrRowMatch.SamePlayerSlot(confirmed, row) ||
                OcrRowMatch.SameHistorySlot(earlier, row) &&
                visible.Count(other => SameNormalizedSender(other.SenderName, row.SenderName) &&
                    string.Equals(OcrRowMatch.NormalizeForMatch(other.Body), key.Normalized, StringComparison.OrdinalIgnoreCase)) == 1 &&
                pending.Count(other => SameNormalizedSender(other.Evidence.SenderName, earlier.SenderName) &&
                    string.Equals(other.Key.Normalized, pending[i].Key.Normalized, StringComparison.OrdinalIgnoreCase)) == 1) &&
                string.Equals(pending[i].Key.Normalized, key.Normalized, StringComparison.OrdinalIgnoreCase)) sameSlotMatch = i;
            if (earlier.Channel == row.Channel && confirmed == null && nearMatch < 0 &&
                pending[i].Key.Near(key)) nearMatch = i;
        }
        return sameSlotMatch >= 0 ? sameSlotMatch : nearMatch >= 0 ? nearMatch : senderJitterMatch;
    }
}
