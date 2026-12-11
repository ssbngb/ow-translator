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
    private readonly AppRuntimeHost host;
    private readonly ConfigStore store;
    private readonly WindowsMediaOcrEngine windows;

    public AppRuntimeHostTests()
    {
        store = new(Path.Combine(folder, "config.json"));
        store.Save(new() { TranslationMode = TranslationMode.LocalOnly, CaptureAnchor = new(10, 12, 20, 10, 800, 600) });
        capture = new(clock);
        windows = new(["ja-JP"], new Backend(), clock);
        host = new(store, new GlossaryStore(Path.Combine(folder, "glossary.json")), clock, game, capture, windows,
            engine, () => new(-1920, -200, 3840, 1500), new Clipboard(), new Foreground());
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
        Assert.Equal(CaptureStatus.DisplayChanged, host.Status.PauseReason);
        host.TogglePause();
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
        host.NotifyDisplayChanged();
        Assert.Equal(CaptureStatus.DisplayChanged, host.Status.PauseReason);
        host.TogglePause();
        Assert.Equal(CaptureStatus.DisplayChanged, host.Status.PauseReason);
        host.SaveGameCaptureAnchor(new(-90, 112, 20, 10));
        await Until(() => host.Status.MonitoringState == MonitoringState.Monitoring);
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
        Assert.Equal(CaptureStatus.DisplayChanged, host.Status.PauseReason);
        Assert.Equal(1, capture.DisplayGeneration);
        host.StopMonitoring();
        Assert.Equal(MonitoringState.Stopped, host.Status.MonitoringState);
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

    private async Task Until(Func<bool> predicate)
    {
        for (int i = 0; i < 200 && !predicate(); i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(50));
            await Task.Delay(5);
        }
        Assert.True(predicate());
    }

    private sealed class Game : IGameWindowLocator
    {
        internal volatile GameWindowInfo Window = new(11, 22, new(-100, 100, 800, 600), false);
        public GameWindowInfo Find() => Window;
        public ForegroundState GetForegroundState(nint game, nint reply) => ForegroundState.GameForeground;
    }

    private sealed class Capturer(ManualTimeProvider clock) : IScreenCapturer
    {
        internal int Calls;
        internal volatile CaptureStatus Status = CaptureStatus.Captured;
        public long DisplayGeneration { get; private set; }
        public void NotifyDisplayChanged() => DisplayGeneration++;
        public ScreenCaptureResult Capture(CaptureSelection selection, long generation, long epoch)
        {
            Interlocked.Increment(ref Calls);
            if (Status != CaptureStatus.Captured) return new(Status);
            return new(CaptureStatus.Captured, new(1, 1, 4, [248, 189, 56, 255],
                clock.GetElapsedTime(0, clock.GetTimestamp()).Ticks / TimeSpan.TicksPerMillisecond, generation, epoch));
        }
    }

    private sealed class Engine : IOcrEngine
    {
        internal string Text = "[Kim]: hold";
        internal bool Hang;
        internal int Calls;
        internal CancellationToken Token;
        public OcrEngineState State => OcrEngineState.Ready;
        public async Task<IReadOnlyList<OcrLine>> RecognizeAsync(CaptureFrame frame, double scaleOverride = 0,
            CancellationToken cancellationToken = default)
        {
            Token = cancellationToken;
            Interlocked.Increment(ref Calls);
            if (Hang) await Task.Delay(Timeout.Infinite, cancellationToken);
            return [new(Text, new(0, 0, 1, 1))];
        }
    }

    private sealed class Backend : IWinRtOcrBackend
    {
        public int MaxImageDimension => 2600;
        public IReadOnlyList<string> AvailableLanguages => ["ja-JP", "ko-KR"];
        public Task<IReadOnlyList<WindowsOcrLine>> RecognizeAsync(string language, ScaledOcrImage image, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<WindowsOcrLine>>([]);
    }

    private sealed class Clipboard : IReplyClipboard
    {
        public ClipboardWriteResult TrySetText(nint owner, string text) => ClipboardWriteResult.Success;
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
}
