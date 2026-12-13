using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class PatrolTests
{
    private static CaptureFrame Frame(long now, byte blue = 0) => new(2, 1, 12,
        [blue, 0, 0, 0, 10, 20, 30, 0, 0, 0, 0, 0], now, 0, 0);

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
