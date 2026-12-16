using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using Xunit;
using Xunit.Abstractions;

namespace OwTranslator.Core.Tests;

public sealed class PatrolTests(ITestOutputHelper output)
{
    private static CaptureFrame Frame(long now, byte blue = 0, long generation = 0) => new(2, 1, 12,
        [blue, 0, 0, 0, 10, 20, 30, 0, 0, 0, 0, 0], now, generation, 0);

    [Fact]
    public void PixelSignatureIgnoresAlphaAndPaddingButIncludesLayoutAndColors()
    {
        var frame = Frame(0);
        ulong signature = PixelDiffDetector.Signature(frame);
        frame.BgraData[3] = 0;
        frame.BgraData[8] = 200;
        Assert.Equal(signature, PixelDiffDetector.Signature(frame));
        Assert.NotEqual(signature, PixelDiffDetector.Signature(Frame(0, 2)));
        Assert.NotEqual(signature, PixelDiffDetector.Signature(new(1, 2, 4, new byte[8], 0, 0, 0)));
    }

    [Fact]
    public void StaticPendingWaits250msAndSlotsBelongToIndividualEngineInstances()
    {
        var scheduler = new AdaptivePatrolScheduler();
        object a = new(), b = new();
        var first = Frame(0);
        Assert.True(scheduler.TryBegin(a, first, false));
        Assert.False(scheduler.CanCapture(a, OcrEngineState.Ready));
        Assert.True(scheduler.CanCapture(b, OcrEngineState.Ready));
        Assert.False(scheduler.CanCapture(b, OcrEngineState.OcrEngineStalled));
        Assert.False(scheduler.CanCapture(b, OcrEngineState.OcrUnavailable));
        scheduler.Finish(a, Frame(0));
        Assert.False(scheduler.CanCapture(a, OcrEngineState.Ready));
        scheduler.Finish(a, first);
        Assert.False(scheduler.TryBegin(a, Frame(249), true));
        Assert.False(scheduler.TryBegin(a, Frame(250), false));
        Assert.True(scheduler.TryBegin(a, Frame(250), true));
    }

    [Fact]
    public void ExpiredCandidateRetriesOnlyOncePerStaticImage()
    {
        var scheduler = new AdaptivePatrolScheduler();
        object engine = new();
        bool Scan(long now, byte blue)
        {
            var frame = Frame(now, blue);
            if (!scheduler.TryBegin(engine, frame, false, confirmationExpired: true)) return false;
            return scheduler.Finish(engine, frame);
        }
        Assert.True(Scan(0, 0));
        Assert.True(Scan(600, 0));
        Assert.False(Scan(1200, 0));
        Assert.True(Scan(1500, 1));
        Assert.True(Scan(2100, 1));
        Assert.False(Scan(2700, 1));
    }

    [Fact]
    public void OneChangedFrameThatStaysStaticStillGetsItsBlindScan()
    {
        var scheduler = new AdaptivePatrolScheduler();
        object engine = new();
        var first = Frame(0);
        Assert.True(scheduler.TryBegin(engine, first, false));
        scheduler.Finish(engine, first);
        Assert.False(scheduler.TryBegin(engine, Frame(100, 10), false, _ => false));
        Assert.False(scheduler.TryBegin(engine, Frame(749, 10), false, _ => false));
        Assert.True(scheduler.TryBegin(engine, Frame(750, 10), false, _ => false));
    }

