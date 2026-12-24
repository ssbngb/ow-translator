using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class ExternalOcrContractsTests
{
    private sealed class ThrottledEngine(int burstMs, int steadyMs) : IPatrolCadenceProvider
    {
        public int BurstIntervalMs => burstMs;
        public int SteadyIntervalMs => steadyMs;
    }

    [Fact]
    public void AdaptivePatrolSchedulerHonorsEngineCadenceWhileKeepingDefaultForOthers()
    {
        var scheduler = new AdaptivePatrolScheduler();
        var fastEngine = new object();
        var rapidEngine = new ThrottledEngine(burstMs: 500, steadyMs: 1000);

        CaptureFrame Frame(long ms, byte pixel) => new(4, 4, 16, Enumerable.Repeat(pixel, 64).ToArray(), ms, 1, 1);

        // Initial scan succeeds for both engines at t=0.
        var f0 = Frame(0, 10);
        Assert.True(scheduler.TryBegin(fastEngine, f0, hasPendingCandidate: true));
        Assert.True(scheduler.Finish(fastEngine, f0));
        Assert.True(scheduler.TryBegin(rapidEngine, f0, hasPendingCandidate: true));
        Assert.True(scheduler.Finish(rapidEngine, f0));

        // Burst cadence (hasPendingCandidate=true): default allows at 250ms, RapidOCR throttles until 500ms.
        var f250 = Frame(250, 20);
        Assert.True(scheduler.TryBegin(fastEngine, f250, hasPendingCandidate: true));
        Assert.True(scheduler.Finish(fastEngine, f250));
        Assert.False(scheduler.TryBegin(rapidEngine, f250, hasPendingCandidate: true));

        var f500 = Frame(500, 30);
        Assert.True(scheduler.TryBegin(rapidEngine, f500, hasPendingCandidate: true));
        Assert.True(scheduler.Finish(rapidEngine, f500));

        // Steady cadence (hasPendingCandidate=false, pixel change): default allows at +750ms, RapidOCR waits until +1000ms.
        var f1250 = Frame(1250, 40);
        Assert.True(scheduler.TryBegin(fastEngine, f1250, hasPendingCandidate: false, hasBrightTextBand: _ => false));
        Assert.True(scheduler.Finish(fastEngine, f1250));
        Assert.False(scheduler.TryBegin(rapidEngine, f1250, hasPendingCandidate: false, hasBrightTextBand: _ => false));

        var f1500 = Frame(1500, 50);
        Assert.True(scheduler.TryBegin(rapidEngine, f1500, hasPendingCandidate: false, hasBrightTextBand: _ => false));
        Assert.True(scheduler.Finish(rapidEngine, f1500));
    }
}
