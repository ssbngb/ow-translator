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

public sealed class MixedSpeakerHostTests
{
    [Fact]
    public async Task EnglishWithLaughterUpdatesNextAutomaticReplyButKeepsSubmittedAndExplicitJapanese()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var clock = new ManualTimeProvider();
            var desktop = new ChatDesktop(clock);
            var config = new ConfigStore(Path.Combine(folder.FullName, "config.json"));
            config.Save(new() { TranslationMode = TranslationMode.LocalOnly, CaptureAnchor = new(0, 0, 20, 10, 800, 600) });
            var glossary = new GlossaryStore();
            glossary.Upsert(new("please wait for me ㅋㅋ", "请等我", DetectedLanguage.English, DetectedLanguage.Chinese));
            using var host = new AppRuntimeHost(config, glossary, clock, desktop, desktop,
                new WindowsMediaOcrEngine(["ja-JP"], desktop, clock), desktop, () => new(0, 0, 1920, 1080), desktop, desktop);
            async Task WaitForMessages(int count)
            {
                for (int i = 0; i < 200 && host.VisibleLines.Count < count; i++)
                {
                    clock.Advance(TimeSpan.FromMilliseconds(50));
                    await Task.Delay(5);
                }
                Assert.Equal(count, host.VisibleLines.Count);
            }

            host.StartMonitoring();
            await WaitForMessages(1);
            Assert.Equal(DetectedLanguage.Japanese, host.LastSpeakerLanguage);
            var bar = host.ReplyBar;
            bar.Open(11);
            await bar.SubmitAsync("集合", confirmBeforeCopy: true);
            Assert.Equal(DetectedLanguage.Japanese, bar.Snapshot.PendingTarget);

            desktop.ShowEnglish = true;
            await WaitForMessages(2);
            Assert.Equal(DetectedLanguage.Mixed, host.VisibleLines[1].SourceLang);
            Assert.Equal(DetectedLanguage.English, host.LastSpeakerLanguage);
            Assert.Equal(DetectedLanguage.Japanese, bar.Snapshot.AutoTarget);
            bar.Open(11);
            await bar.SubmitAsync("集合", confirmBeforeCopy: true);
            Assert.Equal(DetectedLanguage.English, bar.Snapshot.PendingTarget);
            bar.Open(11);
            await bar.SubmitAsync("集合", DetectedLanguage.Japanese, confirmBeforeCopy: true);
            Assert.Equal(DetectedLanguage.Japanese, bar.Snapshot.PendingTarget);
        }
        finally { folder.Delete(recursive: true); }
    }

    private sealed class ChatDesktop(ManualTimeProvider clock) : IGameWindowLocator, IScreenCapturer,
        IOcrEngine, IWinRtOcrBackend, IReplyClipboard, IForegroundWindowService
    {
        internal volatile bool ShowEnglish;
        public GameWindowInfo Find() => new(11, 22, new(0, 0, 800, 600), false);
        public ForegroundState GetForegroundState(nint game, nint reply) => ForegroundState.GameForeground;
        public nint GetForegroundWindow() => 11;
        public bool TrySetForegroundWindow(nint hwnd) => false;
        public ClipboardWriteResult TrySetText(nint owner, string text) => throw new InvalidOperationException();
        public long DisplayGeneration => 0;
        public void NotifyDisplayChanged() { }
        public ScreenCaptureResult Capture(CaptureSelection selection, long generation, long epoch) =>
            new(CaptureStatus.Captured, new(1, 1, 4, [ShowEnglish ? (byte)210 : (byte)248, 189, 56, 255],
                clock.GetTimestamp() / TimeSpan.TicksPerMillisecond, generation, epoch));
        public OcrEngineState State => OcrEngineState.Ready;
        public Task<IReadOnlyList<OcrLine>> RecognizeAsync(CaptureFrame frame, double scaleOverride,
            CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<OcrLine>>(
                [new(ShowEnglish ? "[Lee]: please wait for me ㅋㅋ" : "[Yuki]: 集合して", new(0, 0, 1, 1))]);
        public int MaxImageDimension => 2600;
        public IReadOnlyList<string> AvailableLanguages => ["ja-JP"];
        public Task<IReadOnlyList<WindowsOcrLine>> RecognizeAsync(string language, ScaledOcrImage image,
            CancellationToken ct) => throw new InvalidOperationException();
    }
}
