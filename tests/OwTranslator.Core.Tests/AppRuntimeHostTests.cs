using OwTranslator.App.Reply;
using OwTranslator.App.Runtime;
using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using OwTranslator.Core.Storage;
using OwTranslator.Core.Translation;
using OwTranslator.Ocr;
using OwTranslator.Ocr.Capture;
using OwTranslator.Ocr.Imaging;
using OwTranslator.Ocr.WinOcr;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class AppRuntimeHostTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory().FullName;
    private readonly ManualTimeProvider clock = new();
    private readonly Game game = new();
    private readonly Capturer capture;
    private readonly Engine engine = new();
    private readonly Clipboard clipboard = new();
    private readonly AppRuntimeHost host;
    private readonly ConfigStore store;
    private readonly WindowsMediaOcrEngine windows;
    private IReadOnlyList<PhysicalRect> monitors = [new(-1920, -200, 3840, 1500)];

    public AppRuntimeHostTests() : this(null) { }

    internal AppRuntimeHostTests(IReplyClipboard? nativeClipboard, int limit = 2600)
    {
        store = new(Path.Combine(folder, "config.json"));
        store.Save(new() { TranslationMode = TranslationMode.LocalOnly, CaptureAnchor = new(10, 12, 20, 10, 800, 600) });
        capture = new(clock);
        windows = new(["ja-JP"], new Backend(limit), clock);
        host = new(store, new GlossaryStore(Path.Combine(folder, "glossary.json")), clock, game, capture, windows,
            engine, () => new(-1920, -200, 3840, 1500), nativeClipboard ?? clipboard, new Foreground(),
            monitorBounds: () => monitors, diagnosticsDirectory: Path.Combine(folder, "diagnostics"));
    }

    [Fact]
    public void DebugRecordingCanBeCancelledBeforeMonitoringWithoutPersistingTheSwitch()
    {
        Assert.False(host.DebugRecording.Enabled);
        var before = File.ReadAllText(Path.Combine(folder, "config.json"));
        host.SetDebugRecording(true);
        Assert.True(host.DebugRecording.Enabled);
        Assert.True(host.DebugRecording.Waiting);
        string waitingDirectory = host.DebugRecording.Directory;
        host.SetDebugRecording(true);
        Assert.Equal(waitingDirectory, host.DebugRecording.Directory);
        host.SetDebugRecording(false);
        Assert.False(host.DebugRecording.Enabled);
        Assert.False(Directory.Exists(waitingDirectory));
        Assert.Equal(before, File.ReadAllText(Path.Combine(folder, "config.json")));
    }

    [Fact]
    public async Task DebugRecordingCanRestartInTheSameProcessAndEachSessionReplays()
    {
        host.StartMonitoring();
        await Until(() => engine.Calls > 0);
        var directories = new List<string>();
        for (int i = 0; i < 2; i++)
        {
            host.SetDebugRecording(true);
            await Until(() => host.DebugRecording.Started);
            var status = host.DebugRecording;
            directories.Add(status.Directory);
            Assert.True(status.Enabled);
            host.SetDebugRecording(false);
            Assert.False(host.DebugRecording.Enabled);
            await Until(() => !host.DebugRecording.Saving);
            Assert.Null(host.DebugRecording.FailureCode);
            string archive = await host.ExportFeedbackAsync();
            string extractDir = Path.Combine(folder, $"extract-{i}");
            System.IO.Compression.ZipFile.ExtractToDirectory(archive, extractDir);
            Assert.True(File.Exists(Path.Combine(extractDir, "summary.txt")));
            Assert.Empty(Directory.GetFiles(extractDir, "*.png"));
            var output = new StringWriter();
            Assert.True(OwTranslator.Ocr.Smoke.RecordingReplay.Run(
                Path.Combine(extractDir, "session.jsonl"), output) == 0, output.ToString());
        }
        Assert.NotEqual(directories[0], directories[1]);
        host.Dispose();
        Assert.True(await host.ShutdownCompletion.WaitAsync(TimeSpan.FromSeconds(4)));
    }

    [Fact]
    public async Task MonitoringCollectsOnlyBasicEventsUntilConsentAndCanClearThem()
    {
        host.StartMonitoring();
        await Until(() => engine.Calls > 1);
        Assert.False(host.DebugRecording.Enabled);
        Assert.False(Directory.Exists(host.DiagnosticsDirectory));
        var path = await host.ExportFeedbackAsync();
        using var zip = System.IO.Compression.ZipFile.OpenRead(path);
        Assert.Equal(2, zip.Entries.Count);
        using var reader = new StreamReader(zip.GetEntry("events.jsonl")!.Open());
        string data = reader.ReadToEnd();
        Assert.Contains("recognized", data);
        Assert.Contains("disableDeepSeekThinking", data);
        Assert.Contains("performance", data);
        Assert.DoesNotContain("Kim", data);
        Assert.DoesNotContain("hold", data);
        Assert.DoesNotContain("senderName", data);
        Assert.DoesNotContain("\"body\"", data);
        host.StopMonitoring();
        host.ClearFeedback();
        Assert.False(host.FeedbackStatus.Started);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task LiveDetailedExportReplaysWithoutScreenshotsAndSurvivesMonitoringRestart()
    {
        host.SetBasicLogging(false);
        host.StartMonitoring();
        await Until(() => engine.Calls > 0);
        Assert.False(host.FeedbackStatus.Started);
        host.SetDebugRecording(true);
        engine.Text = "[Lee]: keep left";
        capture.Blue = 113;
        int calls = engine.Calls;
        await Until(() => engine.Calls >= calls + 2);
        string archive = await host.ExportFeedbackAsync(true);
        Assert.Equal(archive, host.LastExportedFeedbackPath);
        string extractDir = Path.Combine(folder, "live-extract");
        System.IO.Compression.ZipFile.ExtractToDirectory(archive, extractDir);
        string session = Path.Combine(extractDir, "session.jsonl");
        Assert.Contains("keep left", File.ReadAllText(session));
        Assert.Empty(Directory.GetFiles(extractDir, "*.png"));
        var replay = new StringWriter();
        Assert.True(OwTranslator.Ocr.Smoke.RecordingReplay.Run(session, replay) == 0, replay.ToString());
        host.StopMonitoring();
        Assert.True(host.DebugRecording.Enabled);
        host.SetDebugRecording(false);
        host.SetBasicLogging(true);
        host.StartMonitoring();
        Assert.True(host.FeedbackStatus.Enabled);
        using var retained = System.IO.Compression.ZipFile.OpenRead(await host.ExportFeedbackAsync(true));
        Assert.NotNull(retained.GetEntry("session.jsonl"));
        host.ClearFeedback();
        Assert.False(host.DebugRecording.Started);
        Assert.True(host.FeedbackStatus.Enabled);
    }

    [Fact]
    public async Task StopMonitoringDoesNotTerminateOrOverwriteActiveDetailedSession()
    {
        host.SetDetailedOptions(64L * 1024 * 1024, ScreenshotCaptureMode.SmartKeyframe);
        host.StartMonitoring();
        await Until(() => engine.Calls > 0);
        host.SetDebugRecording(true, screenshots: true);
        engine.Text = "[Kim]: first match";
        capture.Blue = 90;
        await Until(() => host.DebugRecording.Started && host.DebugRecording.Images >= 1);

        host.StopMonitoring();
        Assert.True(host.DebugRecording.Enabled);

        engine.Text = "[Lee]: second match";
        capture.Blue = 140;
        int prevCalls = engine.Calls;
        host.StartMonitoring();
        await Until(() => engine.Calls >= prevCalls + 2);
        host.SetDebugRecording(false);
        string zipPath = await host.ExportFeedbackAsync(true);
        using var zip = System.IO.Compression.ZipFile.OpenRead(zipPath);
        using var reader = new StreamReader(zip.GetEntry("session.jsonl")!.Open());
        string jsonl = await reader.ReadToEndAsync();
        Assert.Contains("first match", jsonl);
        Assert.Contains("second match", jsonl);
    }

    [Fact]
    public async Task PollDeduplicatesRepeatedBlockedEventsToStateChangesAndTenSecondHeartbeat()
    {
        game.Foreground = ForegroundState.ExternalForeground;
        host.StartMonitoring();
        for (int i = 0; i < 15; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(50));
            await Task.Delay(5);
        }
        clock.Advance(TimeSpan.FromSeconds(11));
        await Task.Delay(30);
        host.StopMonitoring();
        string zipPath = await host.ExportFeedbackAsync(false);
        using var zip = System.IO.Compression.ZipFile.OpenRead(zipPath);
        using var reader = new StreamReader(zip.GetEntry("events.jsonl")!.Open());
        int blockedCount = (await reader.ReadToEndAsync())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Count(line => line.Contains("\"kind\":\"blocked\""));
        Assert.InRange(blockedCount, 1, 3);
    }

    [Fact]
    public async Task MarkDiagnosticMomentRecordsMarkerAndSavesLastGameFrameAfterAltTab()
    {
        host.StartMonitoring();
        host.SetDebugRecording(true, screenshots: true);
        await Until(() => host.DebugRecording.Started && engine.Calls > 0);

        game.Foreground = ForegroundState.ExternalForeground;
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.True(host.MarkDiagnosticMoment("韩文没翻"));
        host.SetDebugRecording(false);
        string zipPath = await host.ExportFeedbackAsync(true);
        using var zip = System.IO.Compression.ZipFile.OpenRead(zipPath);
        Assert.Contains(zip.Entries, e => e.Name.EndsWith("-mark.png", StringComparison.Ordinal));
        using var reader = new StreamReader(zip.GetEntry("summary.txt")!.Open());
        string summary = await reader.ReadToEndAsync();
        Assert.Contains("手动标记时刻", summary);
        Assert.Contains("韩文没翻", summary);
    }

    [Fact]
    public async Task StartupSweepsOrphanedTempSessionsAndDisposeCleansActiveSession()
    {
        string diagDir = Path.Combine(folder, "diag-sweep");
        string orphan = Path.Combine(diagDir, ".sessions", "old-crash");
        Directory.CreateDirectory(orphan);
        File.WriteAllText(Path.Combine(orphan, "session.jsonl"), "{}");
        string keepZip = Path.Combine(diagDir, "OWTranslator-detailed-keep.zip");
        File.WriteAllText(keepZip, "zip");

        using var runtime = new AppRuntimeHost(store, new GlossaryStore(), clock, game, capture, windows,
            engine, () => new(-1920, -200, 3840, 1500), clipboard, new Foreground(),
            monitorBounds: () => monitors, diagnosticsDirectory: diagDir);
        Assert.False(Directory.Exists(orphan));
        Assert.True(File.Exists(keepZip));

        runtime.StartMonitoring();
        runtime.SetDebugRecording(true, screenshots: true);
        await Until(() => runtime.DebugRecording.Started);
        string liveDir = runtime.DebugRecording.Directory;
        Assert.True(Directory.Exists(liveDir));

        runtime.Dispose();
        Assert.True(await runtime.ShutdownCompletion.WaitAsync(TimeSpan.FromSeconds(4)));
        Assert.False(Directory.Exists(liveDir));
        Assert.True(File.Exists(keepZip));
    }

    [Fact]
    public async Task ShutdownDrainsAPreviousRecordingAfterTheSwitchIsEnabledAgain()
    {
        using var release = new ManualResetEventSlim();
        var encoding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recorder = new FieldRecording(Path.Combine(folder, "first"), clock, _ =>
        {
            encoding.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException();
            return [1];
        }, durationSeconds: null);
        using var runtime = new AppRuntimeHost(store, new GlossaryStore(), clock, game, capture, windows,
            engine, () => new(-1920, -200, 3840, 1500), clipboard, new Foreground(),
            monitorBounds: () => monitors, recording: recorder, diagnosticsDirectory: Path.Combine(folder, "diagnostics"));
        runtime.StartMonitoring();
        await Until(() => engine.Calls > 0);
        await encoding.Task.WaitAsync(TimeSpan.FromSeconds(3));
        try
        {
            runtime.SetDebugRecording(false);
            runtime.SetDebugRecording(true);
            runtime.Dispose();
            Assert.False(runtime.ShutdownCompletion.IsCompleted);
            release.Set();
            Assert.True(await runtime.ShutdownCompletion.WaitAsync(TimeSpan.FromSeconds(4)));
            Assert.True(recorder.Completion.IsCompletedSuccessfully);
            Assert.Contains("\"kind\":\"end\"", File.ReadAllText(Path.Combine(folder, "first", "session.jsonl")));
        }
        finally { release.Set(); await recorder.Completion; }
    }

    [Fact]
    public async Task ManualRecordingSurvivesPauseAndEndsWhenMonitoringStops()
    {
        var recorder = Assert.IsType<FieldRecording>(FieldRecording.FromSetting("manual", folder, clock, AppRuntimeHost.EncodePng));
        using var runtime = new AppRuntimeHost(store, new GlossaryStore(), clock, game, capture, windows,
            engine, () => new(-1920, -200, 3840, 1500), clipboard, new Foreground(),
            monitorBounds: () => monitors, recording: recorder);
        runtime.StartMonitoring();
        await Until(() => engine.Calls > 0);
        runtime.TogglePause();
        clock.Advance(TimeSpan.FromMinutes(3));
        Assert.True(recorder.Active);
        int calls = engine.Calls;
        runtime.TogglePause();
        await Until(() => engine.Calls > calls);
        runtime.StopMonitoring();
        Assert.False(recorder.Active);
        await recorder.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        var file = Path.Combine(folder, "session.jsonl");
        var report = new StringWriter();
        Assert.True(OwTranslator.Ocr.Smoke.RecordingReplay.Run(file, report) == 0, report.ToString());
    }

    [Fact]
    public async Task UnavailableDesktopRetriesAndManualPauseStillBlocksCapture()
    {
        capture.Status = CaptureStatus.DesktopUnavailable;
        host.StartMonitoring();
        await Until(() => host.Status.PauseReason == CaptureStatus.DesktopUnavailable);
        Assert.Equal(MonitoringState.Blocked, host.Status.MonitoringState);
        int failedCalls = capture.Calls;
        capture.Status = CaptureStatus.Captured;
        await Until(() => capture.Calls > failedCalls && host.Status.PauseReason == null);
        capture.Status = CaptureStatus.DesktopUnavailable;
        await Until(() => host.Status.PauseReason == CaptureStatus.DesktopUnavailable);
        host.TogglePause();
        host.StopMonitoring();
        host.StartMonitoring();
        Assert.Equal(MonitoringState.Paused, host.Status.MonitoringState);
        host.NotifyDisplayChanged();
        game.Window = game.Window with { ClientRect = new(-100, 100, 900, 600) };
        await Until(() => host.Status.PauseReason == CaptureStatus.ClientSizeChanged);
        Assert.Equal(MonitoringState.Paused, host.Status.MonitoringState);
        capture.Status = CaptureStatus.Captured;
        host.SaveGameCaptureAnchor(new(-90, 112, 20, 10));
        Assert.Equal(MonitoringState.Paused, host.Status.MonitoringState);
        host.TogglePause();
        await Until(() => host.Status.MonitoringState == MonitoringState.Monitoring);
    }

    [Fact]
    public async Task PauseHotkeyDuringRequiredCalibrationDoesNotPreventAutomaticRecovery()
    {
        host.StartMonitoring();
        await Until(() => capture.Calls > 0);
        game.Window = game.Window with { ClientRect = new(-100, 100, 900, 600) };
        await Until(() => host.Status.PauseReason == CaptureStatus.ClientSizeChanged);
        host.TogglePause();
        Assert.Equal(CaptureStatus.ClientSizeChanged, host.Status.PauseReason);
        host.SaveGameCaptureAnchor(new(-90, 112, 20, 10));
        await Until(() => host.Status.MonitoringState == MonitoringState.Monitoring);
    }

    [Fact]
    public async Task SandboxTranslatesTypedPlainTextAndKeepsUncertainPrefixesLocal()
    {
        host.UpsertGlossaryEntry(new("hold the point", "守住目标点", DetectedLanguage.English, DetectedLanguage.Chinese));
        var result = await host.SandboxTranslateAsync("hold the point");
        Assert.Null(result.Parsed?.SenderName);
        Assert.Equal(new TranslationResult("守住目标点", ProviderId.LocalGlossary), result.Translation);
        Assert.Null((await host.SandboxTranslateAsync("Kim]: hold the point")).Translation);
        Assert.Null((await host.SandboxTranslateAsync("]: hold the point")).Translation);
        host.UpdateConfig(host.Config with { Filters = new() { EnableSystemFilter = false } });
        var system = await host.SandboxTranslateAsync("[System]: hold the point");
        Assert.Equal(MessageStatus.SkippedLocal, system.Parsed?.Status);
        Assert.Null(system.Translation);
    }

    [Fact]
    public async Task SandboxRejectsMultipleOcrLikeLinesBeforeSendingAnyBody()
    {
        var result = await host.SandboxTranslateAsync("hold the point\n[PrivateNick]: follow me");
        Assert.Null(result.Parsed);
        Assert.Null(result.Translation);
    }

    [Fact]
    public async Task CalibrationsPersistIndependentlyAndSettingsReachLiveServices()
    {
        host.SaveGameCaptureAnchor(new(-90, 110, 40, 30));
        host.SaveDemoCaptureRect(new(-1200, -50, 501, 251));
        var stored = store.Load();
        Assert.Equal(new CaptureAnchor(10, 10, 40, 30, 800, 600), stored.CaptureAnchor);
        Assert.Equal(new RectI(-1200, -50, 501, 251), stored.DemoCaptureRect);
        Assert.False(host.ValidateSelectionRect(new(0, 0, 3000, 1)));
        Assert.Throws<ArgumentException>(() => host.SaveGameCaptureAnchor(new(1200, 100, 20, 30)));
        long epoch = host.Status.TimelineEpoch;
        host.UpdateConfig(stored with { DemoMode = true, OcrEngineMode = OcrEngineMode.WindowsOcr,
            OcrLanguagePriority = ["ko-KR"], HasAcceptedPrivacyNotice = true, MaxVisibleLines = 2 });
        Assert.Equal(epoch + 1, host.Status.TimelineEpoch);
        Assert.Equal(OcrEngineMode.WindowsOcr, host.Status.ActiveOcr);
        Assert.Equal(["ko-KR"], windows.Languages);
        Assert.Equal(["ja-JP", "ko-KR"], host.GetInstalledWindowsOcrLanguages());
        Assert.True(store.Load().HasAcceptedPrivacyNotice);
        host.UpsertGlossaryEntry(new("call test", "测试指令", DetectedLanguage.English, DetectedLanguage.Chinese));
        var result = await host.SandboxTranslateAsync("[Kim]: call test");
        Assert.Equal("Kim", result.Parsed!.SenderName);
        Assert.Equal("call test", result.Parsed.Body);
        Assert.Equal(new TranslationResult("测试指令", ProviderId.LocalGlossary), result.Translation);
        Assert.Null((await host.SandboxTranslateAsync("[System]: call test")).Parsed);
        Assert.Empty(host.VisibleLines);
        Assert.True(host.RemoveGlossaryEntry("call test", DetectedLanguage.English, DetectedLanguage.Chinese));
        Assert.Null((await host.SandboxTranslateAsync("[Kim]: call test")).Translation);
        Assert.Throws<ArgumentException>(() => host.UpdateConfig(host.Config with { ApiBaseUrl = "http://remote.example/" }));
        Assert.Equal(stored.ApiBaseUrl, store.Load().ApiBaseUrl);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.TestConnectivityAsync());
    }

    [Fact]
    public async Task PidChangeClearsHistoryAndRestoreAutomaticallyChecksClientSize()
    {
        host.UpsertGlossaryEntry(new("힐좀", "加血", DetectedLanguage.Korean, DetectedLanguage.Chinese));
        engine.Text = "[Kim]: 힐좀";
        host.StartMonitoring();
        await Until(() => engine.Calls > 0);
        await Until(() => host.VisibleLines.Count == 1);
        Assert.Equal(DetectedLanguage.Korean, host.LastSpeakerLanguage);
        Assert.Equal("加血", host.VisibleLines[0].TranslatedText);
        long epoch = host.Status.TimelineEpoch;
        game.Window = game.Window with { ProcessId = 44, IsMinimized = true };
        await Until(() => host.Status.PauseReason == CaptureStatus.GameMinimized);
        Assert.Equal(epoch + 1, host.Status.TimelineEpoch);
        Assert.Empty(host.VisibleLines);
        Assert.Equal(DetectedLanguage.English, host.LastSpeakerLanguage);
        game.Window = game.Window with { IsMinimized = false, ClientRect = new(-100, 100, 900, 600) };
        await Until(() => host.Status.PauseReason == CaptureStatus.ClientSizeChanged);
        host.SaveGameCaptureAnchor(new(-50, 150, 20, 10));
        await Until(() => host.Status.MonitoringState == MonitoringState.Monitoring);
        host.NotifyDisplayChanged();
        Assert.Null(host.Status.PauseReason);
        Assert.Equal(1, capture.DisplayGeneration);
        host.StopMonitoring();
        Assert.Equal(MonitoringState.Stopped, host.Status.MonitoringState);
    }

    [Fact]
    public async Task BrieflyMissingGameWindowPreservesHistoryWhenTheSameProcessReturns()
    {
        host.UpsertGlossaryEntry(new("hold the point", "守住目标点", DetectedLanguage.English, DetectedLanguage.Chinese));
        engine.Text = "[Kim]: hold the point";
        Assert.NotNull((await host.SandboxTranslateAsync(engine.Text)).Translation);
        host.StartMonitoring();
        await Until(() => host.VisibleLines.Count == 1);
        var original = Assert.Single(host.VisibleLines);
        long generation = host.Status.CaptureGeneration;

        game.WindowVisible = false;
        await Until(() => host.Status.MonitoringState == MonitoringState.WaitingForGame);
        Assert.Equal(original.TimelineEpoch, host.Status.TimelineEpoch);
        Assert.True(host.Status.CaptureGeneration > generation);
        Assert.Equal(original, Assert.Single(host.VisibleLines));

        int calls = Volatile.Read(ref engine.Calls);
        game.WindowVisible = true;
        await Until(() => Volatile.Read(ref engine.Calls) > calls);
        Assert.Equal(original, Assert.Single(host.History).Message);
        Assert.Equal(original, Assert.Single(host.VisibleLines));
    }

    [Fact]
    public async Task TemporarilyUnknownClientSizeDoesNotReplayTheSameChatAfterRestore()
    {
        host.UpsertGlossaryEntry(new("hold the point", "守住目标点", DetectedLanguage.English, DetectedLanguage.Chinese));
        engine.Text = "[Kim]: hold the point";
        Assert.NotNull((await host.SandboxTranslateAsync(engine.Text)).Translation);
        var originalWindow = game.Window;
        host.StartMonitoring();
        await Until(() => host.VisibleLines.Count == 1);
        var original = Assert.Single(host.VisibleLines);

        game.Window = originalWindow with { ClientRect = new(-100, 100, 900, 600) };
        await Until(() => host.Status.PauseReason == CaptureStatus.ClientSizeChanged);
        Assert.Equal(original.TimelineEpoch, host.Status.TimelineEpoch);
        Assert.Equal(original, Assert.Single(host.VisibleLines));

        int calls = Volatile.Read(ref engine.Calls);
        game.Window = originalWindow;
        await Until(() => Volatile.Read(ref engine.Calls) > calls);
        Assert.Equal(original, Assert.Single(host.History).Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameProcessAnchorTransitionKeepsTheCommittedChat(bool temporarilyOutsideDesktop)
    {
        host.UpdateConfig(host.Config.WithCaptureAnchor(new(35, 45, 40, 20, 900, 700)));
        host.UpsertGlossaryEntry(new("hold the point", "守住目标点", DetectedLanguage.English, DetectedLanguage.Chinese));
        engine.Text = "[Kim]: hold the point";
        var originalWindow = game.Window with { ProcessStartedAtUtcTicks = 100 };
        game.Window = originalWindow;
        host.StartMonitoring();
        await Until(() => host.VisibleLines.Count == 1);
        var original = Assert.Single(host.VisibleLines);
        long generation = host.Status.CaptureGeneration;

        game.Window = temporarilyOutsideDesktop
            ? originalWindow with { ClientRect = new(3000, 100, 800, 600) }
            : originalWindow with { ClientRect = new(620, 50, 900, 700), ProcessStartedAtUtcTicks = 0 };
        if (temporarilyOutsideDesktop)
            await Until(() => host.Status.PauseReason == CaptureStatus.InvalidSelection);
        else
            await Until(() => host.CurrentCaptureRect == new PhysicalRect(655, 95, 40, 20));
        Assert.Equal(original.TimelineEpoch, host.Status.TimelineEpoch);
        Assert.True(host.Status.CaptureGeneration > generation);
        Assert.Equal(original, Assert.Single(host.VisibleLines));

        int calls = Volatile.Read(ref engine.Calls);
        game.Window = originalWindow;
        if (temporarilyOutsideDesktop) host.NotifyDisplayChanged();
        await Until(() => host.CurrentCaptureRect == new PhysicalRect(-90, 112, 20, 10) &&
            Volatile.Read(ref engine.Calls) > calls);
        capture.Blue = 249;
        await Until(() => Volatile.Read(ref engine.Calls) >= calls + 2);
        Assert.Equal(original, Assert.Single(host.History).Message);
        Assert.Equal(original, Assert.Single(host.VisibleLines));
    }

    [Fact]
    public async Task RestoringGameResumesCaptureButPreservesManualPause()
    {
        host.StartMonitoring();
        await Until(() => capture.Calls > 0);
        game.Window = game.Window with { IsMinimized = true };
        await Until(() => host.Status.PauseReason == CaptureStatus.GameMinimized);
        int before = capture.Calls;
        game.Window = game.Window with { IsMinimized = false };
        await Until(() => capture.Calls > before && host.Status.MonitoringState == MonitoringState.Monitoring);
        host.TogglePause();
        game.Window = game.Window with { IsMinimized = true };
        await Until(() => host.CurrentCaptureRect == null);
        game.Window = game.Window with { IsMinimized = false };
        await Until(() => host.CurrentCaptureRect != null);
        Assert.Equal(MonitoringState.Paused, host.Status.MonitoringState);
    }

    [Fact]
    public async Task KnownResolutionsReuseTheirOwnAnchorAndUnknownResolutionRequiresCalibration()
    {
        var second = new CaptureAnchor(35, 45, 40, 20, 900, 700);
        host.UpdateConfig(host.Config.WithCaptureAnchor(second));
        host.StartMonitoring();
        await Until(() => host.CurrentCaptureRect == new PhysicalRect(-90, 112, 20, 10));
        long initialEpoch = host.Status.TimelineEpoch;
        long initialGeneration = host.Status.CaptureGeneration;
        game.Window = game.Window with { ClientRect = new(620, 50, 900, 700) };
        host.NotifyDisplayChanged();
        await Until(() => host.CurrentCaptureRect == new PhysicalRect(655, 95, 40, 20));
        Assert.Equal(initialEpoch, host.Status.TimelineEpoch);
        Assert.True(host.Status.CaptureGeneration > initialGeneration);
        Assert.Equal(MonitoringState.Monitoring, host.Status.MonitoringState);
        game.Window = game.Window with { ClientRect = new(-100, 100, 1000, 700) };
        await Until(() => host.Status.PauseReason == CaptureStatus.ClientSizeChanged);
        Assert.Null(host.CurrentCaptureRect);
        game.Window = game.Window with { ClientRect = new(-100, 100, 800, 600) };
        await Until(() => host.CurrentCaptureRect == new PhysicalRect(-90, 112, 20, 10));
        Assert.Equal(MonitoringState.Monitoring, host.Status.MonitoringState);
    }

    [Fact]
    public async Task LateInvalidSelectionCannotPauseAnAlreadyMovedWindow()
    {
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        capture.FirstCapture = () =>
        {
            started.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(5));
            return new(CaptureStatus.InvalidSelection);
        };
        host.StartMonitoring();
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            game.Window = game.Window with { ClientRect = new(100, 100, 800, 600) };
            await Until(() => host.CurrentCaptureRect == new PhysicalRect(110, 112, 20, 10));
        }
        finally { release.Set(); }
        await Until(() => engine.Calls > 0);
        Assert.Null(host.Status.PauseReason);
    }

    [Fact]
    public async Task MovingBackFromMonitorGapRestartsCaptureWithoutDisplayEvent()
    {
        monitors = [new(-1920, -200, 1920, 1500), new(0, 300, 1920, 1000)];
        var initial = game.Window;
        host.StartMonitoring();
        await Until(() => capture.Calls > 0);
        capture.Status = CaptureStatus.InvalidSelection;
        game.Window = initial with { ClientRect = new(20, 100, 800, 600) };
        await Until(() => host.Status.PauseReason == CaptureStatus.InvalidSelection);
        int blocked = capture.Calls;
        capture.Status = CaptureStatus.Captured;
        game.Window = initial with { ClientRect = new(40, 100, 800, 600) };
        int polls = game.FindCalls;
        await Until(() => game.FindCalls > polls + 3);
        Assert.Equal(blocked, capture.Calls);
        game.Window = initial;
        await Until(() => capture.Calls > blocked && host.Status.PauseReason == null);
        Assert.Equal(new PhysicalRect(-90, 112, 20, 10), host.CurrentCaptureRect);
    }

    [Theory]
    [InlineData(true, false, MonitoringState.Monitoring)]
    [InlineData(false, false, MonitoringState.WaitingForSelection)]
    [InlineData(true, true, MonitoringState.Paused)]
    public async Task DemoDoesNotInheritMissingGameAnchor(bool calibrated, bool paused, MonitoringState expected)
    {
        if (calibrated) host.SaveDemoCaptureRect(new(-60, 5, 20, 10));
        if (paused) host.TogglePause();
        game.Window = game.Window with { ClientRect = new(-100, 100, 900, 600) };
        host.StartMonitoring();
        await Until(() => host.Status.PauseReason == CaptureStatus.ClientSizeChanged);
        host.UpdateConfig(host.Config with { DemoMode = true });
        int polls = game.FindCalls;
        await Until(() => game.FindCalls > polls + 2);
        Assert.Equal(expected, host.Status.MonitoringState);
        Assert.Null(host.Status.PauseReason);
        if (calibrated && !paused) await Until(() => capture.Calls > 0);
        else Assert.Equal(0, capture.Calls);
    }

    [Fact]
    public async Task InvalidCaptureStaysPausedUntilTheDesktopLayoutChanges()
    {
        capture.Status = CaptureStatus.InvalidSelection;
        host.StartMonitoring();
        await Until(() => host.Status.PauseReason == CaptureStatus.InvalidSelection);
        int blockedAt = capture.Calls;
        clock.Advance(TimeSpan.FromSeconds(2));
        await Task.Yield();
        Assert.Equal(blockedAt, capture.Calls);
        Assert.Equal(MonitoringState.Paused, host.Status.MonitoringState);
        capture.Status = CaptureStatus.Captured;
        host.NotifyDisplayChanged();
        await Until(() => capture.Calls > blockedAt && host.Status.MonitoringState == MonitoringState.Monitoring);
    }

    [Fact]
    public async Task AutoAttachHonorsPrivacyAndManualStopUntilTheGameProcessChanges()
    {
        game.Window = game.Window with { ProcessStartedAtUtcTicks = 100 };
        host.UpdateConfig(host.Config with { AutoMonitorOnGameLaunch = true });
        Assert.False(host.TryAutoStart());
        host.UpdateConfig(host.Config with { HasAcceptedPrivacyNotice = true });
        Assert.True(host.TryAutoStart());
        await Until(() => capture.Calls > 0);
        host.StopMonitoring();
        Assert.False(host.TryAutoStart());
        game.Window = game.Window with { IsMinimized = true };
        Assert.False(host.TryAutoStart());
        game.Window = game.Window with { IsMinimized = false };
        Assert.False(host.TryAutoStart());
        Assert.Equal(MonitoringState.Stopped, host.Status.MonitoringState);
        game.Window = game.Window with { ProcessStartedAtUtcTicks = 200 };
        Assert.True(host.TryAutoStart());
        await Until(() => host.Status.MonitoringState == MonitoringState.Monitoring);
    }

    [Fact]
    public async Task AutoAttachTimerFindsNewGameAndRespectsManualStopAcrossTicks()
    {
        var initial = game.Window;
        game.Window = initial with { IsMinimized = true };
        host.UpdateConfig(host.Config with { HasAcceptedPrivacyNotice = true, AutoMonitorOnGameLaunch = true });
        host.ConfigureAutoMonitoring();
        Assert.Equal(MonitoringState.Stopped, host.Status.MonitoringState);
        game.Window = initial;
        await Until(() => capture.Calls > 0);
        host.StopMonitoring();
        int observations = Volatile.Read(ref game.FindCalls);
        await Until(() => Volatile.Read(ref game.FindCalls) > observations);
        Assert.Equal(MonitoringState.Stopped, host.Status.MonitoringState);
        game.Window = initial with { ProcessId = 913 };
        await Until(() => host.Status.MonitoringState == MonitoringState.Monitoring);
    }

    [Fact]
    public async Task AutoMonitoringDoesNotRecaptureStillRunningAAfterAutoAttachingB()
    {
        var a = game.Window with { ProcessStartedAtUtcTicks = 100 };
        var b = a with { ProcessId = 77, ProcessStartedAtUtcTicks = 200 };
        game.Window = a;
        host.UpdateConfig(host.Config with { HasAcceptedPrivacyNotice = true, AutoMonitorOnGameLaunch = true });
        Assert.True(host.TryAutoStart());
        await Until(() => capture.Calls > 0);
        host.StopMonitoring();

        game.Window = b;
        int initial = capture.Calls;
        Assert.True(host.TryAutoStart());
        await Until(() => capture.Calls > initial && host.Status.MonitoringState == MonitoringState.Monitoring);
        game.Window = a;
        await Until(() => host.Status.MonitoringState == MonitoringState.WaitingForGame);
        int afterB = capture.Calls;
        int finds = Volatile.Read(ref game.FindCalls);
        await Until(() => Volatile.Read(ref game.FindCalls) >= finds + 4);
        Assert.Equal(afterB, capture.Calls);
        Assert.Null(host.CurrentCaptureRect);
        host.StopMonitoring();
        Assert.False(host.TryAutoStart());

        game.Window = a with { ProcessStartedAtUtcTicks = 300 };
        Assert.True(host.TryAutoStart());
        await Until(() => capture.Calls > afterB);
    }

    [Fact]
    public void GlossaryExportRejectsManagedPathsAndLeavesCredentialsAndDictionaryIntact()
    {
        string configPath = Path.Combine(folder, "config.json");
        string glossaryPath = Path.Combine(folder, "glossary.json");
        host.UpdateConfig(host.Config.WithApiKey("synthetic-dpapi-fixture"));
        host.UpsertGlossaryEntry(new("export fixture", "样例", DetectedLanguage.English, DetectedLanguage.Chinese));
        byte[] configBefore = File.ReadAllBytes(configPath);
        byte[] glossaryBefore = File.ReadAllBytes(glossaryPath);
        string alias = Path.Combine(folder, "alias.json");
        File.CreateSymbolicLink(alias, configPath);
        foreach (var target in new[]
        {
            configPath, alias, Path.Combine(folder, "CoNfIg.JsOn"), Path.GetRelativePath(Environment.CurrentDirectory, configPath),
            Path.Combine(folder, ".", "config.json"), configPath + ".migrating", configPath + ".dpapi-backup-guard",
            glossaryPath, glossaryPath + ".corrupt-guard", Path.Combine(folder, "CONFIG.JSON. "),
            Path.Combine(new OwTranslator.Ocr.OneOcr.OneOcrRuntimeLocator().CacheDirectory, "forbidden-export.json")
        })
        {
            Assert.Throws<ManagedExportPathException>(() => host.ExportGlossary(target, false));
            Assert.Equal(configBefore, File.ReadAllBytes(configPath));
            Assert.Equal(glossaryBefore, File.ReadAllBytes(glossaryPath));
        }
        Assert.Equal("synthetic-dpapi-fixture", store.Load().ApiKey);
        var ordinary = Path.Combine(folder, "dictionary-export.json");
        Assert.Equal(1, host.ExportGlossary(ordinary, changesOnly: true));
        var serialized = File.ReadAllText(ordinary);
        Assert.Contains("export fixture", serialized);
        Assert.DoesNotContain("ProtectedApiKey", serialized);
    }

    internal async Task CheckHistoryClipboardAsync(Action<string> checkClipboard, Func<uint> sequence,
        TaskCompletionSource queued, Action releaseQueue)
    {
        host.UpsertGlossaryEntry(new("힐좀", "加血", DetectedLanguage.Korean, DetectedLanguage.Chinese));
        host.BindSuggestedDisplayName("Me");
        engine.Text = "[Kim]: 힐좀";
        host.StartMonitoring();
        // The isolated clipboard process cold-starts OCR and parsing on the first frame.
        // Advancing time at 10x can expire that frame before the second capture.
        await Until(() => host.History.Count == 1, stepMs: 5);
        var item = Assert.Single(host.History);
        Assert.Equal("Kim", item.Message.SenderName);
        Assert.True(await host.CopyHistoryAsync(item, translation: false));
        checkClipboard("힐좀");
        Assert.True(await host.CopyHistoryAsync(item, translation: true));
        checkClipboard("加血");

        engine.Text = "[Me]: 힐좀";
        capture.Blue = 249;
        await Until(() => host.History.Count == 2);
        Assert.Equal("Me", host.History[^1].Message.SenderName);
        Assert.Equal(MessageStatus.Translated, host.History[^1].Message.Status);

        uint before = sequence();
        var stale = host.CopyHistoryAsync(item, translation: false);
        try
        {
            await queued.Task.WaitAsync(TimeSpan.FromSeconds(3));
            host.ClearHistory();
            Assert.Empty(host.History);
        }
        finally { releaseQueue(); }
        Assert.False(await stale);
        Assert.Equal(before, sequence());
        checkClipboard("加血");
        Assert.False(await host.CopyHistoryAsync(item, translation: false));
    }

    [Fact]
    public async Task EchoSuggestionPreservesAutoTargetAndNeverPublishesAnEmptyName()
    {
        host.UpsertGlossaryEntry(new("回话", "힐 주세요", DetectedLanguage.Chinese, DetectedLanguage.Korean));
        host.ReplyBar.Open(11);
        await host.ReplyBar.SubmitAsync("回话", DetectedLanguage.Korean);
        engine.Text = "[Anon]: 힐 주세요";
        var suggestion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        int languageEvents = 0;
        host.SuggestedDisplayNameChanged += name => suggestion.TrySetResult(name);
        host.LastSpeakerLanguageChanged += _ => Interlocked.Increment(ref languageEvents);
        host.StartMonitoring();
        await Until(() => suggestion.Task.IsCompleted);
        Assert.Equal("Anon", await suggestion.Task);
        Assert.Equal(DetectedLanguage.English, host.ReplyBar.Snapshot.AutoTarget);
        Assert.Equal(0, languageEvents);
        host.BindSuggestedDisplayName("Anon");
        Assert.Null(host.SuggestedDisplayName);
        Assert.Equal("Anon", store.Load().Filters.DisplayName);
    }

    [Fact]
    public async Task LocalWheelDoesNotChangeAutomaticReplyLanguage()
    {
        host.UpdateConfig(host.Config with { Filters = host.Config.Filters with { EnableSystemFilter = false } });
        host.UpsertGlossaryEntry(new("hold the point", "守住目标点", DetectedLanguage.English, DetectedLanguage.Chinese));
        engine.Text = "[Lee]: hold the point";
        engine.SecondRow = "[Kim] (아나): 지원이 필요합니다";
        host.StartMonitoring();
        await Until(() => host.History.Count == 1);
        host.StopMonitoring();
        Assert.Equal(DetectedLanguage.English, host.ReplyBar.Snapshot.AutoTarget);
        Assert.Equal("hold the point", Assert.Single(host.History).Message.Body);
    }

    [Fact]
    public async Task StaticRetryRestoresSplitPlayerAndMissingSecondRowInHudOrder()
    {
        var first = new OcrLine("]: group up", new(0, 0, 20, 3));
        var second = new OcrLine("[Lee]: 모이자", new(0, 6, 20, 9));
        capture.TwoRows = true;
        engine.Script = call => call switch
        {
            1 => [first, second],
            2 => [first],
            _ => [new("[Scout]", new(0, 0, 7, 3)), new(": group up", new(8, 0, 20, 3)), second]
        };
        var projected = new TaskCompletionSource<IReadOnlyList<ChatMessage>>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.VisibleLinesChanged += lines => { if (lines.Count == 2) projected.TrySetResult(lines); };
        host.StartMonitoring();
        await Until(() => projected.Task.IsCompleted);
        var lines = await projected.Task;
        Assert.Equal(["Scout", "Lee"], lines.Select(m => m.SenderName));
        Assert.Equal([1L, 2L], lines.Select(m => m.Seq));
        Assert.All(lines, m =>
        {
            Assert.Equal(ChatChannel.Team, m.Channel);
            Assert.Equal("集合", m.TranslatedText);
        });
        Assert.Equal(lines, host.History.Select(e => e.Message));
        Assert.Equal(DetectedLanguage.Korean, host.LastSpeakerLanguage);
        Assert.Equal(2, host.ReadHealthSnapshot().LocalFastHits);
        Assert.Equal(4, engine.Calls);
    }

    [Fact]
    public async Task EngineFailurePublishesConfirmedBottomAndBacksOffWithoutAnotherFrame()
    {
        host.UpsertGlossaryEntry(new("모이자", "集合", DetectedLanguage.Korean, DetectedLanguage.Chinese));
        var visible = new TaskCompletionSource<ChatMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.VisibleLinesChanged += lines => { if (lines.Count == 1) visible.TrySetResult(lines[0]); };
        var bottom = new OcrLine("[Lee]: 모이자", new(0, 30, 40, 50));
        engine.Script = call => call switch
        {
            1 => [bottom],
            2 => [new("[Kim]: top", new(0, 0, 40, 20)), bottom],
            3 => throw new InvalidDataException("engine failure"),
            _ => []
        };
        host.StartMonitoring();
        await Until(() => host.Status.PauseReason == CaptureStatus.DesktopUnavailable);
        var message = await visible.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(3, engine.Calls);
        Assert.Equal("集合", message.TranslatedText);
        Assert.Equal(message, Assert.Single(host.VisibleLines));
        Assert.Equal(message, Assert.Single(host.History).Message);
        Assert.Equal(DetectedLanguage.Korean, host.LastSpeakerLanguage);
        await Until(() => engine.Calls > 3 && host.Status.PauseReason == null);
    }

    [Fact]
    public async Task ReplyIntersectionImmediatelyCancelsAnOcrInFlightInDemoMode()
    {
        host.SaveDemoCaptureRect(new(-60, 5, 20, 10));
        host.UpdateConfig(host.Config with { DemoMode = true });
        engine.Hang = true;
        host.StartMonitoring();
        await Until(() => engine.Token.CanBeCanceled);
        long epoch = host.Status.TimelineEpoch;
        host.SetReplyBarState(123, true, true);
        Assert.True(engine.Token.IsCancellationRequested);
        int calls = capture.Calls;
        await Until(() => host.Status.PauseReason == CaptureStatus.ReplyBarIntersects);
        Assert.Equal(calls, capture.Calls);
        Assert.Equal(epoch, host.Status.TimelineEpoch);
        host.SetCalibrating(true);
        Assert.Equal(MonitoringState.Calibrating, host.Status.MonitoringState);
        host.ClearHistory();
        Assert.Equal(epoch + 1, host.Status.TimelineEpoch);
    }

    private async Task Until(Func<bool> predicate, int stepMs = 50)
    {
        for (int i = 0; i < 200 && !predicate(); i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(stepMs));
            await Task.Delay(5);
        }
        Assert.True(predicate());
    }

    private sealed class Game : IGameWindowLocator
    {
        internal volatile GameWindowInfo Window = new(11, 22, new(-100, 100, 800, 600), false);
        internal volatile bool WindowVisible = true;
        internal int FindCalls;
        public GameWindowInfo? Find()
        {
            Interlocked.Increment(ref FindCalls);
            return WindowVisible ? Window : null;
        }
        public ForegroundState Foreground { get; set; } = ForegroundState.GameForeground;
        public ForegroundState GetForegroundState(nint game, nint reply) => Foreground;
    }

    private sealed class Capturer(ManualTimeProvider clock) : IScreenCapturer
    {
        internal int Calls;
        internal volatile byte Blue = 248;
        internal volatile CaptureStatus Status = CaptureStatus.Captured;
        internal volatile string? OccludingProcess;
        internal bool FailMetadata;
        internal bool TwoRows;
        internal Func<ScreenCaptureResult>? FirstCapture;
        public long DisplayGeneration { get { if (FailMetadata) { FailMetadata = false; throw new InvalidOperationException(); } return field; } private set; }
        public void NotifyDisplayChanged() => DisplayGeneration++;
        public ScreenCaptureResult Capture(CaptureSelection selection, long generation, long epoch)
        {
            if (Interlocked.Increment(ref Calls) == 1 && FirstCapture != null) return FirstCapture();
            if (Status != CaptureStatus.Captured) return new(Status, OccludingProcess: OccludingProcess);
            if (TwoRows)
            {
                byte[] pixels = new byte[20 * 10 * 4];
                for (int i = 0; i < 200; i++)
                {
                    if (i / 20 is not (1 or 7)) continue;
                    pixels[4 * i] = Blue;
                    pixels[4 * i + 1] = 189;
                    pixels[4 * i + 2] = 56;
                }
                return new(Status, new(20, 10, 80, pixels, clock.GetTimestamp() / TimeSpan.TicksPerMillisecond, generation, epoch));
            }
            return new(CaptureStatus.Captured, new(1, 1, 4, [Blue, 189, 56, 255],
                clock.GetElapsedTime(0, clock.GetTimestamp()).Ticks / TimeSpan.TicksPerMillisecond, generation, epoch));
        }
    }

    private sealed class Engine : IOcrEngine
    {
        internal string Text = "[Kim]: hold";
        internal string? SecondRow;
        internal bool Hang;
        internal Func<int, IReadOnlyList<OcrLine>>? Script;
        internal int Calls;
        internal CancellationToken Token;
        public OcrEngineState State => OcrEngineState.Ready;
        public async Task<IReadOnlyList<OcrLine>> RecognizeAsync(CaptureFrame frame, double scaleOverride = 0,
            CancellationToken cancellationToken = default)
        {
            Token = cancellationToken;
            int call = Interlocked.Increment(ref Calls);
            if (Script != null) return Script(call);
            if (Hang) await Task.Delay(Timeout.Infinite, cancellationToken);
            RectD bounds = new(0, 0, 1, 1);
            return SecondRow is { } second ? [new(Text, bounds), new(second, bounds)] : [new(Text, bounds)];
        }
    }

    private sealed class Backend(int limit) : IWinRtOcrBackend
    {
        public int MaxImageDimension => limit;
        public IReadOnlyList<string> AvailableLanguages => ["ja-JP", "ko-KR"];
        public Task<IReadOnlyList<WindowsOcrLine>> RecognizeAsync(string language, ScaledOcrImage image, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<WindowsOcrLine>>([]);
    }

    private sealed class Clipboard : IReplyClipboard
    {
        public string? Text { get; private set; }
        public ClipboardWriteResult TrySetText(nint owner, string text)
        {
            Text = text;
            return ClipboardWriteResult.Success;
        }
    }

    private sealed class Foreground : IForegroundWindowService
    {
        public nint GetForegroundWindow() => 11;
        public bool TrySetForegroundWindow(nint hwnd) => false;
    }

    public void Dispose()
    {
        host.Dispose();
        Directory.Delete(folder, recursive: true);
    }

    [Fact]
    public async Task MetadataFaultDoesNotStrandEngine()
    {
        capture.FailMetadata = true;
        host.StartMonitoring();
        await Until(() => capture.Calls > 0);
    }

    [Fact]
    public async Task DemoToGameStartsConsentedWatcher()
    {
        host.UpdateConfig(host.Config with { HasAcceptedPrivacyNotice = true, AutoMonitorOnGameLaunch = true, DemoMode = true });
        host.ConfigureAutoMonitoring();
        host.UpdateConfig(host.Config with { DemoMode = false });
        await Until(() => capture.Calls > 0);
    }

    [Fact]
    public async Task HistoryAcceptanceDoesNotBlockStatusOrReset()
    {
        var blocked = new BlockedClipboard();
        using var rig = new AppRuntimeHostTests(blocked);
        rig.host.UpsertGlossaryEntry(new("hold", "等", DetectedLanguage.English, DetectedLanguage.Chinese));
        rig.host.StartMonitoring();
        await rig.Until(() => rig.host.History.Count == 1);
        var entry = rig.host.History.Single();
        var copy = Task.Run(() => rig.host.CopyHistoryAsync(entry, false));
        try
        {
            await blocked.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Task.Run(() =>
            {
                for (int i = 0; i < 20; i++)
                {
                    rig.clock.Advance(TimeSpan.FromMilliseconds(250));
                    _ = rig.host.Status;
                }
                rig.host.ClearHistory();
            }).WaitAsync(TimeSpan.FromSeconds(1));
        }
        finally { blocked.Resume.Set(); }
        Assert.True(await copy);
        Assert.False(await rig.host.CopyHistoryAsync(entry, false));
    }

    private sealed class BlockedClipboard : IReplyClipboard
    {
        internal TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ManualResetEventSlim Resume = new();
        public ClipboardWriteResult TrySetText(nint owner, string text)
        {
            Started.TrySetResult();
            return Resume.Wait(TimeSpan.FromSeconds(4)) ? ClipboardWriteResult.Success : ClipboardWriteResult.Failed;
        }
    }

    [Fact]
    public void LateTransportCannotRepopulateHealth()
    {
        ITranslatorDiagnostics sink = new AppRuntimeHost.Diagnostics(host);
        var diagnostic = new TranslatorDiagnostic("localhost", "/", 200, 3);
        sink.Record(0, ProviderId.GoogleFree, TransportErrorKind.None, diagnostic);
        Assert.NotNull(host.Status.Providers.Google.LastTransport);
        host.UpdateConfig(host.Config with { TranslationMode = TranslationMode.Free });
        Assert.Null(host.Status.Providers.Google.LastTransport);
        sink.Record(1, ProviderId.GoogleFree, TransportErrorKind.None, diagnostic with { StatusCode = 204 });
        sink.Record(0, ProviderId.GoogleFree, TransportErrorKind.None, diagnostic);
        Assert.Equal(204, host.Status.Providers.Google.LastTransport?.StatusCode);
    }

    [Fact]
    public async Task QueuedLinesDiscardedAfterClear()
    {
        using var release = new ManualResetEventSlim();
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.StatusSnapshotChanged += _ => { blocked.TrySetResult(); release.Wait(TimeSpan.FromSeconds(5)); };
        int stale = 0;
        host.VisibleLinesChanged += lines => { if (lines.Count > 0) Interlocked.Increment(ref stale); };
        host.UpsertGlossaryEntry(new("hold", "等", DetectedLanguage.English, DetectedLanguage.Chinese));
        host.StartMonitoring();
        try
        {
            await blocked.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Until(() => host.VisibleLines.Count > 0);
            host.StopMonitoring();
            host.ClearHistory();
        }
        finally { release.Set(); }
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.HistoryChanged += () => drained.TrySetResult();
        host.ClearHistory();
        await drained.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(0, stale);
    }

    [Fact]
    public async Task MixedSpeakerUsesPrimaryLanguage()
    {
        engine.Text = "[Ana]: Ana 뒤에 있어";
        host.StartMonitoring();
        await Until(() => host.LastSpeakerLanguage == DetectedLanguage.Korean);
        Assert.Equal(DetectedLanguage.Korean, host.ReplyBar.Snapshot.AutoTarget);
    }

    [Fact]
    public async Task OneOcrCalibratesWithoutWinRt()
    {
        using var rig = new AppRuntimeHostTests(null, 0);
        PhysicalRect rect = new(-90, 110, 501, 251);
        rig.host.SaveGameCaptureAnchor(rect);
        rig.host.StartMonitoring();
        await rig.Until(() => rig.engine.Calls >= 2);
        rig.host.UpdateConfig(rig.host.Config with { OcrEngineMode = OcrEngineMode.WindowsOcr });
        Assert.False(rig.host.ValidateSelectionRect(rect));
        Assert.Equal(OcrEngineState.OcrUnavailable, rig.host.Status.OcrState);
    }

    [Fact]
    public async Task BlockedHistoryConsumerCoalescesTenThousandResets()
    {
        int count = 0;
        using var unblock = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.HistoryChanged += () =>
        {
            Interlocked.Increment(ref count);
            entered.TrySetResult();
            unblock.Wait(TimeSpan.FromSeconds(10));
        };
        host.ClearHistory();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        try
        {
            for (int i = 0; i < 10000; i++) host.ClearHistory();
            host.ReplyBar.StateChanged += _ => drained.TrySetResult();
            host.ReplyBar.Open(1);
        }
        finally { unblock.Set(); }
        await drained.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.InRange(count, 1, 2);
    }

    [Fact]
    public void DispatcherProjectionsHoldOnlyLatestPerKind()
    {
        var pending = new List<Action>();
        var queue = new LatestActions(pending.Add);
        var results = new List<int>();
        for (int i = 0; i < 10000; i++)
        {
            int revision = i;
            foreach (string key in new[] { "status", "visible", "history" })
                queue.Post(key, () => results.Add(revision));
        }
        Assert.Equal(3, pending.Count);
        foreach (var callback in pending) callback();
        Assert.Equal([9999, 9999, 9999], results);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShutdownWaitsForSubscriberWithinBudget(bool timeout)
    {
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.HistoryChanged += () => { started.TrySetResult(); release.Wait(TimeSpan.FromSeconds(8)); };
        host.StartMonitoring();
        host.ClearHistory();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        try
        {
            var completion = host.ShutdownCompletion;
            host.Dispose();
            host.Dispose();
            Assert.Same(completion, host.ShutdownCompletion);
            Assert.False(completion.IsCompleted);
            if (!timeout) release.Set();
            Assert.Equal(!timeout, await completion.WaitAsync(TimeSpan.FromSeconds(4)));
            Assert.Throws<ObjectDisposedException>(() => host.UpdateConfig(host.Config));
        }
        finally { release.Set(); }
    }

    [Fact]
    public void CalibrationRejectsOnlyUnmappedStrips()
    {
        PhysicalRect candidate = new(-100, -70, 200, 60);
        PhysicalRect left = new(-500, -100, 500, 300);
        Assert.True(host.ValidateSelectionRect(candidate, [left, new(0, -100, 300, 300)]));
        Assert.False(host.ValidateSelectionRect(candidate, [left, new(2, -100, 300, 300)]));
    }

    [Fact]
    public async Task SystemResumeRefreshesCaptureSurfaceWithoutForcingDemoRecalibration()
    {
        host.UpdateConfig(host.Config with { DemoMode = true, DemoCaptureRect = new(10, 12, 20, 10) });
        capture.Status = CaptureStatus.DesktopUnavailable;
        host.StartMonitoring();
        await Until(() => host.Status.PauseReason == CaptureStatus.DesktopUnavailable);
        long displayBefore = capture.DisplayGeneration;
        long captureBefore = host.Status.CaptureGeneration;

        capture.Status = CaptureStatus.Captured;
        host.NotifySystemResumed();

        Assert.Equal(displayBefore + 1, capture.DisplayGeneration);
        Assert.True(host.Status.CaptureGeneration > captureBefore);
        Assert.Null(host.Status.PauseReason);
        Assert.Equal(MonitoringState.Monitoring, host.Status.MonitoringState);
        await Until(() => capture.Calls > 1 && host.Status.MonitoringState == MonitoringState.Monitoring);
    }

    [Fact]
    public async Task OccludedCaptureSurfacesOccludingProcessAndClearsWhenUnblocked()
    {
        capture.Status = CaptureStatus.Occluded;
        capture.OccludingProcess = "本软件窗口";
        host.StartMonitoring();
        await Until(() => host.Status.PauseReason == CaptureStatus.Occluded);
        Assert.Equal(MonitoringState.Blocked, host.Status.MonitoringState);
        Assert.Equal("本软件窗口", host.Status.OccludingProcess);

        capture.OccludingProcess = "Discord.exe";
        await Until(() => host.Status.OccludingProcess == "Discord.exe");

        capture.Status = CaptureStatus.Captured;
        capture.OccludingProcess = null;
        await Until(() => host.Status.MonitoringState == MonitoringState.Monitoring);
        Assert.Null(host.Status.PauseReason);
        Assert.Null(host.Status.OccludingProcess);
    }
}
