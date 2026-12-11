using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using OwTranslator.Core.Translation;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class PipelineCoordinatorTests : IDisposable
{
    private sealed record Call(TranslationRequest Request, TimeSpan Remaining, CancellationToken Token,
        TaskCompletionSource<TranslationResult?> Reply);

    private sealed class Transport : ITranslator
    {
        internal readonly Channel<Call> Calls = Channel.CreateUnbounded<Call>();
        public Task<TranslationResult?> TranslateAsync(TranslationRequest request, TimeSpan remaining, CancellationToken ct)
        {
            var reply = new TaskCompletionSource<TranslationResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Calls.Writer.TryWrite(new(request, remaining, ct, reply));
            return reply.Task; // Deliberately ignore cancellation to exercise late callbacks.
        }
    }

    private readonly object engine = new();
    private readonly ManualTimeProvider clock = new();
    private readonly Transport translator = new();
    private readonly PolicyGate gate = new(new AppConfig());
    private readonly PipelineCoordinator pipeline;

    public PipelineCoordinatorTests() => pipeline = new(gate, translator, clock);
    public void Dispose() { pipeline.Dispose(); gate.Dispose(); }

    private IReadOnlyList<PipelineCommit> Observe(int count)
    {
        var rows = Enumerable.Range(1, count).Select(i =>
            new OcrLine($"[Kim]: request {i}", new RectD(0, 30 * i, 80, 30 * i + 20), ChatChannel.Team, 1));
        return ObserveRows(rows);
    }

    private IReadOnlyList<PipelineCommit> ObserveRows(IEnumerable<OcrLine> rows, PipelineCoordinator? subject = null)
    {
        subject ??= pipeline;
        var permit = Assert.IsType<CapturePermit>(subject.CheckCapture(new(), engine));
        var frame = new CaptureFrame(2, 1, 8, new byte[8], subject.NowMs, permit.CaptureGeneration, permit.TimelineEpoch);
        Assert.True(subject.TryBeginOcr(permit, frame));
        return subject.CompleteOcr(permit, frame, rows);
    }

    [Fact]
    public async Task FullwidthAndDamagedPrefixesAreKeptOutOfTranslationIncludingNearbyWrappedLines()
    {
        pipeline.RecordCopiedReply("my recent reply", pipeline.NowMs);
        gate.UpdatePolicy(gate.Snapshot.Config with { Filters = new() { DisplayName = "MyName" } });
        OcrLine[] rows = new[] { "［BlueFox 01］：集合", "[Red:Wolf]: hold the bridge", "until I arrive",
            "［PrivateFox 09］ protect our team", "keep moving", "［MyName］：my recent reply", "actual unprefixed chat" }
            .Select((line, i) => new OcrLine(line, new(0, i * 21, 100, i * 21 + 18),
                i == 6 ? ChatChannel.All : ChatChannel.Team, 1)).ToArray();
        Assert.Empty(ObserveRows(rows));
        clock.Advance(TimeSpan.FromMilliseconds(250));
        var commits = ObserveRows(rows);
        Assert.Equal(5, commits.Count);
        Assert.Equal(MessageStatus.SkippedLocal, commits[0].Commit.Message.Status);
        Assert.Equal("Red:Wolf", commits[1].Commit.Message.SenderName);
        Assert.Equal(MessageStatus.SkippedLocal, commits[2].Commit.Message.Status);
        Assert.Contains("PrivateFox", commits[2].Commit.Message.Body);
        Assert.Equal(MessageStatus.SuppressedSelfEcho, commits[3].Commit.Message.Status);
        var calls = new[] { await Next(), await Next() };
        Assert.Equal(["actual unprefixed chat", "hold the bridge until I arrive"], calls.Select(c => c.Request.Text).Order());
        Assert.False(translator.Calls.Reader.TryRead(out _));
        foreach (var call in calls) call.Reply.SetResult(null);
        await Task.WhenAll(commits.Select(c => c.Completion));
    }

    [Theory]
    [InlineData("BlueFox 01］集合")]
    [InlineData("BlueFox 01：集合")]
    [InlineData("BlueFox (Ana)：集合")]
    [InlineData("［蓝狐（Ana）:集合")]
    public async Task OnlyConfirmedBodyReachesHttpAfterDamagedPrefixAndParentheticalWrap(string damaged)
    {
        var bodies = Channel.CreateUnbounded<string>();
        var config = new AppConfig
        {
            TranslationMode = TranslationMode.Ai, AllowAiFallback = false,
            Filters = new() { DisplayName = "BlueFox 01" }
        };
        using var policy = new PolicyGate(config, (_, _) => new JsonBodyRecorder(bodies.Writer), timeProvider: clock);
        using var subject = new PipelineCoordinator(policy, new HybridTranslator(policy, new GlossaryStore(), clock), clock);
        subject.RecordCopiedReply("my private echo", subject.NowMs);
        OcrLine[] rows = new[] { damaged, "[RedWolf]: wait", "(after the next fight)",
            damaged, "［BlueFox 01］：my private echo", "(Other Private Name)" }
            .Select((line, i) => new OcrLine(line, new(0, i * 21, 120, i * 21 + 18), ChatChannel.Team, 1)).ToArray();
        Assert.Empty(ObserveRows(rows, subject));
        clock.Advance(TimeSpan.FromMilliseconds(250));
        var commits = ObserveRows(rows, subject);
        Assert.Equal(new[] { MessageStatus.SkippedLocal, MessageStatus.Pending, MessageStatus.SkippedLocal,
            MessageStatus.SuppressedSelfEcho, MessageStatus.SkippedLocal }, commits.Select(c => c.Commit.Message.Status));
        Assert.Equal(damaged, commits[0].Commit.Message.Body);
        Assert.Equal(damaged, commits[2].Commit.Message.Body);
        var completed = await Task.WhenAll(commits.Select(c => c.Completion)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(MessageStatus.Translated, completed[1].Status);
        Assert.True(bodies.Reader.TryRead(out var body));
        Assert.Equal("wait (after the next fight)", body);
        Assert.False(bodies.Reader.TryRead(out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DamagedVoiceWheelNeverReachesHttpWhenAloneOrImmediatelyAfterPlayer(bool adjacent)
    {
        var bodies = Channel.CreateUnbounded<string>();
        using var policy = new PolicyGate(new AppConfig { TranslationMode = TranslationMode.Ai, AllowAiFallback = false },
            (_, _) => new JsonBodyRecorder(bodies.Writer), timeProvider: clock);
        using var subject = new PipelineCoordinator(policy, new HybridTranslator(policy, new GlossaryStore(), clock), clock);
        var damaged = new OcrLine("BlueFox (Ana)：集合", new(0, 21, 120, 39), ChatChannel.Team, 1);
        var previous = new OcrLine("[RedWolf]: wait", new(0, 0, 120, 18), ChatChannel.Team, 1);
        OcrLine[] rows = adjacent ? [previous, damaged] : [damaged];
        Assert.Empty(ObserveRows(rows, subject));
        clock.Advance(TimeSpan.FromMilliseconds(250));
        var commits = ObserveRows(rows, subject);
        Assert.Equal(adjacent ? 2 : 1, commits.Count);
        Assert.Equal(MessageStatus.SkippedLocal, commits[^1].Commit.Message.Status);
        await Task.WhenAll(commits.Select(c => c.Completion)).WaitAsync(TimeSpan.FromSeconds(5));
        if (adjacent)
        {
            Assert.True(bodies.Reader.TryRead(out var body));
            Assert.Equal("wait", body);
        }
        Assert.False(bodies.Reader.TryRead(out _));
    }

    private sealed class JsonBodyRecorder(ChannelWriter<string> bodies) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            bodies.TryWrite(json.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!);
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"finish_reason":"stop","message":{"content":"等下波团战"}}]}""")
            };
        }
    }

    private IReadOnlyList<PipelineCommit> Commit(int count)
    {
        Assert.Empty(Observe(count));
        clock.Advance(TimeSpan.FromMilliseconds(250));
        return Observe(count);
    }

    private async Task<Call> Next() =>
        await translator.Calls.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

    [Fact]
    public async Task ExpiryAtFirstCapturePlusFourSecondsTerminatesQueuedAndRunningIndependently()
    {
        var committed = Commit(4);
        var calls = new[] { await Next(), await Next(), await Next() };
        Assert.All(calls, call => Assert.Equal(TimeSpan.FromMilliseconds(3750), call.Remaining));
        Assert.False(translator.Calls.Reader.TryRead(out _));
        clock.Advance(TimeSpan.FromMilliseconds(3749));
        Assert.All(committed, item => Assert.False(item.Completion.IsCompleted));
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.All(await Task.WhenAll(committed.Select(c => c.Completion)), m => Assert.Equal(MessageStatus.Expired, m.Status));
        Assert.All(calls, call =>
        {
            Assert.True(call.Token.IsCancellationRequested);
            call.Reply.SetResult(new("too late", ProviderId.EdgeFree));
        });
        Assert.All(pipeline.Messages, m => Assert.Equal(MessageStatus.Expired, m.Status));
        Assert.Empty(pipeline.Visible);
        Assert.False(translator.Calls.Reader.TryRead(out _));
    }

    [Fact]
    public async Task QueueEvictsOldestUnstartedAndCutoffAt300msNeverDispatches()
    {
        var committed = Commit(20);
        var calls = new[] { await Next(), await Next(), await Next() };
        Assert.Equal(MessageStatus.DroppedBackpressure, (await committed[3].Completion).Status);
        Assert.Equal(new[] { "request 1", "request 2", "request 3" }, calls.Select(c => c.Request.Text).Order().ToArray());
        clock.Advance(TimeSpan.FromMilliseconds(3450));
        foreach (var call in calls) call.Reply.SetResult(null);
        var results = await Task.WhenAll(committed.Select(c => c.Completion)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.All(results.Skip(4), m => Assert.Equal(MessageStatus.Expired, m.Status));
        Assert.False(translator.Calls.Reader.TryRead(out _));
    }

    [Fact]
    public async Task OldEpochCancelsWaitingAndActiveClearsBuffersAndRejectsLateCallbacks()
    {
        var pending = Commit(4);
        var active = new[] { await Next(), await Next(), await Next() };
        long generation = pipeline.CaptureGeneration;
        var token = pipeline.ActiveEpochToken;
        pipeline.ResetEpoch();
        Assert.True(token.IsCancellationRequested);
        Assert.Equal(generation + 1, pipeline.CaptureGeneration);
        Assert.Empty(pipeline.Messages);
        Assert.Empty(pipeline.Visible);
        Assert.All(await Task.WhenAll(pending.Select(p => p.Completion)), m => Assert.Equal(MessageStatus.Cancelled, m.Status));
        foreach (var call in active)
        {
            Assert.True(call.Token.IsCancellationRequested);
            call.Reply.SetResult(new("stale", ProviderId.EdgeFree));
        }
        Assert.False(translator.Calls.Reader.TryRead(out _));
    }

    [Fact]
    public async Task EpochCancellationCallbackMayReenterCoordinatorAfterAtomicReset()
    {
        var pending = Assert.Single(Commit(1));
        var call = await Next();
        long observedEpoch = -1;
        using var registration = call.Token.Register(() =>
        {
            observedEpoch = pipeline.TimelineEpoch;
            Assert.Empty(pipeline.Messages);
            Assert.Empty(pipeline.Visible);
            Assert.NotNull(pipeline.CheckCapture(new(), engine));
        });
        await Task.Run(pipeline.ResetEpoch).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, observedEpoch);
        Assert.Equal(MessageStatus.Cancelled, (await pending.Completion).Status);
        call.Reply.SetResult(new("late", ProviderId.EdgeFree));
    }

    [Fact]
    public async Task LaterSequencesPublishImmediatelyAndLateOldestCannotDisplaceFiveNewer()
    {
        var committed = Commit(6);
        var firstThree = new[] { await Next(), await Next(), await Next() };
        var slow = firstThree.Single(c => c.Request.Text == "request 1");
        var second = firstThree.Single(c => c.Request.Text == "request 2");
        second.Reply.SetResult(new("second", ProviderId.EdgeFree));
        await committed[1].Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, Assert.Single(pipeline.Visible).Seq);
        firstThree.Single(c => c.Request.Text == "request 3").Reply.SetResult(new("third", ProviderId.EdgeFree));
        for (int i = 4; i <= 6; i++) (await Next()).Reply.SetResult(new("newer", ProviderId.EdgeFree));
        await Task.WhenAll(committed.Skip(1).Select(c => c.Completion)).WaitAsync(TimeSpan.FromSeconds(5));
        slow.Reply.SetResult(new("first", ProviderId.EdgeFree));
        await committed[0].Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new long[] { 2, 3, 4, 5, 6 }, pipeline.Visible.Select(m => m.Seq));
    }

    [Fact]
    public async Task LateOlderResultInsertsAboveNewerAndTerminalRowsNeverBlockIt()
    {
        var committed = Commit(3);
        var calls = new[] { await Next(), await Next(), await Next() }.ToDictionary(call => call.Request.Text);
        calls["request 2"].Reply.SetResult(null);
        calls["request 3"].Reply.SetResult(new("third", ProviderId.EdgeFree));
        Assert.Equal(MessageStatus.Failed, (await committed[1].Completion.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        await committed[2].Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3, Assert.Single(pipeline.Visible).Seq);
        calls["request 1"].Reply.SetResult(new("first", ProviderId.EdgeFree));
        await committed[0].Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new long[] { 1, 3 }, pipeline.Visible.Select(m => m.Seq));
    }

    [Fact]
    public void SkipAndEchoTerminalStatusesNeverEnterTranslationQueue()
    {
        gate.UpdatePolicy(new AppConfig { Filters = new FilterSettings { DisplayName = "Kim" } });
        pipeline.RecordCopiedReply("heal please", pipeline.NowMs);
        IReadOnlyList<PipelineCommit> Submit()
        {
            var permit = Assert.IsType<CapturePermit>(pipeline.CheckCapture(new(), engine));
            var frame = new CaptureFrame(1, 1, 4, new byte[4], pipeline.NowMs, permit.CaptureGeneration, permit.TimelineEpoch);
            Assert.True(pipeline.TryBeginOcr(permit, frame));
            return pipeline.CompleteOcr(permit, frame,
            [
                new("[Kim]: heal please", new(0, 0, 10, 10)),
                new("[Ren]: 你好", new(0, 20, 10, 30))
            ]);
        }
        Assert.Empty(Submit());
        clock.Advance(TimeSpan.FromMilliseconds(250));
        var commits = Submit();
        Assert.Equal(new[] { MessageStatus.SuppressedSelfEcho, MessageStatus.SkippedLocal },
            commits.Select(c => c.Commit.Message.Status));
        Assert.All(commits, c => Assert.True(c.Completion.IsCompletedSuccessfully));
        Assert.Empty(pipeline.Visible);
        Assert.False(translator.Calls.Reader.TryRead(out _));
    }

    public static TheoryData<PatrolConditions> BlockedConditions => new()
    {
        new(Paused: true, DemoMode: true), new(Calibrating: true, DemoMode: true),
        new(InvalidRect: true, DemoMode: true), new(ReplyBarIntersectsCaptureRect: true, DemoMode: true),
        new(ForegroundState: ForegroundState.ExternalForeground), new(GameMinimized: true),
        new(ForeignWindowOccludesCaptureRect: true)
    };

    [Theory]
    [MemberData(nameof(BlockedConditions))]
    public void EveryHardGateInvalidatesPendingConfirmationBeforeCapture(PatrolConditions blocked)
    {
        Assert.Empty(Observe(1));
        long generation = pipeline.CaptureGeneration;
        Assert.Null(pipeline.CheckCapture(blocked, engine));
        Assert.Equal(generation + 1, pipeline.CaptureGeneration);
        clock.Advance(TimeSpan.FromMilliseconds(250));
        Assert.Empty(Observe(1));
        Assert.Empty(pipeline.Messages);
    }

    [Fact]
    public async Task PolicySwitchSuppressesIgnoredCancellationResult()
    {
        var item = Assert.Single(Commit(1));
        var call = await Next();
        gate.UpdatePolicy(new AppConfig { TranslationMode = TranslationMode.LocalOnly });
        call.Reply.SetResult(new("stale", ProviderId.EdgeFree));
        Assert.Equal(MessageStatus.Cancelled, (await item.Completion.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        Assert.Empty(pipeline.Visible);
    }

    [Fact]
    public async Task ThrowingOcrRowsReleaseExactFrameAndPublishConfirmedRowBehindBarrier()
    {
        (CapturePermit Permit, CaptureFrame Frame) Start()
        {
            var permit = Assert.IsType<CapturePermit>(pipeline.CheckCapture(new(), engine));
            var frame = new CaptureFrame(1, 1, 4, new byte[4], pipeline.NowMs, permit.CaptureGeneration, permit.TimelineEpoch);
            Assert.True(pipeline.TryBeginOcr(permit, frame));
            return (permit, frame);
        }

        var bottom = new OcrLine("[Kim]: bottom", new RectD(0, 30, 40, 50));
        var top = new OcrLine("[Kim]: top", new RectD(0, 0, 40, 20));
        var a = Start();
        Assert.Empty(pipeline.CompleteOcr(a.Permit, a.Frame, [bottom]));
        clock.Advance(TimeSpan.FromMilliseconds(250));
        var b = Start();
        Assert.Empty(pipeline.CompleteOcr(b.Permit, b.Frame, [top, bottom]));
        clock.Advance(TimeSpan.FromMilliseconds(250));
        var c = Start();
        int enumerated = 0;
        IEnumerable<OcrLine> BrokenRows()
        {
            enumerated++;
            yield return top;
            throw new InvalidDataException("incomplete OCR result");
        }
        Assert.Throws<InvalidDataException>(() => pipeline.CompleteOcr(c.Permit, c.Frame, BrokenRows()));
        Assert.Equal("bottom", Assert.Single(pipeline.Messages).Body);
        var call = await Next();
        call.Reply.SetResult(new("confirmed", ProviderId.EdgeFree));
        Assert.NotNull(pipeline.CheckCapture(new(), engine));
        Assert.Empty(pipeline.CompleteOcr(c.Permit, c.Frame, BrokenRows()));
        Assert.Equal(1, enumerated);
    }

    [Fact]
    public void StalledAlternateCannotStealSlotAndLateOriginalCompletionCannotClaimNewEngineFrame()
    {
        object other = new();
        var old = Assert.IsType<CapturePermit>(pipeline.CheckCapture(new(), engine));
        var first = new CaptureFrame(1, 1, 4, new byte[4], pipeline.NowMs, old.CaptureGeneration, old.TimelineEpoch);
        Assert.True(pipeline.TryBeginOcr(old, first));
        Assert.Null(pipeline.CheckCapture(new(), other, OcrEngineState.OcrEngineStalled));
        Assert.False(old.CancellationToken.IsCancellationRequested);
        var replacement = Assert.IsType<CapturePermit>(pipeline.CheckCapture(new(), other));
        Assert.True(old.CancellationToken.IsCancellationRequested);
        var next = new CaptureFrame(1, 1, 4, new byte[4], pipeline.NowMs, replacement.CaptureGeneration, replacement.TimelineEpoch);
        Assert.True(pipeline.TryBeginOcr(replacement, next));
        Assert.Empty(pipeline.CompleteOcr(old, first, []));
        Assert.Null(pipeline.CheckCapture(new(), other));
        Assert.Empty(pipeline.CompleteOcr(replacement, next, []));
        Assert.NotNull(pipeline.CheckCapture(new(), other));
    }

    [Fact]
    public async Task DemoReplyOverlapBlocksCaptureKeepsCommittedHistoryAndInvalidatesOldPermit()
    {
        var item = Assert.Single(Commit(1));
        var call = await Next();
        var old = Assert.IsType<CapturePermit>(pipeline.CheckCapture(new(), engine));
        var demo = new PatrolConditions(DemoMode: true, ForegroundState: ForegroundState.ExternalForeground,
            GameMinimized: true, ForeignWindowOccludesCaptureRect: true);
        Assert.NotNull(pipeline.CheckCapture(demo, engine));
        Assert.Null(pipeline.CheckCapture(demo with { ReplyBarIntersectsCaptureRect = true }, engine));
        Assert.True(old.CancellationToken.IsCancellationRequested);
        Assert.Single(pipeline.Messages);
        Assert.False(call.Token.IsCancellationRequested);
        call.Reply.SetResult(new("allowed", ProviderId.EdgeFree));
        Assert.Equal(MessageStatus.Translated, (await item.Completion.WaitAsync(TimeSpan.FromSeconds(5))).Status);
    }
}
