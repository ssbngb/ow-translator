using System.Text;
using OwTranslator.Core.Models;
using OwTranslator.Core.Parsing;

namespace OwTranslator.Core.Pipeline;

/// <summary>Call BeginFrame before dispatching OCR, then CompleteFrame or CancelFrame with that same frame.</summary>
public sealed class MultiFrameConsensus
{
    private const long ConfirmationDeadlineMs = 450;
    private sealed record Candidate(ParsedMessage Evidence, long FirstObservedAtMs, long CaptureGeneration, long TimelineEpoch,
        ParsedMessage? Confirmed = null, FilterSettings? ConfirmationSettings = null, int? VisibleIndex = null);

    private readonly Func<long> clock;
    private long generation;
    private long? lastCapturedAt;
    private CaptureFrame? inFlight;
    private List<Candidate> pending = [];
    private ParsedMessage[]? deferredObservation;

    public MultiFrameConsensus(Func<long>? clock = null, long initialTimelineEpoch = 0, long initialCaptureGeneration = 0)
    {
        this.clock = clock ?? (() => Environment.TickCount64);
        generation = initialCaptureGeneration;
        Timeline = new TimelineAligner(initialTimelineEpoch);
        Timeline.EpochChanged += OnCaptureGenerationChanged;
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
        pending.RemoveAll(candidate => candidate.Confirmed == null &&
            now - candidate.FirstObservedAtMs >= ConfirmationDeadlineMs);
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
            int known = Timeline.FindNewRows(visible);
            int previousIndex = 0;
            int firstUnmatched = known;
            List<Candidate> next = [];
            for (int i = known; i < visible.Count; i++)
            {
                ParsedMessage row = visible[i];
                int match = FindEvidence(row, previousIndex);
                if (match < 0) continue;
                AddBetweenAnchors(match, i);
                Candidate candidate = pending[match];
                next.Add(candidate with
                {
                    Confirmed = candidate.Confirmed ?? row,
                    ConfirmationSettings = settings,
                    VisibleIndex = i
                });
                previousIndex = match + 1;
                firstUnmatched = i + 1;
            }
            AddBetweenAnchors(pending.Count, visible.Count);
            pending = next;
            var results = PublishConfirmedPrefix(settings, out int lastPublishedEnd);
            Timeline.RememberVisiblePrefix(visible, Math.Max(known, lastPublishedEnd));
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
                    next.Add(new(visible[j], frame.CapturedAtMs, frame.CaptureGeneration, frame.TimelineEpoch));
            }
        }
    }

    private IReadOnlyList<CommitResult> PublishDeferred(FilterSettings? settings)
    {
        var results = PublishConfirmedPrefix(settings, out int lastPublishedEnd);
        if (lastPublishedEnd > 0 && deferredObservation != null)
            Timeline.RememberVisiblePrefix(deferredObservation, lastPublishedEnd);
        if (pending.Count == 0) deferredObservation = null;
        return results;
    }

    private List<CommitResult> PublishConfirmedPrefix(FilterSettings? settings, out int lastPublishedEnd)
    {
        lastPublishedEnd = 0;
        List<CommitResult> results = [];
        int count = 0;
        foreach (Candidate candidate in pending)
        {
            if (candidate.Confirmed is not { } row) break;
            count++;
            if (candidate.CaptureGeneration != generation || candidate.TimelineEpoch != Timeline.TimelineEpoch)
                continue;
            results.Add(Timeline.Append(row, candidate.Evidence.Body, candidate.FirstObservedAtMs,
                SelfEchoFilter, settings ?? candidate.ConfirmationSettings!));
            if (candidate.VisibleIndex is int index) lastPublishedEnd = index + 1;
        }
        pending.RemoveRange(0, count);
        return results;
    }

    private bool IsCurrent(CaptureFrame frame) =>
        frame.CaptureGeneration == generation && frame.TimelineEpoch == Timeline.TimelineEpoch;

    private int FindEvidence(ParsedMessage row, int start)
    {
        int nearMatch = -1;
        for (int i = start; i < pending.Count; i++)
        {
            ParsedMessage earlier = pending[i].Evidence;
            if (earlier.Channel != row.Channel || earlier.SenderName != row.SenderName ||
                earlier.Status != row.Status) continue;
            if (earlier.Body == row.Body || pending[i].Confirmed?.Body == row.Body) return i;
            if (pending[i].Confirmed == null && nearMatch < 0 && IsOcrVariant(earlier.Body, row.Body)) nearMatch = i;
        }
        return nearMatch;
    }

    // Canonical decomposition exposes individual Hangul Jamo. Allow one letter
    // edit for strings of at least eight decomposed scalars. Numbers and
    // punctuation remain significant, and sender names must always match exactly.
    private static bool IsOcrVariant(string first, string second)
    {
        Rune[] a = first.Normalize(NormalizationForm.FormD).EnumerateRunes().ToArray();
        Rune[] b = second.Normalize(NormalizationForm.FormD).EnumerateRunes().ToArray();
        if (a.AsSpan().SequenceEqual(b)) return true;
        if (Math.Min(a.Length, b.Length) < 8 || Math.Abs(a.Length - b.Length) > 1) return false;
        if (a.Length > b.Length) (a, b) = (b, a);
        int i = 0;
        while (i < a.Length && a[i] == b[i]) i++;
        if (!Rune.IsLetter(b[i])) return false;
        if (a.Length < b.Length) return a.AsSpan(i).SequenceEqual(b.AsSpan(i + 1));
        return Rune.IsLetter(a[i]) && a.AsSpan(i + 1).SequenceEqual(b.AsSpan(i + 1));
    }
}
