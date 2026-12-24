using System.Runtime.CompilerServices;
using OwTranslator.Core.Models;

namespace OwTranslator.Core.Pipeline;

public enum OcrEngineState { Ready, OcrEngineStalled, OcrUnavailable, Recovering }

public sealed record PatrolConditions(bool Paused = false, bool Calibrating = false, bool InvalidRect = false,
    bool ReplyBarIntersectsCaptureRect = false, bool DemoMode = false,
    ForegroundState ForegroundState = ForegroundState.GameForeground, bool GameMinimized = false,
    bool ForeignWindowOccludesCaptureRect = false)
{
    public bool BlocksCapture => Paused || Calibrating || InvalidRect || ReplyBarIntersectsCaptureRect ||
        (!DemoMode && (ForegroundState == ForegroundState.ExternalForeground || GameMinimized || ForeignWindowOccludesCaptureRect));
}

public sealed class AdaptivePatrolScheduler
{
    private const int MaxPartialScans = 2;

    private sealed class EngineSlot
    {
        internal CaptureFrame? InFlight, LastSuccess;
        internal long LastComparison;
        internal bool ReadingResult;
        internal long Generation;
        internal long Epoch;
        internal ulong LastScannedSignature;
        internal long LastOcr, NextProbe;
        internal long? BurstActivity;
        internal bool BandPresent;
        internal int EmptyBurstScans;
        internal bool RetriedStaticFrame;
        internal bool PartialRetry;
        internal int PartialScans;
        internal int EmptyRetryMs;
    }

    private readonly ConditionalWeakTable<object, EngineSlot> slots = new();
    internal FieldRecording? Recording { get; set; }

    public bool CanCapture(object engine, OcrEngineState state)
    {
        lock (slots)
            return state == OcrEngineState.Ready && slots.GetOrCreateValue(engine).InFlight == null;
    }

    public bool TryBegin(object engine, CaptureFrame frame, bool hasPendingCandidate,
        Func<CaptureFrame, bool>? hasBrightTextBand = null, bool confirmationExpired = false)
    {
        lock (slots)
        {
            var slot = slots.GetOrCreateValue(engine);
            if (slot.InFlight != null) return false;
            long now = frame.CapturedAtMs;
            bool newGeneration = slot.Generation != frame.CaptureGeneration || slot.Epoch != frame.TimelineEpoch;
            bool first = slot.LastSuccess == null || newGeneration;
            if (!first && now <= slot.LastOcr) return false;
            ulong signature = PixelDiffDetector.Signature(frame);
            slot.Generation = frame.CaptureGeneration;
            slot.Epoch = frame.TimelineEpoch;

            if (first)
            {
                slot.BurstActivity = null;
                slot.BandPresent = false;
                slot.EmptyBurstScans = 0;
                slot.RetriedStaticFrame = false;
                slot.PartialRetry = false;
                if (newGeneration || signature != slot.LastScannedSignature) slot.PartialScans = 0;
                slot.EmptyRetryMs = 0;
                slot.NextProbe = now + 150;
                slot.LastComparison = now;
                slot.LastSuccess = null;
                if (Recording is { Active: true, Detailed: true } trace)
                    trace.Write("patrol", new { frame.CapturedAtMs, first, due = true });
            }
            else
            {
                if (slot.BurstActivity is long lastActivity && now - lastActivity >= 4000)
                    slot.BurstActivity = null;

                int burstMs = 250, steadyMs = 750;
                if (engine is IPatrolCadenceProvider cadence)
                {
                    burstMs = Math.Max(100, cadence.BurstIntervalMs);
                    steadyMs = Math.Max(burstMs, cadence.SteadyIntervalMs);
                }

                long sinceOcr = now - slot.LastOcr;
                bool needsScan = signature != slot.LastScannedSignature;
                bool signatureChanged = needsScan, compared = false, probed = false;
                bool compareDue = now - slot.LastComparison >= steadyMs;
                if (!needsScan && (compareDue || slot.PartialRetry && sinceOcr >= burstMs) && slot.LastSuccess is { } baseline)
                {
                    if (compareDue) slot.LastComparison = now;
                    compared = true;
                    needsScan = !PixelDiffDetector.SameBgr(baseline, frame);
                }
                if (needsScan) slot.PartialRetry = false;
                if (slot.BurstActivity == null && needsScan && now >= slot.NextProbe)
                {
                    slot.NextProbe = now + 150;
                    bool bright = (hasBrightTextBand ?? HasBrightBand)(frame);
                    probed = true;
                    // An unchanged bright band over moving scenery is one hit. Re-arm
                    // after the band disappears or polling has been idle.
                    if (bright && (!slot.BandPresent || sinceOcr >= 1500))
                    {
                        slot.BurstActivity = now;
                        slot.EmptyBurstScans = 0;
                    }
                    slot.BandPresent = bright;
                }
                bool retry = confirmationExpired && !slot.RetriedStaticFrame && !needsScan;
                bool due = sinceOcr >= burstMs && (hasPendingCandidate || slot.BurstActivity != null || retry || slot.PartialRetry)
                    || sinceOcr >= steadyMs && needsScan
                    || !needsScan && slot.EmptyRetryMs > 0 && sinceOcr >= slot.EmptyRetryMs
                    || confirmationExpired && sinceOcr >= 1500;
                if (Recording is { Active: true, Detailed: true } trace)
                    trace.Write("patrol", new { frame.CapturedAtMs, first, due, sinceOcr, signatureChanged, compared,
                        needsScan, probed, slot.BandPresent, slot.NextProbe, slot.BurstActivity, slot.EmptyBurstScans,
                        hasPendingCandidate, confirmationExpired, retry, slot.PartialRetry, slot.EmptyRetryMs });
                if (!due) return false;
                if (needsScan)
                {
                    slot.RetriedStaticFrame = false;
                    slot.PartialScans = 0;
                    slot.EmptyRetryMs = 0;
                }
                else if (retry) slot.RetriedStaticFrame = true;
                else if (slot.PartialRetry && !hasPendingCandidate && slot.BurstActivity == null)
                {
                    if (++slot.PartialScans >= MaxPartialScans) slot.PartialRetry = false;
                }
            }

            slot.LastOcr = now;
            slot.LastScannedSignature = signature;
            slot.InFlight = frame;
            return true;
        }
    }

