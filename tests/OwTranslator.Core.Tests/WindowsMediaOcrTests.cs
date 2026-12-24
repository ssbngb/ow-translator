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
    public void WindowsOcrLanguageDiagnosticsReportsMissingForeignPacksAndInactivePriorityPacks()
    {
        var missing = WindowsOcrLanguageDiagnostics.Inspect(["en-US", "zh-Hans-CN"], ["en-US", "zh-Hans-CN"]);
        Assert.True(missing.HasGap);
        Assert.Equal(["韩语", "日语"], missing.MissingInstalled);
        Assert.Empty(missing.InactiveInstalled);
        Assert.Equal("· 缺语言包", missing.DashboardBadge);
        Assert.Contains("韩语、日语", missing.DashboardSummary);
        Assert.Contains("光学字符识别", missing.SettingsWarning);

        var inactive = WindowsOcrLanguageDiagnostics.Inspect(
            ["zh-Hans-CN", "en-US", "ko-KR", "ja-JP"],
            ["zh-Hans-CN", "en-US", "ko-KR"]);
        Assert.True(inactive.HasGap);
        Assert.Empty(inactive.MissingInstalled);
        Assert.Equal(["日语"], inactive.InactiveInstalled);
        Assert.Equal("· 语言不全", inactive.DashboardBadge);
        Assert.Contains("日语", inactive.DashboardSummary);
        Assert.Contains("前 3", inactive.DashboardSummary);
        Assert.Contains("日语", inactive.SettingsWarning);

        var complete = WindowsOcrLanguageDiagnostics.Inspect(["en-GB", "ko", "ja-JP"], ["en-GB", "ko", "ja-JP"]);
        Assert.False(complete.HasGap);
        Assert.Null(complete.DashboardBadge);
        Assert.Null(complete.DashboardSummary);
        Assert.Null(complete.SettingsWarning);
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
    public async Task RapidOcrRunsOnlyWhenExplicitlySelectedAndDoesNotChangeAutoFallback()
    {
        var one = new OtherEngine();
        var windows = new OtherEngine();
        var rapid = new OtherEngine();
        var manager = new OcrRuntimeManager(one, windows, rapidOcr: rapid);

        Assert.Same(one, manager.ActiveEngine);
        manager.Mode = OcrEngineMode.RapidOcr;
        Assert.Same(rapid, manager.ActiveEngine);
        Assert.Equal("OK", Assert.Single(await manager.RecognizeAsync(Frame())).Text);

        rapid.State = OcrEngineState.OcrUnavailable;
        Assert.Equal(OcrEngineState.OcrUnavailable, manager.State);
        manager.Mode = OcrEngineMode.Auto;
        Assert.Same(one, manager.ActiveEngine);
    }

    [Fact]
    public void NumericChatIsReviewedWithoutLosingConfidentDigits()
    {
        var digits = ("[Rain]:90", .98f);
        Assert.True(RapidChatRecognizer.NeedsKorean(digits));
        Assert.Equal("[Rain]:궁 90퍼", RapidChatRecognizer.Select(digits, ("[Rain]:궁 90퍼", .94f)).Text);
        Assert.Equal(digits, RapidChatRecognizer.Select(digits, ("[Rain]:궁 190퍼", .99f)));
        Assert.Equal(digits, RapidChatRecognizer.Select(digits, ("[Rain]:궁 80퍼", .99f)));
        Assert.Equal(digits, RapidChatRecognizer.Select(digits, ("[한글]:90", .91f)));
        Assert.Equal("[Orbit]:3人", RapidChatRecognizer.Select(("[Orbit]:3人", .97f), ("[Orbit]:3", .99f)).Text);
    }

    [Fact]
    public void RapidCacheReusesOnlyUnchangedPixelsAfterScrolling()
    {
        var cache = new RapidFrameCache();
        var first = Frame();
        first.BgraData[12 * first.Stride + 8 * 4] = 255;
        Assert.Null(cache.Begin(first, 30, 30));
        var lines = cache.Save(first, [new OcrLine("90", new RectD(4, 10, 14, 15))]);
        Assert.Same(lines, cache.Begin(first, 30, 30));
        var next = Frame();
        next.BgraData[6 * next.Stride + 8 * 4] = 255;
        var moved = new RectD(4, 4, 14, 9);
        Assert.Null(cache.Begin(next, 30, 30));
        Assert.Equal("90", cache.FindText(next, moved));
        next.BgraData[6 * next.Stride + 8 * 4] = 254;
        Assert.Null(cache.FindText(next, moved));
        Assert.Null(cache.Begin(first, 40, 40));
        Assert.Null(cache.FindText(first, lines[0].BBox));
        cache.Save(first, [lines[0]]);
        var reset = new CaptureFrame(20, 20, first.Stride, first.BgraData.ToArray(), 0, 1, 0);
        Assert.Null(cache.Begin(reset, 40, 40));
        Assert.Null(cache.FindText(reset, lines[0].BBox));
    }

    [Fact]
    public void RapidChatRoutesMissingBodiesAndPreservesReadableMessages()
    {
        const string message = "[Nova]: 왼쪽 위에 있어";
        foreach (var partial in new[] { "[Nova]: ", "[Nova]：", "[Nova]", "" })
        {
            Assert.True(RapidChatRecognizer.NeedsKorean((partial, .99f)));
            Assert.Equal(message, RapidChatRecognizer.Select((partial, .99f), (message, .91f)).Text);
            Assert.Equal(message, RapidChatRecognizer.Select((message, .91f), (partial, .99f)).Text);
        }
        Assert.False(RapidChatRecognizer.NeedsKorean(("[Nova]: Ana 在右侧", .99f)));
        Assert.True(RapidChatRecognizer.NeedsKorean(("[Nova]: 0", .72f)));
        Assert.Equal(message, RapidChatRecognizer.Select(("[Nova]: 0", .72f), (message, .94f)).Text);
        Assert.Equal("[Nova]:", RapidChatRecognizer.Select(("[Nova]:", .99f), ("noise", .2f)).Text);
    }

    [Fact]
    public void RapidOcrReportsMissingExperimentalModelsAsUnavailable()
    {
        string missingDirectory = Path.Combine(Path.GetTempPath(), "ow-rapidocr-missing-" + Guid.NewGuid().ToString("N"));
        using var engine = new RapidOcrEngine(missingDirectory);

        Assert.Equal(OcrEngineState.OcrUnavailable, engine.State);
        Assert.Contains("模型未安装", engine.LastFailure);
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

    [Fact]
    public async Task WinRtNormalizesArtificialCjkAndBracketSpacesWhilePreservingGenuineGaps()
    {
        var backend = new Backend("en-US", "ko-KR", "ja-JP");
        backend.Read = (tag, _, _) => Task.FromResult<IReadOnlyList<WindowsOcrLine>>(tag switch
        {
            "ja-JP" =>
            [
                // Artificial spaces between Japanese words and split sender "[M ei] :"
                new("[ M ei ] : タ ン ク 差",
                    [new(0, 0, 4, 20), new(5, 0, 16, 20), new(18, 4, 30, 20), new(31, 0, 35, 20), new(36, 2, 39, 20),
                     new(48, 0, 62, 20), new(64, 0, 78, 20), new(80, 0, 94, 20), new(96, 0, 114, 20)],
                    ["[", "M", "ei", "]", ":", "タ", "ン", "ク", "差"]),
                // Tight Latin+Kana boundary ("Anaを守って", gap = 2px = 0.10 * height)
                new("[Luna]: Ana を 守 っ て",
                    [new(0, 30, 45, 50), new(52, 30, 82, 50), new(84, 30, 98, 50), new(100, 30, 116, 50),
                     new(118, 34, 130, 50), new(132, 30, 148, 50)],
                    ["[Luna]:", "Ana", "を", "守", "っ", "て"]),
                // Wide intentional Latin+Han space ("Ana 在右侧", gap = 8px = 0.40 * height)
                new("[Ana]: Ana 在 右 侧",
                    [new(0, 60, 40, 80), new(48, 60, 78, 80), new(86, 60, 102, 80), new(104, 60, 120, 80),
                     new(122, 60, 138, 80)],
                    ["[Ana]:", "Ana", "在", "右", "侧"])
            ],
            "ko-KR" =>
            [
                // Genuine Korean word spaces must never be collapsed
                new("[Genji]: 힐 좀 주세요",
                    [new(0, 90, 55, 110), new(64, 90, 80, 110), new(88, 90, 104, 110), new(112, 90, 160, 110)],
                    ["[Genji]:", "힐", "좀", "주세요"])
            ],
            _ => []
        });
        var engine = new WindowsMediaOcrEngine(["en-US", "ko-KR", "ja-JP"], backend);
        var lines = await engine.RecognizeAsync(Frame(200, 130), 1);
        Assert.Equal([
            "[Mei]: タンク差",
            "[Luna]: Anaを守って",
            "[Ana]: Ana 在右侧",
            "[Genji]: 힐 좀 주세요"
        ], lines.Select(l => l.Text));
    }

    [Fact]
    public async Task FallbackCjkNormalizationCollapsesJapaneseSpacesWithoutTouchingKoreanOrEnglish()
    {
        var backend = new Backend("en-US", "ko-KR", "ja-JP");
        backend.Read = (tag, _, _) => Task.FromResult<IReadOnlyList<WindowsOcrLine>>(tag switch
        {
            "ja-JP" => [new("[Ana]: 回 復", [new(0, 0, 80, 20)])],
            "ko-KR" => [new("[Genji]: 힐 좀 주세요", [new(0, 30, 140, 50)])],
            "en-US" => [new("[Mercy]: I need healing", [new(0, 60, 160, 80)])],
            _ => []
        });
        var engine = new WindowsMediaOcrEngine(["en-US", "ko-KR", "ja-JP"], backend);
        var lines = await engine.RecognizeAsync(Frame(200, 100), 1);
        Assert.Equal(["[Ana]: 回復", "[Genji]: 힐 좀 주세요", "[Mercy]: I need healing"], lines.Select(l => l.Text));
    }

    [Fact]
    public async Task JapaneseMisreadOfHangulCannotOutscoreKoreanOrSpawnDuplicateFragmentCluster()
    {
        var backend = new Backend("en-US", "ko-KR", "ja-JP");
        backend.Read = (tag, _, _) => Task.FromResult<IReadOnlyList<WindowsOcrLine>>(tag switch
        {
            "en-US" => [new("[Genji]: ???", [new(10, 0, 120, 20)])],
            "ko-KR" =>
            [
                new("[Genji]: 힐 좀 주세요", [new(10, 0, 200, 20)]),
                new("[Genji]: 화물 밀어요", [new(10, 30, 200, 50)])
            ],
            "ja-JP" =>
            [
                // Misreads Hangul as kanji+kana+Latin fragments on the same rows
                new("[Gen. 」 i]: 己 ロ 丁", [new(10, 0, 110, 20)]),
                new("司 丕 入 刈 豆", [new(120, 0, 200, 20)]),
                new("[Genji]: 留 OI 豆", [new(10, 30, 190, 50)])
            ],
            _ => []
        });
        var engine = new WindowsMediaOcrEngine(["en-US", "ko-KR", "ja-JP"], backend);
        var lines = await engine.RecognizeAsync(Frame(220, 80), 1);
        Assert.Equal(["[Genji]: 힐 좀 주세요", "[Genji]: 화물 밀어요"], lines.Select(l => l.Text));
    }

    [Fact]
    public async Task KoreanCrossScriptMisreadsCannotStealJapaneseOrEnglishLines()
    {
        var backend = new Backend("en-US", "ko-KR", "ja-JP");
        backend.Read = (tag, _, _) => Task.FromResult<IReadOnlyList<WindowsOcrLine>>(tag switch
        {
            "en-US" =>
            [
                new("[Nova]: Group up on point", [new(10, 0, 220, 20)]),
                new("[Ana]: ??", [new(10, 30, 120, 50)]),
                new("[Mei]: ??", [new(10, 60, 120, 80)]),
                new("[Mercy]: ??", [new(10, 90, 120, 110)]),
                new("[Ana]: ??", [new(10, 120, 120, 140)]),
                new("[Nova]: Ana ???", [new(10, 150, 180, 170)])
            ],
            "ko-KR" =>
            [
                // ko-KR misreads English "on" as Hangul "이가"
                new("[Nova]: Group up 이가 point", [new(10, 0, 220, 20)]),
                // ko-KR misreads Japanese kanji+kana as Hanja+Hangul+garbage salad
                new("[Ana]: 高台춘取/) 5", [new(10, 30, 180, 50)]),
                new("[Mei]: 口- 卜수춘押", [new(10, 60, 180, 80)]),
                new("[Mercy]: 룻`/수2力§後/)", [new(10, 90, 180, 110)]),
                new("[Ana]: 味方춘f寺o(", [new(10, 120, 180, 140)]),
                // Genuine Korean with an English hero name must still win
                new("[Nova]: Ana 뒤에 있어", [new(10, 150, 180, 170)])
            ],
            "ja-JP" =>
            [
                new("[Nova]: Group up on point", [new(10, 0, 220, 20)]),
                new("[Ana]: 高台を取ろう", [new(10, 30, 180, 50)]),
                new("[Mei]: ペイロードを押して", [new(10, 60, 180, 80)]),
                new("[Mercy]: ゲンジが後ろ", [new(10, 90, 180, 110)]),
                new("[Ana]: 味方を待って", [new(10, 120, 180, 140)]),
                new("[Nova]: Ana 留 OI", [new(10, 150, 180, 170)])
            ],
            _ => []
        });
        var engine = new WindowsMediaOcrEngine(["en-US", "ko-KR", "ja-JP"], backend);
        var lines = await engine.RecognizeAsync(Frame(240, 190), 1);
        Assert.Equal([
            "[Nova]: Group up on point",
            "[Ana]: 高台を取ろう",
            "[Mei]: ペイロードを押して",
            "[Mercy]: ゲンジが後ろ",
            "[Ana]: 味方を待って",
            "[Nova]: Ana 뒤에 있어"
        ], lines.Select(l => l.Text));
    }

    [Fact]
    public async Task WinRtNormalizerHandlesYuGothicKerningAndNeverGluesMultiLetterEnglishWords()
    {
        var backend = new Backend("ja-JP");
        backend.Read = (_, _, _) => Task.FromResult<IReadOnlyList<WindowsOcrLine>>([
            // Yu Gothic Latin->Kana gap ~0.24 * height should stay tight ("Anaを守って")
            new("[Mei]: Ana を 守 っ て",
                [new(0, 0, 45, 20), new(53, 0, 83, 20), new(87.8, 0, 102, 20), new(106.8, 0, 122, 20),
                 new(127.2, 4, 139, 20), new(143, 0, 159, 20)],
                ["[Mei]:", "Ana", "を", "守", "っ", "て"]),
            // YaHei intentional Latin->Han space ~0.37 * height should keep a space ("Ana 在右侧")
            new("[Kite]: Ana 在 右 侧",
                [new(0, 30, 48, 50), new(56, 30, 86, 50), new(93.4, 30, 110, 50), new(112, 30, 128, 50),
                 new(130, 30, 146, 50)],
                ["[Kite]:", "Ana", "在", "右", "侧"]),
            // Two multi-letter English words with tight gap in ja-JP pass must NOT be glued ("Tracer left")
            new("[Nova]: Tracer left flank",
                [new(0, 60, 50, 80), new(58, 60, 106, 80), new(108.5, 60, 134, 80), new(141, 60, 180, 80)],
                ["[Nova]:", "Tracer", "left", "flank"])
        ]);
        var engine = new WindowsMediaOcrEngine(["ja-JP"], backend);
        var lines = await engine.RecognizeAsync(Frame(220, 100), 1);
        Assert.Equal([
            "[Mei]: Anaを守って",
            "[Kite]: Ana 在右侧",
            "[Nova]: Tracer left flank"
        ], lines.Select(l => l.Text));
    }

    [Fact]
    public async Task CrossLanguageFullLinePrunesEnclosedLosingSubFragment()
    {
        var backend = new Backend("en-US", "ko-KR", "ja-JP");
        backend.Read = (tag, _, _) => Task.FromResult<IReadOnlyList<WindowsOcrLine>>(tag switch
        {
            // en-US splits a Korean row into an inner stray fragment plus a partial line.
            "en-US" =>
            [
                new("61", [new(88, 10, 105, 22)]),
                new("[Genji]: a", [new(15, 4, 163, 30)])
            ],
            // ko-KR recognizes the full line covering both boxes.
            "ko-KR" =>
            [
                new("[Genji]: 힐 좀 주세요", [new(15, 4, 205, 30)])
            ],
            // ja-JP upgrades the orphaned inner fragment with kanji noise inside the ko-KR bounds.
            "ja-JP" =>
            [
                new("司 丕 入刈豆", [new(88, 8, 205, 29)]),
                new("[Gen.」 i]: 己 ロ 丁", [new(15, 4, 163, 30)])
            ],
            _ => []
        });
        var engine = new WindowsMediaOcrEngine(["en-US", "ko-KR", "ja-JP"], backend);
        var lines = await engine.RecognizeAsync(Frame(240, 48), 1);
        Assert.Equal(["[Genji]: 힐 좀 주세요"], lines.Select(l => l.Text));
    }

    [Fact]
    public async Task NormalizerJoinsBracketedSingleAsciiLetterFragmentInCjkPass()
    {
        var backend = new Backend("ja-JP");
        backend.Read = (_, _, _) => Task.FromResult<IReadOnlyList<WindowsOcrLine>>([
            // WinRT ja-JP at 1.5x splits "[Mei]:" into "[M" + "ei]" + ":" with gapRatio = 5/33 = 0.1515.
            new("[M ei] : 左 か ら 行 こ う",
                [new(40, 4, 78, 37), new(83, 4, 119, 37), new(126, 12, 130, 29),
                 new(144, 6, 175, 35), new(180, 8, 209, 35), new(218, 6, 241, 35),
                 new(248, 4, 279, 36), new(286, 10, 309, 34), new(322, 6, 341, 35)],
                ["[M", "ei]", ":", "左", "か", "ら", "行", "こ", "う"]),
            // Two multi-letter bracketed words with an intentional space must still stay separated.
            new("[Team Lead]: 集合",
                [new(10, 50, 70, 80), new(81, 50, 140, 80), new(144, 58, 148, 75),
                 new(160, 52, 190, 80), new(194, 52, 224, 80)],
                ["[Team", "Lead]", ":", "集", "合"])
        ]);
        var engine = new WindowsMediaOcrEngine(["ja-JP"], backend);
        var lines = await engine.RecognizeAsync(Frame(360, 100), 1);
        Assert.Equal([
            "[Mei]: 左から行こう",
            "[Team Lead]: 集合"
        ], lines.Select(l => l.Text));
    }

    [Fact]
    public async Task WinRtNormalizerPreservesSpacesAroundAsciiEmoticonsAndAfterChatPrefix()
    {
        var backend = new Backend("en-US", "ja-JP");
        backend.Read = (tag, _, _) => Task.FromResult<IReadOnlyList<WindowsOcrLine>>(tag switch
        {
            "en-US" =>
            [
                // Chat prefix followed directly by an emoticon must keep the space after `]:`
                new("[Ana]: :)",
                    [new(0, 0, 48, 20), new(56, 0, 72, 20)],
                    ["[Ana]:", ":)"]),
                // Emoticons starting with `:` or ending with `(` must not glue onto adjacent words
                new("[Nova]: good :)",
                    [new(0, 30, 54, 50), new(62, 30, 100, 50), new(108, 30, 124, 50)],
                    ["[Nova]:", "good", ":)"]),
                new("[Nova]: :( rip",
                    [new(0, 60, 54, 80), new(62, 60, 78, 80), new(86, 60, 114, 80)],
                    ["[Nova]:", ":(", "rip"]),
                new("[Mei]: gg :D",
                    [new(0, 90, 48, 110), new(56, 90, 78, 110), new(86, 90, 106, 110)],
                    ["[Mei]:", "gg", ":D"]),
                // Real parentheses still stay tight around enclosed text
                new("[Mei]: ( team ) push",
                    [new(0, 120, 48, 140), new(56, 120, 62, 140), new(66, 120, 102, 140), new(106, 120, 112, 140), new(120, 120, 158, 140)],
                    ["[Mei]:", "(", "team", ")", "push"])
            ],
            "ja-JP" =>
            [
                // Fallback path without word texts must also preserve spaces for `[Ana]: :)` and `:( rip`
                new("[Ana]: :)", [new(0, 150, 80, 170)]),
                new("[Nova]: :( rip", [new(0, 180, 120, 200)])
            ],
            _ => []
        });
        var engine = new WindowsMediaOcrEngine(["en-US", "ja-JP"], backend);
        var lines = await engine.RecognizeAsync(Frame(240, 220), 1);
        Assert.Equal([
            "[Ana]: :)",
            "[Nova]: good :)",
            "[Nova]: :( rip",
            "[Mei]: gg :D",
            "[Mei]: (team) push",
            "[Ana]: :)",
            "[Nova]: :( rip"
        ], lines.Select(l => l.Text));
    }

    [Fact]
    public async Task SingleHangulSyllableCalloutAfterEnglishHeroNameStillBeatsEnglishMisread()
    {
        var backend = new Backend("en-US", "ko-KR", "ja-JP");
        backend.Read = (tag, _, _) => Task.FromResult<IReadOnlyList<WindowsOcrLine>>(tag switch
        {
            "en-US" =>
            [
                // en-US misreads single Korean syllable callouts after an English hero name
                new("[Hanzo]: Ana E", [new(10, 0, 140, 20)]),
                new("[Hanzo]: Genji T", [new(10, 30, 160, 50)]),
                // Genuine English rows that ko-KR misreads with bare jamo or inside multi-word English
                new("[Nova]: Ana I", [new(10, 60, 130, 80)]),
                new("[Nova]: Push left now", [new(10, 90, 200, 110)])
            ],
            "ko-KR" =>
            [
                new("[Hanzo]: Ana 힐", [new(10, 0, 140, 20)]),
                new("[Hanzo]: Genji 궁", [new(10, 30, 160, 50)]),
                new("[Nova]: Ana ㅣ", [new(10, 60, 130, 80)]),
                new("[Nova]: Push 럐 now", [new(10, 90, 200, 110)])
            ],
            _ => []
        });
        var engine = new WindowsMediaOcrEngine(["en-US", "ko-KR", "ja-JP"], backend);
        var lines = await engine.RecognizeAsync(Frame(240, 130), 1);
        Assert.Equal([
            "[Hanzo]: Ana 힐",
            "[Hanzo]: Genji 궁",
            "[Nova]: Ana I",
            "[Nova]: Push left now"
        ], lines.Select(l => l.Text));
    }

    [Fact]
    public async Task FusionPenalizesOcrGarbageInSenderNameSoJapaneseSenderBeatsEnglishGarbage()
    {
        var backend = new Backend("en-US", "ko-KR", "ja-JP");
        backend.Read = (tag, _, _) => Task.FromResult<IReadOnlyList<WindowsOcrLine>>(tag switch
        {
            "en-US" =>
            [
                new("[Th'tv\\]: 67", [new(10, 0, 140, 22)]),
                new("[Ch-Jtv\\]: caonima.", [new(10, 30, 190, 52)]),
                // Clean English sender must still win over Japanese pass on English body
                new("[Mercy]: Push the payload", [new(10, 60, 210, 82)])
            ],
            "ja-JP" =>
            [
                new("[てんい]: 67", [new(10, 0, 140, 22)]),
                new("[てんい]: caonima", [new(10, 30, 190, 52)]),
                new("[Mercy]: Push the payload", [new(10, 60, 210, 82)])
            ],
            _ => []
        });
        var engine = new WindowsMediaOcrEngine(["en-US", "ko-KR", "ja-JP"], backend);
        var lines = await engine.RecognizeAsync(Frame(240, 100), 1);
        Assert.Equal([
            "[てんい]: 67",
            "[てんい]: caonima",
            "[Mercy]: Push the payload"
        ], lines.Select(l => l.Text));
    }

    [Fact]
    public async Task FusionPrefersCleanNativeEastAsianSenderOverCleanLatinMisread()
    {
        var backend = new Backend("en-US", "ko-KR", "ja-JP");
        backend.Read = (tag, _, _) => Task.FromResult<IReadOnlyList<WindowsOcrLine>>(tag switch
        {
            "en-US" =>
            [
                new("[360]: push the payload", [new(10, 0, 220, 22)]),
                new("[CAO]: lonely night", [new(10, 30, 190, 52)]),
                new("[Bob]: push point", [new(10, 60, 180, 82)]),
                // Clean English sender & body must still beat a Japanese pass that mangles the English body
                new("[Mercy]: I need healing", [new(10, 90, 210, 112)]),
                new("[Yui]: group up now", [new(10, 120, 190, 142)])
            ],
            "ko-KR" =>
            [
                new("[봄속에]: push point", [new(10, 60, 180, 82)])
            ],
            "ja-JP" =>
            [
                new("[あおい]: push the payload", [new(10, 0, 220, 22)]),
                new("[てんい]: lonely night", [new(10, 30, 190, 52)]),
                new("[Mercy]:l need healing", [new(10, 90, 210, 112)]),
                new("[ゆい]: 9 「oup up now", [new(10, 120, 190, 142)])
            ],
            _ => []
        });
        var engine = new WindowsMediaOcrEngine(["en-US", "ko-KR", "ja-JP"], backend);
        var lines = await engine.RecognizeAsync(Frame(260, 160), 1);
        Assert.Equal([
            "[あおい]: push the payload",
            "[てんい]: lonely night",
            "[봄속에]: push point",
            "[Mercy]: I need healing",
            "[Yui]: group up now"
        ], lines.Select(l => l.Text));
    }
}
