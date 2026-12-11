using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using OwTranslator.Ocr;
using OwTranslator.Ocr.Imaging;
using OwTranslator.Ocr.WinOcr;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class WindowsMediaOcrTests
{
    private static CaptureFrame Frame(int width = 20, int height = 20) =>
        new(width, height, width * 4, new byte[width * height * 4], 0, 0, 0);

    private sealed class Backend(params string[] available) : IWinRtOcrBackend
    {
        public IReadOnlyList<string> Installed { get; set; } = available;
        public IReadOnlyList<string> AvailableLanguages { get; private set; } = [];
        public void RefreshAvailableLanguages() => AvailableLanguages = Installed;
        public int MaxImageDimension { get; init; } = 2000;
        public List<string> Calls { get; } = [];
        public Func<string, ScaledOcrImage, CancellationToken, Task<IReadOnlyList<WindowsOcrLine>>> Read { get; set; } =
            (_, _, _) => Task.FromResult<IReadOnlyList<WindowsOcrLine>>([]);
        public Task<IReadOnlyList<WindowsOcrLine>> RecognizeAsync(string tag, ScaledOcrImage image, CancellationToken token)
        {
            Calls.Add(tag);
            return Read(tag, image, token);
        }
    }

    private sealed class OtherEngine : IOcrEngine
    {
        public OcrEngineState State { get; set; } = OcrEngineState.Ready;
        public Func<Task<IReadOnlyList<OcrLine>>> Read { get; set; } = () =>
            Task.FromResult<IReadOnlyList<OcrLine>>([new("OK", new(0, 0, 1, 1))]);
        public Task<IReadOnlyList<OcrLine>> RecognizeAsync(CaptureFrame frame, double scaleOverride = 0,
            CancellationToken cancellationToken = default) => Read();
    }

    [Fact]
    public async Task InstalledLanguagesRunOnceInPriorityOrderAndWordsMapBeforeUnion()
    {
        var backend = new Backend("ja-JP", "en-US") { MaxImageDimension = 9 };
        backend.Read = (tag, img, _) =>
        {
            Assert.Equal((9, 5, 36), (img.Width, img.Height, img.Stride));
            IReadOnlyList<WindowsOcrLine> lines = tag == "en-US" ?
                [new("bottom", [new(2, 4, 3, 7)]), new("first", [new(-2, 1, 3, 2), new(6, 1, 12, 3), new(30, 3, 31, 4)]),
                 new("offscreen", [new(12, 0, 13, 1)]), new("empty", []), new("NaN", [new(double.NaN, 1, 3, 2)])] : [];
            return Task.FromResult(lines);
        };
        var engine = new WindowsMediaOcrEngine(["ko-KR", "en-us", "en-US", "ja-JP"], backend);
        var result = await engine.RecognizeAsync(Frame(11, 6), 2);
        Assert.Equal(["en-US", "ja-JP"], backend.Calls);
        Assert.Equal(["first", "bottom"], result.Select(line => line.Text));
        Assert.Equal(0, result[0].BBox.Left);
        Assert.Equal(1.2, result[0].BBox.Top, 12);
        Assert.Equal(11, result[0].BBox.Right);
        Assert.Equal(3.6, result[0].BBox.Bottom, 12);
        Assert.Equal(6, result[1].BBox.Bottom);
    }

    [Fact]
    public async Task NoConfiguredPackIsUnavailableAndNeverInvoked()
    {
        var backend = new Backend("de-DE");
        var engine = new WindowsMediaOcrEngine(["en-US"], backend);
        Assert.Equal(OcrEngineState.OcrUnavailable, engine.State);
        var manager = new OcrRuntimeManager(null, engine);
        Assert.Equal(["de-DE"], manager.AvailableWindowsLanguages);
        await Assert.ThrowsAsync<OcrFrameDroppedException>(() => engine.RecognizeAsync(Frame()));
        Assert.Empty(backend.Calls);
    }

    [Theory]
    [InlineData("zh-CN", "en-US", "丨")]
    [InlineData("en-US", "zh-CN", "一")]
    [InlineData("ja-JP", "en-US", "ロ")]
    public async Task LoneCjkCharacterCannotOutscoreCoherentEnglish(string first, string second, string noise)
    {
        var backend = new Backend(first, second);
        backend.Read = (tag, _, _) => Task.FromResult<IReadOnlyList<WindowsOcrLine>>(
            [new(tag == "en-US" ? "[Mercy]: I need healing" : $"[Mercy]: {noise} need healing", [new(0, 0, 5, 5)])]);
        var engine = new WindowsMediaOcrEngine([first, second], backend);
        Assert.Equal("[Mercy]: I need healing", Assert.Single(await engine.RecognizeAsync(Frame())).Text);
    }

    [Fact]
    public async Task RefreshPicksUpInstalledAndRemovedPacksBetweenFrames()
    {
        var backend = new Backend();
        var windows = new WindowsMediaOcrEngine(["en-US", "ja-JP"], backend);
        Assert.Equal(OcrEngineState.OcrUnavailable, windows.State);
        backend.Installed = ["en-US"];
        windows.RefreshAvailableLanguages();
        Assert.Equal(OcrEngineState.Ready, windows.State);
        var started = Signal();
        var release = Signal();
        backend.Read = async (_, _, ct) => { started.TrySetResult(); await release.Task.WaitAsync(ct); return []; };
        var frame = windows.RecognizeAsync(Frame());
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        backend.Installed = ["ja-JP"];
        windows.RefreshAvailableLanguages();
        Assert.Equal(["ja-JP"], windows.AvailableLanguages);
        Assert.Equal(["en-US"], windows.Languages);
        release.TrySetResult();
        await frame;
        await windows.RecognizeAsync(Frame());
        Assert.Equal(["en-US", "ja-JP"], backend.Calls);
        backend.Installed = [];
        windows.RefreshAvailableLanguages();
        Assert.Equal(OcrEngineState.OcrUnavailable, windows.State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FirstThreeInstalledPreferencesIncludeFourthChoiceOnChineseOnlyMachine(bool chineseOnly)
    {
        string[] preferred = ["en-US", "ko-KR", "ja-JP", "zh-Hans-CN"];
        var backend = new Backend(chineseOnly ? ["zh-Hans-CN", "de-DE"] : [.. preferred, "de-DE"]);
        var engine = new WindowsMediaOcrEngine(preferred, backend);
        Assert.Equal(OcrEngineState.Ready, engine.State);
        await engine.RecognizeAsync(Frame());
        Assert.Equal(chineseOnly ? ["zh-Hans-CN"] : preferred[..3], backend.Calls);
    }

    [Theory]
    [InlineData("ja-JP", "タンク差")]
    [InlineData("ja-JP", "回復")]
    [InlineData("zh-CN", "回復")]
    [InlineData("zh-CN", "好")]
    [InlineData("ko-KR", "탱커 diff")]
    public async Task ScriptEvidenceSelectsMultilingualReadings(string tag, string expected)
    {
        var backend = new Backend("en-US", tag);
        backend.Read = (lang, _, _) => Task.FromResult<IReadOnlyList<WindowsOcrLine>>(
            [new(lang == tag ? expected : "IIl", [new(0, 0, 5, 5)])]);
        var engine = new WindowsMediaOcrEngine(["en-US", tag], backend);
        Assert.Equal(expected, Assert.Single(await engine.RecognizeAsync(Frame())).Text);
    }

    [Fact]
    public async Task PrefixAndLanguagePriorityBreakTiesBeforeLength()
    {
        var backend = new Backend("en-US", "en-GB");
        backend.Read = (tag, _, _) => Task.FromResult<IReadOnlyList<WindowsOcrLine>>(
            [new(tag == "en-US" ? "Kim hold" : "[Kim]: hold", [new(0, 0, 5, 5)]),
             new(tag == "en-US" ? "wait" : "waiting", [new(0, 6, 5, 11)])]);
        var engine = new WindowsMediaOcrEngine(["en-US", "en-GB"], backend);
        Assert.Equal(["[Kim]: hold", "wait"], (await engine.RecognizeAsync(Frame())).Select(x => x.Text));
    }

    [Fact]
    public async Task WithinLanguageTallestLineClaimsClusterFirstAndEachClusterCanMatchOnce()
    {
        var backend = new Backend("en-US", "ja-JP");
        backend.Read = (tag, _, _) => Task.FromResult<IReadOnlyList<WindowsOcrLine>>(tag == "en-US" ?
            [new("A", [new(0, 0, 3, 10)]), new("B", [new(0, 6, 3, 16)])] :
            [new("回復", [new(0, 0, 4, 10)]), new("タンク差", [new(0, 2, 4, 14)])]);
        var engine = new WindowsMediaOcrEngine(["en-US", "ja-JP"], backend);
        Assert.Equal(["回復", "タンク差", "B"], (await engine.RecognizeAsync(Frame(), 1)).Select(x => x.Text));
    }

    [Fact]
    public async Task HalfIoUMatchesAndIdenticalGeometryUsesFirstCluster()
    {
        var backend = new Backend("en-US", "ja-JP");
        backend.Read = (tag, _, _) => Task.FromResult<IReadOnlyList<WindowsOcrLine>>(tag == "en-US" ?
            [new("A", [new(0, 0, 3, 10)]), new("B", [new(4, 0, 7, 10)])] :
            [new("回復", [new(0, 0, 4, 5)])]);
        var engine = new WindowsMediaOcrEngine(["en-US", "ja-JP"], backend);
        Assert.Equal(["回復", "B"], (await engine.RecognizeAsync(Frame(), 1)).Select(x => x.Text));
    }

    [Fact]
    public async Task LargerIoUWinsOverEarlierEligibleCluster()
    {
        var backend = new Backend("en-US", "ja-JP");
        backend.Read = (tag, _, _) => Task.FromResult<IReadOnlyList<WindowsOcrLine>>(tag == "en-US" ?
            [new("A", [new(0, 1, 3, 14)]), new("B", [new(4, 3, 7, 10)])] :
            [new("回復", [new(0, 2, 4, 10)])]);
        var engine = new WindowsMediaOcrEngine(["en-US", "ja-JP"], backend);
        Assert.Equal(["A", "回復"], (await engine.RecognizeAsync(Frame(), 1)).Select(x => x.Text));
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task FrameDeadlineIsSharedAcrossLanguagesAndDropsPartialResults()
    {
        var clock = new ManualTimeProvider();
        var secondLanguage = Signal();
        var backend = new Backend("en-US", "ja-JP", "ko-KR");
        backend.Read = async (tag, _, token) =>
        {
            if (tag == "en-US")
            {
                clock.Advance(TimeSpan.FromMilliseconds(1800));
                return [new("first", [new(0, 0, 5, 5)])];
            }
            secondLanguage.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return [];
        };
        var engine = new WindowsMediaOcrEngine(["en-US", "ja-JP", "ko-KR"], backend, clock);
        var first = engine.RecognizeAsync(Frame());
        await secondLanguage.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAsync<OcrFrameDroppedException>(() => first.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(["en-US", "ja-JP"], backend.Calls);
        Assert.Equal(OcrEngineState.Ready, engine.State);
    }

    [Fact]
    public async Task BackendFaultDropsFrameAndNextValidEmptyReadIsAccepted()
    {
        var backend = new Backend("en-US");
        backend.Read = (_, _, _) => throw new InvalidOperationException("test frame error");
        var engine = new WindowsMediaOcrEngine(["en-US"], backend);
        await Assert.ThrowsAsync<OcrFrameDroppedException>(() => engine.RecognizeAsync(Frame()));
        backend.Read = (_, _, _) => Task.FromResult<IReadOnlyList<WindowsOcrLine>>([]);
        Assert.Empty(await engine.RecognizeAsync(Frame()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IgnoredCancellationPermanentlyKeepsSlotButIndependentEngineCanRecover(bool callerCancelled)
    {
        var clock = new ManualTimeProvider();
        var started = Signal();
        var cancelled = Signal();
        var exit = Signal();
        var backend = new Backend("en-US", "ko-KR");
        backend.Read = async (_, _, token) =>
        {
            using var register = token.Register(() => cancelled.TrySetResult());
            started.TrySetResult();
            await exit.Task;
            return [new("stale", [new(0, 0, 1, 1)])];
        };
        var windows = new WindowsMediaOcrEngine(["en-US", "ko-KR"], backend, clock);
        var manager = new OcrRuntimeManager(new OtherEngine(), windows, OcrEngineMode.WindowsOcr);
        using var userCancellation = new CancellationTokenSource();
        var first = manager.RecognizeAsync(Frame(), cancellationToken: userCancellation.Token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAsync<OcrFrameDroppedException>(() => manager.RecognizeAsync(Frame()));
            if (callerCancelled) userCancellation.Cancel();
            else
            {
                clock.Advance(TimeSpan.FromMilliseconds(1999));
                Assert.False(cancelled.Task.IsCompleted);
                clock.Advance(TimeSpan.FromMilliseconds(1));
            }
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            clock.Advance(TimeSpan.FromMilliseconds(499));
            Assert.False(first.IsCompleted);
            clock.Advance(TimeSpan.FromMilliseconds(1));
            if (callerCancelled) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(TimeSpan.FromSeconds(5)));
            else await Assert.ThrowsAsync<OcrFrameDroppedException>(() => first.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(OcrEngineState.OcrEngineStalled, manager.State);
            windows.SetLanguagePriority(["ko-KR"]);
            Assert.Equal(OcrEngineState.OcrEngineStalled, manager.State);
            await Assert.ThrowsAsync<OcrFrameDroppedException>(() => windows.RecognizeAsync(Frame()));
            manager.Mode = OcrEngineMode.OneOcr;
            Assert.Equal("OK", Assert.Single(await manager.RecognizeAsync(Frame())).Text);
            manager.Mode = OcrEngineMode.WindowsOcr;
            Assert.Equal(OcrEngineState.OcrEngineStalled, manager.State);
            Assert.Equal(["en-US"], backend.Calls);
        }
        finally { exit.TrySetResult(); }
    }

    [Fact]
    public async Task NativeExitDuringGraceDropsFrameAndReleasesSlot()
    {
        var clock = new ManualTimeProvider();
        var started = Signal();
        var backend = new Backend("en-US");
        backend.Read = async (_, _, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return [];
        };
        var engine = new WindowsMediaOcrEngine(["en-US"], backend, clock);
        var first = engine.RecognizeAsync(Frame());
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAsync<OcrFrameDroppedException>(() => first.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(OcrEngineState.Ready, engine.State);
        backend.Read = (_, _, _) => Task.FromResult<IReadOnlyList<WindowsOcrLine>>([new("new", [new(0, 0, 2, 2)])]);
        Assert.Equal("new", Assert.Single(await engine.RecognizeAsync(Frame())).Text);
    }

    [Fact]
    public async Task AutoWaitsDuringRecoveryThenUsesFallbackWhileForcedModeReportsUnavailable()
    {
        var one = new OtherEngine { State = OcrEngineState.Recovering };
        var windows = new OtherEngine();
        var manager = new OcrRuntimeManager(one, windows);
        Assert.Same(one, manager.ActiveEngine);
        Assert.Equal(OcrEngineState.Recovering, manager.State);
        await Assert.ThrowsAsync<OcrFrameDroppedException>(() => manager.RecognizeAsync(Frame()));
        one.State = OcrEngineState.OcrUnavailable;
        Assert.Same(windows, manager.ActiveEngine);
        Assert.Single(await manager.RecognizeAsync(Frame()));
        manager.Mode = OcrEngineMode.OneOcr;
        Assert.Equal(OcrEngineState.OcrUnavailable, manager.State);
        await Assert.ThrowsAsync<OcrFrameDroppedException>(() => manager.RecognizeAsync(Frame()));
        windows.State = OcrEngineState.OcrUnavailable;
        manager.Mode = OcrEngineMode.Auto;
        Assert.Equal(OcrEngineState.OcrUnavailable, manager.State);
    }

    [Fact]
    public async Task SwitchingEnginesDuringReadLetsNewEngineRunAndDiscardsLateResult()
    {
        var gate = new TaskCompletionSource<IReadOnlyList<OcrLine>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var one = new OtherEngine { Read = () => gate.Task };
        var manager = new OcrRuntimeManager(one, new OtherEngine());
        var pending = manager.RecognizeAsync(Frame());
        await Assert.ThrowsAsync<OcrFrameDroppedException>(() => manager.RecognizeAsync(Frame()));
        manager.Mode = OcrEngineMode.WindowsOcr;
        Assert.Single(await manager.RecognizeAsync(Frame()));
        manager.Mode = OcrEngineMode.Auto;
        await Assert.ThrowsAsync<OcrFrameDroppedException>(() => manager.RecognizeAsync(Frame()));
        gate.SetResult([new("late", new(0, 0, 1, 1))]);
        await Assert.ThrowsAsync<OcrFrameDroppedException>(() => pending);
    }

    [Fact]
    public async Task ChangedSelectionRejectsCapturePermitBeforeCallingNewEngine()
    {
        var one = new OtherEngine();
        var windows = new OtherEngine { Read = () => throw new InvalidOperationException("unexpected OCR invocation") };
        var manager = new OcrRuntimeManager(one, windows);
        manager.Mode = OcrEngineMode.WindowsOcr;
        await Assert.ThrowsAsync<OcrFrameDroppedException>(() => manager.RecognizeSelectedAsync(one, Frame(), 0, default));
        manager.Mode = OcrEngineMode.OneOcr;
        Assert.Single(await manager.RecognizeSelectedAsync(one, Frame(), 0, default));
    }
}