    internal bool TryReadResult(object engine, CaptureFrame frame)
    {
        lock (slots)
        {
            if (!slots.TryGetValue(engine, out var slot) || !ReferenceEquals(slot.InFlight, frame) || slot.ReadingResult)
                return false;
            slot.ReadingResult = true;
            return true;
        }
    }

    public bool Finish(object engine, CaptureFrame frame, bool cancelled = false, bool empty = false) =>
        Finish(engine, frame, out _, cancelled, empty);

    internal bool Finish(object engine, CaptureFrame frame, out CaptureFrame? previous, bool cancelled = false, bool empty = false)
    {
        lock (slots)
        {
            previous = null;
            if (!slots.TryGetValue(engine, out var slot) || !ReferenceEquals(slot.InFlight, frame)) return false;
            previous = slot.LastSuccess;
            slot.InFlight = null;
            slot.ReadingResult = false;
            // Keep probing an empty static crop, backing off to one scan every four seconds.
            slot.EmptyRetryMs = empty ? Math.Clamp(slot.EmptyRetryMs * 2, 500, 4000) : 0;
            slot.LastSuccess = cancelled ? null : frame;
            slot.LastComparison = frame.CapturedAtMs;
            if (cancelled || empty) slot.PartialRetry = false;
            if (!empty) slot.EmptyBurstScans = 0;
            else if (slot.BurstActivity != null && ++slot.EmptyBurstScans >= 3)
            {
                slot.BurstActivity = null;
                slot.NextProbe = frame.CapturedAtMs + 1500;
            }
            return true;
        }
    }

    internal void ReportConsensus(object engine, CaptureFrame frame, CaptureFrame? previous,
        MultiFrameConsensus.FrameActivity activity)
    {
        lock (slots)
        {
            if (!slots.TryGetValue(engine, out var slot) || !ReferenceEquals(slot.LastSuccess, frame)) return;
            if (slot.BandPresent && (activity.HasCandidates || activity.NewPlayer))
                slot.BurstActivity = frame.CapturedAtMs;

            // A candidate found by a rescan now has its own confirmation. Publishing
            // a different row already awaiting confirmation doesn't resolve a loss.
            if (activity.HasCandidates) slot.PartialRetry = false;
            if (!activity.LostUnconfirmed || previous == null || previous.CaptureGeneration != frame.CaptureGeneration ||
                previous.TimelineEpoch != frame.TimelineEpoch || previous.Width != frame.Width || previous.Height != frame.Height ||
                PixelDiffDetector.Signature(previous) != slot.LastScannedSignature) return;

            if (PixelDiffDetector.SameBgr(previous, frame))
                slot.PartialRetry = slot.PartialScans < MaxPartialScans;
            else
            {
                slot.PartialRetry = false;
                slot.PartialScans = 0;
            }
        }
    }

    public static bool HasBrightBand(CaptureFrame frame)
    {
        // Multiple strokes on a darker row distinguish bright lettering from a uniformly lit scene.
        int rows = Math.Min(frame.Height, 24), cols = Math.Min(frame.Width, 48);
        for (int row = 0; row < rows; row++)
        {
            int offset = (int)((long)row * frame.Height / rows) * frame.Stride;
            int bright = 0, runs = 0, darkest = 765, brightest = 0;
            bool previousBright = false;
            for (int col = 0; col < cols; col++)
            {
                int p = offset + (int)((long)col * frame.Width / cols) * 4;
                int b = frame.BgraData[p], g = frame.BgraData[p + 1], r = frame.BgraData[p + 2];
                int sum = b + g + r;
                bool isBright = sum >= 320 && Math.Max(Math.Max(b, g), r) >= 165;
                darkest = Math.Min(darkest, sum);
                brightest = Math.Max(brightest, sum);
                if (isBright)
                {
                    bright++;
                    if (!previousBright) runs++;
                }
                if (runs >= 2 && bright >= 3 && brightest - darkest >= 150) return true;
                previousBright = isBright;
            }
        }
        return false;
    }
}
