namespace OwTranslator.Core.Pipeline;

public enum SessionHealthLevel { Healthy, Degraded, Warning }

/// <summary>
/// Purely numeric, privacy-safe runtime telemetry for long-session stability checks.
/// Contains zero chat text, sender names, URLs, credentials, or cookies.
/// </summary>
public sealed record SessionHealthSnapshot(
    SessionHealthLevel Level,
    long OcrFramesCompleted,
    long OcrFramesDropped,
    int OcrP95Ms,
    long LocalFastHits,
    long RemoteTranslated,
    long QueueExpiredOrDropped,
    int WorkerRestarts,
    int WorkingSetMiB,
    int GdiHandles,
    int UserHandles);

/// <summary>Fixed-memory, zero-per-frame-allocation session health aggregator.</summary>
public sealed class SessionHealthTracker
{
    private const int SampleCapacity = 64;
    private readonly object sync = new();
    private readonly int[] ocrSamples = new int[SampleCapacity];
    private int sampleIndex, sampleCount;
    private long ocrCompleted, ocrDropped;
    private long localFastHits, remoteTranslated, queueExpiredOrDropped;
    private int workerRestarts;

    public void RecordOcrFrame(long elapsedMs)
    {
        int clamped = (int)Math.Clamp(elapsedMs, 0, 60_000);
        lock (sync)
        {
            ocrCompleted++;
            ocrSamples[sampleIndex] = clamped;
            sampleIndex = (sampleIndex + 1) % SampleCapacity;
            if (sampleCount < SampleCapacity) sampleCount++;
        }
    }

    public void RecordOcrDrop()
    {
        lock (sync) ocrDropped++;
    }

    public void RecordWorkerRestart()
    {
        lock (sync) workerRestarts++;
    }

    public void RecordLocalFastHit()
    {
        lock (sync) localFastHits++;
    }

    public void RecordRemoteTranslated()
    {
        lock (sync) remoteTranslated++;
    }

    public void RecordQueueDropOrExpire()
    {
        lock (sync) queueExpiredOrDropped++;
    }

    public SessionHealthSnapshot Snapshot(int workingSetMiB, int gdiHandles, int userHandles)
    {
        lock (sync)
        {
            int p95 = ComputeP95Locked();
            var level = Classify(p95, workerRestarts, queueExpiredOrDropped, workingSetMiB, gdiHandles, userHandles);
            return new(level, ocrCompleted, ocrDropped, p95, localFastHits, remoteTranslated,
                queueExpiredOrDropped, workerRestarts, workingSetMiB, gdiHandles, userHandles);
        }
    }

    private int ComputeP95Locked()
    {
        if (sampleCount == 0) return 0;
        Span<int> copy = stackalloc int[sampleCount];
        ocrSamples.AsSpan(0, sampleCount).CopyTo(copy);
        copy.Sort();
        int rank = Math.Clamp((int)Math.Ceiling(0.95 * sampleCount) - 1, 0, sampleCount - 1);
        return copy[rank];
    }

    internal static SessionHealthLevel Classify(int ocrP95Ms, int workerRestarts, long queueExpiredOrDropped,
        int workingSetMiB, int gdiHandles, int userHandles)
    {
        if (gdiHandles >= 500 || userHandles >= 500 || workingSetMiB >= 600 || workerRestarts >= 3)
            return SessionHealthLevel.Warning;
        if (gdiHandles >= 250 || userHandles >= 250 || workingSetMiB >= 380 || ocrP95Ms >= 350 ||
            queueExpiredOrDropped >= 5 || workerRestarts >= 1)
            return SessionHealthLevel.Degraded;
        return SessionHealthLevel.Healthy;
    }
}
