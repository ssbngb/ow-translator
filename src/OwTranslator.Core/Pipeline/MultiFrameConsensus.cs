using OwTranslator.Core.Models;
using OwTranslator.Core.Parsing;

namespace OwTranslator.Core.Pipeline;

/// <summary>Call BeginFrame before dispatching OCR, then CompleteFrame or CancelFrame with that same frame.</summary>
public sealed class MultiFrameConsensus
{
    private const long ConfirmationDeadlineMs = 450;
    private sealed record Restoration(long Epoch, long Generation, long Seq, string Sender, string Body, long ReadyAtMs);
    private sealed record Candidate(ParsedMessage Evidence, long FirstObservedAtMs, long CaptureGeneration, long TimelineEpoch,
        ParsedMessage? Confirmed = null, FilterSettings? ConfirmationSettings = null,
        long? RetryReadyAtMs = null,
        long? BlockedSince = null, string? Alternate = null, long? BeforeSeq = null)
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
    private List<Restoration> restorations = [];
    internal bool ConfirmationExpired { get; private set; }
    internal FieldRecording? Recording { get; set; }
    private FieldRecording? Trace => Recording is { Active: true } trace ? trace : null;

    internal sealed record RecordedCandidate(FieldRecording.RecordedRow Evidence, long FirstObservedAtMs,
        long CaptureGeneration, long TimelineEpoch, FieldRecording.RecordedRow? Confirmed,
        FilterSettings? ConfirmationSettings, long? RetryReadyAtMs, long? BlockedSince, string? Alternate, long? BeforeSeq = null);
    internal sealed record RecordedRestoration(long Epoch, long Generation, long Seq, string Sender, string Body, long ReadyAtMs);
    internal sealed record RecordingState(TimelineAligner.RecordingState Timeline, long? LastCapturedAt,
        bool ConfirmationExpired, bool RetryingExpiredFrame, RecordedCandidate[] Pending, RecordedRestoration[] Restorations);
    internal RecordingState ExportRecordingState()
    {
        lock (Timeline.SyncRoot) return new(Timeline.ExportRecordingState(), lastCapturedAt,
            ConfirmationExpired, retryingExpiredFrame, pending.Select(c => new RecordedCandidate(
                FieldRecording.RecordedRow.From(c.Evidence), c.FirstObservedAtMs, c.CaptureGeneration, c.TimelineEpoch,
                c.Confirmed == null ? null : FieldRecording.RecordedRow.From(c.Confirmed),
                c.ConfirmationSettings is { } filters ? filters with { DisplayName = null } : null,
                c.RetryReadyAtMs, c.BlockedSince, c.Alternate, c.BeforeSeq)).ToArray(),
            restorations.Select(r => new RecordedRestoration(r.Epoch, r.Generation, r.Seq, r.Sender, r.Body, r.ReadyAtMs)).ToArray());
    }
    internal void ImportRecordingState(RecordingState state)
    {
        lock (Timeline.SyncRoot)
        {
            Timeline.ImportRecordingState(state.Timeline);
            lastCapturedAt = state.LastCapturedAt;
            ConfirmationExpired = state.ConfirmationExpired;
            retryingExpiredFrame = state.RetryingExpiredFrame;
            pending = state.Pending.Select(c => new Candidate(c.Evidence.Restore(), c.FirstObservedAtMs,
                c.CaptureGeneration, c.TimelineEpoch, c.Confirmed?.Restore(), c.ConfirmationSettings,
                c.RetryReadyAtMs, c.BlockedSince, c.Alternate, c.BeforeSeq)).ToList();
            restorations = state.Restorations.Select(r => new Restoration(r.Epoch, r.Generation, r.Seq,
                r.Sender, r.Body, r.ReadyAtMs)).ToList();
        }
    }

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
    internal bool HasFrameInFlight { get { lock (Timeline.SyncRoot) return inFlight != null; } }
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
                return pending.Count > 0 || restorations.Count > 0;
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
            restorations.Clear();
            ConfirmationExpired = false;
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
        if (inFlight != null || pending.Count == 0 && restorations.Count == 0)
            return;
        long now = clock();
        int before = pending.Count + restorations.Count;
        if (restorations.RemoveAll(item => now - item.ReadyAtMs >= ConfirmationDeadlineMs) > 0)
            ConfirmationExpired = true;
        if (pending.RemoveAll(candidate => candidate.Confirmed == null &&
            now - (candidate.RetryReadyAtMs ?? candidate.FirstObservedAtMs) >= ConfirmationDeadlineMs) > 0)
            ConfirmationExpired = true;
        if (before != pending.Count + restorations.Count)
            Trace?.Write("expired", new { count = before - pending.Count - restorations.Count });
    }

    public IReadOnlyList<CommitResult> CancelFrame(CaptureFrame frame, FilterSettings? settings = null)
    {
        lock (Timeline.SyncRoot)
        {
            if (!ReferenceEquals(inFlight, frame)) return [];
            Trace?.Write("cancel", new { frame.CapturedAtMs });
            inFlight = null;
            pending.RemoveAll(candidate => candidate.Confirmed == null);
            restorations.Clear();
            return PublishDeferred(settings);
        }
    }

    internal readonly record struct FrameActivity(bool LostUnconfirmed, bool HasCandidates, bool NewPlayer);

    public IReadOnlyList<CommitResult> CompleteFrame(CaptureFrame frame, IReadOnlyList<ParsedMessage> visible,
        FilterSettings settings) => CompleteFrame(frame, visible, settings, out _);

    internal IReadOnlyList<CommitResult> CompleteFrame(CaptureFrame frame, IReadOnlyList<ParsedMessage> visible,
        FilterSettings settings, out FrameActivity activity)
    {
        lock (Timeline.SyncRoot)
        {
            activity = default;
            if (!ReferenceEquals(frame, inFlight) || !IsCurrent(frame))
                return [];
            inFlight = null;
            visible = ResolveMapContext(visible);
            var decisions = Timeline.AlignRows(visible);
            bool IsNew(int index) => decisions[index].Kind == TimelineAligner.RowKind.New;
            Dictionary<int, long>? matches = null;
            for (int i = 0; i < decisions.Length; i++)
                if (decisions[i] is { Kind: TimelineAligner.RowKind.Restore, MatchedSeq: long seq })
                    (matches ??= []).Add(i, seq);
            // If slow OCR consumed the confirmation window, start the retry window
            // on return while retaining the original capture age for translation.
            long? retryReady = retryingExpiredFrame ? clock() : null;
            List<CommitResult> results = [];
            bool lost = restorations.Count > 0 && restorations.Exists(item => matches == null || !matches.ContainsValue(item.Seq));
            ConfirmRestorations(matches, visible, retryReady ?? frame.CapturedAtMs, settings, results);
            int previousIndex = 0;
            int firstUnmatched = 0;
            List<Candidate> next = [];
            for (int i = firstUnmatched; i < visible.Count; i++)
            {
                if (!IsNew(i)) continue;
                ParsedMessage row = visible[i];
                int match = FindEvidence(row, previousIndex, visible);
                if (match < 0) continue;
                AddBetweenAnchors(match, i);
                Candidate candidate = pending[match];
                if (candidate.Confirmed == null && candidate.Evidence.Body != row.Body &&
                    candidate.Alternate == null &&
                    (OcrRowMatch.SameHangulJamoSkeleton(candidate.Evidence.Body, row.Body) ||
                     frame.CapturedAtMs - candidate.FirstObservedAtMs < ConfirmationDeadlineMs &&
                     IsKoreanReadingConflict(candidate.Evidence, row)))
                {
                    next.Add(candidate with { Alternate = row.Body, RetryReadyAtMs = clock() });
                    previousIndex = match + 1;
                    firstUnmatched = i + 1;
                    continue;
                }
                next.Add(candidate with
                {
                    Confirmed = candidate.Confirmed ?? Confirm(row, candidate.Evidence),
                    ConfirmationSettings = settings, BeforeSeq = decisions[i].BeforeSeq ?? candidate.BeforeSeq
                });
                previousIndex = match + 1;
                firstUnmatched = i + 1;
            }
            AddBetweenAnchors(pending.Count, visible.Count);
            pending = next;
            PublishConfirmedPrefix(settings, results);
            activity = new(lost, pending.Count > 0 || restorations.Count > 0,
                results.Any(c => c.Message.SenderName != null));
            if (Trace is { Detailed: true } details)
                details.Write("alignment", new { frame.CapturedAtMs, restorations = matches,
                Timeline.LastObservationAmbiguous, lost, rows = visible.Select((r, index) => new {
                    r.SenderName, r.Body, r.Channel, r.Status, r.PlayerRowAnchor,
                    decision = decisions[index].Kind.ToString(), matchedSeq = decisions[index].MatchedSeq }).ToArray(),
                pending = pending.Select(c => new { c.Evidence.Body, c.FirstObservedAtMs, confirmed = c.Confirmed != null }).ToArray(),
                committed = results.Select(c => c.Message.Seq).ToArray() });
            return results;

            // Preserve previously confirmed rows that scrolled away while an
            // earlier row was pending. New evidence follows them up to the next
            // shared anchor. Unconfirmed rows missing in this frame disappear.
            void AddBetweenAnchors(int priorEnd, int currentEnd)
            {
                for (int j = previousIndex; j < priorEnd; j++)
                {
                    if (pending[j].Confirmed != null)
                        next.Add(pending[j]);
                    else lost = true;
                }
                for (int j = firstUnmatched; j < currentEnd; j++)
                    if (IsNew(j))
                        next.Add(new(visible[j], frame.CapturedAtMs, frame.CaptureGeneration, frame.TimelineEpoch,
                            RetryReadyAtMs: retryReady, BeforeSeq: decisions[j].BeforeSeq));
            }
        }
    }

    private static bool IsKoreanReadingConflict(ParsedMessage first, ParsedMessage next) =>
        first.SourceLang == DetectedLanguage.Korean && next.SourceLang == DetectedLanguage.Korean &&
        first.SenderName != null && SameNormalizedSender(first.SenderName, next.SenderName) &&
        OcrRowMatch.SameHistorySlot(first, next) && !OcrRowMatch.SameWithoutSpaces(first.Body, next.Body) &&
        new MatchRow(first).IsVariantOf(new MatchRow(next), stationary: true);

    private static IReadOnlyList<ParsedMessage> ResolveMapContext(IReadOnlyList<ParsedMessage> rows)
    {
        // 앱 (app) is a real word. Only restore 맵 (map) after a spatial instruction
        // from the same player, keeping the raw OCR available in the detailed log.
        ParsedMessage[]? corrected = null;
        for (int i = 1; i < rows.Count; i++)
        {
            var row = rows[i];
            var above = rows[i - 1];
            if (row.SenderName == null || !row.Body.StartsWith("앱을", StringComparison.Ordinal) ||
                row.SenderName != above.SenderName || row.Channel != above.Channel ||
                !above.Body.Replace(" ", "").Contains("원을그리", StringComparison.Ordinal)) continue;
            corrected ??= rows.ToArray();
            corrected[i] = row with { Body = "맵" + row.Body[1..] };
        }
        return corrected ?? rows;
    }

    private void ConfirmRestorations(Dictionary<int, long>? matches, IReadOnlyList<ParsedMessage> visible,
        long readyAtMs, FilterSettings settings, List<CommitResult> results)
    {
        if (matches == null)
        {
            restorations.Clear();
            return;
        }

        List<Restoration> next = [];
        foreach (var (index, seq) in matches)
        {
            var row = visible[index];
            var previous = restorations.Find(item => item.Epoch == Timeline.TimelineEpoch &&
                item.Generation == generation && item.Seq == seq && item.Sender == row.SenderName);
            if (previous == null)
                next.Add(new(Timeline.TimelineEpoch, generation, seq, row.SenderName!, row.Body, readyAtMs));
            else if (Timeline.TryRestore(seq, row, previous.Body, SelfEchoFilter, settings) is { } restored)
                results.Add(restored);
        }
        restorations = next;
    }

    private IReadOnlyList<CommitResult> PublishDeferred(FilterSettings? settings)
    {
        List<CommitResult> results = [];
        PublishConfirmedPrefix(settings, results);
        return results;
    }

    private void PublishConfirmedPrefix(FilterSettings? settings, List<CommitResult> results)
    {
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
        }
        pending.RemoveRange(0, count);
        if (count > 0 && restorations.Count > 0)
            restorations.RemoveAll(item => !Timeline.ContainsSequence(item.Seq));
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
            if (confirmed == null && nearMatch < 0 &&
                (earlier.Channel == row.Channel && (pending[i].Key.Near(key) || IsKoreanReadingConflict(earlier, row)) ||
                 channelCompat && pending[i].Alternate == row.Body && OcrRowMatch.SameHistorySlot(earlier, row))) nearMatch = i;
        }
        return sameSlotMatch >= 0 ? sameSlotMatch : nearMatch >= 0 ? nearMatch : senderJitterMatch;
    }
}
