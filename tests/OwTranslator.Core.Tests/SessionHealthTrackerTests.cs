using OwTranslator.Core.Pipeline;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class SessionHealthTrackerTests
{
    [Fact]
    public void ComputesP95OverRollingWindowWithoutHeapGrowthAndTracksCounters()
    {
        var tracker = new SessionHealthTracker();
        for (int i = 1; i <= 100; i++)
            tracker.RecordOcrFrame(i);
        tracker.RecordOcrDrop();
        tracker.RecordLocalFastHit();
        tracker.RecordLocalFastHit();
        tracker.RecordRemoteTranslated();

        var snap = tracker.Snapshot(workingSetMiB: 120, gdiHandles: 45, userHandles: 30);
        Assert.Equal(SessionHealthLevel.Healthy, snap.Level);
        Assert.Equal(100, snap.OcrFramesCompleted);
        Assert.Equal(1, snap.OcrFramesDropped);
        // Rolling window holds 37..100 (64 samples); 95th percentile nearest-rank index 60 => value 97.
        Assert.Equal(97, snap.OcrP95Ms);
        Assert.Equal(2, snap.LocalFastHits);
        Assert.Equal(1, snap.RemoteTranslated);
        Assert.Equal(0, snap.QueueExpiredOrDropped);
        Assert.Equal(0, snap.WorkerRestarts);
    }

    [Theory]
    [InlineData(80, 0, 0, 120, 40, 30, SessionHealthLevel.Healthy)]
    [InlineData(400, 0, 0, 120, 40, 30, SessionHealthLevel.Degraded)]
    [InlineData(80, 1, 0, 120, 40, 30, SessionHealthLevel.Degraded)]
    [InlineData(80, 0, 5, 120, 40, 30, SessionHealthLevel.Degraded)]
    [InlineData(80, 0, 0, 400, 40, 30, SessionHealthLevel.Degraded)]
    [InlineData(80, 0, 0, 120, 260, 30, SessionHealthLevel.Degraded)]
    [InlineData(80, 3, 0, 120, 40, 30, SessionHealthLevel.Warning)]
    [InlineData(80, 0, 0, 620, 40, 30, SessionHealthLevel.Warning)]
    [InlineData(80, 0, 0, 120, 510, 30, SessionHealthLevel.Warning)]
    [InlineData(80, 0, 0, 120, 40, 510, SessionHealthLevel.Warning)]
    public void ClassifiesHealthLevelsAtThresholds(int p95, int restarts, long drops, int mem, int gdi, int user,
        SessionHealthLevel expected)
    {
        Assert.Equal(expected, SessionHealthTracker.Classify(p95, restarts, drops, mem, gdi, user));
    }
}
