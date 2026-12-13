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
    private sealed class EngineSlot
    {
        internal CaptureFrame? InFlight, LastSuccess;
        internal long LastComparison;
        internal bool ReadingResult;
        internal long Generation;
        internal long Epoch;
        internal ulong? Signature;
        internal ulong LastScannedSignature;
        internal long LastOcr, LastProbe;
        internal long? BurstActivity;
        internal bool RetriedStaticFrame;
        internal int EmptyRetryMs;
    }

    private readonly ConditionalWeakTable<object, EngineSlot> slots = new();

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
            bool first = slot.Signature == null || slot.Generation != frame.CaptureGeneration || slot.Epoch != frame.TimelineEpoch;
            if (!first && now <= slot.LastOcr) return false;
            ulong signature = PixelDiffDetector.Signature(frame);
            bool changed = slot.Signature != signature;
            slot.Signature = signature;
            slot.Generation = frame.CaptureGeneration;
            slot.Epoch = frame.TimelineEpoch;

            if (first)
            {
                slot.BurstActivity = null;
                slot.RetriedStaticFrame = false;
                slot.EmptyRetryMs = 0;
                slot.LastProbe = slot.LastComparison = now;
                slot.LastSuccess = null;
            }
            else
            {
                if (slot.BurstActivity is long lastActivity)
                {
                    if (now - lastActivity >= 4000) slot.BurstActivity = null;
                    else if (changed) slot.BurstActivity = now;
                }

                bool needsScan = signature != slot.LastScannedSignature;
                if (!needsScan && now - slot.LastComparison >= 750 && slot.LastSuccess is { } baseline)
                {
                    slot.LastComparison = now;
                    needsScan = !PixelDiffDetector.SameBgr(baseline, frame);
                }
                if (slot.BurstActivity == null && needsScan && now - slot.LastProbe >= 150)
                {
                    slot.LastProbe = now;
                    if ((hasBrightTextBand ?? HasBrightBand)(frame)) slot.BurstActivity = now;
                }
                long sinceOcr = now - slot.LastOcr;
                bool retry = confirmationExpired && !slot.RetriedStaticFrame && !needsScan;
                bool due = sinceOcr >= 250 && (hasPendingCandidate || slot.BurstActivity != null || retry)
                    || sinceOcr >= 750 && needsScan
                    || slot.EmptyRetryMs > 0 && sinceOcr >= slot.EmptyRetryMs
                    || confirmationExpired && sinceOcr >= 1500;
                if (!due) return false;
                if (needsScan)
                {
                    slot.RetriedStaticFrame = false;
                    slot.EmptyRetryMs = 0;
                }
                else if (retry) slot.RetriedStaticFrame = true;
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

    public bool Finish(object engine, CaptureFrame frame, bool cancelled = false, bool empty = false)
    {
        lock (slots)
        {
            if (!slots.TryGetValue(engine, out var slot) || !ReferenceEquals(slot.InFlight, frame)) return false;
            slot.InFlight = null;
            slot.ReadingResult = false;
            // Keep probing an empty static crop, backing off to one scan every four seconds.
            slot.EmptyRetryMs = empty ? Math.Clamp(slot.EmptyRetryMs * 2, 500, 4000) : 0;
            slot.LastSuccess = cancelled ? null : frame;
            slot.LastComparison = frame.CapturedAtMs;
            if (cancelled) slot.Signature = null;
            return true;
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
