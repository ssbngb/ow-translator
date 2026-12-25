using System.Net;
using System.Text.Json;
using OwTranslator.App.Runtime;
using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using OwTranslator.Core.Translation;
using OwTranslator.Ocr.Smoke;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class FieldRecordingTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory().FullName;
    private readonly ManualTimeProvider clock = new();
    private readonly object engine = new();
    public void Dispose() => Directory.Delete(root, true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartingMidMonitoringPreservesHistoryAndPendingConfirmationInReplay(bool pending)
    {
        using var gate = new PolicyGate(new() { TranslationMode = TranslationMode.LocalOnly });
        using var pipeline = new PipelineCoordinator(gate, new HybridTranslator(gate, new GlossaryStore(), clock), clock);
        OcrLine[] lines = [new("[Kim]: hold the corner", new(0, 0, 180, 20), ChatChannel.Team, 1)];
        void Scan(byte pixels)
        {
            var permit = pipeline.CheckCapture(new(), engine)!;
            var frame = new CaptureFrame(1, 1, 4, [pixels, 0, 0, 0], pipeline.NowMs, permit.CaptureGeneration, permit.TimelineEpoch);
            Assert.True(pipeline.TryBeginOcr(permit, frame, _ => true));
            pipeline.CompleteOcr(permit, frame, lines);
            clock.Advance(TimeSpan.FromMilliseconds(250));
        }
        Scan(0);
        if (!pending) Scan(1);
        var recorder = new FieldRecording(root, clock, AppRuntimeHost.EncodePng, durationSeconds: null);
        pipeline.Recording = recorder;
        try
        {
            Scan(2);
            Scan(3);
        }
        finally
        {
            recorder.Stop();
            await recorder.Completion;
        }
        var output = new StringWriter();
        Assert.True(RecordingReplay.Run(Path.Combine(root, "session.jsonl"), output) == 0, output.ToString());
        Assert.Single(pipeline.Messages);
    }

    [Theory]
    [InlineData("60", 60)]
    [InlineData("120", 120)]
    public async Task RecordingStopsAtRequestedDurationAndReplays(string setting, int seconds)
    {
        var recorder = Assert.IsType<FieldRecording>(FieldRecording.FromSetting(setting, root, clock, AppRuntimeHost.EncodePng));
        recorder.Start(new CaptureFrame(1, 1, 4, new byte[4], 0, 0, 0), new());
        clock.Advance(TimeSpan.FromSeconds(seconds - 1));
        Assert.True(recorder.Active);
        recorder.Write("busy", new { });
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.False(recorder.Active);
        await recorder.Completion;
        var file = Path.Combine(root, "session.jsonl");
        Assert.Contains("busy", File.ReadAllText(file));
        var report = new StringWriter();
        Assert.Equal(0, RecordingReplay.Run(file, report));
        Assert.Contains($"duration={seconds * 1000}ms", report.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("121")]
    public void MissingOrUnknownDurationKeepsRecordingOff(string? setting) =>
        Assert.Null(FieldRecording.FromSetting(setting, root, clock, AppRuntimeHost.EncodePng));

    [Fact]
    public async Task DiskFailureIsVisibleWithoutExposingTheExceptionMessage()
    {
        string blocked = Path.Combine(root, "file");
        File.WriteAllText(blocked, "occupied");
        var recorder = new FieldRecording(Path.Combine(blocked, "PrivatePath"), clock, _ => [1], durationSeconds: null);
        recorder.Start(new(1, 1, 4, new byte[4], 0, 0, 0), new());
        await recorder.Completion.WaitAsync(TimeSpan.FromSeconds(4));
        var status = recorder.Status;
        Assert.False(status.Enabled);
        Assert.False(status.Saving);
        Assert.NotNull(status.FailureCode);
        Assert.DoesNotContain("PrivatePath", status.FailureCode);
    }

    [Fact]
    public void RecordingStatePreservesGeometryAndSequenceAfterResetWithoutTranslatedText()
    {
        long now = 0;
        var consensus = new MultiFrameConsensus(() => now);
        var settings = new FilterSettings { DisplayName = "PrivateDisplayName" };
        var row = new ParsedMessage("Kim", "hold the corner", ChatChannel.Team, DetectedLanguage.English)
        {
            PlayerRowAnchor = new(1, 2, 30, 20), ClosingBracketResidualAnchor = new(8, 2, 4, 20),
            HasWrappedBody = true, MayTranslateRemotely = true, IsAiContextEligible = true
        };
        for (int i = 0; i < 2; i++)
        {
            var frame = new CaptureFrame(1, 1, 4, new byte[4], now, 0, 0);
            Assert.True(consensus.BeginFrame(frame));
            consensus.CompleteFrame(frame, [row], settings);
            now += 250;
        }
        consensus.Timeline.SetTerminalMessage(Assert.Single(consensus.Timeline.Messages) with
            { Status = MessageStatus.Translated, TranslatedText = "PrivateTranslation" });
        string json = JsonSerializer.Serialize(consensus.ExportRecordingState(), FieldRecording.Json);
        Assert.DoesNotContain("Private", json);
        var state = JsonSerializer.Deserialize<MultiFrameConsensus.RecordingState>(json, FieldRecording.Json)!;
        var restored = Assert.Single(state.Timeline.Entries).Row.Restore();
        Assert.Equal(row, restored);
        consensus.Reset(1);
        var copy = new MultiFrameConsensus(() => now, 1, 1);
        copy.ImportRecordingState(JsonSerializer.Deserialize<MultiFrameConsensus.RecordingState>(
            JsonSerializer.Serialize(consensus.ExportRecordingState(), FieldRecording.Json), FieldRecording.Json)!);
        for (int i = 0; i < 2; i++)
        {
            var frame = new CaptureFrame(1, 1, 4, new byte[4], now, 1, 1);
            Assert.True(copy.BeginFrame(frame));
            copy.CompleteFrame(frame, [row], settings);
            now += 250;
        }
        Assert.Equal(2, Assert.Single(copy.Timeline.Messages).Seq);
    }

    [Fact]
    public async Task OnlyChangedOrSubmittedPixelsAreSavedAndRecyclingIsSafe()
    {
        using var released = new ManualResetEventSlim();
        var recorder = new FieldRecording(root, clock, frame =>
        {
            if (!released.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            return [frame.BgraData[0]];
        });
        CaptureFrame Frame(byte first, long ms) => new(1, 1, 4, [first, 0, 0, 0], ms, 1, 0);
        var start = Frame(1, 0);
        recorder.Start(start, new());
        recorder.Sample(start, true);
        recorder.Sample(Frame(2, 50), false);
        recorder.Sample(Frame(1, 250), false);
        var changed = Frame(3, 300);
        recorder.Sample(changed, false);
        changed.BgraData[0] = 4;
        recorder.Sample(Frame(3, 350), true);
        clock.Advance(TimeSpan.FromSeconds(60));
        recorder.Start(start, new());
        recorder.Write("late", new { });
        released.Set();
        await recorder.Completion;
        Assert.Equal(new byte[] { 1, 3, 3 }, Directory.GetFiles(root, "*.png").Order().Select(f => File.ReadAllBytes(f)[0]));
        Assert.DoesNotContain("late", File.ReadAllText(Path.Combine(root, "session.jsonl")));
    }

    [Fact]
    public async Task ImageErrorsAndLimitDoNotInterruptLogOrBlockPatrol()
    {
        int calls = 0;
        var recorder = new FieldRecording(root, clock, _ => ++calls == 1 ? throw new IOException("Private") : new byte[8], maxImageBytes: 8);
        var frame = new CaptureFrame(1, 1, 4, new byte[4], 0, 0, 0);
        recorder.Start(frame, new());
        for (int i = 0; i < 4; i++) recorder.Sample(frame, true);
        recorder.Write("stillRunning", new { });
        recorder.Stop();
        await recorder.Completion;
        Assert.Single(Directory.GetFiles(root, "*.png"));
        var events = File.ReadAllLines(Path.Combine(root, "session.jsonl"));
        Assert.Contains("stillRunning", events[^2]);
        using var end = JsonDocument.Parse(events[^1]);
        Assert.Equal(1, end.RootElement.GetProperty("data").GetProperty("imageErrors").GetInt32());
        Assert.Equal(2, end.RootElement.GetProperty("data").GetProperty("capped").GetInt32());
    }

    [Fact]
    public async Task DemoNeverWritesAndGameCanStartAfterIt()
    {
        using var gate = new PolicyGate(new());
        var recorder = new FieldRecording(root, clock, AppRuntimeHost.EncodePng);
        using var pipeline = new PipelineCoordinator(gate, new HybridTranslator(gate, new GlossaryStore(), clock), clock)
            { Recording = recorder };
        void Observe(bool demo)
        {
            var permit = pipeline.CheckCapture(new(DemoMode: demo), engine)!;
            var frame = new CaptureFrame(1, 1, 4, new byte[4], pipeline.NowMs, permit.CaptureGeneration, permit.TimelineEpoch);
            Assert.True(pipeline.TryBeginOcr(permit, frame));
            pipeline.CompleteOcr(permit, frame, [new(demo ? "private desktop" : "[Kim]: nice play", new(0, 0, 180, 20))]);
        }
        Observe(true);
        Assert.False(recorder.Active);
        pipeline.ResetEpoch();
        Observe(false);
        clock.Advance(TimeSpan.FromMilliseconds(500));
        pipeline.CheckConsensusDeadline();
        pipeline.ResetEpoch();
        Observe(false);
        pipeline.Dispose();
        await recorder.Completion;
        string file = Assert.Single(Directory.GetFiles(root, "*.jsonl"));
        Assert.DoesNotContain("private desktop", File.ReadAllText(file));
        var output = new StringWriter();
        Assert.Equal(0, RecordingReplay.Run(file, output));
        Assert.Contains("expired=1", output.ToString());
    }

    [Fact]
    public async Task SmokeCommandReplaysBlankAndCancelledFramesAndFlagsDivergingCommits()
    {
        using var gate = new PolicyGate(new AppConfig { TranslationMode = TranslationMode.LocalOnly });
        var recorder = new FieldRecording(root, clock, AppRuntimeHost.EncodePng);
        using var pipeline = new PipelineCoordinator(gate, new HybridTranslator(gate, new GlossaryStore(), clock), clock)
            { Recording = recorder };
        var permit = pipeline.CheckCapture(new(), engine)!;
        OcrLine[] lines = [new("[Kim]: tank diff", new(0, 0, 80, 20), ChatChannel.Team, 1)];
        foreach (var rows in new OcrLine[]?[] { lines, [], lines, null, lines, lines })
        {
            clock.Advance(TimeSpan.FromMilliseconds(250));
            var frame = new CaptureFrame(1, 1, 4, [(byte)(pipeline.NowMs / 250), 0, 0, 0], pipeline.NowMs, 0, 0);
            Assert.True(pipeline.TryBeginOcr(permit, frame, _ => true));
            if (rows == null) pipeline.CancelOcr(permit, frame);
            else pipeline.CompleteOcr(permit, frame, rows);
        }
        recorder.Stop();
        await recorder.Completion;
        var file = Path.Combine(root, "session.jsonl");
        var info = new System.Diagnostics.ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "OwTranslator.Ocr.Smoke.exe"))
        {
            ArgumentList = { "--replay-recording", file }, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
        };
        using var process = System.Diagnostics.Process.Start(info)!;
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        var report = await process.StandardOutput.ReadToEndAsync();
        Assert.Equal(0, process.ExitCode);
        Assert.Contains("lostFrames=1", report);
        Assert.Contains("commits=1 diffs=0", report);
        Assert.Contains("replayedPlayers=1 recordedOnly=0 replayOnly=0", report);
        Assert.Contains("replayed +", report);
        Assert.Contains("Translated=1", report);
        using var terminal = JsonDocument.Parse(File.ReadLines(file).Single(line => line.Contains("\"kind\":\"terminal\"")));
        Assert.Equal(Assert.Single(pipeline.Messages).TranslatedText,
            terminal.RootElement.GetProperty("data").GetProperty("translatedText").GetString());
        var edited = File.ReadAllLines(file).Select(row => row.Contains(",\"kind\":\"ocr\"") ? row.Replace("tank diff", "nice try") : row);
        File.WriteAllLines(file, edited);
        var changedReport = new StringWriter();
        Assert.Equal(2, RecordingReplay.Run(file, changedReport));
        Assert.Contains("recordedOnly=1 replayOnly=1", changedReport.ToString());
    }

    private sealed class FakeAi(bool timeout) : HttpMessageHandler
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Started.TrySetResult();
            if (timeout) await Task.Delay(Timeout.Infinite, token);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"finish_reason":"length","message":{"content":"PrivateOutput"}}]}""")
            };
        }
    }

    [Theory]
    [InlineData(true, "timeout")]
    [InlineData(false, "rejected")]
    public async Task ReplayUsesRecordedOcrAndReportsFailureWithoutCredentials(bool timeout, string code)
    {
        var config = new AppConfig { TranslationMode = TranslationMode.Ai, AllowAiFallback = false, ApiKey = "PrivateSecret",
            Filters = new() { DisplayName = "PrivateSetting" } };
        var ai = new FakeAi(timeout);
        using var gate = new PolicyGate(config, (_, _) => ai, timeProvider: clock);
        var recorder = new FieldRecording(root, clock, AppRuntimeHost.EncodePng);
        using var pipeline = new PipelineCoordinator(gate, new HybridTranslator(gate, new GlossaryStore(), clock), clock)
            { Recording = recorder };
        var permit = pipeline.CheckCapture(new(), engine)!;
        CaptureFrame Frame(byte value = 0) => new(1, 1, 4, [value, 0, 0, 0], pipeline.NowMs, permit.CaptureGeneration, permit.TimelineEpoch);
        IReadOnlyList<PipelineCommit> Scan(byte value = 0)
        {
            var frame = Frame(value);
            Assert.True(pipeline.TryBeginOcr(permit, frame));
            clock.Advance(TimeSpan.FromMilliseconds(20));
            return pipeline.CompleteOcr(permit, frame, [new("[Kim]: meet Jin by the bridge", new(0, 0, 180, 20), ChatChannel.Team, 1)]);
        }
        Assert.Empty(Directory.GetFiles(root));
        Assert.Empty(Scan());
        Assert.False(pipeline.TryBeginOcr(permit, Frame()));
        clock.Advance(TimeSpan.FromMilliseconds(230));
        var job = Assert.Single(Scan());
        await ai.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (timeout) clock.Advance(TimeSpan.FromMilliseconds(config.AiTimeoutMs));
        var done = await job.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(MessageStatus.Failed, done.Status);
        pipeline.InvalidateCaptureGeneration();
        permit = pipeline.CheckCapture(new(), engine)!;
        Scan(1);
        clock.Advance(TimeSpan.FromSeconds(60));
        await recorder.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        string file = Assert.Single(Directory.GetFiles(root, "*.jsonl"));
        var log = File.ReadAllText(file);
        Assert.DoesNotContain("Private", log);
        Assert.Contains("meet Jin by the bridge", log);
        Assert.Contains("Team", log);
        Assert.Contains("bBox", log);
        Assert.Contains(code, log);
        Assert.Equal(3, Directory.GetFiles(root, "*.png").Length);
        var output = new StringWriter();
        Assert.Equal(0, RecordingReplay.Run(file, output));
        Assert.Contains("commits=1", output.ToString());
        Assert.Contains("diffs=0", output.ToString());
        Assert.Contains(code, output.ToString());
        if (timeout) Assert.Contains($"timeout {config.AiTimeoutMs}ms", output.ToString());
        File.WriteAllLines(file, File.ReadAllLines(file).SkipLast(1).ToArray());
        Assert.NotEqual(0, RecordingReplay.Run(file, TextWriter.Null));
    }

    [Fact]
    public async Task SmartKeyframeModeSkipsIdenticalOcrFramesAndCapturesChangesCommitsAndErrors()
    {
        string sessionDir = Path.Combine(root, ".sessions", "smart");
        using var store = new DiskFeedbackStore(sessionDir, screenshots: true, "test");
        using var gate = new PolicyGate(new AppConfig { TranslationMode = TranslationMode.LocalOnly });
        using var recorder = new FieldRecording(sessionDir, clock, AppRuntimeHost.EncodePng,
            durationSeconds: null, feedback: store, screenshotMode: ScreenshotCaptureMode.SmartKeyframe);
        using var pipeline = new PipelineCoordinator(gate, new HybridTranslator(gate, new GlossaryStore(), clock), clock)
            { Recording = recorder };
        var permit = pipeline.CheckCapture(new(), engine)!;

        // Frame 0: initial text A -> saved (first frame)
        var f0 = new CaptureFrame(2, 2, 8, new byte[16], pipeline.NowMs, permit.CaptureGeneration, permit.TimelineEpoch);
        Assert.True(pipeline.TryBeginOcr(permit, f0));
        pipeline.CompleteOcr(permit, f0, [new("[Kim]: hello", new(0, 0, 80, 20), ChatChannel.Team, 1)]);

        // Frame 1 (after 250ms, moving background pixels, same text A, commits player message) -> saved due to commit
        clock.Advance(TimeSpan.FromMilliseconds(250));
        var f1 = new CaptureFrame(2, 2, 8, Enumerable.Repeat((byte)20, 16).ToArray(), pipeline.NowMs, permit.CaptureGeneration, permit.TimelineEpoch);
        Assert.True(pipeline.TryBeginOcr(permit, f1));
        var commits = pipeline.CompleteOcr(permit, f1, [new("[Kim]: hello", new(0, 0, 80, 20), ChatChannel.Team, 1)]);
        Assert.Single(commits);

        // Frame 2 (after 1000ms, moving background pixels, identical text A, no commit) -> SKIPPED in SmartKeyframe!
        clock.Advance(TimeSpan.FromMilliseconds(1000));
        var f2 = new CaptureFrame(2, 2, 8, Enumerable.Repeat((byte)40, 16).ToArray(), pipeline.NowMs, permit.CaptureGeneration, permit.TimelineEpoch);
        Assert.True(pipeline.TryBeginOcr(permit, f2));
        Assert.Empty(pipeline.CompleteOcr(permit, f2, [new("[Kim]: hello", new(0, 0, 80, 20), ChatChannel.Team, 1)]));

        // Frame 3 (after 1000ms, text changed to B) -> saved
        clock.Advance(TimeSpan.FromMilliseconds(1000));
        var f3 = new CaptureFrame(2, 2, 8, Enumerable.Repeat((byte)60, 16).ToArray(), pipeline.NowMs, permit.CaptureGeneration, permit.TimelineEpoch);
        Assert.True(pipeline.TryBeginOcr(permit, f3));
        pipeline.CompleteOcr(permit, f3, [new("[Kim]: hello", new(0, 0, 80, 20), ChatChannel.Team, 1),
            new("[Jin]: push", new(0, 24, 80, 44), ChatChannel.Team, 1)]);

        // Frame 4 (after 1000ms, OCR error / drop) -> saved
        clock.Advance(TimeSpan.FromMilliseconds(1000));
        var f4 = new CaptureFrame(2, 2, 8, Enumerable.Repeat((byte)80, 16).ToArray(), pipeline.NowMs, permit.CaptureGeneration, permit.TimelineEpoch);
        Assert.True(pipeline.TryBeginOcr(permit, f4));
        pipeline.CancelOcr(permit, f4);

        recorder.Stop();
        string zipPath = await recorder.ExportAsync(root);
        using var zip = System.IO.Compression.ZipFile.OpenRead(zipPath);
        Assert.NotNull(zip.GetEntry("0.png"));
        Assert.NotNull(zip.GetEntry("250.png"));
        Assert.Null(zip.GetEntry("1250.png"));
        Assert.NotNull(zip.GetEntry("2250.png"));
        Assert.NotNull(zip.GetEntry("3250.png"));
    }

    [Fact]
    public async Task DetailedRecordingWorksInDemoModeWhileBasicLogDoesNot()
    {
        using var gate = new PolicyGate(new AppConfig { DemoMode = true, TranslationMode = TranslationMode.LocalOnly });
        string sessionDir = Path.Combine(root, ".sessions", "demo");
        using var detailedStore = new DiskFeedbackStore(sessionDir, screenshots: false, "test");
        using var detailed = new FieldRecording(sessionDir, clock, AppRuntimeHost.EncodePng,
            durationSeconds: null, feedback: detailedStore);
        using var pipeline = new PipelineCoordinator(gate, new HybridTranslator(gate, new GlossaryStore(), clock), clock)
            { Recording = detailed };
        var permit = pipeline.CheckCapture(new(DemoMode: true), engine)!;
        var frame = new CaptureFrame(2, 2, 8, new byte[16], pipeline.NowMs, permit.CaptureGeneration, permit.TimelineEpoch);
        Assert.True(pipeline.TryBeginOcr(permit, frame));
        pipeline.CompleteOcr(permit, frame, [new("[Demo]: hi", new(0, 0, 80, 20))]);
        Assert.True(detailed.Active);
        detailed.Stop();
        string zipPath = await detailed.ExportAsync(root);
        Assert.True(File.Exists(zipPath));

        using var basicStore = new FeedbackLog(detailed: false, screenshots: false, "test");
        using var basic = new FieldRecording(root, clock, AppRuntimeHost.EncodePng, durationSeconds: null, feedback: basicStore);
        basic.Checkpoint(permit.CaptureGeneration, permit.TimelineEpoch, gate.Snapshot.Config);
        pipeline.Recording = basic;
        clock.Advance(TimeSpan.FromMilliseconds(800));
        var frame2 = new CaptureFrame(2, 2, 8, Enumerable.Repeat((byte)5, 16).ToArray(), pipeline.NowMs, permit.CaptureGeneration, permit.TimelineEpoch);
        Assert.True(pipeline.TryBeginOcr(permit, frame2));
        Assert.False(basic.Active);
    }

    [Fact]
    public async Task MarkMomentSavesLastRememberedGameFrameEvenWithoutLiveFrame()
    {
        string sessionDir = Path.Combine(root, ".sessions", "mark");
        using var store = new DiskFeedbackStore(sessionDir, screenshots: true, "test");
        using var recorder = new FieldRecording(sessionDir, clock, AppRuntimeHost.EncodePng,
            durationSeconds: null, feedback: store, screenshotMode: ScreenshotCaptureMode.SmartKeyframe);
        recorder.Checkpoint(1, 1, new());
        clock.Advance(TimeSpan.FromSeconds(1));
        var gameFrame = new CaptureFrame(2, 2, 8, Enumerable.Repeat((byte)120, 16).ToArray(), 1000, 1, 1);
        recorder.RememberFrame(gameFrame);

        clock.Advance(TimeSpan.FromMilliseconds(3200));
        Assert.True(recorder.MarkMoment(liveFrame: null, note: "切出后补标"));
        recorder.Stop();
        string zipPath = await recorder.ExportAsync(root);
        using var zip = System.IO.Compression.ZipFile.OpenRead(zipPath);
        Assert.NotNull(zip.GetEntry("1000-mark.png"));
        using var reader = new StreamReader(zip.GetEntry("summary.txt")!.Open());
        string summary = await reader.ReadToEndAsync();
        Assert.Contains("手动标记时刻（共 1 处）", summary);
        Assert.Contains("切出后补标", summary);
        Assert.Contains("3.2s 前", summary);
    }
}
