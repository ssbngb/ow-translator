using System.IO.Compression;
using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using OwTranslator.Core.Translation;
using OwTranslator.Ocr.Smoke;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class FeedbackLogTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory().FullName;
    private readonly ManualTimeProvider clock = new();
    public void Dispose() => Directory.Delete(folder, true);

    private static string Read(ZipArchive zip, string entry)
    {
        using var reader = new StreamReader(zip.GetEntry(entry)!.Open());
        return reader.ReadToEnd();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExportNeverIncludesCredentialsOrUnrequestedImages(bool detailed)
    {
        int calls = 0;
        var log = new FieldRecording(folder, clock, _ => { calls++; return [1]; }, durationSeconds: null,
            feedback: new FeedbackLog(detailed, !detailed, "test"));
        var cfg = new AppConfig { Model = "secret", ApiKey = "secret", ApiBaseUrl = "https://example.com/secret",
            Proxy = new(ProxyMode.Http, new Uri("http://secret:secret@localhost")),
            Filters = new() { DisplayName = "secret" } };
        log.Checkpoint(0, 0, cfg);
        log.Settings(cfg);
        log.Write("ocr", new { text = "knownChat" });
        log.Write("alignment", new { body = "knownChat" });
        log.Write("commit", new { senderName = "knownChat", body = "a" });
        log.Sample(new(1, 1, 4, new byte[4], 0, 0, 0), true);
        log.Stop();
        using var zip = ZipFile.OpenRead(await log.ExportAsync(folder));
        Assert.Equal(0, calls);
        Assert.Equal(2, zip.Entries.Count);
        string data = Read(zip, detailed ? "session.jsonl" : "events.jsonl");
        Assert.DoesNotContain("secret", data);
        Assert.Equal(detailed, data.Contains("knownChat"));
        Assert.DoesNotContain("knownChat", Read(zip, "summary.txt"));
    }

    [Fact]
    public async Task ScreenshotConsentIsRevocableAndImagesRollIndependently()
    {
        var log = new FieldRecording(folder, clock, _ => [1, 2], durationSeconds: null,
            feedback: new FeedbackLog(true, false, "test", imageLimit: 3));
        log.Checkpoint(1, 1, new());
        log.SetScreenshots(true);
        for (int i = 1; i <= 2; i++) log.Sample(new(1, 1, 4, new byte[4], i * 1000, 1, 1), true);
        using var first = ZipFile.OpenRead(await log.ExportAsync(folder));
        Assert.NotNull(first.GetEntry("2000.png"));
        Assert.Null(first.GetEntry("1000.png"));
        log.SetScreenshots(false);
        log.Stop();
        using var second = ZipFile.OpenRead(await log.ExportAsync(folder));
        Assert.Equal(2, second.Entries.Count);
        Assert.Equal(0, log.Status.Images);
    }

    [Fact]
    public void ReEnablingScreenshotsCannotRestoreFramesQueuedBeforeRevocation()
    {
        var log = new FeedbackLog(true, true, "test");
        log.Append(0, "start", new { });
        int old = log.ImageGeneration;
        log.SetScreenshots(false);
        log.SetScreenshots(true);
        log.AddImage(old, 1, "1.png", [1]);
        Assert.Equal(0, log.Stats.Images);
        log.AddImage(log.ImageGeneration, 2, "2.png", [2]);
        Assert.Equal(1, log.Stats.Images);
    }

    [Fact]
    public async Task TimeWindowExportsOneReplayableStartAndCanRetryAfterIoError()
    {
        var log = new FieldRecording(folder, clock, _ => [], durationSeconds: null,
            feedback: new FeedbackLog(true, false, "test", windowMs: 30 * 60 * 1000));
        for (int minute = 0; minute <= 31; minute++)
        {
            log.Checkpoint(1, 1, new(), new MultiFrameConsensus(() => 0, 1, 1).ExportRecordingState());
            log.Write("recognized", new { elapsedMs = minute });
            clock.Advance(TimeSpan.FromMinutes(1));
        }
        log.Stop();
        var file = Path.Combine(folder, "file");
        File.WriteAllText(file, "");
        await Assert.ThrowsAnyAsync<IOException>(() => log.ExportAsync(file));
        var path = await log.ExportAsync(folder);
        ZipFile.ExtractToDirectory(path, folder);
        var session = Path.Combine(folder, "session.jsonl");
        string[] lines = File.ReadAllLines(session);
        Assert.Single(lines, line => line.Contains("\"kind\":\"start\""));
        Assert.Contains("\"ms\":120000", lines[0]);
        Assert.True(log.Status.ImageLimit);
        var output = new StringWriter();
        Assert.True(RecordingReplay.Run(session, output) == 0, output.ToString());
    }

    [Fact]
    public void CapacityRemovesWholeIntervalsAndRecoversAfterOversizedRecord()
    {
        var log = new FeedbackLog(true, false, "test", limit: 400);
        log.Append(0, "start", new { });
        log.Append(1, "ocr", new { text = new string('a', 200) });
        log.Append(2, "start", new { });
        log.Append(3, "ocr", new { text = new string('b', 200) });
        Assert.Equal(2, log.Stats.Start);
        log.Append(4, "ocr", new { text = new string('c', 500) });
        Assert.True(log.NeedsStart);
        log.Append(5, "start", new { });
        Assert.False(log.NeedsStart);
        Assert.Equal(5, log.Stats.Start);
    }

    [Fact]
    public async Task BasicLogExplainsSkippedPlayerTextWithoutRecordingIt()
    {
        var log = new FieldRecording(folder, clock, _ => [], durationSeconds: null,
            feedback: new FeedbackLog(false, false, "test"));
        using var gate = new PolicyGate(new() { TranslationMode = TranslationMode.LocalOnly });
        using var pipeline = new PipelineCoordinator(gate, new HybridTranslator(gate, new GlossaryStore(), clock), clock)
            { Recording = log };
        log.Checkpoint(0, 0, gate.Snapshot.Config);
        var engine = new object();
        for (byte i = 0; i < 2; i++)
        {
            var permit = pipeline.CheckCapture(new(), engine)!;
            var frame = new CaptureFrame(1, 1, 4, [i, 0, 0, 0], pipeline.NowMs, permit.CaptureGeneration, permit.TimelineEpoch);
            Assert.True(pipeline.TryBeginOcr(permit, frame));
            pipeline.CompleteOcr(permit, frame, [new("[PrivateFox]:等一下", new(0, 0, 180, 20), ChatChannel.All, 1),
                new("[PrivateFox]: tank diff", new(0, 25, 180, 45), ChatChannel.All, 1)]);
            clock.Advance(TimeSpan.FromMilliseconds(250));
        }
        log.Stop();
        using var zip = ZipFile.OpenRead(await log.ExportAsync(folder));
        string data = Read(zip, "events.jsonl");
        Assert.DoesNotContain("PrivateFox", data);
        Assert.Contains("\"status\":\"Translated\"", data);
        Assert.DoesNotContain("translatedText", data);
        Assert.DoesNotContain("等一下", data);
        Assert.Contains("\"sourceLang\":\"Chinese\"", data);
        Assert.Contains("未检测到需翻译的外语", Read(zip, "summary.txt"));
    }

    [Fact]
    public async Task BasicSummaryAccountsForFilteredRepliesSeparatelyFromFailures()
    {
        var log = new FieldRecording(folder, clock, _ => [], durationSeconds: null,
            feedback: new FeedbackLog(false, false, "test"));
        log.Checkpoint(1, 1, new());
        log.Write("terminal", new { status = "Translated", totalMs = 2435 });
        log.Write("terminal", new { status = "Translated", totalMs = 3933 });
        log.Write("terminal", new { status = "SuppressedSelfEcho", totalMs = 934 });
        log.Stop();
        using var zip = ZipFile.OpenRead(await log.ExportAsync(folder));
        string summary = Read(zip, "summary.txt");
        Assert.Contains("已屏蔽自己的回话 1 条", summary);
        Assert.Contains("翻译成功 2 条  失败或过期 0 条", summary);
    }

    [Fact]
    public async Task SummaryShowsWhyAnAiTimeoutLeftNoTranslation()
    {
        var log = new FieldRecording(folder, clock, _ => [], durationSeconds: null,
            feedback: new FeedbackLog(false, false, "test"));
        log.Checkpoint(1, 1, new() { TranslationMode = TranslationMode.Ai, AiTimeoutMs = 3500, AllowAiFallback = false });
        log.Write("provider", new { provider = "OpenAiCompatible", code = "timeout", elapsedMs = 3517 });
        log.Stop();
        using var zip = ZipFile.OpenRead(await log.ExportAsync(folder));
        string summary = Read(zip, "summary.txt");
        Assert.Contains("超时上限 3500 ms", summary);
        Assert.Contains("免费降级 关", summary);
        Assert.Contains("翻译请求超时", summary);
    }

    [Fact]
    public async Task BasicSummarySeparatesFrameReuseFromDetectedBoxes()
    {
        var log = new FieldRecording(folder, clock, _ => [], durationSeconds: null,
            feedback: new FeedbackLog(false, false, "test"));
        log.Checkpoint(1, 1, new());
        log.Write("performance", new { workingSet = 123L * 1048576 });
        log.Write("performance", new { workingSet = 95L * 1048576 });
        foreach (string path in new[] { "blank", "identical", "detected" })
            log.Write("recognized", new { elapsedMs = 8,
                rapid = new ExternalOcrScanStats(path, 4, 3, 1) });
        log.Stop();
        using var zip = ZipFile.OpenRead(await log.ExportAsync(folder));
        string summary = Read(zip, "summary.txt");
        Assert.Contains("采样峰值 123", summary);
        Assert.Contains("整帧复用 1 帧  空白跳过 1 帧  文字框复用 3/4  韩文复核 1 次", summary);
    }

    [Fact]
    public async Task SummaryFlagsPossibleRepeatsWithoutExposingTheMessage()
    {
        var log = new FieldRecording(folder, clock, _ => [], durationSeconds: null,
            feedback: new FeedbackLog(true, false, "test"));
        log.Checkpoint(1, 1, new());
        for (int i = 0; i < 2; i++)
            log.Write("commit", new { timelineEpoch = 1, senderName = "example", body = "a" });
        log.Write("enqueue", new { count = 3 });
        log.Write("provider", new { code = "rejected_retry_without_context" });
        log.Write("terminal", new { status = MessageStatus.Translated, totalMs = 420 });
        log.Stop();
        using var zip = ZipFile.OpenRead(await log.ExportAsync(folder));
        string summary = Read(zip, "summary.txt");
        Assert.Contains("请核对是否重翻", summary);
        Assert.Contains("单字符", summary);
        Assert.Contains("420 ms", summary);
        Assert.Contains("重试 1 次", summary);
        Assert.DoesNotContain("example", summary);
    }

    [Fact]
    public void BasicLogRetainsTwoHoursAndSeparatesEventTrimFromImageCap()
    {
        var log = new FeedbackLog(true, true, "test", imageLimit: 3);
        log.Append(0, "start", new { });
        log.Append(90L * 60 * 1000, "recognized", new { elapsedMs = 20 });
        Assert.False(log.Stats.EventsTrimmed);
        Assert.False(log.Stats.ImagesCapped);
        Assert.Equal(0, log.Stats.Start);

        log.AddImage(log.ImageGeneration, 1000, "1000.png", [1, 2]);
        log.AddImage(log.ImageGeneration, 2000, "2000.png", [3, 4]);
        Assert.True(log.Stats.ImagesCapped);
        Assert.False(log.Stats.EventsTrimmed);

        log.Append(121L * 60 * 1000, "start", new { });
        Assert.True(log.Stats.EventsTrimmed);
    }

    [Fact]
    public async Task SummaryListsMarkedMomentsAtTopWithoutExposingChatText()
    {
        var log = new FieldRecording(folder, clock, _ => [], durationSeconds: null,
            feedback: new FeedbackLog(true, false, "test"));
        log.Checkpoint(1, 1, new());
        clock.Advance(TimeSpan.FromSeconds(45));
        log.Write("commit", new { timelineEpoch = 1, senderName = "SecretPlayer", body = "SecretChat" });
        log.Write("marker", new { note = "韩文漏翻", frameCapturedAtMs = 43800L, frameAgeMs = 1200L, hasFrame = true });
        log.Stop();
        using var zip = ZipFile.OpenRead(await log.ExportAsync(folder));
        string summary = Read(zip, "summary.txt");
        Assert.Contains("手动标记时刻", summary);
        Assert.Contains("00:00:45", summary);
        Assert.Contains("韩文漏翻", summary);
        Assert.DoesNotContain("SecretPlayer", summary);
        Assert.DoesNotContain("SecretChat", summary);
    }
}
