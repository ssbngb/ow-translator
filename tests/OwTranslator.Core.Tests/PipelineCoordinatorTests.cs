using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using OwTranslator.Core.Storage;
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

    private IReadOnlyList<PipelineCommit> ObserveRows(IEnumerable<OcrLine> rows, PipelineCoordinator? subject = null,
        byte background = 0, bool hasBrightText = false)
    {
        subject ??= pipeline;
        var permit = Assert.IsType<CapturePermit>(subject.CheckCapture(new(), engine));
        var frame = new CaptureFrame(2, 1, 8, [background, 0, 0, 0, 0, 0, 0, 0],
            subject.NowMs, permit.CaptureGeneration, permit.TimelineEpoch);
        Assert.True(subject.TryBeginOcr(permit, frame, hasBrightText ? static _ => true : null));
        return subject.CompleteOcr(permit, frame, rows);
    }

    [Fact]
    public async Task HistoricalMiddleLineDoesNotEnterTranslationQueueOrHistory()
    {
        var top = new OcrLine("[Kim]: group up", new(0, 25, 180, 45), ChatChannel.Team, 1);
        var middle = new OcrLine("[Lee]: wait for me", new(0, 50, 180, 70), ChatChannel.Team, 1);
        var bottom = new OcrLine("[Zoe]: take the stairs", new(0, 75, 180, 95), ChatChannel.Team, 1);
        Assert.Empty(ObserveRows([top, bottom]));
        clock.Advance(TimeSpan.FromMilliseconds(250));
        var original = ObserveRows([top, bottom]);
        Assert.Equal(2, original.Count);
        clock.Advance(TimeSpan.FromMilliseconds(750));
        Assert.Empty(ObserveRows([top, middle, bottom], background: 1));
        clock.Advance(TimeSpan.FromMilliseconds(750));
        Assert.Empty(ObserveRows([top, middle, bottom], background: 2));
        for (int i = 0; i < 2; i++)
            (await Next()).Reply.SetResult(new("译文", ProviderId.EdgeFree));
        await Task.WhenAll(original.Select(c => c.Completion));
        Assert.Equal(["Kim", "Zoe"], pipeline.Visible.Select(m => m.SenderName));
        Assert.Equal(["Kim", "Zoe"], pipeline.History.Select(e => e.Message.SenderName));
        Assert.False(translator.Calls.Reader.TryRead(out _));
    }

    [Theory]
    [InlineData(3, 750)]
    [InlineData(4, 1000)]
    [InlineData(0, 750)]
    public async Task StaticPartialOcrRetriesUntilRecoveryOrTwoExtraScans(int recoveredAt, int lastScanMs)
    {
        var a = new OcrLine("[Kim]: group up", new(0, 0, 180, 20), ChatChannel.Team, 1);
        var b = new OcrLine("[Zoe]: hold the corner", new(0, 25, 180, 45), ChatChannel.Team, 1);
        var scans = new List<int>();
        for (int ms = 0; ms <= 5000; ms += 50)
        {
            var permit = Assert.IsType<CapturePermit>(pipeline.CheckCapture(new(), engine));
            var frame = new CaptureFrame(2, 1, 8, new byte[8], pipeline.NowMs, 0, 0);
            if (pipeline.TryBeginOcr(permit, frame, _ => false))
            {
                scans.Add(ms);
                bool showBoth = scans.Count == 1 || recoveredAt > 0 && scans.Count >= recoveredAt;
                var commits = pipeline.CompleteOcr(permit, frame, showBoth ? [a, b] : [a]);
                foreach (var item in commits)
                {
                    var call = await Next();
                    Assert.Equal(ms == 250 ? "group up" : "hold the corner", call.Request.Text);
                    call.Reply.SetResult(new("译文", ProviderId.EdgeFree));
                    Assert.Equal(MessageStatus.Translated, (await item.Completion).Status);
                }
            }
            else Assert.Empty(pipeline.CheckConsensusDeadline());
            clock.Advance(TimeSpan.FromMilliseconds(50));
        }
        Assert.Equal(Enumerable.Range(0, lastScanMs / 250 + 1).Select(i => i * 250), scans);
        string[] expected = recoveredAt == 0 ? ["Kim"] : ["Kim", "Zoe"];
        Assert.Equal(expected, pipeline.History.Select(e => e.Message.SenderName));
        Assert.Equal(expected, pipeline.Visible.Select(m => m.SenderName));
        Assert.False(translator.Calls.Reader.TryRead(out _));
    }

    [Fact]
    public void ReturnedMiddleCandidateBelowTwoCommittedAnchorsDoesNotTriggerBackfill()
    {
        var a = new OcrLine("[Kim]: 集合", new(0, 0, 180, 20), ChatChannel.Team, 1);
        var b = new OcrLine("[Zoe]: hold the corner", new(0, 25, 180, 45), ChatChannel.Team, 1);
        var c = new OcrLine("[Lee]: 等我", new(0, 50, 180, 70), ChatChannel.Team, 1);
        Assert.Empty(ObserveRows([a, b]));
        Assert.Equal("Kim", Assert.Single(After(250, 0, a, c)).Commit.Message.SenderName);
        Assert.Equal("Lee", Assert.Single(After(250, 0, a, c)).Commit.Message.SenderName);
        Assert.Empty(After(250, 0, a, b, c));
        Assert.Empty(After(750, 1, a, b, c));
        Assert.False(translator.Calls.Reader.TryRead(out _));
        Assert.Equal(["Kim", "Lee"], pipeline.Messages.Select(m => m.SenderName));
    }

    [Fact]
    public void StaticPartialOcrDoesNotChargeConfirmationsOrReplenishOnRepeatedLoss()
    {
        var a = new OcrLine("[Kim]: 集合", new(0, 0, 180, 20), ChatChannel.Team, 1);
        var b = new OcrLine("[Zoe]: hold the corner", new(0, 25, 180, 45), ChatChannel.Team, 1);
        Assert.Empty(ObserveRows([a, b]));
        Assert.Single(After(250, 0, a));
        for (int retry = 0; retry < 2; retry++)
        {
            Assert.Empty(After(250, 0, a, b));
            Assert.Empty(After(250, 0, a));
        }
        clock.Advance(TimeSpan.FromMilliseconds(1500));
        var permit = Assert.IsType<CapturePermit>(pipeline.CheckCapture(new(), engine));
        Assert.False(pipeline.TryBeginOcr(permit, new(2, 1, 8, new byte[8], pipeline.NowMs, 0, 0), _ => false));
        Assert.Single(pipeline.Messages);
        Assert.Empty(After(50, 1, a, b));
        Assert.Empty(After(250, 1, a));
        Assert.Empty(After(250, 1, a));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public void StaticPartialOcrRejectsScrolledPixelsEvenWhenTheSignatureMatches(int byteIndex)
    {
        var a = new OcrLine("[Kim]: 集合", new(0, 0, 180, 20), ChatChannel.Team, 1);
        var b = new OcrLine("[Zoe]: hold the corner", new(0, 25, 180, 45), ChatChannel.Team, 1);
        var permit = Assert.IsType<CapturePermit>(pipeline.CheckCapture(new(), engine));
        var first = new CaptureFrame(64, 1, 256, new byte[256], 0, 0, 0);
        Assert.True(pipeline.TryBeginOcr(permit, first, _ => false));
        Assert.Empty(pipeline.CompleteOcr(permit, first, [a, b]));
        var changed = new byte[256];
        changed[byteIndex] = 42;
        clock.Advance(TimeSpan.FromMilliseconds(250));
        var second = new CaptureFrame(64, 1, 256, changed, pipeline.NowMs, 0, 0);
        Assert.Equal(byteIndex == 4, PixelDiffDetector.Signature(first) == PixelDiffDetector.Signature(second));
        Assert.True(pipeline.TryBeginOcr(permit, second, _ => false));
        Assert.Single(pipeline.CompleteOcr(permit, second, [a]));
        clock.Advance(TimeSpan.FromMilliseconds(750));
        Assert.False(pipeline.TryBeginOcr(permit, new(64, 1, 256, changed.ToArray(), pipeline.NowMs, 0, 0), _ => false));
    }

    [Fact]
    public void StaticPartialOcrDiscardsLateConfirmationOnGenerationChange()
    {
        var a = new OcrLine("[Kim]: 集合", new(0, 0, 180, 20), ChatChannel.Team, 1);
        var b = new OcrLine("[Zoe]: hold the corner", new(0, 25, 180, 45), ChatChannel.Team, 1);
        Assert.Empty(ObserveRows([a, b]));
        Assert.Single(After(250, 0, a));
        Assert.Empty(After(250, 0, a, b));
        var old = Assert.IsType<CapturePermit>(pipeline.CheckCapture(new(), engine));
        clock.Advance(TimeSpan.FromMilliseconds(250));
        var frame = new CaptureFrame(2, 1, 8, new byte[8], pipeline.NowMs, 0, 0);
        Assert.True(pipeline.TryBeginOcr(old, frame));
        pipeline.InvalidateCaptureGeneration();
        Assert.Empty(pipeline.CompleteOcr(old, frame, [a, b]));
        Assert.Empty(After(50, 0, a));
        var current = Assert.IsType<CapturePermit>(pipeline.CheckCapture(new(), engine));
        clock.Advance(TimeSpan.FromMilliseconds(750));
        Assert.False(pipeline.TryBeginOcr(current, new(2, 1, 8, new byte[8], pipeline.NowMs, 1, 0)));
        Assert.Single(pipeline.Messages);
        Assert.False(translator.Calls.Reader.TryRead(out _));
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(3, 0)]
    [InlineData(0, 510)]
    public void StaticChatRecoversAfterEmptyOrPersistentlySlowOcr(int emptyFrames, int latency)
    {
        var row = new OcrLine("[Kim]: group up", new(0, 75, 180, 95), ChatChannel.Team, 1);
        int scans = 0;
        for (int tick = 0; tick < 48; tick++)
        {
            var permit = Assert.IsType<CapturePermit>(pipeline.CheckCapture(new(), engine));
            var frame = new CaptureFrame(2, 1, 8, new byte[8], pipeline.NowMs, 0, 0);
            if (pipeline.TryBeginOcr(permit, frame))
            {
                clock.Advance(TimeSpan.FromMilliseconds(latency));
                pipeline.CompleteOcr(permit, frame, ++scans <= emptyFrames ? [] : [row]);
            }
            else pipeline.CheckConsensusDeadline();
            clock.Advance(TimeSpan.FromMilliseconds(250));
        }
        Assert.Equal("group up", Assert.Single(pipeline.Messages).Body);
        Assert.InRange(scans, 2, emptyFrames + 4);
    }

    [Fact]
    public async Task DynamicBackgroundConfirmsNewChatAndDoesNotRenewBurstOnHistory()
    {
        var line = new OcrLine("[Kim]: hold the corner", new(0, 0, 180, 20), ChatChannel.Team, 1);
        var scans = new List<int>();
        var deliveries = new List<ChatMessage>();
        for (int ms = 0; ms <= 30_000; ms += 50)
        {
            var permit = Assert.IsType<CapturePermit>(pipeline.CheckCapture(new(), engine));
            var frame = new CaptureFrame(2, 1, 8, [(byte)(ms / 50), 0, 0, 0, 0, 0, 0, 0], pipeline.NowMs, 0, 0);
            bool hasText = ms is >= 10000 and < 22000;
            if (pipeline.TryBeginOcr(permit, frame, _ => ms == 900 || hasText))
            {
                scans.Add(ms);
                foreach (var item in pipeline.CompleteOcr(permit, frame, hasText ? [line] : []))
                {
                    var call = await Next();
                    Assert.Equal("hold the corner", call.Request.Text);
                    call.Reply.SetResult(new("守住拐角", ProviderId.EdgeFree));
                    deliveries.Add(await item.Completion);
                }
            }
            else Assert.Empty(pipeline.CheckConsensusDeadline());
            clock.Advance(TimeSpan.FromMilliseconds(50));
        }
        var delivered = Assert.Single(deliveries);
        Assert.Equal(delivered, Assert.Single(pipeline.Visible));
        Assert.Equal(delivered, Assert.Single(pipeline.History).Message);
        Assert.InRange(delivered.FirstObservedAtMs, 10000, 10750);
        Assert.Contains((int)delivered.FirstObservedAtMs + 250, scans);
        Assert.All(scans.Zip(scans.Skip(1)).Where(p => p.First is >= 5000 and < 9000 or >= 16000),
            p => Assert.Equal(750, p.Second - p.First));
    }

    [Fact]
    public async Task StaticChatCanStillConfirmAfterFirstOcrMissesItsDeadline()
    {
        var permit = Assert.IsType<CapturePermit>(pipeline.CheckCapture(new(), engine));
        var frame = new CaptureFrame(2, 1, 8, new byte[8], pipeline.NowMs, permit.CaptureGeneration, permit.TimelineEpoch);
        Assert.True(pipeline.TryBeginOcr(permit, frame));
        var row = new OcrLine("[Kim]: group up", new(0, 75, 180, 95), ChatChannel.Team, 1);
        clock.Advance(TimeSpan.FromMilliseconds(600));
        Assert.Empty(pipeline.CompleteOcr(permit, frame, [row]));
        clock.Advance(TimeSpan.FromMilliseconds(250));
        Assert.Empty(ObserveRows([row]));
        clock.Advance(TimeSpan.FromMilliseconds(250));
        var added = Assert.Single(ObserveRows([row]));
        var call = await Next();
        call.Reply.SetResult(new("集合", ProviderId.LocalGlossary));
        Assert.Equal(MessageStatus.Translated, (await added.Completion).Status);
    }

    [Theory]
    [InlineData("take the stairs")]
    [InlineData("group up")]
    public async Task FadedChatOnlyDispatchesAndDisplaysTheNewBottomRow(string newBody)
    {
        OcrLine Line(string text, int y) => new(text, new(0, y, 180, y + 20), ChatChannel.Team, 1);
        var first = Line("[Scout]: hold high ground", 75);
        var second = Line("[Kim]: group up", 100);
        Assert.Empty(ObserveRows([first, second]));
        clock.Advance(TimeSpan.FromMilliseconds(250));
        var original = ObserveRows([first, second]);
        Assert.Equal(2, original.Count);
        for (int i = 0; i < 2; i++)
            (await Next()).Reply.SetResult(new("已翻译", ProviderId.LocalGlossary));
        await Task.WhenAll(original.Select(commit => commit.Completion)).WaitAsync(TimeSpan.FromSeconds(5));

        for (byte background = 1; background <= 12; background++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.Empty(ObserveRows([], background: background));
        }

        OcrLine[] restored = [Line(first.Text, 50), Line(second.Text, 75), Line($"[Kim]: {newBody}", 100)];
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Empty(ObserveRows(restored));
        clock.Advance(TimeSpan.FromMilliseconds(250));
        var added = Assert.Single(ObserveRows(restored));
        Assert.Equal(3, added.Commit.Message.Seq);
        var call = await Next();
        Assert.Equal(newBody, call.Request.Text);
        call.Reply.SetResult(new("新译文", ProviderId.LocalGlossary));
        Assert.Equal(MessageStatus.Translated, (await added.Completion.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        Assert.False(translator.Calls.Reader.TryRead(out _));
        Assert.Equal(new long[] { 1, 2, 3 }, pipeline.Visible.Select(message => message.Seq));
    }

    [Fact]
    public async Task PostMatchChatMovementAndColorJitterDoNotDispatchTheKoreanRowsAgain()
    {
        const string firstBody = "다음엔 천딜넣어봐", secondBody = "아무런 방법이 없네";
        var first = new OcrLine($"[推车公主]: {firstBody}", new(0, 75, 180, 93), ChatChannel.Team, 1);
        var second = new OcrLine($"[봄속에]: {secondBody}", new(0, 100, 180, 118), ChatChannel.Team, 1);
        byte background = 0;

        IReadOnlyList<PipelineCommit> ObserveStable(params OcrLine[] rows)
        {
            clock.Advance(TimeSpan.FromMilliseconds(250));
            var firstFrame = ObserveRows(rows, background: ++background, hasBrightText: true);
            clock.Advance(TimeSpan.FromMilliseconds(250));
            return firstFrame.Concat(ObserveRows(rows, background: ++background, hasBrightText: true)).ToArray();
        }

        var original = ObserveStable(first, second);
        Assert.Equal(new[] { firstBody, secondBody }, original.Select(commit => commit.Commit.Message.Body));
        var calls = new[] { await Next(), await Next() };
        Assert.Equal(new[] { firstBody, secondBody }, calls.Select(call => call.Request.Text).Order(StringComparer.Ordinal));
        foreach (var call in calls)
            call.Reply.SetResult(new("已翻译", ProviderId.LocalGlossary));
        await Task.WhenAll(original.Select(commit => commit.Completion)).WaitAsync(TimeSpan.FromSeconds(5));

        var movedFirst = first with { BBox = new(0, 125, 180, 143) };
        var movedSecond = second with { BBox = new(0, 150, 180, 168), Channel = ChatChannel.Unknown };
        var iconDrift = second with { BBox = new(20, 150, 180, 168) };
        clock.Advance(TimeSpan.FromMilliseconds(2500));
        var moved = ObserveStable(movedFirst, movedSecond);
        clock.Advance(TimeSpan.FromMilliseconds(2500));
        var partiallyObscured = ObserveStable(iconDrift);
        clock.Advance(TimeSpan.FromMilliseconds(500));
        var restored = ObserveStable(movedFirst, iconDrift);

        Assert.Empty(moved.Concat(partiallyObscured).Concat(restored).Select(commit => commit.Commit.Message));
        Assert.False(translator.Calls.Reader.TryRead(out _));
        Assert.Equal(new long[] { 1, 2 }, pipeline.History.Select(entry => entry.Message.Seq));
        Assert.Equal(new long[] { 1, 2 }, pipeline.Visible.Select(message => message.Seq));
    }

    [Fact]
    public async Task NoisyOldCopyAndIdenticalNewRowDispatchOnlyTheNewSequence()
    {
        const string body = "wait for our team";
        var top = new OcrLine("[Scout]: hold the high ground", new(0, 0, 180, 20), ChatChannel.Team, 1);
        var old = new OcrLine($"[PrivateFox]: {body}", new(0, 40, 180, 60), ChatChannel.Team, 1);
        Assert.Empty(ObserveRows([top, old]));
        clock.Advance(TimeSpan.FromMilliseconds(250));
        var initial = ObserveRows([top, old]);
        Assert.Equal(2, initial.Count);
        var initialCalls = new[] { await Next(), await Next() };
        Assert.Equal(new[] { "hold the high ground", body }, initialCalls.Select(call => call.Request.Text).Order());
        foreach (var call in initialCalls) call.Reply.SetResult(new("首轮译文", ProviderId.LocalGlossary));
        await Task.WhenAll(initial.Select(item => item.Completion)).WaitAsync(TimeSpan.FromSeconds(5));

        var noisy = old with { Text = "[PrivateFox]: wait for oar team", Channel = ChatChannel.Unknown };
        var secondCopy = old with { BBox = new(0, 80, 180, 100) };
        pipeline.InvalidateCaptureGeneration();
        clock.Advance(TimeSpan.FromMilliseconds(250));
        Assert.Empty(ObserveRows([top, noisy, secondCopy]));
        clock.Advance(TimeSpan.FromMilliseconds(250));
        var repeated = Assert.Single(ObserveRows([top, noisy, secondCopy]));
        Assert.Equal(3, repeated.Commit.Message.Seq);
        var request = await Next();
        Assert.Equal(body, request.Request.Text);
        request.Reply.SetResult(new("重复发言的译文", ProviderId.LocalGlossary));
        Assert.Equal(MessageStatus.Translated, (await repeated.Completion.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        Assert.False(translator.Calls.Reader.TryRead(out _));
        Assert.Equal(new long[] { 1, 2, 3 }, pipeline.Visible.Select(message => message.Seq));
    }

    [Fact]
    public async Task FullwidthAndDamagedPrefixesAreKeptOutOfTranslationIncludingNearbyWrappedLines()
    {
        pipeline.RecordCopiedReply("my recent reply", pipeline.NowMs);
        gate.UpdatePolicy(gate.Snapshot.Config with { Filters = new() { DisplayName = "MyName" } });
        OcrLine[] rows = new[] { "［BlueFox 01］：集合", "[Red:Wolf]: hold the bridge", "until I arrive",
            "［PrivateFox 09］ protect our team", "keep moving", "［MyName］：my recent reply", "unprefixed map sign" }
            .Select((line, i) => new OcrLine(line, new(0, i * 21, 100, i * 21 + 18),
                i == 6 ? ChatChannel.All : ChatChannel.Team, 1)).ToArray();
        Assert.Empty(ObserveRows(rows));
        clock.Advance(TimeSpan.FromMilliseconds(250));
        var commits = ObserveRows(rows);
        Assert.Equal(4, commits.Count);
        Assert.Equal(MessageStatus.SkippedLocal, commits[0].Commit.Message.Status);
        Assert.Equal("Red:Wolf", commits[1].Commit.Message.SenderName);
        Assert.Equal(MessageStatus.SkippedLocal, commits[2].Commit.Message.Status);
        Assert.Contains("PrivateFox", commits[2].Commit.Message.Body);
        Assert.Equal(MessageStatus.SuppressedSelfEcho, commits[3].Commit.Message.Status);
        var call = await Next();
        Assert.Equal("hold the bridge until I arrive", call.Request.Text);
        Assert.False(translator.Calls.Reader.TryRead(out _));
        call.Reply.SetResult(null);
        await Task.WhenAll(commits.Select(c => c.Completion));
    }

    [Theory]
    [InlineData("BlueFox 01］集合")]
    [InlineData("BlueFox 01：集合")]
    [InlineData("BlueFox (Ana)：集合")]
    [InlineData("［蓝狐（Ana）:集合")]
    public async Task OnlyConfirmedBodyReachesHttpAfterDamagedPrefixAndParentheticalRow(string damaged)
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
        Assert.Equal(new[] { MessageStatus.SkippedLocal, MessageStatus.Pending, MessageStatus.SkippedLocal, MessageStatus.SkippedLocal,
            MessageStatus.SuppressedSelfEcho, MessageStatus.SkippedLocal }, commits.Select(c => c.Commit.Message.Status));
        Assert.Equal(damaged, commits[0].Commit.Message.Body);
        Assert.Equal("(after the next fight)", commits[2].Commit.Message.Body);
        Assert.Equal(damaged, commits[3].Commit.Message.Body);
        var completed = await Task.WhenAll(commits.Select(c => c.Completion)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(MessageStatus.Translated, completed[1].Status);
        Assert.True(bodies.Reader.TryRead(out var body));
        Assert.Equal("wait", body);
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
            bodies.TryWrite(json.RootElement.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString()!);
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"finish_reason":"stop","message":{"content":"等下波团战"}}]}""")
            };
        }
    }

    [Theory]
    [InlineData("Kim joined the team", "voice channel.")]
    [InlineData("Kim (Kirlko) wants to attack the objective!", null)]
    [InlineData("Kim (安娜)需要治疗", null)]
    [InlineData("Kim (An0) wants to attack", "the objective!")]
    [InlineData("Mercy (雾子)对Kim (士兵:76)说：你好！", null)]
    [InlineData("Mercy (雾子)对", "Kim (士兵:76)说：你好！")]
    [InlineData("Mercy (黑影)正在等待", "复活！(7秒)")]
    [InlineData("Mercy (黑影)正在等待", "复活！(7秒)", true)]
    [InlineData("(Lee and the tank)", null)]
    [InlineData("WELCOME TO BUSAN", null)]
    public async Task SplitSystemAndDamagedWheelDoNotReachHttpOrAiContext(string first, string? second, bool extraColumn = false)
    {
        var requests = Channel.CreateUnbounded<JsonElement>();
        using var policy = new PolicyGate(new AppConfig { TranslationMode = TranslationMode.Ai, AllowAiFallback = false },
            (_, _) => new AiPayloadRecorder(requests.Writer), timeProvider: clock);
        using var subject = new PipelineCoordinator(policy, new HybridTranslator(policy, new GlossaryStore(), clock), clock);
        int x = extraColumn ? 240 : 0;
        List<OcrLine> rows = [
            new("[Lee]: hold the point", new(x, 0, x + 120, 20), ChatChannel.Team, 1),
            new(first, new(x, 21, x + 120, 41), ChatChannel.Team, 1)
        ];
        if (second != null) rows.Add(new(second, new(x, 42, x + 120, 62), ChatChannel.Team, 1));
        if (extraColumn) rows.Add(new("ON THE AIR", new(0, 42, 120, 62), ChatChannel.Team, 1));
        rows.Add(new("[Peer]: push the bridge now", new(x, 90, x + 120, 110), ChatChannel.Team, 1));
        Assert.Empty(ObserveRows(rows, subject));
        clock.Advance(TimeSpan.FromMilliseconds(250));
        await Task.WhenAll(ObserveRows(rows, subject).Select(commit => commit.Completion)).WaitAsync(TimeSpan.FromSeconds(5));

        List<JsonElement> messages = [];
        while (requests.Reader.TryRead(out var payload)) messages.Add(payload);
        Assert.Equal(2, messages.Count);
        Assert.Equal(new[] { "hold the point", "push the bridge now" },
            messages.Select(message => message.EnumerateArray().Last().GetProperty("content").GetString()).Order());
        var next = Assert.Single(messages, message => message.GetArrayLength() == 4);
        Assert.Equal(new[] { "hold the point" },
            JsonSerializer.Deserialize<string[]>(next[1].GetProperty("content").GetString()!));
    }

    [Fact]
    public async Task DisabledSystemFilterKeepsEventsLocalAndAnAmbiguousTailOutOfHttp()
    {
        var bodies = Channel.CreateUnbounded<string>();
        var config = new AppConfig
        {
            TranslationMode = TranslationMode.Ai, AllowAiFallback = false,
            Filters = new() { EnableSystemFilter = false }
        };
        using var policy = new PolicyGate(config, (_, _) => new JsonBodyRecorder(bodies.Writer), timeProvider: clock);
        using var subject = new PipelineCoordinator(policy, new HybridTranslator(policy, new GlossaryStore(), clock), clock);
        OcrLine[] rows = [
            new("[Lee]: hold the point", new(0, 0, 120, 20), ChatChannel.Team, 1),
            new(": an uncertain tail", new(0, 22, 120, 42), ChatChannel.Team, 1),
            new("[System]: the lobby is closing", new(0, 75, 120, 95), ChatChannel.SystemAlert, 1),
            new("[Kim] (Ana): I need healing", new(0, 110, 120, 130), ChatChannel.Team, 1)
        ];
        Assert.Empty(ObserveRows(rows, subject));
        clock.Advance(TimeSpan.FromMilliseconds(250));
        var messages = await Task.WhenAll(ObserveRows(rows, subject).Select(commit => commit.Completion)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new[] { MessageStatus.Translated, MessageStatus.SkippedLocal, MessageStatus.SkippedLocal },
            messages.Select(message => message.Status));
        Assert.True(bodies.Reader.TryRead(out string? body));
        Assert.Equal("hold the point", body);
        Assert.False(bodies.Reader.TryRead(out _));
        Assert.All(messages, message => Assert.False(message.IsAiContextEligible));
    }

    [Fact]
    public async Task AiContextContainsOnlyThreeEligibleBodiesAndDoesNotSurviveEpochOrPolicyChanges()
    {
        var recordings = Channel.CreateUnbounded<JsonElement>();
        var config = new AppConfig
        {
            TranslationMode = TranslationMode.Ai, AllowAiFallback = false,
            Filters = new() { EnableSystemFilter = false, EnableWhisper = false }
        };
        using var policy = new PolicyGate(config, (_, _) => new AiPayloadRecorder(recordings.Writer), timeProvider: clock);
        using var subject = new PipelineCoordinator(policy, new HybridTranslator(policy, new GlossaryStore(), clock), clock);

        async Task<IReadOnlyList<ChatMessage>> Rows(params (string Text, ChatChannel Channel)[] entries)
        {
            subject.InvalidateCaptureGeneration();
            clock.Advance(TimeSpan.FromMilliseconds(250));
            var rows = entries.Select((row, i) => new OcrLine(row.Text, new(0, i * 24, 180, i * 24 + 16), row.Channel, 1)).ToArray();
            Assert.Empty(ObserveRows(rows, subject));
            clock.Advance(TimeSpan.FromMilliseconds(250));
            var commits = ObserveRows(rows, subject);
            return await Task.WhenAll(commits.Select(item => item.Completion)).WaitAsync(TimeSpan.FromSeconds(5));
        }

        async Task<JsonElement> Current(string expectedText = "watch left from the high ground")
        {
            JsonElement messages;
            do { messages = await recordings.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)); }
            while (messages.EnumerateArray().Last().GetProperty("content").GetString() != expectedText);
            return messages;
        }

        await Rows(("[OldNick]: 第一条过多应淘汰", ChatChannel.Team), ("[PrivateOne]: 向后退", ChatChannel.Team),
            ("[PrivateTwo]: 守在墙边", ChatChannel.Team), ("[PrivateThree]: 等治疗", ChatChannel.Group),
            ("[System]: the lobby is closing", ChatChannel.SystemAlert), ("[SecretWhisper]: 保密内容", ChatChannel.Whisper),
            ("HiddenWheel (Ana)：集合", ChatChannel.Team), ("[VoiceUser] (Ana)：need health", ChatChannel.Team),
            ("[CurrentNick]: watch left from the high ground", ChatChannel.Team));
        var messages = await Current();
        Assert.Equal(4, messages.GetArrayLength());
        Assert.Equal("user", messages[3].GetProperty("role").GetString());
        Assert.Equal(new[] { "向后退", "守在墙边", "等治疗" },
            JsonSerializer.Deserialize<string[]>(messages[1].GetProperty("content").GetString()!));
        Assert.DoesNotContain("Nick", messages.GetRawText());
        Assert.DoesNotContain("Private", messages.GetRawText());
        Assert.DoesNotContain("HiddenWheel", messages.GetRawText());
        Assert.DoesNotContain("lobby", messages.GetRawText());
        Assert.DoesNotContain("need health", messages.GetRawText());

        await Rows(("[PolicyOld]: 旧策略正文", ChatChannel.Team));
        policy.UpdatePolicy(config with { Model = "changed-model" });
        const string afterPolicyChange = "watch right from the high ground";
        await Rows(($"[CurrentNick]: {afterPolicyChange}", ChatChannel.Team));
        Assert.Equal(2, (await Current(afterPolicyChange)).GetArrayLength());
        await Rows(("[EpochOld]: 旧对局正文", ChatChannel.Team));
        subject.ResetEpoch();
        const string firstAfterReset = "hold the new corner after regrouping";
        await Rows(($"[CurrentNick]: {firstAfterReset}", ChatChannel.Team));
        Assert.Equal(2, (await Current(firstAfterReset)).GetArrayLength());

        await Rows(("[FreshNick]: 守在右边", ChatChannel.Team));
        clock.Advance(TimeSpan.FromSeconds(60));
        const string firstAfterExpiry = "push through the river entrance";
        await Rows(($"[CurrentNick]: {firstAfterExpiry}", ChatChannel.Team));
        Assert.Equal(2, (await Current(firstAfterExpiry)).GetArrayLength());
    }

    [Theory]
    [InlineData(TranslationMode.Free, true, false)]
    [InlineData(TranslationMode.LocalOnly, true, false)]
    [InlineData(TranslationMode.Ai, false, false)]
    [InlineData(TranslationMode.Ai, true, true)]
    public async Task InboundContextAndDeadlineFollowConfiguredPolicy(TranslationMode mode, bool enableContext, bool expected)
    {
        using var policy = new PolicyGate(new AppConfig
        {
            TranslationMode = mode, EnableAiContext = enableContext, AiTimeoutMs = 8000, AllowAiFallback = false
        });
        using var subject = new PipelineCoordinator(policy, translator, clock);
        OcrLine[] rows =
        [
            new("[Alpha]: 先撤退", new(0, 0, 140, 16), ChatChannel.Team, 1),
            new("[Beta]: protect the high ground", new(0, 24, 140, 40), ChatChannel.Team, 1)
        ];
        Assert.Empty(ObserveRows(rows, subject));
        clock.Advance(TimeSpan.FromMilliseconds(250));
        var commits = ObserveRows(rows, subject);
        var call = await Next();
        Assert.Equal(expected ? ["先撤退"] : Array.Empty<string>(), call.Request.AiContext.Select(line => line.Body).ToArray());
        Assert.Equal(TimeSpan.FromMilliseconds(mode == TranslationMode.Ai ? 8750 : 3750), call.Remaining);
        call.Reply.SetResult(new("守高台", ProviderId.LocalGlossary));
        await Task.WhenAll(commits.Select(item => item.Completion));
    }

    [Fact]
    public async Task HistoryKeepsLatestHundredTranslatedRowsAndClearsOnEpochChange()
    {
        using var policy = new PolicyGate(new AppConfig());
        using var subject = new PipelineCoordinator(policy, new InstantTranslator(), clock);
        for (int i = 0; i < 103; i++)
        {
            subject.InvalidateCaptureGeneration();
            var rows = new[] { new OcrLine($"[Kim]: defend the tower at sector {i}", new(0, 0, 140, 16), ChatChannel.Team, 1) };
            clock.Advance(TimeSpan.FromMilliseconds(250));
            Assert.Empty(ObserveRows(rows, subject));
            clock.Advance(TimeSpan.FromMilliseconds(250));
            var commit = Assert.Single(ObserveRows(rows, subject));
            Assert.Equal(MessageStatus.Translated, (await commit.Completion.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        }
        var history = subject.History;
        Assert.Equal(100, history.Count);
        Assert.EndsWith("sector 3", history[0].Message.Body);
        Assert.EndsWith("sector 102", history[^1].Message.Body);
        Assert.True(history[0].ObservedAt < history[^1].ObservedAt);
        subject.ResetEpoch();
        Assert.Empty(subject.History);
        Assert.Empty(subject.Visible);
    }

    private sealed class InstantTranslator : ITranslator
    {
        public Task<TranslationResult?> TranslateAsync(TranslationRequest request, TimeSpan remaining, CancellationToken ct) =>
            Task.FromResult<TranslationResult?>(new("守住塔楼", ProviderId.LocalGlossary));
    }

    [Theory]
    [InlineData("candidate-echo")]
    [InlineData("ambiguous-wrap")]
    [InlineData("bound-short-echo")]
    [InlineData("upgraded-config")]
    public async Task ContextPrivacySurvivesRealConsensusAndRecordedHttp(string scenario)
    {
        var recordings = Channel.CreateUnbounded<JsonElement>();
        var config = new AppConfig
        {
            TranslationMode = TranslationMode.Ai, AllowAiFallback = false,
            Filters = new() { DisplayName = scenario == "bound-short-echo" ? "LocalPlayer" : null }
        };
        if (scenario == "upgraded-config")
        {
            var folder = Directory.CreateTempSubdirectory();
            try
            {
                string path = Path.Combine(folder.FullName, "config.json");
                File.WriteAllText(path, """{"HasAcceptedPrivacyNotice":true,"TranslationMode":1,"AllowAiFallback":false}""");
                config = new ConfigStore(path).Load();
                Assert.False(config.EnableAiContext);
            }
            finally { folder.Delete(true); }
        }
        using var policy = new PolicyGate(config, (_, _) => new AiPayloadRecorder(recordings.Writer), timeProvider: clock);
        var hybrid = new HybridTranslator(policy, new GlossaryStore(), clock);
        using var subject = new PipelineCoordinator(policy, hybrid, clock);
        string priorBody = scenario switch
        {
            "candidate-echo" => "staged reply with unique words",
            "ambiguous-wrap" => "hold their bridge",
            "bound-short-echo" => "ごめん",
            _ => "先等一下"
        };
        if (scenario == "bound-short-echo")
        {
            var reply = await hybrid.TranslateAsync(new("抱歉我的", DetectedLanguage.Chinese, DetectedLanguage.Japanese,
                TranslationDirection.Outgoing, policy.Snapshot.Generation), TimeSpan.FromSeconds(3), default);
            Assert.Equal(new TranslationResult(priorBody, ProviderId.LocalGlossary), reply);
            subject.RecordCopiedReply(reply!.Text, subject.NowMs);
        }
        if (scenario == "candidate-echo") subject.RecordCopiedReply(priorBody, subject.NowMs);
        OcrLine[] earlier = scenario == "ambiguous-wrap"
            ? [new("[LocalPlayer]: hold their bridge", new(0, 0, 180, 16), ChatChannel.Team, 1),
                new(": incoming second row", new(0, 18, 180, 34), ChatChannel.Team, 1)]
            : [new($"[LocalPlayer]: {priorBody}", new(0, 0, 180, 16), ChatChannel.Team, 1)];
        OcrLine trusted = new("[Trusted]: 我先撤退", new(0, 85, 180, 101), ChatChannel.Team, 1);
        var first = await CommitRows([.. earlier, trusted]);
        var commit = first[0].Commit;
        Assert.Equal(priorBody, commit.Message.Body);
        if (scenario == "candidate-echo")
        {
            Assert.Equal("LocalPlayer", commit.SuggestedDisplayName);
            Assert.True(commit.SuppressAutoTargetLangUpdate);
        }
        if (scenario == "bound-short-echo") Assert.Equal(MessageStatus.SuppressedSelfEcho, commit.Message.Status);
        if (scenario is "candidate-echo" or "ambiguous-wrap")
            Assert.Equal(priorBody, Assert.Single(Drain()).EnumerateArray().Last().GetProperty("content").GetString());
        else Assert.Empty(Drain());

        subject.InvalidateCaptureGeneration();
        const string currentText = "take the right stairs after they rotate";
        var next = Assert.Single(await CommitRows([new($"[Peer]: {currentText}", new(0, 0, 180, 16), ChatChannel.Team, 1)]));
        Assert.Equal(MessageStatus.Translated, (await next.Completion).Status);
        var messages = Assert.Single(Drain());
        Assert.Equal(currentText, messages.EnumerateArray().Last().GetProperty("content").GetString());
        if (scenario == "upgraded-config") Assert.Equal(2, messages.GetArrayLength());
        else
        {
            Assert.Equal(4, messages.GetArrayLength());
            Assert.Equal(["我先撤退"], JsonSerializer.Deserialize<string[]>(messages[1].GetProperty("content").GetString()!)!);
        }

        async Task<IReadOnlyList<PipelineCommit>> CommitRows(OcrLine[] rows)
        {
            clock.Advance(TimeSpan.FromMilliseconds(250));
            Assert.Empty(ObserveRows(rows, subject));
            clock.Advance(TimeSpan.FromMilliseconds(250));
            var commits = ObserveRows(rows, subject);
            await Task.WhenAll(commits.Select(item => item.Completion)).WaitAsync(TimeSpan.FromSeconds(5));
            return commits;
        }

        List<JsonElement> Drain()
        {
            List<JsonElement> messages = [];
            while (recordings.Reader.TryRead(out var request)) messages.Add(request);
            return messages;
        }
    }

    [Theory]
    [InlineData("[luckyFox]:까빙", "可惜差一点")]
    [InlineData("[Fox]:ㄲㅂ", "可惜差一点")]
    [InlineData("[Fox]:ㄹo?", "真的？")]
    [InlineData("[]:조선말로해라", "说韩语吧")]
    [InlineData("[]:가지가지한다", "真是什么花样都有")]
    public async Task KoreanChatReachesOverlayEvenWhenAiIsUnavailable(string text, string expected)
    {
        var config = new AppConfig { TranslationMode = TranslationMode.Ai, AiTimeoutMs = 3500, AllowAiFallback = false };
        int calls = 0;
        using var policy = new PolicyGate(config, (_, _) => new DispatchRecorder((_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }), timeProvider: clock);
        using var subject = new PipelineCoordinator(policy, new HybridTranslator(policy, new GlossaryStore(), clock), clock);
        OcrLine[] rows = [new(text, new(55, 304, 209, 341), ChatChannel.Team, 1)];
        Assert.Empty(ObserveRows(rows, subject));
        clock.Advance(TimeSpan.FromMilliseconds(300));
        var commit = Assert.Single(ObserveRows(rows, subject));
        var result = await commit.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(MessageStatus.Translated, result.Status);
        Assert.Equal(expected, Assert.Single(subject.Visible).TranslatedText);
        if (text.StartsWith("[]"))
        {
            Assert.False(result.MayTranslateRemotely);
            Assert.False(result.MayUseAsContext);
            var restored = rows[0] with { Text = text.Replace("[]", "[Fox]") };
            clock.Advance(TimeSpan.FromMilliseconds(750));
            Assert.Empty(ObserveRows([restored], subject, background: 1));
            clock.Advance(TimeSpan.FromMilliseconds(750));
            Assert.Empty(ObserveRows([restored], subject, background: 2));
        }
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task EmptyKoreanNameWithNoGlossaryHitNeedsAConfirmedSenderBeforeDispatch()
    {
        var row = new OcrLine("[]:지금 모여주세요", new(0, 25, 180, 45), ChatChannel.All, 1);
        Assert.Empty(ObserveRows([row]));
        var original = await Assert.Single(After(250, 0, row)).Completion;
        Assert.Equal(MessageStatus.SkippedLocal, original.Status);
        Assert.False(translator.Calls.Reader.TryRead(out _));
        var complete = row with { Text = "[Peer]:지금 모여주세요" };
        Assert.Empty(After(750, 1, complete));
        var result = Assert.Single(After(250, 1, complete));
        var call = await Next();
        Assert.Equal("지금 모여주세요", call.Request.Text);
        call.Reply.SetResult(new("现在集合", ProviderId.EdgeFree));
        Assert.Equal(original.Seq, (await result.Completion).Seq);
    }

    [Fact]
    public async Task IncomingAiTimeoutWithoutFallbackIsIdentifiableWithoutRecordingChat()
    {
        var config = new AppConfig { TranslationMode = TranslationMode.Ai, AllowAiFallback = false, AiTimeoutMs = 3500 };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var policy = new PolicyGate(config, (_, _) => new DispatchRecorder(async (_, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException();
        }), timeProvider: clock);
        var hybrid = new HybridTranslator(policy, new GlossaryStore(), clock);
        using var subject = new PipelineCoordinator(policy, hybrid, clock);
        var observations = new List<ProviderObservation>();
        hybrid.ProviderObserved += observations.Add;
        OcrLine[] rows = [new("[Peer]: wait at the upper passage", new(0, 0, 180, 16), ChatChannel.Team, 1)];
        Assert.Empty(ObserveRows(rows, subject));
        clock.Advance(TimeSpan.FromMilliseconds(250));
        var commit = Assert.Single(ObserveRows(rows, subject));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromMilliseconds(3500));
        var result = await commit.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(MessageStatus.Failed, result.Status);
        var observation = Assert.Single(observations);
        Assert.Equal(ProviderOutcome.TimedOut, observation.Outcome);
        Assert.Equal(result.TimelineEpoch, observation.IncomingTimeoutEpoch);
        Assert.Empty(subject.History);
        Assert.Empty(subject.Visible);
    }

    [Fact]
    public async Task SlowAiPassesControlToTheActualFreeChainWithinPipelineDeadline()
    {
        var aiStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ai = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatches = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var config = new AppConfig { TranslationMode = TranslationMode.Ai, AiTimeoutMs = 6000, AllowAiFallback = true };
        using var policy = new PolicyGate(config, (_, _) => new DispatchRecorder(async (request, token) =>
        {
            var uri = request.RequestUri!;
            dispatches.Enqueue(uri.Host);
            if (uri.Host == "api.deepseek.com")
            {
                aiStarted.TrySetResult();
                return await ai.Task.WaitAsync(token);
            }
            if (uri.Host == "cn.bing.com") return new(HttpStatusCode.ServiceUnavailable);
            Assert.Equal("api.mymemory.translated.net", uri.Host);
            Assert.Equal("wait at the upper passage", System.Web.HttpUtility.ParseQueryString(uri.Query)["q"]);
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"responseStatus":200,"responseData":{"translatedText":"在上层通道等候"}}""")
            };
        }), timeProvider: clock);
        using var subject = new PipelineCoordinator(policy, new HybridTranslator(policy, new GlossaryStore(), clock), clock);
        OcrLine[] rows = [new("[Peer]: wait at the upper passage", new(0, 0, 180, 16), ChatChannel.Team, 1)];
        Assert.Empty(ObserveRows(rows, subject));
        clock.Advance(TimeSpan.FromMilliseconds(250));
        var commit = Assert.Single(ObserveRows(rows, subject));
        await aiStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromMilliseconds(5999));
        Assert.False(commit.Completion.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        var result = await commit.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(MessageStatus.Translated, result.Status);
        Assert.Equal("在上层通道等候", result.TranslatedText);
        Assert.Equal(["api.deepseek.com", "cn.bing.com", "api.mymemory.translated.net"], dispatches.ToArray());
    }

    private sealed class DispatchRecorder(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request, token);
    }

    private sealed class AiPayloadRecorder(ChannelWriter<JsonElement> recordings) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            recordings.TryWrite(json.RootElement.GetProperty("messages").Clone());
            return new(HttpStatusCode.OK) { Content = new StringContent("""{"choices":[{"message":{"content":"注意左边高台"}}]}""") };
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

    private static readonly OcrLine Residual = new("]: hold near the bridge", new(0, 25, 180, 45), ChatChannel.Team, 1);
    private static readonly OcrLine Restored = Residual with { Text = "[Scout]: hold near the bridge" };

    private IReadOnlyList<PipelineCommit> After(int delayMs, byte background, params OcrLine[] rows)
    {
        clock.Advance(TimeSpan.FromMilliseconds(delayMs));
        return ObserveRows(rows, background: background);
    }

    [Fact]
    public async Task ResidualOnlyEntersTransportOnceAfterItsSenderIsConfirmed()
    {
        Assert.Empty(ObserveRows([Residual]));
        var original = await Assert.Single(After(250, 0, Residual)).Completion;
        Assert.Equal(MessageStatus.SkippedLocal, original.Status);
        Assert.Empty(After(750, 1, Restored));
        Assert.False(translator.Calls.Reader.TryRead(out _));
        var item = Assert.Single(After(250, 1, Restored));
        Assert.False(item.Commit.SuppressAutoTargetLangUpdate);
        var call = await Next();
        Assert.Equal("hold near the bridge", call.Request.Text);
        call.Reply.SetResult(new("守住桥头", ProviderId.EdgeFree));
        var translated = await item.Completion;
        Assert.Equal((original.DisplayOrder, original.FirstObservedAtMs, "Scout", MessageStatus.Translated),
            (translated.DisplayOrder, translated.FirstObservedAtMs, translated.SenderName, translated.Status));
        Assert.Empty(After(750, 2, Residual));
        Assert.Empty(After(750, 3, Restored));
        Assert.Equal(translated, Assert.Single(pipeline.Messages));
        Assert.Equal(translated, Assert.Single(pipeline.Visible));
        Assert.Equal(translated, Assert.Single(pipeline.History).Message);
        Assert.False(translator.Calls.Reader.TryRead(out _));
    }

    [Theory]
    [InlineData(true, MessageStatus.SuppressedSelfEcho)]
    [InlineData(false, MessageStatus.Expired)]
    public async Task RestoredRowChecksSelfEchoAndAgeAtOriginalObservation(bool self, MessageStatus expected)
    {
        gate.UpdatePolicy(new AppConfig { TranslationMode = TranslationMode.Ai, EnableAiContext = true,
            AiTimeoutMs = 2000, AllowAiFallback = false, Filters = new() { DisplayName = "Scout" } });
        if (self) pipeline.RecordCopiedReply("hold near the bridge", pipeline.NowMs);
        Assert.Empty(ObserveRows([Residual]));
        Assert.Single(After(250, 0, Residual));
        Assert.Empty(After(self ? 750 : 4000, 1, Restored));
        var item = Assert.Single(After(250, 1, Restored));
        Assert.Equal(expected, (await item.Completion).Status);
        Assert.Equal(expected, Assert.Single(pipeline.Messages).Status);
        Assert.Empty(pipeline.History);
        Assert.Empty(pipeline.Visible);
        Assert.False(translator.Calls.Reader.TryRead(out _));
        var next = new OcrLine("[Ana]: take the stairs", new(0, 50, 180, 70), ChatChannel.Team, 1);
        Assert.Empty(After(750, 2, Restored, next));
        var fresh = Assert.Single(After(250, 2, Restored, next));
        var call = await Next();
        Assert.Empty(call.Request.AiContext);
        call.Reply.SetResult(new("走楼梯", ProviderId.EdgeFree));
        await fresh.Completion;
        if (!self) Assert.True(item.Commit.SuppressAutoTargetLangUpdate);
    }

    [Fact]
    public async Task StaticPartialOcrRetriesWhenTheRecoveredSenderDisappearsOnConfirmation()
    {
        var top = new OcrLine("[Kim]: 守高台", new(0, 0, 180, 20), ChatChannel.Team, 1);
        Assert.Empty(ObserveRows([top, Residual]));
        Assert.Equal(2, After(250, 0, top, Residual).Count);
        Assert.Empty(After(750, 1, top, Restored));
        Assert.Empty(After(250, 1, top));
        Assert.Empty(After(250, 1, top, Restored));
        var restored = Assert.Single(After(250, 1, top, Restored));
        Assert.Equal(2, restored.Commit.Message.Seq);
        (await Next()).Reply.SetResult(new("守住桥头", ProviderId.EdgeFree));
        Assert.Equal(MessageStatus.Translated, (await restored.Completion).Status);
        Assert.Equal("Scout", Assert.Single(pipeline.Visible).SenderName);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RestorationCannotUseAnInFlightConfirmationFromAPreviousGeneration(bool resetEpoch)
    {
        Assert.Empty(ObserveRows([Residual]));
        Assert.Single(After(250, 0, Residual));
        Assert.Empty(After(750, 1, Restored));
        clock.Advance(TimeSpan.FromMilliseconds(250));
        var permit = Assert.IsType<CapturePermit>(pipeline.CheckCapture(new(), engine));
        var frame = new CaptureFrame(2, 1, 8, [1, 0, 0, 0, 0, 0, 0, 0], pipeline.NowMs, 0, 0);
        Assert.True(pipeline.TryBeginOcr(permit, frame, _ => false));
        if (resetEpoch) pipeline.ResetEpoch();
        else pipeline.InvalidateCaptureGeneration();
        Assert.Empty(pipeline.CompleteOcr(permit, frame, [Restored]));
        Assert.Empty(After(250, 1, Restored));
        if (resetEpoch) Assert.Empty(pipeline.Messages);
        else Assert.Null(Assert.Single(pipeline.Messages).SenderName);
        Assert.False(translator.Calls.Reader.TryRead(out _));
    }

    [Fact]
    public async Task RestoringBetweenKnownRowsKeepsHistoryOrderAndDoesNotAppendOldContext()
    {
        gate.UpdatePolicy(new AppConfig { TranslationMode = TranslationMode.Ai, EnableAiContext = true });
        var top = new OcrLine("[Kim]: 守高台", new(0, 0, 180, 20), ChatChannel.Team, 1);
        var newer = new OcrLine("[Zoe]: take the stairs", new(0, 50, 180, 70), ChatChannel.Team, 1);
        var last = new OcrLine("[Ana]: follow the tank", new(0, 75, 180, 95), ChatChannel.Team, 1);
        Assert.Empty(ObserveRows([top, Residual, newer]));
        var first = After(250, 0, top, Residual, newer);
        Assert.Equal(3, first.Count);
        (await Next()).Reply.SetResult(new("走楼梯", ProviderId.EdgeFree));
        await Task.WhenAll(first.Select(c => c.Completion));
        Assert.Empty(After(750, 1, top, Restored, newer));
        var restored = Assert.Single(After(250, 1, top, Restored, newer));
        Assert.Equal(2, restored.Commit.Message.Seq);
        Assert.True(restored.Commit.SuppressAutoTargetLangUpdate);
        var restoredCall = await Next();
        Assert.Equal(["守高台"], restoredCall.Request.AiContext.Select(c => c.Body));
        restoredCall.Reply.SetResult(new("守住桥头", ProviderId.EdgeFree));
        await restored.Completion;
        Assert.Equal([2L, 3L], pipeline.Visible.Select(m => m.Seq));
        Assert.Equal([2L, 3L], pipeline.History.Select(m => m.Message.Seq));
        Assert.Empty(After(750, 2, top, Restored, newer, last));
        var fresh = Assert.Single(After(250, 2, top, Restored, newer, last));
        var call = await Next();
        Assert.Equal(["守高台", "take the stairs"], call.Request.AiContext.Select(c => c.Body));
        call.Reply.SetResult(new("跟紧坦克", ProviderId.EdgeFree));
        await fresh.Completion;
    }

    [Fact]
    public async Task LateClipboardAcceptanceCannotCrossEpoch()
    {
        long original = pipeline.TimelineEpoch;
        pipeline.ResetEpoch();
        pipeline.RecordCopiedReply(original, "request 1", pipeline.NowMs);
        var item = Assert.Single(Commit(1));
        Assert.Null(item.Commit.SuggestedDisplayName);
        (await Next()).Reply.SetResult(null);
        await item.Completion;
    }

    [Fact]
    public async Task BurstReservesLocalAndSkipsDoomedFourthWave()
    {
        var requests = Channel.CreateUnbounded<TaskCompletionSource<HttpResponseMessage>>();
        using var policy = new PolicyGate(new() { TranslationMode = TranslationMode.Ai, AllowAiFallback = true,
            EnableAiContext = false }, (_, _) => new WaveHandler(requests), timeProvider: clock);
        using var subject = new PipelineCoordinator(policy, new HybridTranslator(policy, new(), clock), clock);
        var rows = Enumerable.Range(1, 20).Select(i => new OcrLine(i == 20 ? "[Kim]: group up" : $"[Kim]: remote line {i}",
            new RectD(0, 30 * i, 180, 30 * i + 20), ChatChannel.Team, 1)).ToArray();
        Assert.Empty(ObserveRows(rows, subject));
        clock.Advance(TimeSpan.FromMilliseconds(250));
        var commits = ObserveRows(rows, subject);
        Assert.Equal(20, commits.Count);
        for (int wave = 0; wave < 3; wave++)
        {
            List<TaskCompletionSource<HttpResponseMessage>> batch = [];
            for (int i = 0; i < 3; i++)
                batch.Add(await requests.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)));
            clock.Advance(TimeSpan.FromMilliseconds(2300));
            foreach (var reply in batch) reply.SetResult(new(HttpStatusCode.OK)
                { Content = new StringContent("""{"choices":[{"message":{"content":"绕左"}}]}""") });
        }
        var messages = await Task.WhenAll(commits.Select(c => c.Completion)).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(MessageStatus.Translated, messages[^1].Status);
        Assert.Equal(10, messages.Count(m => m.Status == MessageStatus.Translated));
        Assert.False(requests.Reader.TryRead(out _));
        Assert.Equal(20, messages.Select(m => m.Seq).Distinct().Count());
        Assert.Equal(subject.Visible.OrderBy(m => m.DisplayOrder), subject.Visible);
    }

    private sealed class WaveHandler(Channel<TaskCompletionSource<HttpResponseMessage>> requests) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var result = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            requests.Writer.TryWrite(result);
            return result.Task.WaitAsync(ct);
        }
    }

    [Fact]
    public async Task BurstResolvesWarmL1CacheWithoutEnteringRemoteQueueAndLocalOnlySkipsCache()
    {
        var requests = Channel.CreateUnbounded<TaskCompletionSource<HttpResponseMessage>>();
        using var policy = new PolicyGate(new()
        {
            TranslationMode = TranslationMode.Ai, AllowAiFallback = false, EnableAiContext = false
        }, (_, _) => new WaveHandler(requests), timeProvider: clock);
        var hybrid = new HybridTranslator(policy, new(), clock);
        using var subject = new PipelineCoordinator(policy, hybrid, clock);

        // Warm L1 cache with a non-glossary phrase.
        var warmRows = new[] { new OcrLine("[Kim]: watch the left stairs", new(0, 0, 180, 20), ChatChannel.Team, 1) };
        Assert.Empty(ObserveRows(warmRows, subject));
        clock.Advance(TimeSpan.FromMilliseconds(250));
        var warmCommit = Assert.Single(ObserveRows(warmRows, subject));
        var warmReq = await requests.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        warmReq.SetResult(new(HttpStatusCode.OK) { Content = new StringContent("""{"choices":[{"message":{"content":"看左边楼梯"}}]}""") });
        Assert.Equal("看左边楼梯", (await warmCommit.Completion.WaitAsync(TimeSpan.FromSeconds(2))).TranslatedText);

        // Burst 20 lines where the last line hits L1 cache while the first 19 saturate the remote queue.
        subject.InvalidateCaptureGeneration();
        var rows = Enumerable.Range(1, 20).Select(i => new OcrLine(
            i == 20 ? "[Ana]: watch the left stairs" : $"[Kim]: burst remote line {i}",
            new RectD(0, 30 * i, 180, 30 * i + 20), ChatChannel.Team, 1)).ToArray();
        Assert.Empty(ObserveRows(rows, subject));
        clock.Advance(TimeSpan.FromMilliseconds(250));
        var commits = ObserveRows(rows, subject);
        Assert.Equal(20, commits.Count);

        // Line 20 must already be synchronously completed from L1 cache before any remote wave replies.
        Assert.True(commits[^1].Completion.IsCompletedSuccessfully);
        var cachedMsg = await commits[^1].Completion;
        Assert.Equal(MessageStatus.Translated, cachedMsg.Status);
        Assert.Equal("看左边楼梯", cachedMsg.TranslatedText);

        // Switching to LocalOnly must never resolve from remote L1 cache.
        policy.UpdatePolicy(new() { TranslationMode = TranslationMode.LocalOnly });
        var localProbe = new TranslationRequest("watch the left stairs", DetectedLanguage.English,
            DetectedLanguage.Chinese, TranslationDirection.Incoming, policy.Snapshot.Generation);
        Assert.False(hybrid.TryResolveLocal(localProbe, out _));
    }

    private sealed class LambdaHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }

    [Fact]
    public async Task FreeChainFastCacheReportsActualCachedProviderAndRejectsStaleGeneration()
    {
        using var policy = new PolicyGate(new() { TranslationMode = TranslationMode.Free, EnableGoogleFallback = false },
            (uri, _) => new LambdaHandler((request, _) =>
            {
                if (request.RequestUri!.IdnHost == "api.mymemory.translated.net")
                {
                    return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"responseData":{"translatedText":"撤退集合"}}""",
                            System.Text.Encoding.UTF8, "application/json")
                    });
                }
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
            }), timeProvider: clock);
        var hybrid = new HybridTranslator(policy, new(), clock);
        long gen = policy.Snapshot.Generation;
        var request = new TranslationRequest("fall back and regroup", DetectedLanguage.English,
            DetectedLanguage.Chinese, TranslationDirection.Incoming, gen);

        var translated = await hybrid.TranslateAsync(request, TimeSpan.FromSeconds(3), default);
        Assert.Equal(new TranslationResult("撤退集合", ProviderId.MyMemory), translated);

        Assert.True(hybrid.TryResolveLocal(request, out string cached, out ProviderId provider));
        Assert.Equal("撤退集合", cached);
        Assert.Equal(ProviderId.MyMemory, provider);

        // Stale policy generation must never resolve from fast cache.
        Assert.False(hybrid.TryResolveLocal(request with { PolicyGeneration = gen + 1 }, out _, out _));
    }

    [Fact]
    public async Task HistoricalMiddleRowDoesNotEnterAiContext()
    {
        var recordings = Channel.CreateUnbounded<JsonElement>();
        using var policy = new PolicyGate(new()
        {
            TranslationMode = TranslationMode.Ai, AllowAiFallback = false, EnableAiContext = true
        }, (_, _) => new AiPayloadRecorder(recordings.Writer), timeProvider: clock);
        var hybrid = new HybridTranslator(policy, new(), clock);
        using var subject = new PipelineCoordinator(policy, hybrid, clock);

        byte bg = 1;
        async Task CommitFrame(OcrLine[] rows)
        {
            byte frameBg = bg++;
            clock.Advance(TimeSpan.FromMilliseconds(250));
            Assert.Empty(ObserveRows(rows, subject, background: frameBg, hasBrightText: true));
            clock.Advance(TimeSpan.FromMilliseconds(250));
            var commits = ObserveRows(rows, subject, background: frameBg, hasBrightText: true);
            await Task.WhenAll(commits.Select(c => c.Completion)).WaitAsync(TimeSpan.FromSeconds(5));
        }

        // First observe top & bottom rows (middle row temporarily occluded/missed).
        await CommitFrame([
            new("[Alpha]: 先守高台", new(0, 0, 180, 18), ChatChannel.Team, 1),
            new("[Gamma]: 等我大招", new(0, 48, 180, 66), ChatChannel.Team, 1)
        ]);
        // A row revealed between committed anchors is historical browsing and remains uncommitted.
        await CommitFrame([
            new("[Alpha]: 先守高台", new(0, 0, 180, 18), ChatChannel.Team, 1),
            new("[Beta]: 刚才漏掉的旧话", new(0, 24, 180, 42), ChatChannel.Team, 1),
            new("[Gamma]: 等我大招", new(0, 48, 180, 66), ChatChannel.Team, 1)
        ]);
        // Now a fresh foreign line arrives; its AI context must keep chronological order without Beta appended at tail.
        await CommitFrame([
            new("[Alpha]: 先守高台", new(0, 0, 180, 18), ChatChannel.Team, 1),
            new("[Beta]: 刚才漏掉的旧话", new(0, 24, 180, 42), ChatChannel.Team, 1),
            new("[Gamma]: 等我大招", new(0, 48, 180, 66), ChatChannel.Team, 1),
            new("[Delta]: push point right now", new(0, 72, 180, 90), ChatChannel.Team, 1)
        ]);

        var messages = await recordings.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        var ctx = JsonSerializer.Deserialize<string[]>(messages[1].GetProperty("content").GetString()!)!;
        Assert.Equal(["先守高台", "等我大招"], ctx);
    }

    [Fact]
    public async Task EarlyExpiredCommitIncrementsHealthDropCounter()
    {
        using var policy = new PolicyGate(new() { TranslationMode = TranslationMode.Free }, timeProvider: clock);
        using var subject = new PipelineCoordinator(policy, new InstantTranslator(), clock);
        var rows = new[] { new OcrLine("[Kim]: push high ground now", new(0, 0, 180, 18), ChatChannel.Team, 1) };

        clock.Advance(TimeSpan.FromMilliseconds(250));
        Assert.Empty(ObserveRows(rows, subject, background: 1, hasBrightText: true));

        // Second frame captured within deadline, but OCR returns after the 4s message age budget has elapsed.
        clock.Advance(TimeSpan.FromMilliseconds(250));
        var permit = subject.CheckCapture(new(), engine);
        Assert.NotNull(permit);
        var frame = new CaptureFrame(2, 1, 8, [2, 0, 0, 0, 0, 0, 0, 0],
            subject.NowMs, permit!.CaptureGeneration, permit.TimelineEpoch);
        Assert.True(subject.TryBeginOcr(permit, frame, _ => true));
        clock.Advance(TimeSpan.FromMilliseconds(4000));
        var commit = Assert.Single(subject.CompleteOcr(permit, frame, rows));

        Assert.Equal(MessageStatus.Expired, (await commit.Completion).Status);
        Assert.Equal(1, subject.Health.Snapshot(0, 0, 0).QueueExpiredOrDropped);
    }
}