    [Fact]
    public void DynamicPatrolUses150msProbe750msBlindScanAndFourSecondBurst()
    {
        var scheduler = new AdaptivePatrolScheduler();
        object engine = new();
        int probes = 0;
        bool hit = false;
        bool Poll(long now, byte blue)
        {
            var frame = Frame(now, blue);
            bool start = scheduler.TryBegin(engine, frame, false, _ => { probes++; return hit; });
            scheduler.Finish(engine, frame);
            return start;
        }
        Assert.True(Poll(0, 0));
        Assert.False(Poll(150, 1));
        Assert.False(Poll(200, 2));
        Assert.Equal(1, probes);
        Assert.False(Poll(749, 3));
        Assert.True(Poll(750, 4));
        hit = true;
        Assert.False(Poll(900, 5)); // Burst starts, the previous OCR is only 150ms old.
        Assert.True(Poll(1000, 5));
        Assert.False(Poll(1249, 5));
        Assert.True(Poll(1250, 5));
        Assert.True(Poll(4899, 5));
        hit = false;
        Assert.False(Poll(4900, 5));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DynamicBackgroundStopsBurstAfterEmptyOcrDespiteFalsePositives(bool persistentBand)
    {
        var scheduler = new AdaptivePatrolScheduler();
        var engine = new object();
        var scans = new List<long>();
        bool Probe(CaptureFrame frame) => frame.CapturedAtMs == 900 || persistentBand && frame.CapturedAtMs > 900;
        int gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int ms = 0; ms <= 30_000; ms += 50)
        {
            var frame = Frame(ms, (byte)(ms / 50));
            if (!scheduler.TryBegin(engine, frame, false, Probe)) continue;
            scans.Add(ms);
            Assert.True(scheduler.Finish(engine, frame, empty: true));
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        output.WriteLine($"30s, persistent band={persistentBand}, OCR={scans.Count}, test thread={allocated / 30} B/s, " +
            $"process GC={GC.CollectionCount(0) - gc0}/{GC.CollectionCount(1) - gc1}/{GC.CollectionCount(2) - gc2}");
        Assert.Contains(scans, ms => ms is >= 900 and <= 1000);
        Assert.InRange(scans.Count, 40, 48);
        Assert.All(scans.Zip(scans.Skip(1)).Where(p => p.First >= 5000),
            p => Assert.Equal(750, p.Second - p.First));
    }

    [Fact]
    public void LateOcrCannotReleaseANewDisplayFrameOrTransferTheBrightBandCooldown()
    {
        var scheduler = new AdaptivePatrolScheduler();
        object engine = new();
        for (int i = 0; i < 3; i++)
        {
            var frame = Frame(250 * i, (byte)i);
            Assert.True(scheduler.TryBegin(engine, frame, false, _ => true));
            Assert.True(scheduler.Finish(engine, frame, empty: true));
        }
        var late = Frame(750, 3);
        Assert.True(scheduler.TryBegin(engine, late, false, _ => true));
        var current = Frame(1000, 4, generation: 1);
        Assert.False(scheduler.TryBegin(engine, current, false));
        Assert.True(scheduler.Finish(engine, late, empty: true));
        Assert.False(scheduler.TryBegin(engine, Frame(1000, 4), false, _ => true));
        Assert.True(scheduler.TryBegin(engine, current, false));
        Assert.False(scheduler.Finish(engine, late, empty: true));
        Assert.False(scheduler.CanCapture(engine, OcrEngineState.Ready));
        Assert.True(scheduler.Finish(engine, current));
        Assert.True(scheduler.TryBegin(engine, Frame(1250, 5, generation: 1), false, _ => true));
    }

    [Fact]
    public void MissedGridStrokeTriggersBoundedCheck()
    {
        var scheduler = new AdaptivePatrolScheduler();
        var engine = new object();
        CaptureFrame Image(long ms) => new(501, 251, 2016, new byte[2016 * 251], ms, 0, 0);
        var first = Image(0);
        Assert.True(scheduler.TryBegin(engine, first, false));
        scheduler.Finish(engine, first);
        var same = Image(750);
        same.BgraData[3] = same.BgraData[2015] = 255;
        Assert.False(scheduler.TryBegin(engine, same, false));
        var changed = Image(1500);
        for (int y = 234; y < 250; y++) changed.BgraData[y * 2016 + 4] = 255;
        Assert.Equal(PixelDiffDetector.Signature(first), PixelDiffDetector.Signature(changed));
        Assert.True(scheduler.TryBegin(engine, changed, false));
    }
}
