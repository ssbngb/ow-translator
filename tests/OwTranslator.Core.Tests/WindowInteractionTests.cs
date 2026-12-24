using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Input;
using System.Windows.Interop;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Security.Cryptography;
using OwTranslator.App.Overlay;
using OwTranslator.App.Runtime;
using OwTranslator.App.Reply;
using OwTranslator.App.UI;
using OwTranslator.App.Updates;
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

[Collection("ProcessGdi")]
public sealed class WindowInteractionTests
{
    [Fact]
    public async Task NativeClipboardAcceptanceAndRecoveryUseAnIsolatedWindowStation()
    {
        await RunIsolatedClipboardFixture("--isolated-clipboard-fixture");
    }

    [Fact]
    public async Task HistoryCopiesBothTextsWithPrivacyFormatsAndCannotCommitAfterResetOnPrivateOleClipboard()
    {
        await RunIsolatedClipboardFixture("--isolated-history-fixture");
    }

    private static async Task RunIsolatedClipboardFixture(string fixture)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        start.ArgumentList.Add(typeof(WindowInteractionTests).Assembly.Location);
        start.ArgumentList.Add(fixture);
        using var child = Process.Start(start)!;
        var stdout = child.StandardOutput.ReadToEndAsync();
        var stderr = child.StandardError.ReadToEndAsync();
        try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)); }
        finally { if (!child.HasExited) child.Kill(); }
        Assert.True(child.ExitCode == 0, (await stdout) + (await stderr));
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length != 1 || args[0] is not ("--isolated-clipboard-fixture" or "--isolated-history-fixture")) return 2;
        try
        {
            // Only the child switches window stations. Windows releases its private desktop and clipboard on exit.
            const uint maximumAllowed = 0x02000000;
            nint station = CreateWindowStation("OWTranslator.Tests." + Guid.NewGuid().ToString("N"), 0, maximumAllowed, 0);
            Assert.NotEqual(0, station);
            Assert.True(SetProcessWindowStation(station), $"SetProcessWindowStation: {Marshal.GetLastWin32Error()}");
            Assert.NotEqual(0, CreateDesktop("Default", 0, 0, 0, maximumAllowed, 0));
            if (args[0] == "--isolated-history-fixture") CheckNativeHistoryClipboard();
            else CheckNativeClipboard();
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    [Fact]
    public void OccludedStatusDetailIdentifiesProcessWithoutLeakingUnknownFallback()
    {
        Assert.Equal("检测到本软件窗口遮挡聊天区，请将其移离游戏聊天区域。",
            MainWindow.FormatOccludedDetail("本软件窗口"));
        Assert.Equal("检测到其他窗口（Discord.exe）遮挡聊天区，本轮已自动跳过。",
            MainWindow.FormatOccludedDetail("Discord.exe"));
        Assert.Equal("检测到其他窗口遮挡聊天区，本轮已自动跳过。",
            MainWindow.FormatOccludedDetail(null));
        Assert.Equal("检测到其他窗口遮挡聊天区，本轮已自动跳过。",
            MainWindow.FormatOccludedDetail("   "));
    }

    [Fact]
    public async Task DashboardEditsAndOverlayUpdatesUseTheWpfControls()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { ExerciseWindows(); completion.SetResult(); }
            catch (Exception error) { completion.SetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private static void ExerciseWindows()
    {
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        ThemeManager.Initialize(application, AppTheme.Dark);
        var directory = Directory.CreateTempSubdirectory("ow-ui-");
        try
        {
            string glossary = Path.Combine(directory.FullName, "glossary.json");
            File.WriteAllText(glossary, "{");
            string configPath = Path.Combine(directory.FullName, "config.json");
            var stagedTranslation = new StagedTranslation();
            var clipboard = new WindowClipboard();
            var winOcrBackend = new FakeWinRtBackend("en-US", "ko-KR", "ja-JP", "zh-Hans-CN");
            var windowsOcr = new WindowsMediaOcrEngine(["en-US", "ko-KR", "ja-JP", "zh-Hans-CN"], winOcrBackend);
            var fakeOneOcr = new FakeReadyOcrEngine();
            using var host = new AppRuntimeHost(new ConfigStore(configPath), new GlossaryStore(glossary),
                TimeProvider.System, new GameWindowLocator(), null, windowsOcr, fakeOneOcr,
                DisplayWorkAreaProvider.GetVirtualDesktopBounds, clipboard, replyTranslator: stagedTranslation);
            host.UpdateConfig(host.Config with
            {
                Filters = host.Config.Filters with { DisplayName = "MercyMain", EnableTeam = false },
                TranslationMode = TranslationMode.LocalOnly,
                Hotkeys = new("Ctrl+Alt+Shift+F6", "Ctrl+Alt+Shift+F7", "Ctrl+Alt+Shift+F8", "Ctrl+Alt+Shift+F9")
            });
            var updates = new UpdateFixture();
            var main = new MainWindow(host, false, (_, _) => () => { }, updates.CheckAsync, updates.Opened.Add);
            try
            {
                Assert.Equal(Visibility.Visible, main.RecoveryNoticeBanner.Visibility);
                main.ResetOverlayFilterToDefaults();
                Assert.True(host.Config.Filters.EnableTeam);
                Assert.Equal("MercyMain", host.Config.Filters.DisplayName);
                Assert.Equal(TranslationMode.LocalOnly, host.Config.TranslationMode);
                MeasureGlossarySearch(main);
                CheckGlossaryEdits(main, host, glossary);
                CheckOverlayUpdates();
                CheckWindowsOcrLanguageWarning(main, host, winOcrBackend);
                CheckDefaultEndpointConfirmation(main, host, configPath);
                var notice = new PrivacyNoticeWindow { Opacity = 0, ShowInTaskbar = false };
                notice.ContentRendered += (_, _) => notice.Close();
                bool? dismissed = notice.ShowDialog();
                Assert.False(dismissed);
                Assert.False(host.Config.HasAcceptedPrivacyNotice);
                host.UpdateConfig(host.Config with
                {
                    HasAcceptedPrivacyNotice = true, DemoMode = true,
                    Hotkeys = new("Ctrl+Alt+Shift+F6", "Ctrl+Alt+Shift+F7", "Ctrl+Alt+Shift+F8", "Ctrl+Alt+Shift+F9")
                });
                main.Show();
                CheckUpdatesPage(main, host, configPath, updates);
                CheckDebugPage(main, host);
                CheckDesktopAndSandbox(main);
                CheckProbeDraftVersion(main);
                CheckHotkeyRollback(main, host, configPath);
                CheckFocusedHotkeyMessages(main, host, application);
                CheckBindingFailure(main, host, configPath);
                CheckDraftIsolation(main, host, configPath);
                CheckConnectivityDraft(main, host, configPath);
                main.ClearApiKeyButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                main.AiApiKeyBox.Password = "synthetic-replacement";
                Assert.True(main.SaveTranslationSettings());
                Assert.Equal("synthetic-replacement", new ConfigStore(configPath).Load().ApiKey);
                main.ClearApiKeyButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.True(main.SaveTranslationSettings());
                Assert.Empty(new ConfigStore(configPath).Load().ApiKey);
                CheckCalibration(main, host, application);
                host.StopMonitoring();
                CheckReplyWindow(host, stagedTranslation, clipboard, main);
                CheckReplyFollowsHud(main, host, application);
                var pendingUpdate = main.CheckForUpdatesAsync();
                var updateToken = updates.LastToken;
                Assert.False(main.HandlePrivacyDecision(dismissed));
                Assert.True(updateToken.IsCancellationRequested);
                PumpUntil(main.Dispatcher, () => pendingUpdate.IsCompletedSuccessfully);
            }
            finally { main.ExitApplication(); }
        }
        finally { directory.Delete(recursive: true); }
    }

    private static void CheckWindowsOcrLanguageWarning(MainWindow main, AppRuntimeHost host, FakeWinRtBackend backend)
    {
        var originalMode = host.Config.OcrEngineMode;
        try
        {
            backend.Installed = ["en-US", "zh-Hans-CN"];
            host.RefreshWindowsOcrLanguages();
            host.UpdateConfig(host.Config with { OcrEngineMode = OcrEngineMode.WindowsOcr });
            PumpUntil(main.Dispatcher, () => main.OcrActiveBackendText.Text == "Windows OCR" &&
                main.OcrHealthStateText.Text == "· 缺语言包");
            Assert.Contains("韩语、日语", main.OcrDiagnosticText.Text);
            Assert.Equal(Visibility.Visible, main.OcrInstallLangBtn.Visibility);
            Assert.Equal(Visibility.Visible, main.WindowsOcrLangWarningText.Visibility);
            Assert.Contains("光学字符识别", main.WindowsOcrLangWarningText.Text);

            main.OcrInstallLangBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(main.NavGlossaryOcr.IsChecked);
            Assert.NotNull(main.FindName("RapidPackStatusText"));
            Assert.NotNull(main.FindName("RapidPackDownloadBtn"));
            Assert.NotNull(main.FindName("RapidPackImportBtn"));
            Assert.NotNull(main.FindName("RapidPackUninstallBtn"));

            backend.Installed = ["en-US", "ko-KR", "ja-JP", "zh-Hans-CN"];
            host.RefreshWindowsOcrLanguages();
            PumpUntil(main.Dispatcher, () => main.OcrHealthStateText.Text == "· 就绪");
            Assert.Equal(Visibility.Collapsed, main.OcrInstallLangBtn.Visibility);
            Assert.Equal(Visibility.Collapsed, main.WindowsOcrLangWarningText.Visibility);

            backend.Installed = ["en-US"];
            host.RefreshWindowsOcrLanguages();
            PumpUntil(main.Dispatcher, () => main.OcrHealthStateText.Text == "· 缺语言包");
            host.UpdateConfig(host.Config with { OcrEngineMode = OcrEngineMode.OneOcr });
            PumpUntil(main.Dispatcher, () => main.OcrActiveBackendText.Text == "OneOCR");
            Assert.Equal("· 就绪", main.OcrHealthStateText.Text);
            Assert.Equal(Visibility.Collapsed, main.OcrInstallLangBtn.Visibility);
        }
        finally
        {
            backend.Installed = ["en-US", "ko-KR", "ja-JP", "zh-Hans-CN"];
            host.RefreshWindowsOcrLanguages();
            host.UpdateConfig(host.Config with { OcrEngineMode = originalMode });
            main.NavDashboard.IsChecked = true;
            PumpUntil(main.Dispatcher, () => main.PageDashboard.Visibility == Visibility.Visible);
        }
    }

    private sealed class FakeWinRtBackend(params string[] available) : IWinRtOcrBackend
    {
        public IReadOnlyList<string> Installed { get; set; } = available;
        public IReadOnlyList<string> AvailableLanguages { get; private set; } = [];
        public int MaxImageDimension => 2000;
        public void RefreshAvailableLanguages() => AvailableLanguages = Installed;
        public Task<IReadOnlyList<WindowsOcrLine>> RecognizeAsync(string languageTag, ScaledOcrImage image, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<WindowsOcrLine>>([]);
    }

    private sealed class FakeReadyOcrEngine : IOcrEngine
    {
        public OcrEngineState State => OcrEngineState.Ready;
        public Task<IReadOnlyList<OcrLine>> RecognizeAsync(CaptureFrame frame, double scaleOverride = 0, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OcrLine>>([]);
    }

    private sealed class UpdateFixture
    {
        internal int Requests;
        internal ProxyConfig? LastProxy;
        internal CancellationToken LastToken;
        internal readonly Queue<TaskCompletionSource<UpdateCheckResult>> Responses = new();
        internal readonly List<Uri> Opened = [];

        internal Task<UpdateCheckResult> CheckAsync(ProxyConfig proxy, CancellationToken token)
        {
            Requests++;
            LastProxy = proxy;
            LastToken = token;
            var response = new TaskCompletionSource<UpdateCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            Responses.Enqueue(response);
            return response.Task.WaitAsync(token);
        }
    }

    private static void CheckUpdatesPage(MainWindow main, AppRuntimeHost host, string configPath, UpdateFixture fixture)
    {
        Assert.Equal(1, fixture.Requests);
        Assert.False(main.CheckUpdatesButton.IsEnabled);
        main.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        main.CheckUpdatesButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(1, fixture.Requests);
        fixture.Responses.Dequeue().SetResult(new(UpdateCheckStatus.UpToDate));
        PumpUntil(main.Dispatcher, () => main.CheckUpdatesButton.IsEnabled);
        Assert.Contains("最新", main.UpdateStatusText.Text);
        main.Close();
        Assert.False(main.IsVisible);
        main.Show();
        Assert.Equal(1, fixture.Requests);

        main.NavUpdates.IsChecked = true;
        Assert.Equal(Visibility.Visible, main.PageUpdates.Visibility);
        Assert.Equal(Visibility.Collapsed, main.PageDashboard.Visibility);
        Assert.Equal(Visibility.Collapsed, main.PageDebug.Visibility);
        main.AutoUpdateCheck.IsChecked = false;
        Assert.False(new ConfigStore(configPath).Load().CheckUpdatesOnStartup);
        using (File.Open(configPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            main.AutoUpdateCheck.IsChecked = true;
        Assert.False(main.AutoUpdateCheck.IsChecked);
        Assert.False(host.Config.CheckUpdatesOnStartup);
        main.AutoUpdateCheck.IsChecked = true;
        Assert.True(new ConfigStore(configPath).Load().CheckUpdatesOnStartup);
        Assert.Equal(1, fixture.Requests);
        main.FeedbackToast.Visibility = Visibility.Collapsed;

        main.CheckUpdatesButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(2, fixture.Requests);
        Assert.Equal(host.Config.Proxy, fixture.LastProxy);
        var release = new UpdateRelease("v0.3.3", new Uri("https://github.com/ssbngb/ow-translator/releases/tag/v0.3.3"),
            "# 更新内容\n修复与改进 <b>按原文显示</b>");
        fixture.Responses.Dequeue().SetResult(new(UpdateCheckStatus.UpdateAvailable, release));
        PumpUntil(main.Dispatcher, () => main.CheckUpdatesButton.IsEnabled);
        Assert.Contains("v0.3.3", main.UpdateStatusText.Text);
        Assert.Equal(release.Notes, main.UpdateReleaseNotesText.Text);
        Assert.Equal(Visibility.Visible, main.UpdateAvailableBanner.Visibility);
        main.OpenReleaseButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(release.PageUri, Assert.Single(fixture.Opened));
        main.NavDashboard.IsChecked = true;
        Assert.Equal(Visibility.Visible, main.UpdateAvailableBanner.Visibility);
        main.ViewUpdateButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.True(main.NavUpdates.IsChecked);

        main.CheckUpdatesButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        fixture.Responses.Dequeue().SetResult(new(UpdateCheckStatus.Failed, Failure: UpdateCheckFailure.RateLimited));
        PumpUntil(main.Dispatcher, () => main.CheckUpdatesButton.IsEnabled);
        Assert.Contains("限流", main.UpdateStatusText.Text);
        Assert.Equal(Visibility.Visible, main.UpdateAvailableBanner.Visibility);
        Assert.Equal(release.Notes, main.UpdateReleaseNotesText.Text);

        double width = main.Width, height = main.Height;
        main.Width = main.MinWidth;
        main.Height = main.MinHeight;
        foreach (var theme in new[] { AppTheme.Dark, AppTheme.Light })
        {
            ThemeManager.Apply(theme);
            main.UpdateLayout();
            PumpUntil(main.Dispatcher, () => main.PageUpdates.ViewportHeight > 0 && main.PageUpdatesBody.Opacity > .99);
            Assert.True(main.UpdateReleaseNotesText.ActualWidth <= main.PageUpdates.ViewportWidth);
            Assert.True(main.UpdateUsageText.ActualWidth <= main.PageUpdates.ViewportWidth);
            Assert.True(main.UpdateUsageText.IsVisible);
            main.PageUpdates.ScrollToTop();
            main.UpdateLayout();
            SaveUpdateScreenshot(main, theme, "top");
            main.PageUpdates.ScrollToEnd();
            main.UpdateLayout();
            Assert.Equal(main.PageUpdates.ScrollableHeight, main.PageUpdates.VerticalOffset, precision: 1);
            SaveUpdateScreenshot(main, theme, "bottom");
            main.PageUpdates.ScrollToTop();
        }
        ThemeManager.Apply(AppTheme.Dark);
        main.Width = width;
        main.Height = height;
        main.CheckUpdatesButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        fixture.Responses.Dequeue().SetResult(new(UpdateCheckStatus.UpToDate));
        PumpUntil(main.Dispatcher, () => main.CheckUpdatesButton.IsEnabled);
        Assert.Equal(Visibility.Collapsed, main.UpdateAvailableBanner.Visibility);
        main.NavDashboard.IsChecked = true;
    }

    private static void SaveUpdateScreenshot(MainWindow main, AppTheme theme, string position)
    {
        if (Environment.GetEnvironmentVariable("OWTRANSLATOR_TEST_UI_SNAPSHOTS") is not { Length: > 0 } directory) return;
        Directory.CreateDirectory(directory);
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)main.ActualWidth,
            (int)main.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        bitmap.Render(main);
        var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
        png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using var output = File.Create(Path.Combine(directory, $"updates-{theme}-{position}.png"));
        png.Save(output);
    }

    private static void CheckDebugPage(MainWindow main, AppRuntimeHost host)
    {
        var nav = Assert.IsType<RadioButton>(main.FindName("NavDebug"));
        Assert.Equal("日志与反馈", nav.Content);
        nav.IsChecked = true;
        Assert.Equal(Visibility.Visible, Assert.IsType<ScrollViewer>(main.FindName("PageDebug")).Visibility);
        Assert.Equal(Visibility.Collapsed, main.PageDashboard.Visibility);
        var toggle = Assert.IsType<CheckBox>(main.FindName("DebugModeCheck"));
        Assert.True(main.BasicLogCheck.IsChecked);
        Assert.False(main.ScreenshotCheck.IsEnabled);
        Assert.False(main.DetailExportButton.IsEnabled);
        Assert.False(main.MarkMomentButton.IsEnabled);
        Assert.False(toggle.IsChecked);

        // Select 256 MiB capacity and Periodic500ms mode.
        main.DetailedCapacityCombo.SelectedIndex = 2; // 256 MiB
        main.ScreenshotModeCombo.SelectedIndex = 1;   // Periodic500ms
        Assert.Equal(256L * 1024 * 1024, host.DetailedCapacityBytes);
        Assert.Equal(ScreenshotCaptureMode.Periodic500ms, host.DetailedScreenshotMode);
        main.DetailedCapacityCombo.SelectedIndex = 1; // back to 128 MiB default
        main.ScreenshotModeCombo.SelectedIndex = 0;   // back to SmartKeyframe default
        Assert.Equal(128L * 1024 * 1024, host.DetailedCapacityBytes);
        Assert.Equal(ScreenshotCaptureMode.SmartKeyframe, host.DetailedScreenshotMode);

        toggle.IsChecked = true;
        Assert.True(main.ScreenshotCheck.IsEnabled);
        Assert.False(main.ScreenshotCheck.IsChecked);
        main.ScreenshotCheck.IsChecked = true;
        Assert.True(host.ScreenshotsEnabled);
        main.ScreenshotCheck.IsChecked = false;
        Assert.False(host.ScreenshotsEnabled);
        Assert.Contains("等待", Assert.IsType<TextBlock>(main.FindName("DebugRecordingStateText")).Text);
        // Stopping monitoring must NOT stop an active/waiting detailed recording.
        host.StopMonitoring();
        main.RefreshDebugRecordingForTest();
        Assert.True(toggle.IsChecked);
        Assert.True(host.DebugRecording.Enabled);

        toggle.IsChecked = false;
        Assert.Contains("关闭", Assert.IsType<TextBlock>(main.FindName("DebugRecordingStateText")).Text);
        Assert.False(host.DebugRecording.Enabled);
        var guide = Assert.IsType<TextBlock>(main.FindName("DebugUsageText")).Text;
        Assert.Contains("停止监控", guide);
        Assert.Contains("重新", guide);
        Assert.Contains("Ctrl+Alt+F9", guide);
        Assert.Contains("玩家名", Assert.IsType<TextBlock>(main.FindName("DebugPrivacyText")).Text);
        double width = main.Width, height = main.Height;
        main.Width = main.MinWidth;
        main.Height = main.MinHeight;
        var page = Assert.IsType<ScrollViewer>(main.FindName("PageDebug"));
        foreach (var theme in new[] { AppTheme.Dark, AppTheme.Light })
        {
            ThemeManager.Apply(theme);
            main.UpdateLayout();
            PumpUntil(main.Dispatcher, () => page.ViewportHeight > 0 && main.PageDebugBody.Opacity > .99);
            Assert.True(page.ScrollableHeight > 0);
            Assert.True(main.DebugUsageText.ActualWidth <= page.ViewportWidth);
            Assert.True(main.DebugPrivacyText.ActualWidth <= page.ViewportWidth);
            if (Environment.GetEnvironmentVariable("OWTRANSLATOR_TEST_UI_SNAPSHOTS") is { Length: > 0 } directory)
            {
                Directory.CreateDirectory(directory);
                var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)main.ActualWidth,
                    (int)main.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                bitmap.Render(main);
                var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
                png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                using var output = File.Create(Path.Combine(directory, $"debug-{theme}.png"));
                png.Save(output);
            }
            page.ScrollToEnd();
            main.UpdateLayout();
            Assert.Equal(page.ScrollableHeight, page.VerticalOffset, precision: 1);
            page.ScrollToTop();
        }
        ThemeManager.Apply(AppTheme.Dark);
        main.Width = width;
        main.Height = height;
        main.NavDashboard.IsChecked = true;
        Assert.Equal(Visibility.Collapsed, Assert.IsType<ScrollViewer>(main.FindName("PageDebug")).Visibility);
    }

    private static void CheckHotkeyRollback(MainWindow main, AppRuntimeHost host, string path)
    {
        var old = host.Config.Hotkeys;
        var saved = host.Config;
        var bytes = File.ReadAllBytes(path);
        main.SaveWithHotkeys(saved with
        {
            Hotkeys = old with { Reply = old.Pause },
            Filters = saved.Filters with { EnableTeam = !saved.Filters.EnableTeam }
        }, "Conflict");
        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Equal(saved, host.Config);
        var next = old with { Reply = "Ctrl+Alt+Shift+F10" };
        Assert.False(RegisterHotKey(0, 901, 7, 0x75));
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            main.SaveWithHotkeys(host.Config with { Hotkeys = next }, "Saved");
        Assert.Contains($"当前生效：{old.Reply}", main.HotkeyStatusText.Text);
        Assert.Contains($"{old.Reply} 回话", main.HotkeySummaryText.Text);
        Assert.DoesNotContain(next.Reply, main.HotkeySummaryText.Text);
        Assert.Equal(old, new ConfigStore(path).Load().Hotkeys);
        Assert.False(RegisterHotKey(0, 902, 7, 0x75));
        Assert.True(RegisterHotKey(0, 903, 7, 0x79));
        Assert.True(UnregisterHotKey(0, 903));
        Assert.True(main.HkReplyBox.IsReadOnly);
        main.RecordHotkey(main.HkReplyBox, Key.F10, ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift);
        Assert.Equal(next.Reply, main.HkReplyBox.Text);
        Assert.Contains($"{old.Reply} 回话", main.HotkeySummaryText.Text);
        main.RecordHotkey(main.HkReplyBox, Key.Back, ModifierKeys.None);
        Assert.Equal(old.Reply, main.HkReplyBox.Text);
        main.SaveWithHotkeys(host.Config with { Hotkeys = next }, "Saved");
        Assert.Contains($"{next.Reply} 回话", main.HotkeySummaryText.Text);
        Assert.Contains(next.Reply, main.TrayTooltip);
        Assert.Contains(next.Reply, main.DockReplyBtn.Content.ToString());
        Assert.DoesNotContain(old.Reply, main.TrayTooltip);
        Assert.Equal(next, new ConfigStore(path).Load().Hotkeys);
        main.SaveWithHotkeys(host.Config with { Hotkeys = old }, "Restored");
        Assert.Contains($"{old.Reply} 回话", main.HotkeySummaryText.Text);
    }

    private static void CheckFocusedHotkeyMessages(MainWindow main, AppRuntimeHost host, Application application)
    {
        main.NavOverlay.IsChecked = true;
        main.UpdateLayout();
        main.Activate();
        main.HkReplyBox.BringIntoView();
        main.HkReplyBox.Focus();
        PumpUntil(main.Dispatcher, () => Keyboard.FocusedElement == main.HkReplyBox);
        var handle = new WindowInteropHelper(main).Handle;
        foreach (string binding in new[] { host.Config.Hotkeys.Reply, host.Config.Hotkeys.Calibrate })
        {
            Assert.True(GlobalHotkeyManager.TryParse(binding, out var chord, out _));
            nint id = 0x2000 + (int)((chord.Modifiers << 8) | chord.VirtualKey);
            SendMessage(handle, GlobalHotkeyManager.WmHotkey, id, (nint)((chord.VirtualKey << 16) | chord.Modifiers));
            Assert.Equal(binding, main.HkReplyBox.Text);
            Assert.False(host.ReplyBar.Snapshot.IsVisible);
            Assert.Empty(application.Windows.OfType<CalibrationOverlayWindow>());
            Assert.Equal(main.HkReplyBox, Keyboard.FocusedElement);
        }
        var revert = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(main), 0, Key.Delete)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        main.HkReplyBox.RaiseEvent(revert);
        Assert.True(revert.Handled);
        Assert.Equal(host.Config.Hotkeys.Reply, main.HkReplyBox.Text);
        main.NavDashboard.IsChecked = true;
        main.NavDashboard.Focus();
    }

    private static void CheckConnectivityDraft(MainWindow main, AppRuntimeHost host, string path)
    {
        var original = host.Config;
        byte[] saved = File.ReadAllBytes(path);
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        main.ModeAiRadio.IsChecked = true;
        main.AiBaseUrlBox.Text = $"http://{listener.LocalEndpoint}";
        main.AiModelBox.Text = "probe-model";
        main.TestConnectivityBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        PumpUntil(main.Dispatcher, listener.Pending);
        using (var client = listener.AcceptTcpClient())
            client.GetStream().Write("HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\n\r\n"u8);
        PumpUntil(main.Dispatcher, () => main.TestConnectivityBtn.IsEnabled);
        Assert.Same(original, host.Config);
        Assert.Equal(saved, File.ReadAllBytes(path));
        Assert.Equal("probe-model", main.AiModelBox.Text);
    }

    private static void CheckCalibration(MainWindow main, AppRuntimeHost host, Application application)
    {
        host.StartMonitoring();
        var hwnd = new WindowInteropHelper(main).Handle;
        GlobalHotkeyManager.TryParse(host.Config.Hotkeys.Calibrate, out var chord, out _);
        nint id = 0x2000 + (int)((chord.Modifiers << 8) | chord.VirtualKey);
        var verify = main.Dispatcher.InvokeAsync(() =>
        {
            var first = Assert.Single(application.Windows.OfType<CalibrationOverlayWindow>());
            try
            {
                Assert.Equal(MonitoringState.Calibrating, host.Status.MonitoringState);
                SendMessage(hwnd, GlobalHotkeyManager.WmHotkey, id, 0);
                Assert.Same(first, Assert.Single(application.Windows.OfType<CalibrationOverlayWindow>()));
                Assert.Equal(MonitoringState.Calibrating, host.Status.MonitoringState);
            }
            finally { first.Close(); }
        }, DispatcherPriority.Background);
        SendMessage(hwnd, GlobalHotkeyManager.WmHotkey, id, 0);
        verify.Task.GetAwaiter().GetResult();
        Assert.NotEqual(MonitoringState.Calibrating, host.Status.MonitoringState);
    }

    private static void CheckDefaultEndpointConfirmation(MainWindow main, AppRuntimeHost host, string configPath)
    {
        var original = host.Config;
        string encrypted = Convert.ToBase64String(ProtectedData.Protect(
            "https://former.example/v1"u8.ToArray(), "different context"u8.ToArray(), DataProtectionScope.CurrentUser));
        var blocked = original.WithApiKey("synthetic-old-gateway-key") with
            { TranslationMode = TranslationMode.Ai, UnreadableApiBaseUrl = encrypted };
        foreach (string endpoint in new[] { "https://api.deepseek.com", "https://api.deepseek.com/v1",
            "https://api.deepseek.com/v1/chat/completions", "HTTPS://API.DEEPSEEK.COM/V1/",
            "https://api.deepseek.com/V1/CHAT/COMPLETIONS/" })
        foreach (var decision in new[] { MessageBoxResult.Yes, MessageBoxResult.No, MessageBoxResult.Cancel })
        {
            host.UpdateConfig(blocked);
            int prompts = 0;
            main.ModeAiRadio.IsChecked = true;
            main.AiBaseUrlBox.Text = endpoint;
            bool saved = main.SaveTranslationSettings(() => { prompts++; return decision; });
            Assert.Equal(1, prompts);
            Assert.Equal(decision != MessageBoxResult.Cancel, saved);
            var persisted = new ConfigStore(configPath).Load();
            Assert.Equal(decision == MessageBoxResult.Cancel, persisted.HasUnreadableApiBaseUrl);
            Assert.Equal(decision == MessageBoxResult.No ? "" : blocked.ApiKey, persisted.ApiKey);
            Assert.Equal(decision == MessageBoxResult.Cancel ? blocked.ApiBaseUrl : endpoint, persisted.ApiBaseUrl);
            Assert.Equal(persisted.HasUnreadableApiBaseUrl, host.Config.HasUnreadableApiBaseUrl);
            Assert.Equal(persisted.ApiKey, host.Config.ApiKey);
        }
        Assert.True(main.SaveTranslationSettings(() => MessageBoxResult.No));
        Assert.DoesNotContain("无法解密 API 端点", main.RecoveryNoticeText.Text);
        host.UpdateConfig(original);
    }

    private static void CheckReplyFollowsHud(MainWindow main, AppRuntimeHost host, Application application)
    {
        var original = host.Config;
        var display = DisplayWorkAreaProvider.GetFor(new PhysicalRect(0, 0, 1, 1));
        var work = display.WorkArea;
        int topSpace = (int)Math.Ceiling((ReplyBarWindow.HeightFor(original) + 88) * display.DpiScaleY);
        var capture = new PhysicalRect(work.X, work.Y + topSpace, work.Width, work.Height - topSpace - 8);
        var overlay = main.overlayWindow;
        var reply = Assert.Single(application.Windows.OfType<ReplyBarWindow>());
        var lines = Enumerable.Range(1, 5).Select(i => new ChatMessage(i, null, "group up", ChatChannel.Team,
            DetectedLanguage.English, 0, 0, MessageStatus.Translated, "集合")).ToArray();

        void Drain() => main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        PhysicalRect Bounds(Window window) => Win32WindowStyles.GetPhysicalBounds(new WindowInteropHelper(window).Handle)!.Value;
        void ObserveSelection(PhysicalRect selection)
        {
            host.UpdateConfig(host.Config with { DemoCaptureRect = new(selection.X, selection.Y, selection.Width, selection.Height) });
            // Let the host observe the demo selection without starting screen capture or OCR.
            host.SetCalibrating(true);
            host.StartMonitoring();
            try { PumpUntil(main.Dispatcher, () => host.CurrentCaptureRect == selection); }
            finally { host.StopMonitoring(); host.SetCalibrating(false); }
            overlay.UpdateCaptureRect(selection);
            Drain();
        }

        try
        {
            ObserveSelection(capture);
            overlay.UpdateConfig(original with { OverlayMaxWidthDip = 180, OverlayPosition = OverlayPosition.Above });
            overlay.UpdateMessages(lines[..1]);
            main.DockReplyBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(main.Dispatcher, () => overlay.IsVisible && reply.InputBox.IsKeyboardFocusWithin);
            Drain();
            reply.InputBox.Text = "保留草稿";
            var status = host.Status;
            var initial = Bounds(reply);
            Assert.Equal(work.X, initial.X);
            Assert.False(initial.Intersects(Bounds(overlay)));
            Assert.False(initial.Intersects(capture));

            for (int i = 2; i <= lines.Length; i++) overlay.UpdateMessages(lines[..i]);
            Drain();
            var tall = Bounds(overlay);
            var moved = Bounds(reply);
            Assert.Equal(status, host.Status);
            Assert.True(tall.Intersects(initial));
            Assert.Equal(Math.Min(topSpace - (int)Math.Ceiling(8 * display.DpiScaleY),
                (int)Math.Ceiling(overlay.MeasureDesiredHeight(180) * display.DpiScaleY)), tall.Height);
            Assert.False(tall.Intersects(moved));
            Assert.True(moved.X > initial.X);
            Assert.True(work.Contains(moved));
            Assert.False(capture.Intersects(moved));
            Assert.False(capture.Intersects(tall));
            Assert.True(reply.InputBox.IsKeyboardFocusWithin);
            Assert.Equal("保留草稿", reply.InputBox.Text);

            overlay.SetUserVisible(false);
            Drain();
            Assert.Equal(initial, Bounds(reply));
            overlay.SetUserVisible(true);
            Drain();
            Assert.Equal(moved, Bounds(reply));
            overlay.UpdateMessages(lines[..1]);
            Drain();
            Assert.Equal(initial, Bounds(reply));
            Assert.True(reply.InputBox.IsKeyboardFocusWithin);

            ObserveSelection(work);
            PumpUntil(main.Dispatcher, () => overlay.IsSuspendedNoSpace && !overlay.IsVisible &&
                host.Status.PauseReason == CaptureStatus.ReplyBarIntersects);
            Assert.Contains("暂缓抓屏", reply.StatusText.Text);
        }
        finally
        {
            host.ReplyBar.CancelByEsc();
            overlay.UpdateMessages([]);
            overlay.UpdateConfig(original);
            host.UpdateConfig(original);
            PumpUntil(main.Dispatcher, () => !reply.IsVisible);
        }
    }

    private static void CheckReplyWindow(AppRuntimeHost host, StagedTranslation translation, WindowClipboard writer, Window main)
    {
        ReplyBarLayoutResult? layout = null;
        var reply = new ReplyBarWindow(host, () => layout);
        try
        {
            reply.OpenBar();
            SystemCommands.CloseWindow(reply);
            PumpUntil(reply.Dispatcher, () => !reply.IsVisible);
            reply.OpenBar();
            Assert.True(reply.IsVisible);
            var send = host.ReplyBar.SubmitAsync("fixture draft");
            PumpUntil(reply.Dispatcher, () => !reply.InputBox.IsEnabled);
            Assert.False(reply.LangKoRadio.IsEnabled);
            reply.SelectLanguage(2);
            reply.LangKoRadio.IsChecked = true;
            Assert.True(reply.LangAutoRadio.IsChecked);
            RaiseEscape(reply);
            translation.Complete("cancelled fixture");
            PumpUntil(reply.Dispatcher, () => send.IsCompleted && !reply.IsVisible);
            Assert.Equal("previous fixture", writer.Text);

            reply.OpenBar();
            writer.PauseNextCommit();
            send = host.ReplyBar.SubmitAsync("cancel queued copy");
            translation.Complete("must never replace clipboard");
            try
            {
                PumpUntil(reply.Dispatcher, () => writer.Waiting && !reply.InputBox.IsEnabled);
                Assert.Equal(ReplyBarState.Copying, host.ReplyBar.Snapshot.State);
                Assert.False(reply.LangJaRadio.IsEnabled);
                RaiseEscape(reply);
            }
            finally { writer.ResumeCommit(); }
            PumpUntil(reply.Dispatcher, () => send.IsCompleted && !reply.IsVisible);
            Assert.Equal("previous fixture", writer.Text);

            reply.OpenBar();
            send = host.ReplyBar.SubmitAsync("retained draft");
            main.Activate();
            Win32WindowStyles.TryActivateWindow(new WindowInteropHelper(main).Handle);
            PumpUntil(reply.Dispatcher, () => !host.ReplyBar.Snapshot.IsVisible);
            translation.Complete("external fixture");
            PumpUntil(reply.Dispatcher, () => send.IsCompleted && !reply.IsVisible);
            Assert.Equal("retained draft", host.ReplyBar.Snapshot.Draft);
            Assert.Equal("previous fixture", writer.Text);

            reply.OpenBar();
            writer.Busy = true;
            send = host.ReplyBar.SubmitAsync("try copying");
            translation.Complete("busy result");
            PumpUntil(reply.Dispatcher, () => send.IsCompleted && reply.RetryCopyButton.Visibility == Visibility.Visible);
            Assert.Equal(ReplyBarState.ClipboardFailed, host.ReplyBar.Snapshot.State);
            Assert.Equal("try copying", host.ReplyBar.Snapshot.Draft);
            Assert.Equal("previous fixture", writer.Text);
            Assert.True(reply.InputBox.IsKeyboardFocusWithin);

            writer.Busy = false;
            host.ReplyBar.CancelByEsc();
            PumpUntil(reply.Dispatcher, () => !reply.IsVisible);
            host.UpdateConfig(host.Config with { ReplyConfirmBeforeCopy = true });
            reply.OpenBar();
            Assert.Equal(6, reply.CalloutButtons.Children.Count);
            Assert.Equal(ReplyBarWindow.HeightFor(host.Config), reply.Height);
            reply.InputBox.Text = "";
            var composition = new TextComposition(InputManager.Current, reply.InputBox, "");
            reply.InputBox.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice, composition)
                { RoutedEvent = TextCompositionManager.PreviewTextInputStartEvent });
            Assert.False(RaiseReplyKey(reply, Key.Enter).Handled);
            // Empty TSF/IME composition update (e.g. Backspace-to-empty or Esc cancel) must clear composing state.
            reply.InputBox.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice, composition)
                { RoutedEvent = TextCompositionManager.PreviewTextInputUpdateEvent });
            Assert.True(RaiseReplyKey(reply, Key.Enter).Handled);
            RaiseReplyKey(reply, Key.Enter, keyUp: true);

            reply.InputBox.Text = "集合";
            reply.InputBox.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice, composition)
                { RoutedEvent = TextCompositionManager.PreviewTextInputStartEvent });
            Assert.False(RaiseReplyKey(reply, Key.Enter).Handled);
            Assert.False(RaiseReplyKey(reply, Key.Escape).Handled);
            Assert.Equal(ReplyBarState.Editing, host.ReplyBar.Snapshot.State);
            reply.InputBox.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice, composition)
                { RoutedEvent = TextCompositionManager.PreviewTextInputEvent });
            Assert.True(RaiseReplyKey(reply, Key.Enter).Handled);
            translation.Complete("first translation");
            PumpUntil(reply.Dispatcher, () => reply.InputBox.Text == "first translation");
            Assert.True(reply.LangKoRadio.IsEnabled);
            Assert.True(RaiseReplyKey(reply, Key.Enter, repeat: true).Handled);
            // Even a second event accidentally marked non-repeat cannot pass without KeyUp.
            Assert.True(RaiseReplyKey(reply, Key.Enter).Handled);
            Assert.Equal(ReplyBarState.Preview, host.ReplyBar.Snapshot.State);
            Assert.Equal(0, writer.AcceptedCount);
            Assert.Equal("previous fixture", writer.Text);
            RaiseReplyKey(reply, Key.Enter, keyUp: true);
            reply.InputBox.SelectAll();
            Assert.False(ApplicationCommands.Copy.CanExecute(null, reply.InputBox));
            foreach (var (invalid, reason) in new[]
            {
                (new string('x', 49), "当前 49 / 上限 48，请缩短 1 个字符"),
                (new string('x', 100), "当前 100 / 上限 48，请缩短 52 个字符"),
                (" ", "空白"), ("a\tb", "控制字符")
            })
            {
                reply.InputBox.Text = invalid;
                Assert.False(reply.SendButton.IsEnabled);
                Assert.Contains(reason, reply.StatusText.Text);
                Assert.True(RaiseReplyKey(reply, Key.Enter).Handled);
                RaiseReplyKey(reply, Key.Enter, keyUp: true);
                reply.SendButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.True(reply.InputBox.IsKeyboardFocusWithin);
                Assert.Equal(invalid, reply.InputBox.Text);
                Assert.Equal(ReplyBarState.Preview, host.ReplyBar.Snapshot.State);
                Assert.Equal(0, writer.AcceptedCount);
            }
            reply.InputBox.Text = new string('x', 48);
            Assert.True(reply.SendButton.IsEnabled);
            Assert.Contains("Enter 确认", reply.StatusText.Text);
            reply.InputBox.Text = "now edited before language change";
            Assert.False(reply.CalloutButtons.IsEnabled);
            Assert.IsType<Button>(reply.CalloutButtons.Children[0]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("now edited before language change", host.ReplyBar.Snapshot.RetryText);
            reply.InputBox.Text = "edited result";
            Assert.True(RaiseReplyKey(reply, Key.Enter).Handled);
            PumpUntil(reply.Dispatcher, () => host.ReplyBar.Snapshot.State == ReplyBarState.CopiedToast &&
                reply.InputBox.IsReadOnly);
            Assert.Equal("edited result", writer.Text);
        var dashboard = Assert.IsType<MainWindow>(main);
        PumpUntil(main.Dispatcher, () => dashboard.FeedbackBannerText.Text.Contains("已复制"));
        Assert.DoesNotContain("edited result", dashboard.FeedbackBannerText.Text);
            Assert.Equal(1, writer.AcceptedCount);
            RaiseReplyKey(reply, Key.Enter, keyUp: true);

            reply.OpenBar();
            PumpUntil(reply.Dispatcher, () => host.ReplyBar.Snapshot.State == ReplyBarState.Editing && !reply.InputBox.IsReadOnly);
            reply.InputBox.Text = "需要保留的手打草稿";
            Assert.IsType<Button>(reply.CalloutButtons.Children[0]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(host.Config.QuickCallouts[0], translation.LastText);
            translation.Complete("translated callout");
            PumpUntil(reply.Dispatcher, () => reply.InputBox.Text == "translated callout");
            Assert.Equal("需要保留的手打草稿", host.ReplyBar.Snapshot.Draft);
            reply.InputBox.Text = "edited callout draft";
            reply.SelectLanguage(2);
            Assert.Equal(DetectedLanguage.Korean, translation.LastTarget);
            Assert.Equal(host.Config.QuickCallouts[0], translation.LastText);
            translation.Complete("translated in the new language");
            // The controller has advanced, but the dispatcher still displays the previous preview.
            Assert.True(SpinWait.SpinUntil(() => host.ReplyBar.Snapshot.State == ReplyBarState.Preview, TimeSpan.FromSeconds(2)));
            reply.InputBox.Text = "late edit";
            reply.SendButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("translated in the new language", host.ReplyBar.Snapshot.RetryText);
            PumpUntil(reply.Dispatcher, () => reply.InputBox.Text == "translated in the new language");
            reply.OpenBar(); // F6 uses this same entry point.
            PumpUntil(reply.Dispatcher, () => reply.InputBox.Text == "需要保留的手打草稿");
            Assert.Null(host.ReplyBar.Snapshot.RetryText);
            Assert.Equal(1, writer.AcceptedCount);

            var keys = new byte[256];
            Assert.True(GetKeyboardState(keys));
            var altState = (byte[])keys.Clone();
            altState[0x12] = altState[0xa4] = 0x80; // VK_MENU and VK_LMENU in this WPF test thread.
            Assert.True(SetKeyboardState(altState));
            try
            {
                Assert.Equal(ModifierKeys.Alt, Keyboard.Modifiers);
                Assert.True(RaiseReplyKey(reply, Key.D5, system: true).Handled);
            }
            finally { Assert.True(SetKeyboardState(keys)); }
            Assert.Equal(host.Config.QuickCallouts[0], translation.LastText);
            translation.Complete("keyboard callout");
            PumpUntil(reply.Dispatcher, () => reply.InputBox.Text == "keyboard callout");
            reply.InputBox.Text = "edited before losing focus";
            main.Activate();
            Win32WindowStyles.TryActivateWindow(new WindowInteropHelper(main).Handle);
            PumpUntil(reply.Dispatcher, () => !reply.IsVisible);
            Assert.Equal(1, writer.AcceptedCount);
            reply.OpenBar();
            Assert.Equal("需要保留的手打草稿", reply.InputBox.Text);
            Assert.Null(host.ReplyBar.Snapshot.RetryText);
            RaiseEscape(reply);
            PumpUntil(reply.Dispatcher, () => !reply.IsVisible);
            Assert.Empty(host.ReplyBar.Snapshot.Draft);

            host.UpdateConfig(host.Config with { QuickCallouts = [.. Enumerable.Range(1, 12).Select(i => $"战术短语 {i}")] });
            const double narrowDip = 275;
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(reply);
            var narrow = new PhysicalRect(30, 30, (int)Math.Ceiling(narrowDip * dpi.DpiScaleX), 550);
            layout = OverlayLayoutCalculator.Calculate(new(60, 50, 60, 18), narrow, dpi.DpiScaleX, dpi.DpiScaleY,
                OverlayPosition.Above, 80, ReplyBarWindow.PreferredWidthDip, ReplyBarWindow.HeightFor(host.Config, narrowDip)).ReplyBar;
            reply.OpenBar();
            reply.UpdateLayout();
            Assert.Equal(12, reply.CalloutButtons.Children.Count);
            Assert.Equal(2, reply.CalloutButtons.Columns);
            Assert.Equal(layout.WorkAreaBoundsDip.Height, reply.Height);
            Assert.InRange(reply.Width, narrowDip, narrowDip + 1);
            Assert.InRange(reply.Height, ReplyBarWindow.HeightFor(host.Config, narrowDip),
                ReplyBarWindow.HeightFor(host.Config, narrowDip) + 1);
            Assert.True(reply.CalloutScroll.ScrollableHeight > 0);
            var last = Assert.IsType<Button>(reply.CalloutButtons.Children[11]);
            last.BringIntoView();
            PumpUntil(reply.Dispatcher, () => reply.CalloutScroll.VerticalOffset > 0);
            host.UpdateConfig(host.Config with { ShowQuickCallouts = false });
            layout = OverlayLayoutCalculator.Calculate(new(60, 50, 60, 18), narrow, dpi.DpiScaleX, dpi.DpiScaleY,
                OverlayPosition.Above, 80, ReplyBarWindow.PreferredWidthDip, ReplyBarWindow.HeightFor(host.Config, narrowDip)).ReplyBar;
            reply.RefreshCallouts();
            reply.RefreshLayout();
            Assert.Equal(Visibility.Collapsed, reply.CalloutScroll.Visibility);
            Assert.Empty(reply.CalloutButtons.Children);
            Assert.InRange(reply.Height, ReplyBarWindow.HeightFor(host.Config, narrowDip),
                ReplyBarWindow.HeightFor(host.Config, narrowDip) + 1);
            reply.InputBox.Text = "集合";
            reply.SendButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            translation.Complete("group up");
            PumpUntil(reply.Dispatcher, () => reply.InputBox.Text == "group up");
            reply.InputBox.Text = new string('x', 49);
            reply.UpdateLayout();
            var fullWarning = new TextBlock { Text = reply.StatusText.Text, FontSize = reply.StatusText.FontSize,
                FontFamily = reply.StatusText.FontFamily };
            fullWarning.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Assert.True(reply.StatusText.ActualWidth >= fullWarning.DesiredSize.Width,
                $"Warning width {reply.StatusText.ActualWidth}, text width {fullWarning.DesiredSize.Width}");
            reply.InputBox.Text = new string('x', 48);
            reply.SendButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(RaiseReplyKey(reply, Key.Enter).Handled);
            PumpUntil(reply.Dispatcher, () => reply.InputBox.IsReadOnly);
            Assert.Equal(new string('x', 48), writer.Text);
            Assert.Equal(2, writer.AcceptedCount);
            host.ReplyBar.CancelByEsc();
            PumpUntil(reply.Dispatcher, () => !reply.IsVisible);
        }
        finally { reply.CloseForExit(); }
    }

    private sealed class WindowClipboard : IReplyClipboard
    {
        private TaskCompletionSource? pause;
        internal volatile string Text = "previous fixture";
        internal volatile bool Waiting, Busy;
        internal int AcceptedCount;
        internal void PauseNextCommit() => pause = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void ResumeCommit() => pause!.SetResult();
        public ClipboardWriteResult TrySetText(nint owner, string text)
        {
            if (Busy) return ClipboardWriteResult.Busy;
            Text = text;
            return ClipboardWriteResult.Success;
        }

        public async Task<ClipboardWriteResult> TrySetTextAsync(nint owner, string text, Func<bool> canCommit,
            Action? onAccepted = null)
        {
            if (pause is { } waiting)
            {
                Waiting = true;
                await waiting.Task.ConfigureAwait(false);
                pause = null;
            }
            if (!canCommit()) return ClipboardWriteResult.Cancelled;
            var result = TrySetText(owner, text);
            if (result == ClipboardWriteResult.Success && onAccepted != null)
            {
                onAccepted();
                Interlocked.Increment(ref AcceptedCount);
            }
            return result;
        }
    }

    private static void CheckNativeHistoryClipboard()
    {
        using var owner = new HwndSource(new HwndSourceParameters("OW Translator history fixture"));
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        using var writer = new Win32ReplyClipboard(() => Task.CompletedTask, OleFlushClipboard, () =>
        {
            if (++attempts != 3) return Task.CompletedTask;
            queued.SetResult();
            return release.Task;
        });
        using var fixture = new AppRuntimeHostTests(writer);
        var run = owner.Dispatcher.InvokeAsync(() => fixture.CheckHistoryClipboardAsync(text =>
        {
            Assert.Equal(text, Clipboard.GetText());
            Assert.True(OpenClipboard(owner.Handle));
            try { CheckClipboardPrivacyFormats(); }
            finally { Assert.True(CloseClipboard()); }
        }, GetClipboardSequenceNumber, queued, () => release.TrySetResult())).Task.Unwrap();
        PumpUntil(owner.Dispatcher, () => run.IsCompleted);
        run.GetAwaiter().GetResult();
        Assert.Equal(3, attempts);
    }

    private static void CheckNativeClipboard()
    {
        using var owner = new HwndSource(new HwndSourceParameters("OW Translator clipboard fixture"));
        using var writer = new StagedClipboard();
        var translation = new StagedTranslation();
        var clock = new ManualTimeProvider();
        int dispatches = 0;
        using var policy = new PolicyGate(new AppConfig { Filters = new() { DisplayName = "MyName" } },
            (_, _) => { Interlocked.Increment(ref dispatches); throw new InvalidOperationException("Unexpected dispatch."); },
            timeProvider: clock);
        using var pipeline = new PipelineCoordinator(policy, new HybridTranslator(policy, new GlossaryStore(), clock), clock);
        var records = new List<(string Text, long AcceptedAt)>();
        using var controller = new ReplyBarController(translation, writer, new Win32ForegroundWindowService(),
            () => policy.Snapshot.Generation, (text, at) => { records.Add((text, at)); pipeline.RecordCopiedReply(text, at); },
            () => pipeline.NowMs, clock);
        controller.SetWindowHandle(owner.Handle);

        var initial = writer.TrySetTextAsync(owner.Handle, "previous fixture", () => true);
        PumpUntil(owner.Dispatcher, () => initial.IsCompleted);
        Assert.Equal(ClipboardWriteResult.Success, initial.GetAwaiter().GetResult());
        Assert.Equal("previous fixture", Clipboard.GetText());
        uint initialSequence = GetClipboardSequenceNumber();
        Assert.True(OpenClipboard(owner.Handle));
        try
        {
            CheckClipboardPrivacyFormats();
            var busy = writer.TrySetTextAsync(owner.Handle, "busy fixture", () => true);
            PumpUntil(owner.Dispatcher, () => busy.IsCompleted);
            Assert.Equal(ClipboardWriteResult.Busy, busy.GetAwaiter().GetResult());
        }
        finally { Assert.True(CloseClipboard()); }
        Assert.Equal(initialSequence, GetClipboardSequenceNumber());

        writer.PauseNextCommit();
        controller.Open(0);
        var cancelled = controller.SubmitAsync("cancel before acceptance");
        translation.Complete("must not replace clipboard");
        try
        {
            PumpUntil(owner.Dispatcher, () => writer.Waiting);
            controller.CancelByEsc();
        }
        finally { writer.ResumeCommit(); }
        PumpUntil(owner.Dispatcher, () => cancelled.IsCompleted);
        cancelled.GetAwaiter().GetResult();
        Assert.Empty(records);
        Assert.Equal(initialSequence, GetClipboardSequenceNumber());
        Assert.Equal("previous fixture", Clipboard.GetText());

        var engine = new object();
        foreach (bool escape in new[] { true, false })
        {
            records.Clear();
            writer.HoldAfterAcceptance();
            controller.Open(0);
            string text = escape ? "accepted before Escape" : "accepted before persistence retry";
            long acceptedAt = pipeline.NowMs;
            var send = controller.SubmitAsync("fixture reply");
            translation.Complete(text);
            try
            {
                PumpUntil(owner.Dispatcher, () => writer.Accepted);
                Assert.Equal((text, acceptedAt), Assert.Single(records));
                Assert.Equal(0, writer.FlushAttempts);
                if (escape) controller.CancelByEsc();
            }
            finally { writer.ResumeInitialFlush(); }

            PumpUntil(owner.Dispatcher, () => send.IsCompleted);
            send.GetAwaiter().GetResult();
            Assert.Equal(escape ? ReplyBarState.Hidden : ReplyBarState.ClipboardFailed, controller.Snapshot.State);
            if (!escape) Assert.Equal("fixture reply", controller.Snapshot.Draft);
            Assert.True(writer.FlushAttempts >= 4);
            Assert.Equal(text, Clipboard.GetText());
            pipeline.InvalidateCaptureGeneration();
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.Empty(ObserveEchoFrame(pipeline, engine, text));
            clock.Advance(TimeSpan.FromMilliseconds(250));
            var echo = Assert.Single(ObserveEchoFrame(pipeline, engine, text));
            Assert.Equal(MessageStatus.SuppressedSelfEcho, echo.Commit.Message.Status);
            Assert.Equal(MessageStatus.SuppressedSelfEcho, echo.Completion.GetAwaiter().GetResult().Status);
            Assert.Equal(0, Volatile.Read(ref dispatches));
            writer.AllowFlush();
            PumpUntil(owner.Dispatcher, () => writer.Flushed);
            Assert.Equal(text, Clipboard.GetText());
            Assert.Equal((text, acceptedAt), Assert.Single(records));
        }

        records.Clear();
        using (var callouts = new ReplyBarController(new HybridTranslator(policy, new GlossaryStore(), clock), writer,
            new Win32ForegroundWindowService(), () => policy.Snapshot.Generation,
            (text, at) => { records.Add((text, at)); pipeline.RecordCopiedReply(text, at); }, () => pipeline.NowMs, clock))
        {
            callouts.SetWindowHandle(owner.Handle);
            callouts.Open(0);
            uint beforePreview = GetClipboardSequenceNumber();
            callouts.SubmitAsync(AppConfig.DefaultQuickCallouts[0], DetectedLanguage.English, confirmBeforeCopy: true)
                .GetAwaiter().GetResult();
            Assert.Equal("Focus the backline", callouts.Snapshot.LastTranslation);
            Assert.Equal(beforePreview, GetClipboardSequenceNumber());
            Assert.Empty(records);
            callouts.SetPreviewText("Focus their backline now");
            writer.HoldAfterAcceptance();
            var confirm = callouts.ConfirmPreviewAsync();
            try
            {
                PumpUntil(owner.Dispatcher, () => writer.Accepted);
                Assert.Equal(0, writer.FlushAttempts);
                Assert.Equal(("Focus their backline now", pipeline.NowMs), Assert.Single(records));
            }
            finally
            {
                writer.AllowFlush();
                writer.ResumeInitialFlush();
            }
            PumpUntil(owner.Dispatcher, () => confirm.IsCompleted);
            confirm.GetAwaiter().GetResult();
            Assert.Equal(ReplyBarState.CopiedToast, callouts.Snapshot.State);
            Assert.Equal("Focus their backline now", Clipboard.GetText());
            Assert.True(OpenClipboard(owner.Handle));
            try { CheckClipboardPrivacyFormats(); }
            finally { Assert.True(CloseClipboard()); }
            pipeline.InvalidateCaptureGeneration();
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.Empty(ObserveEchoFrame(pipeline, engine, "Focus their backline now"));
            clock.Advance(TimeSpan.FromMilliseconds(250));
            Assert.Equal(MessageStatus.SuppressedSelfEcho,
                Assert.Single(ObserveEchoFrame(pipeline, engine, "Focus their backline now")).Completion.GetAwaiter().GetResult().Status);
            Assert.Single(records);
            Assert.Equal(0, Volatile.Read(ref dispatches));
        }

        writer.HoldAfterAcceptance();
        var replaced = writer.TrySetTextAsync(owner.Handle, "pending fixture", () => true);
        uint replacementSequence;
        try
        {
            PumpUntil(owner.Dispatcher, () => writer.Accepted);
            Clipboard.SetText("replacement from a different STA");
            replacementSequence = GetClipboardSequenceNumber();
        }
        finally { writer.ResumeInitialFlush(); }
        PumpUntil(owner.Dispatcher, () => replaced.IsCompleted);
        Assert.Equal(ClipboardWriteResult.Failed, replaced.GetAwaiter().GetResult());
        writer.AllowFlush();
        Assert.Equal(replacementSequence, GetClipboardSequenceNumber());
        Assert.Equal("replacement from a different STA", Clipboard.GetText());
    }

    private static void CheckClipboardPrivacyFormats()
    {
        foreach (string format in new[] { Win32ReplyClipboard.ExcludeFromMonitoring, Win32ReplyClipboard.IncludeInHistory,
            Win32ReplyClipboard.UploadToCloud, Win32ReplyClipboard.AlternateCloudFormat })
        {
            nint handle = GetClipboardData(RegisterClipboardFormat(format));
            Assert.NotEqual(0, handle);
            Assert.Equal((nuint)4, GlobalSize(handle));
            nint data = GlobalLock(handle);
            Assert.NotEqual(0, data);
            try { Assert.Equal(0, Marshal.ReadInt32(data)); }
            finally { GlobalUnlock(handle); }
        }
    }

    private static IReadOnlyList<PipelineCommit> ObserveEchoFrame(PipelineCoordinator pipeline, object engine, string reply)
    {
        var permit = Assert.IsType<CapturePermit>(pipeline.CheckCapture(new(), engine));
        var frame = new CaptureFrame(2, 1, 8, new byte[8], pipeline.NowMs, permit.CaptureGeneration, permit.TimelineEpoch);
        Assert.True(pipeline.TryBeginOcr(permit, frame));
        return pipeline.CompleteOcr(permit, frame, [new($"[MyName]: {reply}", new(0, 0, 100, 20), ChatChannel.Team, 1)]);
    }

    private static KeyEventArgs RaiseReplyKey(ReplyBarWindow reply, Key key, bool repeat = false, bool keyUp = false, bool system = false)
    {
        var input = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(reply), 0, key)
            { RoutedEvent = keyUp ? Keyboard.PreviewKeyUpEvent : Keyboard.PreviewKeyDownEvent };
        if (repeat)
        {
            typeof(KeyEventArgs).GetMethod("SetRepeat", System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic)!.Invoke(input, [true]);
            Assert.True(input.IsRepeat);
        }
        if (system)
            typeof(KeyEventArgs).GetMethod("MarkSystem", System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic)!.Invoke(input, null);
        reply.InputBox.RaiseEvent(input);
        return input;
    }

    private static void RaiseEscape(ReplyBarWindow reply)
    {
        Assert.True(reply.IsKeyboardFocusWithin);
        var focused = Assert.IsAssignableFrom<UIElement>(Keyboard.FocusedElement);
        var esc = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(reply), 0, Key.Escape)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        focused.RaiseEvent(esc);
        Assert.True(esc.Handled);
    }

    private static void PumpUntil(Dispatcher dispatcher, Func<bool> condition)
    {
        var frame = new DispatcherFrame();
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        var timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += (_, _) => { if (condition() || deadline.Elapsed >= TimeSpan.FromSeconds(4)) frame.Continue = false; };
        timer.Start();
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
        Assert.True(condition());
    }

    private sealed class StagedTranslation : ITranslator
    {
        private TaskCompletionSource<TranslationResult?>? response;
        internal DetectedLanguage LastTarget;
        internal string? LastText;
        public Task<TranslationResult?> TranslateAsync(TranslationRequest request, TimeSpan remaining, CancellationToken ct)
        {
            LastTarget = request.TargetLang;
            LastText = request.Text;
            response = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return response.Task;
        }
        internal void Complete(string text) => response!.SetResult(new(text, ProviderId.LocalGlossary));
    }

    private sealed class StagedClipboard : IReplyClipboard, IDisposable
    {
        private readonly Win32ReplyClipboard inner;
        private volatile TaskCompletionSource? paused;
        private volatile TaskCompletionSource? flushBarrier;
        private volatile bool holdFlush;
        internal volatile bool Accepted, Flushed;
        internal int FlushAttempts;
        internal volatile bool Waiting;

        internal StagedClipboard()
        {
            inner = new Win32ReplyClipboard(() =>
            {
                if (flushBarrier is not { } barrier) return Task.CompletedTask;
                Accepted = true;
                return barrier.Task;
            }, () =>
            {
                Interlocked.Increment(ref FlushAttempts);
                if (holdFlush) return unchecked((int)0x800401D0);
                int hr = OleFlushClipboard();
                if (hr == 0) Flushed = true;
                return hr;
            });
        }

        internal void PauseNextCommit() => paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void ResumeCommit() => paused?.TrySetResult();
        internal void HoldAfterAcceptance()
        {
            FlushAttempts = 0;
            Accepted = false;
            Flushed = false;
            holdFlush = true;
            flushBarrier = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        internal void ResumeInitialFlush() => flushBarrier?.TrySetResult();
        internal void AllowFlush() => holdFlush = false;
        public ClipboardWriteResult TrySetText(nint owner, string text) => inner.TrySetText(owner, text);
        public void Dispose()
        {
            AllowFlush();
            ResumeInitialFlush();
            inner.Dispose();
        }

        public async Task<ClipboardWriteResult> TrySetTextAsync(nint owner, string text, Func<bool> canCommit,
            Action? onAccepted = null)
        {
            if (paused is { } pause)
            {
                Waiting = true;
                await pause.Task.ConfigureAwait(false);
                paused = null;
            }
            return await inner.TrySetTextAsync(owner, text, canCommit, onAccepted).ConfigureAwait(false);
        }
    }

    [DllImport("user32.dll")] private static extern bool OpenClipboard(nint hwnd);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowStation(string name, uint flags, uint access, nint attributes);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetProcessWindowStation(nint station);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateDesktop(string name, nint device, nint devmode, uint flags, uint access, nint attributes);
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string name);
    [DllImport("user32.dll")] private static extern nint GetClipboardData(uint format);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint handle);
    [DllImport("kernel32.dll")] private static extern nuint GlobalSize(nint handle);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint handle);
    [DllImport("user32.dll")] private static extern bool GetKeyboardState([Out] byte[] state);
    [DllImport("user32.dll")] private static extern bool SetKeyboardState(byte[] state);
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(nint hwnd, int id);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint hwnd, int message, nint wParam, nint lParam);
    [DllImport("ole32.dll")] private static extern int OleFlushClipboard();

    private static void CheckGlossaryEdits(MainWindow main, AppRuntimeHost host, string glossary)
    {
        main.GlossarySourceBox.Text = "ui-smoke-term";
        main.GlossaryTargetBox.Text = "译文";
        main.GlossarySrcLangCombo.SelectedIndex = 0; // English
        main.GlossaryDstLangCombo.SelectedIndex = 1; // English
        main.SaveGlossaryEntryButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Contains("不同", main.FeedbackBannerText.Text);
        Assert.False(File.Exists(glossary));

        main.GlossaryDstLangCombo.SelectedIndex = 0; // Chinese
        main.SaveGlossaryEntryButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var entry = Assert.Single(host.GetGlossaryEntries(), e => e.Source == "ui-smoke-term");
        string oversized = Path.Combine(Path.GetDirectoryName(glossary)!, "oversized.json");
        File.WriteAllBytes(oversized, new byte[GlossaryStore.MaxImportBytes + 1]);
        var original = host.GetGlossaryEntries();
        byte[] before = File.ReadAllBytes(glossary);
        main.ImportGlossaryFile(oversized);
        Assert.Contains("2 MiB", main.FeedbackBannerText.Text);
        Assert.Same(original, host.GetGlossaryEntries());
        Assert.Equal(before, File.ReadAllBytes(glossary));
        using var locked = File.Open(glossary, FileMode.Open, FileAccess.Read, FileShare.None);
        main.GlossaryGrid.SelectedItem = entry;
        main.DeleteGlossaryEntryButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Contains("删除失败", main.FeedbackBannerText.Text);
        main.GlossaryTargetBox.Text = "另一个译文";
        main.SaveGlossaryEntryButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Contains("词典操作失败", main.FeedbackBannerText.Text);
        Assert.Contains(entry, host.GetGlossaryEntries());
    }

    private static void CheckOverlayUpdates()
    {
        var overlay = new TranslationOverlayWindow(_ => { }, _ => { }) { Opacity = 0 };
        try
        {
            overlay.SetUserVisible(false);
            overlay.UpdateCaptureRect(new PhysicalRect(100, 150, 300, 100));
            overlay.ShowTimeoutNotice();
            Assert.False(overlay.IsVisible);
            overlay.SetUserVisible(true);
            overlay.ShowTimeoutNotice();
            overlay.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.True(overlay.IsVisible, $"Timeout notice layout: {overlay.ComputeLayout().Overlay}");
            Assert.Empty(overlay.LinesList.Items);
            Assert.True(overlay.TimeoutNotice.IsVisible, "Timeout notice hidden");
            overlay.SetUserVisible(false);
            Assert.Equal(Visibility.Collapsed, overlay.TimeoutNotice.Visibility);
            overlay.UpdateConfig(new AppConfig { MaxVisibleLines = 2 });
            var longLine = new ChatMessage(2, "Kim", "msg", ChatChannel.Team, DetectedLanguage.Korean,
                0, 0, MessageStatus.Translated, new string('译', 300));
            overlay.UpdateMessages([longLine with { Seq = 1 }, longLine]);
            var retained = overlay.LinesList.Items[1];
            overlay.UpdateMessages([longLine, longLine with { Seq = 3 }]);
            Assert.Same(retained, overlay.LinesList.Items[0]);

            overlay.LinesList.Measure(new Size(400, double.PositiveInfinity));
            double wideHeight = overlay.LinesList.DesiredSize.Height;
            overlay.LinesList.Measure(new Size(88, double.PositiveInfinity));
            Assert.True(overlay.LinesList.DesiredSize.Height > wideHeight);

            var display = DisplayWorkAreaProvider.GetFor(new PhysicalRect(0, 0, 1, 1));
            var work = display.WorkArea;
            int sidePixels = (int)Math.Ceiling(88 * display.DpiScaleX);
            int gapPixels = (int)Math.Ceiling(8 * display.DpiScaleX);
            var capture = work with { Width = work.Width - sidePixels - gapPixels };
            overlay.UpdateCaptureRect(capture);
            var (layout, reply) = overlay.ComputeLayout();
            Assert.NotNull(layout);
            Assert.NotNull(reply);
            Assert.Equal(LayoutSide.Right, layout.ActualPosition);
            Assert.Equal(sidePixels, layout.PhysicalBounds.Width);
            overlay.LinesList.Measure(new Size(layout.WorkAreaBoundsDip.Width, double.PositiveInfinity));
            int expectedHeight = (int)Math.Ceiling(overlay.LinesList.DesiredSize.Height * display.DpiScaleY);
            Assert.Equal(Math.Min(work.Height, expectedHeight), layout.PhysicalBounds.Height);
            Assert.Equal(Math.Min(work.Width, (int)Math.Ceiling(504 * display.DpiScaleX)), reply.PhysicalBounds.Width);
            Assert.Equal(Math.Min(work.Height, (int)Math.Ceiling(104 * display.DpiScaleY)), reply.PhysicalBounds.Height);
            overlay.SetUserVisible(true);
            overlay.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.True(Win32WindowStyles.HasPhysicalBounds(overlay.WindowHandle, layout.PhysicalBounds),
                $"Expected {layout.PhysicalBounds}, actual {Win32WindowStyles.GetPhysicalBounds(overlay.WindowHandle)}, max height {overlay.MaxHeight}");
            Assert.Equal(layout.WorkAreaBoundsDip.Width, overlay.Width, 6);
            Assert.True(overlay.LinesScroll.ScrollableHeight > 0, "Long lines should scroll");
            Assert.Equal(overlay.LinesScroll.ScrollableHeight, overlay.LinesScroll.VerticalOffset, 3);
            double translatedOnlyHeight = overlay.MeasureDesiredHeight(300);
            overlay.UpdateConfig(new AppConfig { MaxVisibleLines = 2, ShowOriginalInOverlay = true });
            Assert.Equal("msg", Assert.IsType<TranslationOverlayWindow.OverlayLineItem>(overlay.LinesList.Items[0]).OriginalBody);
            Assert.True(overlay.MeasureDesiredHeight(300) > translatedOnlyHeight);
            var handle = typeof(TranslationOverlayWindow).GetField("hwnd",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var original = overlay.WindowHandle;
            try
            {
                handle.SetValue(overlay, (nint)0);
                overlay.UpdateCaptureRect(capture, displayChanged: true);
                Assert.False(overlay.IsVisible);
            }
            finally { handle.SetValue(overlay, original); }
        }
        finally { overlay.Close(); }
    }

    private static void CheckBindingFailure(MainWindow main, AppRuntimeHost host, string path)
    {
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var field = typeof(AppRuntimeHost).GetField("suggestedName", flags)!;
        field.SetValue(host, "NewName");
        typeof(MainWindow).GetMethod("OnSuggestedDisplayNameChanged", flags)!.Invoke(main, ["NewName"]);
        PumpUntil(main.Dispatcher, () => main.SuggestedNameBanner.Visibility == Visibility.Visible);
        var button = ((Grid)main.SuggestedNameBanner.Child).Children.OfType<StackPanel>().Single().Children.OfType<Button>().First();
        string? prior = host.Config.Filters.DisplayName;
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(prior, host.Config.Filters.DisplayName);
        Assert.Equal(Visibility.Visible, main.SuggestedNameBanner.Visibility);
        host.ClearHistory();
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(prior, new ConfigStore(path).Load().Filters.DisplayName);
        Assert.Equal(Visibility.Collapsed, main.SuggestedNameBanner.Visibility);
    }

    private static void CheckDraftIsolation(MainWindow main, AppRuntimeHost host, string path)
    {
        host.UpdateConfig(host.Config with { TranslationMode = TranslationMode.Free });
        main.ModeAiRadio.IsChecked = true;
        main.AiTimeoutBox.Clear();
        main.AiModelBox.Text = "unsaved";
        main.ModeLocalRadio.IsChecked = true;
        bool saved = main.SaveTranslationSettings();
        var original = host.Config.Theme;
        var changed = original == AppTheme.Light ? main.ThemeDarkRadio : main.ThemeLightRadio;
        changed.IsChecked = true;
        string draft = main.AiModelBox.Text;
        var active = host.Config.Theme;
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            (original == AppTheme.Light ? main.ThemeLightRadio : main.ThemeDarkRadio).IsChecked = true;
        Assert.Equal((true, TranslationMode.LocalOnly, "unsaved", active),
            (saved, new ConfigStore(path).Load().TranslationMode, draft, ThemeManager.CurrentTheme));
        Assert.Equal(active, host.Config.Theme);
        main.AiTimeoutBox.Text = host.Config.AiTimeoutMs.ToString();
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    public void PlacementMustBeReadBack(int scenario, bool expected)
    {
        PhysicalRect target = new(0, 0, 100, 100), capture = new(0, 100, 100, 100);
        int moves = 0;
        Assert.Equal(expected, TranslationOverlayWindow.TryPlaceAndVerify(target, capture,
            () => scenario == 4 ? null : moves == 2 && scenario == 1 ? target : capture,
            () => ++moves > 1 && scenario != 2));
        Assert.Equal(2, moves);
    }

    private static void MeasureGlossarySearch(MainWindow main)
    {
        var filter = typeof(MainWindow).GetMethod("ApplyGlossaryFilter",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.CreateDelegate<Action>(main);
        int count = main.GlossaryGrid.Items.Count;
        var bytes = AllocationTests.Measure($"search{count}", 30, filter);
        Assert.Equal(count, main.GlossaryGrid.Items.Count);
        Assert.True(bytes < 500_000, $"allocated {bytes}");
    }

    private static void CheckDesktopAndSandbox(MainWindow main)
    {
        int revision = main.DisplayRevision;
        for (int i = 0; i < 20; i++) main.OnDisplayMessage(0x001a);
        PumpUntil(main.Dispatcher, () => main.DisplayRevision > revision);
        Assert.Equal(revision + 1, main.DisplayRevision);
        // WM_POWERBROADCAST: suspend (0x0004) must be ignored; resume automatic (0x0012) refreshes layout.
        main.OnDisplayMessage(0x0218, 0x0004);
        main.OnDisplayMessage(0x0218, 0x0012);
        PumpUntil(main.Dispatcher, () => main.DisplayRevision > revision + 1);
        Assert.Equal(revision + 2, main.DisplayRevision);
        // Restoring default quick callouts must preserve unsaved sibling checkboxes on the same page.
        bool originalConfirm = main.ReplyConfirmCheck.IsChecked == true;
        main.ReplyConfirmCheck.IsChecked = !originalConfirm;
        main.RestoreCalloutsBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(!originalConfirm, main.ReplyConfirmCheck.IsChecked == true);
        main.ReplyConfirmCheck.IsChecked = originalConfirm;
        int calls = 0;
        var first = new TaskCompletionSource<SandboxTranslation>();
        CancellationToken token = default;
        Task<SandboxTranslation> Send(string input, CancellationToken ct)
        {
            calls++;
            if (input == "A") { token = ct; return first.Task; }
            return Task.FromResult(new SandboxTranslation(null, null));
        }
        main.SandboxInputBox.Text = "A";
        var a = main.RunSandboxAsync(Send);
        for (int i = 0; i < 20; i++) Assert.True(main.RunSandboxAsync(Send).IsCompleted);
        Assert.Equal(1, calls);
        main.SandboxInputBox.Text = "B";
        Assert.True(token.IsCancellationRequested);
        var b = main.RunSandboxAsync(Send);
        PumpUntil(main.Dispatcher, () => b.IsCompletedSuccessfully);
        Assert.Contains("拦截", main.SandboxResultText.Text);
        first.SetException(new IOException());
        PumpUntil(main.Dispatcher, () => a.IsCompletedSuccessfully);
        Assert.Contains("拦截", main.SandboxResultText.Text);
        Assert.Equal(2, calls);
    }

    private static void CheckProbeDraftVersion(MainWindow main)
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        main.ModeAiRadio.IsChecked = true;
        main.AiBaseUrlBox.Text = $"http://{listener.LocalEndpoint}";
        main.AiModelBox.Text = "versionA";
        main.TestConnectivityBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        PumpUntil(main.Dispatcher, listener.Pending);
        using var client = listener.AcceptTcpClient();
        main.AiModelBox.Text = "versionB";
        main.AiModelBox.Text = "versionA";
        client.GetStream().Write("HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\n\r\n"u8);
        PumpUntil(main.Dispatcher, () => main.TestConnectivityBtn.IsEnabled);
        Assert.Empty(main.ConnectivityResultText.Text);
        main.ModeLocalRadio.IsChecked = true;
    }
}
