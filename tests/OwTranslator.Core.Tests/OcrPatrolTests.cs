using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using OwTranslator.Core.Translation;
using OwTranslator.Ocr;
using OwTranslator.Ocr.Capture;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class OcrPatrolTests : IDisposable
{
    private readonly ManualTimeProvider clock = new();
    private readonly PolicyGate gate = new(new AppConfig { TranslationMode = TranslationMode.LocalOnly });
    private readonly CaptureSelection selection = new(new(0, 0, 4, 1, 4, 1), 0, 0, 4000, 0, DemoMode: true);
    private readonly PipelineCoordinator pipeline;
    private readonly Capturer capturer;
    private readonly Engine engine = new();
    private readonly OcrPatrol patrol;

    public OcrPatrolTests()
    {
        pipeline = new(gate, new HybridTranslator(gate, new GlossaryStore(), clock), clock);
        capturer = new(() => pipeline.NowMs);
        patrol = new(pipeline, capturer, new OcrRuntimeManager(engine, null));
    }

    private sealed class Capturer(Func<long> nowMs) : IScreenCapturer
    {
        public long DisplayGeneration => 0;
        public void NotifyDisplayChanged() { }
        internal CaptureStatus Status = CaptureStatus.Captured;
        internal Action? DuringCapture;
        internal int Calls;
        internal byte[] Pixels = [248, 189, 56, 0, 248, 189, 56, 0, 248, 189, 56, 0, 248, 189, 56, 0];
        public ScreenCaptureResult Capture(CaptureSelection selection, long generation, long epoch)
        {
            Calls++;
            DuringCapture?.Invoke();
            if (Status != CaptureStatus.Captured) return new(Status);
            return new(Status, new(4, 1, 16, Pixels, nowMs(), generation, epoch));
        }
    }

    private sealed class Engine : IOcrEngine
    {
        public OcrEngineState State => OcrEngineState.Ready;
        internal bool Drop;
        internal string Text = "[Kim]: hold the point";
        public Task<IReadOnlyList<OcrLine>> RecognizeAsync(CaptureFrame frame, double scaleOverride = 0,
            CancellationToken cancellationToken = default) => Drop ? throw new OcrFrameDroppedException() :
            Task.FromResult<IReadOnlyList<OcrLine>>([new(Text, new(0.1, 0, 3.9, 1))]);
    }

    [Fact]
    public async Task NeutralOcrPixelsCanConfirmAValidPlayerRowAndOcclusionDoesNotReplayIt()
    {
        var game = selection with { DemoMode = false };
        var teamPixels = capturer.Pixels;
        byte[] neutralPixels = [200, 200, 200, 0, 200, 200, 200, 0, 200, 200, 200, 0, 200, 200, 200, 0];
        Assert.Empty((await patrol.TickAsync(game, new())).Commits);
        capturer.Pixels = neutralPixels;
        clock.Advance(TimeSpan.FromMilliseconds(250));
        var first = Assert.Single((await patrol.TickAsync(game, new())).Commits);
        Assert.Equal(ChatChannel.Team, first.Commit.Message.Channel);
        Assert.False(first.Commit.Message.IsAiContextEligible);
        await first.Completion;

        capturer.Status = CaptureStatus.Occluded;
        Assert.Equal(CaptureStatus.Occluded, (await patrol.TickAsync(game, new())).CaptureStatus);
        capturer.Status = CaptureStatus.Captured;
        capturer.Pixels = teamPixels;
        clock.Advance(TimeSpan.FromMilliseconds(250));
        Assert.Empty((await patrol.TickAsync(game, new())).Commits);
        clock.Advance(TimeSpan.FromMilliseconds(250));
        Assert.Empty((await patrol.TickAsync(game, new())).Commits);
        Assert.Equal(first.Commit.Message.Seq, Assert.Single(pipeline.Messages).Seq);
    }

    [Fact]
    public async Task OnlyDemoConfirmsHighConfidenceDesktopTextWithoutAPrefix()
    {
        engine.Text = "hold the point";
        Assert.Empty((await patrol.TickAsync(selection with { DemoMode = false }, new())).Commits);
        clock.Advance(TimeSpan.FromMilliseconds(250));
        Assert.Empty((await patrol.TickAsync(selection with { DemoMode = false }, new())).Commits);

        pipeline.InvalidateCaptureGeneration();
        clock.Advance(TimeSpan.FromMilliseconds(250));
        Assert.Empty((await Tick()).Commits);
        clock.Advance(TimeSpan.FromMilliseconds(250));
        var committed = await Assert.Single((await Tick()).Commits).Completion;
        Assert.Null(committed.SenderName);
        Assert.Equal("hold the point", committed.Body);
        Assert.False(committed.IsAiContextEligible);
    }

    [Fact]
    public async Task PrefixedLineIsParsedFromOriginalChannelPixelsAndCommittedOnlyOnConfirmation()
    {
        Assert.Empty((await Tick()).Commits);
        clock.Advance(TimeSpan.FromMilliseconds(250));
        var committed = Assert.Single((await Tick()).Commits);
        Assert.Equal(ChatChannel.Team, (await committed.Completion).Channel);
        Assert.Equal("Kim", Assert.Single(pipeline.Messages).SenderName);
        Assert.Equal("hold the point", Assert.Single(pipeline.Messages).Body);
        long oldEpoch = pipeline.TimelineEpoch;
        long oldGeneration = pipeline.CaptureGeneration;
        capturer.Status = CaptureStatus.Occluded;
        Assert.Equal(CaptureStatus.Occluded, (await Tick()).CaptureStatus);
        Assert.Equal(oldGeneration + 1, pipeline.CaptureGeneration);
        Assert.Equal(oldEpoch, pipeline.TimelineEpoch);
        Assert.Single(pipeline.Messages);
    }

    [Fact]
    public async Task DroppedConfirmationReleasesSlotAndDemoReplyBarStopsCaptureBeforeBitBlt()
    {
        await Tick();
        clock.Advance(TimeSpan.FromMilliseconds(250));
        engine.Drop = true;
        Assert.Empty((await Tick()).Commits);
        engine.Drop = false;
        clock.Advance(TimeSpan.FromMilliseconds(250));
        Assert.Empty((await Tick()).Commits);
        clock.Advance(TimeSpan.FromMilliseconds(250));
        Assert.Single((await Tick()).Commits);
        int calls = capturer.Calls;
        Assert.Null((await patrol.TickAsync(selection, new(ReplyBarIntersectsCaptureRect: true))).CaptureStatus);
        Assert.Equal(calls, capturer.Calls);
    }

    private Task<OcrPatrolResult> Tick() => patrol.TickAsync(selection, new());
    [Fact]
    public async Task DesktopFailureFromAnInvalidatedSelectionDoesNotPauseNewSelection()
    {
        capturer.Status = CaptureStatus.DesktopUnavailable;
        capturer.DuringCapture = () => pipeline.InvalidateCaptureGeneration();
        Assert.Null((await Tick()).CaptureStatus);
    }

    public void Dispose() { pipeline.Dispose(); gate.Dispose(); }
}
