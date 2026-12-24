using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using OwTranslator.App.Runtime;
using OwTranslator.App.Reply;
using OwTranslator.App.Updates;
using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using OwTranslator.Core.Translation;
using OwTranslator.Ocr.Capture;

namespace OwTranslator.App.UI;

public partial class MainWindow : Window
{
    private static readonly SolidColorBrush StatusGreenBrush = Freeze(Color.FromRgb(48, 209, 88));
    private static readonly SolidColorBrush StatusYellowBrush = Freeze(Color.FromRgb(255, 214, 10));
    private static readonly SolidColorBrush StatusBlueBrush = Freeze(Color.FromRgb(100, 210, 255));
    private static readonly SolidColorBrush StatusSlateBrush = Freeze(Color.FromRgb(155, 176, 201));
    private static readonly SolidColorBrush StatusOrangeBrush = Freeze(Color.FromRgb(255, 94, 58));
    private static readonly SolidColorBrush StatusGrayBrush = Freeze(Color.FromRgb(120, 120, 128));
    private static readonly SolidColorBrush StatusRedBrush = Freeze(Color.FromRgb(255, 69, 58));
    private static readonly SolidColorBrush LightBlueBrush = Freeze(Color.FromRgb(0, 122, 255));
    private static readonly SolidColorBrush LightAmberBrush = Freeze(Color.FromRgb(230, 162, 0));
    private static readonly SolidColorBrush LightAmberTextBrush = Freeze(Color.FromRgb(140, 88, 0));
    private static readonly SolidColorBrush DarkAmberTextBrush = Freeze(Color.FromRgb(255, 230, 128));
    private static readonly SolidColorBrush NeutralGrayBrush = Freeze(Color.FromRgb(142, 142, 147));
    private static readonly SolidColorBrush LightGreenBrush = Freeze(Color.FromRgb(36, 138, 61));
    private static readonly SolidColorBrush LightRedBrush = Freeze(Color.FromRgb(215, 0, 21));
    private static readonly SolidColorBrush LightRedTextBrush = Freeze(Color.FromRgb(196, 30, 30));
    private static readonly SolidColorBrush DarkRedTextBrush = Freeze(Color.FromRgb(255, 180, 174));

    private static SolidColorBrush Freeze(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private readonly AppRuntimeHost host;
    internal readonly TranslationOverlayWindow overlayWindow;
    private readonly ReplyBarWindow replyBarWindow;
    private readonly TrayIconService tray;
    private readonly Func<bool, bool, Action> applyStartupRegistration;
    private readonly DispatcherTimer toastTimer;
    private readonly SettingsPresenter settings;
    private readonly DispatcherTimer glossarySearch = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly HistoryProjection historyProjection = new();
    private readonly LatestActions projections;
    private GlobalHotkeyManager? hotkeys;
    private CalibrationOverlayWindow? calibration;
    private HwndSource? hwndSource;
    private volatile bool isExiting;
    private bool loadingControls { get => settings.Loading; set => settings.Loading = value; }
    private bool shownTrayHint;
    internal bool clearApiKeyRequested;
    private bool testingConnectivity;
    private long draftRevision;
    private bool pulseRunning;
    private AppRuntimeHost.ViewSnapshot? pendingSuggestion;
    private IReadOnlyList<GlossaryEntry> allGlossary = [];

    private readonly bool startMinimized;
    private bool startupComplete;

    public MainWindow(AppRuntimeHost host, bool startMinimized = false)
        : this(host, startMinimized, StartupRegistration.Apply) { }

    internal MainWindow(AppRuntimeHost host, bool startMinimized, Func<bool, bool, Action> applyStartupRegistration,
        Func<ProxyConfig, CancellationToken, Task<UpdateCheckResult>>? checkUpdates = null, Action<Uri>? openReleasePage = null)
    {
        this.applyStartupRegistration = applyStartupRegistration;
        this.checkUpdates = checkUpdates ?? GitHubUpdateChecker.CheckCurrentAsync;
        this.openReleasePage = openReleasePage ?? (uri => Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }));
        this.host = host;
        this.startMinimized = startMinimized;
        settings = new(this, host);
        InitializeComponent();
        if (host.Config.HasAcceptedPrivacyNotice && (startMinimized || host.Config.StartMinimizedToTray))
        {
            ShowInTaskbar = false;
            WindowState = WindowState.Minimized;
        }

        projections = new(QueueUi);
        void InvalidateProbe(object? sender, RoutedEventArgs args)
        {
            draftRevision++;
            ConnectivityResultText.Text = "";
        }
        foreach (var box in new[] { AiModelBox, AiBaseUrlBox, AiTimeoutBox, ProxyAddressBox })
            box.TextChanged += InvalidateProbe;
        AiApiKeyBox.PasswordChanged += InvalidateProbe;
        ProxyModeCombo.SelectionChanged += InvalidateProbe;
        foreach (var toggle in new System.Windows.Controls.Primitives.ToggleButton[] { ModeFreeRadio,
            ModeLocalRadio, ModeAiRadio, EnableGoogleCheck, EnableAiContextCheck, DisableThinkingCheck, AllowAiFallbackCheck })
        {
            toggle.Checked += InvalidateProbe;
            toggle.Unchecked += InvalidateProbe;
        }
        SandboxInputBox.TextChanged += (_, _) => CancelSandbox();
        glossarySearch.Tick += (_, _) => ApplyGlossaryFilter();

        toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.2) };
        toastTimer.Tick += (_, _) =>
        {
            toastTimer.Stop();
            HideToastAnimated();
        };

        overlayWindow = new TranslationOverlayWindow(
            hwnd => host.SetOverlayHwnd(hwnd),
            suspended => QueueUi(() =>
            {
                NoSpaceWarningBanner.Visibility = suspended ? Visibility.Visible : Visibility.Collapsed;
            }));

        replyBarWindow = new ReplyBarWindow(host, () =>
            overlayWindow.ComputeLayout(replyHeight: width => ReplyBarWindow.HeightFor(host.Config, width)).ReplyBar);
        overlayWindow.PlacementChanged += replyBarWindow.QueueLayout;
        overlayWindow.VisibilityRecorded += host.RecordOverlayVisibility;

        tray = new TrayIconService(
            onShowMain: () => QueueUi(RestoreFromTray),
            onTogglePause: () => QueueUi(() => { if (host.Config.HasAcceptedPrivacyNotice) TogglePauseAction(); }),
            onToggleOverlay: () => QueueUi(() => { if (host.Config.HasAcceptedPrivacyNotice) ToggleOverlayAction(); }),
            onOpenReply: () => QueueUi(() => { if (host.Config.HasAcceptedPrivacyNotice) OpenReplyAction(); }),
            onExit: () => QueueUi(ExitApplication));

        host.StatusSnapshotChanged += OnStatusChanged;
        host.IncomingAiTimedOut += OnIncomingAiTimedOut;
        host.VisibleLinesChanged += OnVisibleLinesChanged;
        host.HistoryChanged += OnHistoryChanged;
        host.ReplyBar.StateChanged += OnReplyChanged;
        host.SuggestedDisplayNameChanged += OnSuggestedDisplayNameChanged;
        host.SuggestionInvalidated += OnSuggestionInvalidated;

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        Closing += OnWindowClosing;

        LoadConfigIntoControls(host.Config);
        LoadExperienceControls(host.Config);
        RefreshHotkeySummary();
        RefreshGlossary();
        RefreshWindowsOcrLanguages();
        ApplyStatus(host.Status);
        InitializeDebugPage();
        InitializeUpdatesPage();
    }

    private void OnStatusChanged(RuntimeStatusSnapshot status) => projections.Post("status", () => ApplyStatus(host.Status));
    private void OnIncomingAiTimedOut(long epoch) => QueueUi(() =>
    {
        var status = host.Status;
        if (status.TimelineEpoch == epoch && status.MonitoringState == MonitoringState.Monitoring &&
            status.TranslationMode == TranslationMode.Ai && status.Providers.Ai.LastOutcome == ProviderOutcome.TimedOut &&
            !host.Config.AllowAiFallback)
            overlayWindow.ShowTimeoutNotice();
    });
    private void OnVisibleLinesChanged(IReadOnlyList<ChatMessage> lines) => projections.Post("visible", RefreshView);
    private void OnSuggestedDisplayNameChanged(string name) => projections.Post("suggestion", () => RefreshView(showSuggestion: true));
    private void OnSuggestionInvalidated() => projections.Post("suggestion", RefreshView);

    private void RefreshView() => RefreshView(false);
    private void RefreshView(bool showSuggestion)
    {
        var view = host.View;
        overlayWindow.UpdateMessages(view.Lines);
        host.RecordOverlayUpdate(view);
        if (view.SuggestedName == null || pendingSuggestion?.Epoch != view.Epoch)
            DismissSuggestion();
        if (view.SuggestedName != null && (showSuggestion || pendingSuggestion != null))
            ShowSuggestedName(view);
    }
    private void OnHistoryChanged() => projections.Post("history", RefreshHistory);
    private void OnReplyChanged(ReplyBarSnapshot snapshot)
    {
        if (snapshot.State != ReplyBarState.CopiedToast || string.IsNullOrWhiteSpace(snapshot.LastTranslation)) return;
        QueueUi(() =>
        {
            if (IsVisible) ShowFeedback("译文已复制到剪贴板。");
        });
    }

    private void QueueUi(Action action)
    {
        if (isExiting || Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(() => { if (!isExiting) action(); });
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        nint hwnd = new WindowInteropHelper(this).Handle;
        Win32WindowStyles.ApplyTitleBarTheme(hwnd, host.Config.Theme == AppTheme.Dark);

        hwndSource = HwndSource.FromHwnd(hwnd);
        hwndSource?.AddHook(WndProc);

        hotkeys = new GlobalHotkeyManager(hwnd);
        if (!hotkeys.TryRebind(host.Config.Hotkeys, out string? error))
        {
            HotkeyStatusText.Text = $"⚠ 部分热键注册失败：{error}";
            HotkeyStatusText.Foreground = StatusYellowBrush;
        }
        RefreshHotkeySummary();
        ApplyStatus(host.Status);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (startupComplete) return;
        startupComplete = true;
        AnimatePageEnter(PageDashboardBody, PageDashboardSlide);

        if (!host.Config.HasAcceptedPrivacyNotice)
        {
            var notice = new PrivacyNoticeWindow { Owner = this };
            if (!HandlePrivacyDecision(notice.ShowDialog())) return;
            if (notice.ShouldLaunchCalibration) LaunchCalibration();
        }
        else if (host.Config.DemoMode && HasActiveSelection(host.Config))
        {
            host.StartMonitoring();
        }
        host.ConfigureAutoMonitoring();
        try { StartupRegistration.Reconcile(host.Config, applyStartupRegistration); }
        catch (Exception error) when (IsStartupError(error))
        {
            ShowFeedback("无法更新当前用户的登录启动项。", isError: true);
        }
        if (startMinimized || host.Config.StartMinimizedToTray)
            Dispatcher.BeginInvoke(() => { if (!isExiting) Hide(); });
        if (host.Config.CheckUpdatesOnStartup) _ = CheckForUpdatesAsync();
    }

    internal bool HandlePrivacyDecision(bool? accepted)
    {
        if (isExiting) return false;
        if (accepted == true)
        {
            if (TryApplyConfig(host.Config with { HasAcceptedPrivacyNotice = true }, null)) return true;
            MessageBox.Show(this, FeedbackBannerText.Text, "未能保存隐私设置", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        ExitApplication();
        return false;
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == GlobalHotkeyManager.WmHotkey && !isExiting && wParam == DiagnosticMarkerHotkeyId)
        {
            handled = true;
            HandleMarkerHotkey();
            return 0;
        }
        if (msg == GlobalHotkeyManager.WmHotkey && !isExiting && host.Config.HasAcceptedPrivacyNotice &&
            hotkeys != null && hotkeys.TryGetAction(wParam, out var action))
        {
            handled = true;
            if (Keyboard.FocusedElement is TextBox recorder && IsHotkeyRecorder(recorder))
            {
                long encoded = lParam.ToInt64();
                RecordHotkey(recorder, new HotkeyChord((uint)encoded & 0xf, (uint)(encoded >> 16) & 0xffff));
                return 0;
            }
            switch (action)
            {
                case HotkeyAction.Reply: OpenReplyAction(); break;
                case HotkeyAction.Calibrate: LaunchCalibration(); break;
                case HotkeyAction.Pause: TogglePauseAction(); break;
                case HotkeyAction.ToggleOverlay: ToggleOverlayAction(); break;
            }
        }
        else OnDisplayMessage(msg, wParam);
        return 0;
    }

    internal int DisplayRevision { get; private set; }

    internal void OnDisplayMessage(int message, nint wParam = 0)
    {
        const int settingChanged = 0x001a, dpiChanged = 0x02e0, powerBroadcast = 0x0218;
        const int pbtResumeSuspend = 0x0007, pbtResumeAutomatic = 0x0012;
        if (isExiting) return;
        if (message == powerBroadcast)
        {
            if (wParam != pbtResumeSuspend && wParam != pbtResumeAutomatic) return;
            host.NotifySystemResumed();
        }
        else if (message is not (Win32WindowStyles.WmDisplayChange or settingChanged or dpiChanged)) return;
        else if (message == Win32WindowStyles.WmDisplayChange)
        {
            host.NotifyDisplayChanged();
            calibration?.Close();
        }
        else if (message == dpiChanged) calibration?.InvalidateSelection();
        projections.Post("display", () =>
        {
            DisplayRevision++;
            overlayWindow.UpdateCaptureRect(host.CurrentCaptureRect ?? FallbackRectFromConfig(host.Config), displayChanged: true);
            replyBarWindow.RefreshLayout();
        });
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        settings.Flush();

        if (!isExiting)
        {
            e.Cancel = true;
            Hide();
            if (!shownTrayHint)
            {
                shownTrayHint = true;
                tray.ShowBalloon("OW Translator 已最小化到托盘", $"{HotkeySummaryText.Text}。双击托盘图标可重新打开。");
            }
            return;
        }

        toastTimer.Stop();
        debugRecordingTimer.Stop();
        updateLifetime.Cancel();
        updateLifetime.Dispose();
        settings.Cancel();
        host.StatusSnapshotChanged -= OnStatusChanged;
        host.IncomingAiTimedOut -= OnIncomingAiTimedOut;
        host.VisibleLinesChanged -= OnVisibleLinesChanged;
        host.HistoryChanged -= OnHistoryChanged;
        host.ReplyBar.StateChanged -= OnReplyChanged;
        HistoryList.ItemsSource = null;
        host.SuggestedDisplayNameChanged -= OnSuggestedDisplayNameChanged;
        host.SuggestionInvalidated -= OnSuggestionInvalidated;
        hwndSource?.RemoveHook(WndProc);
        UnregisterMarkerHotkey();
        hotkeys?.Dispose();
        tray.Dispose();
        overlayWindow.PlacementChanged -= replyBarWindow.QueueLayout;
        overlayWindow.VisibilityRecorded -= host.RecordOverlayVisibility;
        overlayWindow.Close();
        calibration?.Close();
        replyBarWindow.CloseForExit();
    }

    private void RestoreFromTray()
    {
        ShowInTaskbar = true;
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        RefreshRuntimeHealthSummary();
    }

    internal void ExitApplication()
    {
        if (isExiting) return;
        isExiting = true;
        UnregisterMarkerHotkey();
        CancelSandbox();
        glossarySearch.Stop();
        Close();
        Application.Current?.Shutdown();
    }

    // ==================== NAVIGATION + 60FPS PAGE TRANSITIONS ====================

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        PageDashboard.Visibility = Visibility.Collapsed;
        PageTranslation.Visibility = Visibility.Collapsed;
        PageOverlay.Visibility = Visibility.Collapsed;
        PageGlossaryOcr.Visibility = Visibility.Collapsed;
        PageHistory.Visibility = Visibility.Collapsed;
        PageDebug.Visibility = Visibility.Collapsed;
        PageUpdates.Visibility = Visibility.Collapsed;
        HistoryList.ItemsSource = null;

        if (NavDashboard.IsChecked == true)
        {
            PageDashboard.Visibility = Visibility.Visible;
            RefreshRuntimeHealthSummary();
            AnimatePageEnter(PageDashboardBody, PageDashboardSlide);
        }
        else if (NavTranslation.IsChecked == true)
        {
            PageTranslation.Visibility = Visibility.Visible;
            AnimatePageEnter(PageTranslationBody, PageTranslationSlide);
        }
        else if (NavOverlay.IsChecked == true)
        {
            PageOverlay.Visibility = Visibility.Visible;
            AnimatePageEnter(PageOverlayBody, PageOverlaySlide);
        }
        else if (NavGlossaryOcr.IsChecked == true)
        {
            PageGlossaryOcr.Visibility = Visibility.Visible;
            AnimatePageEnter(PageGlossaryOcrBody, PageGlossaryOcrSlide);
        }
        else if (NavDebug.IsChecked == true)
        {
            PageDebug.Visibility = Visibility.Visible;
            RefreshDebugRecording();
            AnimatePageEnter(PageDebugBody, PageDebugSlide);
        }
        else if (NavHistory.IsChecked == true)
        {
            PageHistory.Visibility = Visibility.Visible;
            RefreshHistory();
        }
        else if (NavUpdates.IsChecked == true)
        {
            PageUpdates.Visibility = Visibility.Visible;
            AnimatePageEnter(PageUpdatesBody, PageUpdatesSlide);
        }
    }

    private static void AnimatePageEnter(UIElement element, TranslateTransform slide)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        element.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
        slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(230)) { EasingFunction = ease });
    }

    private void UpdatePulseAnimation(bool active)
    {
        if (pulseRunning == active) return;
        pulseRunning = active;
        if (active)
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var dur = TimeSpan.FromSeconds(1.8);
            PulseScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, 2.3, dur) { RepeatBehavior = RepeatBehavior.Forever, EasingFunction = ease });
            PulseScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, 2.3, dur) { RepeatBehavior = RepeatBehavior.Forever, EasingFunction = ease });
            PulseRing.BeginAnimation(OpacityProperty, new DoubleAnimation(0.65, 0.0, dur) { RepeatBehavior = RepeatBehavior.Forever, EasingFunction = ease });
        }
        else
        {
            PulseScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            PulseScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            PulseRing.BeginAnimation(OpacityProperty, null);
            PulseRing.Opacity = 0;
        }
    }

    // ==================== CONFIG & STATUS SYNC ====================

    private void LoadConfigIntoControls(AppConfig cfg, Section sections = Section.All) =>
        settings.LoadConfigIntoControls(cfg, sections);

    internal void UpdateTranslationSectionsVisibility(TranslationMode mode, bool animate)
    {
        bool showAi = mode == TranslationMode.Ai;
        bool showNet = mode != TranslationMode.LocalOnly;
        AiConfigSection.Visibility = showAi ? Visibility.Visible : Visibility.Collapsed;
        NetworkConfigSection.Visibility = showNet ? Visibility.Visible : Visibility.Collapsed;
        TestConnectivityBtn.IsEnabled = CanTestConnectivity(mode);

        if (animate)
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            if (showAi) AiConfigSection.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });
            if (showNet) NetworkConfigSection.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });
        }
    }

    private void ApplyStatus(RuntimeStatusSnapshot status)
    {
        var cfg = host.Config;
        bool running = status.MonitoringState != MonitoringState.Stopped;
        bool paused = status.MonitoringState == MonitoringState.Paused;
        bool needsCalibration = paused && status.PauseReason.HasValue;

        DockStartStopBtn.Content = running ? "停止监控" : "启动监控";
        DockPauseBtn.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        DockPauseBtn.Content = needsCalibration ? $"需重新框选 {KeyLabel(HotkeyAction.Calibrate)}" : paused ? $"继续 {KeyLabel(HotkeyAction.Pause)}" : $"暂停 {KeyLabel(HotkeyAction.Pause)}";
        DockPauseBtn.IsEnabled = status.MonitoringState != MonitoringState.Calibrating;

        var (dockTitle, heroHeadline, dotBrush) = status.MonitoringState switch
        {
            MonitoringState.Monitoring => ("实时监控中", "正在实时翻译", StatusGreenBrush),
            MonitoringState.Paused when needsCalibration => ("待重新框选", "请重新框选聊天区域", StatusYellowBrush),
            MonitoringState.Paused => ("已暂停监控", "监控已暂停", StatusYellowBrush),
            MonitoringState.Calibrating => ("框选区域中", "正在框选聊天区域", StatusBlueBrush),
            MonitoringState.WaitingForGame => ("等待游戏窗口", "等待 Overwatch.exe 启动", StatusSlateBrush),
            MonitoringState.WaitingForSelection => ("待框选区域", "请先框选聊天区域", StatusOrangeBrush),
            MonitoringState.Blocked => ("抓屏暂缓中", "抓屏已自动暂缓", StatusYellowBrush),
            _ => ("未启动监控", "准备就绪", StatusGrayBrush)
        };

        DockStatusTitle.Text = dockTitle;
        DockStatusDot.Fill = dotBrush;
        UpdatePulseAnimation(status.MonitoringState == MonitoringState.Monitoring);
        HeroStateHeadline.Text = heroHeadline;
        MonitorDetailText.Text = DescribeStatusDetail(status, cfg);

        string ocrName = status.ActiveOcr switch
        {
            OcrEngineMode.OneOcr => "OneOCR",
            OcrEngineMode.WindowsOcr => "Windows OCR",
            OcrEngineMode.RapidOcr => "增强 OCR",
            _ => "OCR 未就绪"
        };
        OcrActiveBackendText.Text = ocrName;
        bool winOcrGap = status.ActiveOcr == OcrEngineMode.WindowsOcr && status.OcrState == OcrEngineState.Ready &&
            !string.IsNullOrWhiteSpace(status.WindowsOcrWarning);
        OcrHealthStateText.Text = winOcrGap
            ? (status.WindowsOcrWarningBadge ?? "· 缺语言包")
            : status.OcrState switch
            {
                OcrEngineState.Ready => "· 就绪",
                OcrEngineState.Recovering => "· 准备中",
                OcrEngineState.OcrEngineStalled => "· 卡死",
                OcrEngineState.OcrUnavailable => "· 不可用",
                _ => $"· {status.OcrState}"
            };
        OcrHealthStateText.Foreground = winOcrGap
            ? StatusYellowBrush
            : status.OcrState switch
            {
                OcrEngineState.Ready => StatusGreenBrush,
                OcrEngineState.Recovering => StatusYellowBrush,
                _ => StatusRedBrush
            };
        OcrDiagnosticText.Text = !string.IsNullOrWhiteSpace(status.OcrFailure)
            ? status.OcrFailure
            : winOcrGap
                ? status.WindowsOcrWarning!
                : status.ActiveOcr switch
                {
                    OcrEngineMode.OneOcr => "独立隔离进程运行",
                    OcrEngineMode.RapidOcr => "Win10 扩展包 · 独立隔离进程运行",
                    _ => status.RapidOcrPackInstalled ? "系统原生识别" : "系统原生识别（Win10 可在词典与 OCR 安装增强扩展包）"
                };
        OcrDiagnosticText.ToolTip = winOcrGap ? status.WindowsOcrWarning : null;
        OcrInstallLangBtn.Visibility = winOcrGap ? Visibility.Visible : Visibility.Collapsed;
        OcrRecoveryPanel.Visibility = status.OcrState is OcrEngineState.OcrEngineStalled or OcrEngineState.OcrUnavailable
            ? Visibility.Visible
            : Visibility.Collapsed;
        UpdateWindowsOcrLanguageWarning();
        RefreshRapidOcrPackUi();

        string modeLabel = status.TranslationMode switch
        {
            TranslationMode.Free => "免费直连 · Bing",
            TranslationMode.Ai => $"AI · {cfg.Model}",
            TranslationMode.LocalOnly => "纯本地词典",
            _ => status.TranslationMode.ToString()
        };
        TransModeSummaryText.Text = modeLabel;
        bool timedOut = status.TranslationMode == TranslationMode.Ai && status.Providers.Ai.LastOutcome == ProviderOutcome.TimedOut;
        if (!timedOut || status.MonitoringState != MonitoringState.Monitoring) overlayWindow.HideTimeoutNotice();
        AiTimeoutHint.Visibility = timedOut ? Visibility.Visible : Visibility.Collapsed;
        if (timedOut)
        {
            string advice = cfg.AiTimeoutMs < 6000
                ? "可在「翻译与网络」将 AI 超时调至 6000 毫秒。"
                : "请检查网络或稍后重试。";
            if (!cfg.DisableDeepSeekThinking && OpenAiCompatibleTranslator.IsDefaultEndpoint(cfg.ApiBaseUrl))
                advice += "建议勾选「关闭 DeepSeek 思考模式」。";
            AiTimeoutHint.Text = $"上次 AI 请求超时（上限 {cfg.AiTimeoutMs} 毫秒）。{advice}";
        }
        ProviderHealthSummaryText.Text = status.TranslationMode switch
        {
            TranslationMode.LocalOnly => "完全离线 · 零网络外发",
            TranslationMode.Ai when !cfg.AllowAiFallback => $"AI：{FormatProvider(status.Providers.Ai)} · 免费降级已关闭",
            TranslationMode.Ai => $"AI：{FormatProvider(status.Providers.Ai)} · Bing：{FormatProvider(status.Providers.Edge)}",
            _ => $"Bing：{FormatProvider(status.Providers.Edge)} · MyMemory：{FormatProvider(status.Providers.MyMemory)}"
        };
        RefreshRuntimeHealthSummary();

        string rectBrief = status.CaptureRect is { Width: > 0, Height: > 0 } r ? $"{r.Width}×{r.Height}" : "未选区";
        DockStatusSub.Text = $"{rectBrief} · {ocrName} · {modeLabel}";

        UpdateDemoWarningBanner(cfg);
        UpdateCaptureTile(cfg, status.CaptureRect);
        overlayWindow.UpdateCaptureRect(status.CaptureRect ?? FallbackRectFromConfig(cfg));
        replyBarWindow.QueueLayout();
        tray.UpdateLabels(paused && !needsCalibration, overlayWindow.IsUserVisible, dockTitle);
    }

    private string DescribeStatusDetail(RuntimeStatusSnapshot status, AppConfig cfg)
    {
        if (status.PauseReason is { } reason)
        {
            return reason switch
            {
                CaptureStatus.ClientSizeChanged => $"游戏分辨率已变化，请按 {KeyLabel(HotkeyAction.Calibrate)} 重新框选聊天区域。",
                CaptureStatus.DisplayChanged => $"显示器配置已变化，请按 {KeyLabel(HotkeyAction.Calibrate)} 重新确认选区。",
                CaptureStatus.GameMinimized => "游戏已最小化，恢复窗口后自动继续（历史已保留）。",
                CaptureStatus.InvalidSelection => "当前选区超出边界或尺寸限制，请重新框选。",
                CaptureStatus.ReplyBarIntersects => "回话条弹出期间已自动暂停抓屏。",
                CaptureStatus.ExternalForeground => "当前前台非游戏窗口，已低开销挂起（CPU < 0.5%）。",
                CaptureStatus.Occluded => FormatOccludedDetail(status.OccludingProcess),
                CaptureStatus.DesktopUnavailable => "桌面抓屏暂时不可用，恢复后会自动重试。",
                _ => $"暂缓原因：{reason}"
            };
        }

        return status.MonitoringState switch
        {
            MonitoringState.Monitoring => cfg.DemoMode
                ? $"演示模式实时巡检中 · 悬浮窗严格零遮挡 · 按 {KeyLabel(HotkeyAction.Reply)} 快速回话"
                : $"已锁定 Overwatch.exe 客户区 · 按 {KeyLabel(HotkeyAction.Reply)} 安全回话，按 {KeyLabel(HotkeyAction.Pause)} 暂停",
            MonitoringState.WaitingForGame => "未检测到守望先锋窗口（无游戏调试可在右侧切「演示模式」）。",
            MonitoringState.WaitingForSelection => $"点击底栏「框选 {KeyLabel(HotkeyAction.Calibrate)}」标定聊天区域即可开始翻译。",
            MonitoringState.Paused => $"按 {KeyLabel(HotkeyAction.Pause)} 即可恢复监控，已有聊天历史不会重复翻译。",
            _ => "框选聊天区域后点击下方「启动监控」，即可自动翻译队友发言。"
        };
    }

    internal static string FormatOccludedDetail(string? occludingProcess)
    {
        string? name = occludingProcess?.Trim();
        if (string.IsNullOrEmpty(name)) return "检测到其他窗口遮挡聊天区，本轮已自动跳过。";
        if (name == "本软件窗口") return "检测到本软件窗口遮挡聊天区，请将其移离游戏聊天区域。";
        return $"检测到其他窗口（{name}）遮挡聊天区，本轮已自动跳过。";
    }

    private static string FormatProvider(ProviderStatus status)
    {
        if (status.LastOutcome == ProviderOutcome.TimedOut) return "超时";
        if (status.LastOutcome is { } outcome && outcome != ProviderOutcome.Succeeded)
            return outcome == ProviderOutcome.CoolingDown ? "冷却中" : "失败";
        if (status.LastTransport is { } diag)
            return diag.StatusCode is int code ? $"HTTP {code} ({diag.LatencyMs}ms)" : $"网络异常 ({diag.LatencyMs}ms)";
        return "待机";
    }

    private void RefreshRuntimeHealthSummary()
    {
        if (RuntimeHealthSummaryText == null || !IsVisible || PageDashboard.Visibility != Visibility.Visible) return;
        var h = host.ReadHealthSnapshot();
        string levelText = h.Level switch
        {
            SessionHealthLevel.Warning => "偏高（建议重检 OCR 或重启）",
            SessionHealthLevel.Degraded => "轻微波动",
            _ => "正常"
        };
        string ocrPart = h.OcrFramesCompleted > 0 ? $"OCR P95 {h.OcrP95Ms}ms ({h.OcrFramesCompleted} 帧)" : "OCR 待机";
        string restartPart = h.WorkerRestarts > 0 ? $" · 重启 {h.WorkerRestarts} 次" : "";
        RuntimeHealthSummaryText.Text =
            $"运行健康：{levelText} · {ocrPart} · 快通 {h.LocalFastHits} / 远端 {h.RemoteTranslated}{restartPart} · 内存 {h.WorkingSetMiB} MiB · GDI {h.GdiHandles}";
        RuntimeHealthSummaryText.Foreground = (Brush)FindResource(h.Level switch
        {
            SessionHealthLevel.Warning => "DangerBtnTextBrush",
            SessionHealthLevel.Degraded => "BannerDemoTextBrush",
            _ => "TextTertiaryBrush"
        });
    }

    internal void UpdateDemoWarningBanner(AppConfig cfg) =>
        DemoWarningBanner.Visibility = cfg.DemoMode && cfg.TranslationMode != TranslationMode.LocalOnly
            ? Visibility.Visible
            : Visibility.Collapsed;

    internal void UpdateCaptureTile(AppConfig cfg, PhysicalRect? liveRect)
    {
        if (liveRect is { Width: > 0, Height: > 0 } r)
        {
            TileCaptureValue.Text = $"{r.Width} × {r.Height} px";
            TileCaptureSub.Text = cfg.DemoMode ? $"演示坐标 ({r.X}, {r.Y})" : $"锚定游戏客户区 ({r.X}, {r.Y})";
        }
        else if (cfg.DemoMode && cfg.DemoCaptureRect is { } d)
        {
            TileCaptureValue.Text = $"{d.Width} × {d.Height} px";
            TileCaptureSub.Text = $"演示选区 ({d.X}, {d.Y})";
        }
        else if (!cfg.DemoMode && cfg.CaptureAnchor is { } a)
        {
            TileCaptureValue.Text = $"{a.Width} × {a.Height} px";
            TileCaptureSub.Text = $"基准客户区 {a.ClientWidth}×{a.ClientHeight}";
        }
        else
        {
            TileCaptureValue.Text = "未框选";
            TileCaptureSub.Text = $"按 {KeyLabel(HotkeyAction.Calibrate)} 框选游戏聊天区域";
        }
    }

    private static PhysicalRect? FallbackRectFromConfig(AppConfig cfg) =>
        cfg.DemoMode && cfg.DemoCaptureRect is { Width: > 0, Height: > 0 } d
            ? new PhysicalRect(d.X, d.Y, d.Width, d.Height)
            : null;

    private static bool HasActiveSelection(AppConfig cfg) =>
        cfg.DemoMode ? cfg.DemoCaptureRect != null : cfg.CaptureAnchor != null || cfg.CaptureAnchors.Count > 0;

    private static OverlayPosition ReadPosition(RadioButton below, RadioButton right, RadioButton left) =>
        below.IsChecked == true ? OverlayPosition.Below : right.IsChecked == true ? OverlayPosition.Right :
        left.IsChecked == true ? OverlayPosition.Left : OverlayPosition.Above;

    private void LoadExperienceControls(AppConfig cfg)
    {
        ReplyConfirmCheck.IsChecked = cfg.ReplyConfirmBeforeCopy;
        ShowCalloutsCheck.IsChecked = cfg.ShowQuickCallouts;
        CalloutsBox.Text = string.Join(Environment.NewLine, cfg.QuickCallouts);
        LaunchAtStartupCheck.IsChecked = cfg.LaunchAtStartup;
        StartInTrayCheck.IsChecked = cfg.StartMinimizedToTray;
        AutoMonitorCheck.IsChecked = cfg.AutoMonitorOnGameLaunch;
    }

    private static bool IsStartupError(Exception error) => error is
        ArgumentException or IOException or UnauthorizedAccessException or System.Security.SecurityException;

    private void SaveExperienceSettings_Click(object sender, RoutedEventArgs e)
    {
        var previous = host.Config;
        string[] phrases = CalloutsBox.Text.Split(['\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (phrases.Length > AppConfig.MaxQuickCallouts ||
            phrases.Any(phrase => phrase.Length > AppConfig.MaxCalloutLength || phrase.Any(char.IsControl)) ||
            phrases.Distinct(StringComparer.Ordinal).Count() != phrases.Length)
        {
            ShowFeedback("战术短语须不重复，最多 12 条且每条不超过 48 字符。", isError: true);
            return;
        }
        var next = previous with
        {
            ReplyConfirmBeforeCopy = ReplyConfirmCheck.IsChecked == true,
            ShowQuickCallouts = ShowCalloutsCheck.IsChecked == true,
            QuickCallouts = [.. phrases],
            LaunchAtStartup = LaunchAtStartupCheck.IsChecked == true,
            StartMinimizedToTray = StartInTrayCheck.IsChecked == true,
            AutoMonitorOnGameLaunch = AutoMonitorCheck.IsChecked == true
        };
        Action? rollback = null;
        try
        {
            if (previous.LaunchAtStartup != next.LaunchAtStartup ||
                next.LaunchAtStartup && previous.StartMinimizedToTray != next.StartMinimizedToTray)
                rollback = applyStartupRegistration(next.LaunchAtStartup, next.StartMinimizedToTray);
        }
        catch (Exception error) when (IsStartupError(error))
        {
            ShowFeedback("无法更新当前用户的登录启动项。设置保留原值。", isError: true);
            return;
        }
        if (!TryApplyConfig(next, "已保存回话与启动设置"))
        {
            try { rollback?.Invoke(); }
            catch (Exception error) when (IsStartupError(error))
            {
                ShowFeedback("配置保存失败，登录启动项也无法恢复。", isError: true);
            }
            return;
        }
        host.ConfigureAutoMonitoring();
        replyBarWindow.RefreshCallouts();
        replyBarWindow.QueueLayout();
        LoadExperienceControls(host.Config);
    }

    private void ImportCallouts_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "战术短语 JSON (*.json)|*.json" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var imported = host.ImportQuickCallouts(dialog.FileName);
            CalloutsBox.Text = string.Join(Environment.NewLine, host.Config.QuickCallouts);
            replyBarWindow.RefreshCallouts();
            replyBarWindow.QueueLayout();
            ShowFeedback($"已导入 {imported.Length} 条战术短语。");
        }
        catch (Exception error) when (error is InvalidDataException or JsonException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShowFeedback("导入战术短语失败。请检查文件格式（最多 12 条、每条 ≤ 48 字符且不重复）。", isError: true);
        }
    }

    private void ExportCallouts_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "战术短语 JSON (*.json)|*.json", DefaultExt = ".json", FileName = "OWTranslator-callouts.json"
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            int count = host.ExportQuickCallouts(dialog.FileName);
            ShowFeedback($"已导出 {count} 条战术短语。");
        }
        catch (OwTranslator.Core.Storage.ManagedExportPathException)
        {
            ShowFeedback("不能导出到应用管理的配置或词典文件，请改选其他路径。", isError: true);
        }
        catch (Exception error) when (error is InvalidDataException or JsonException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShowFeedback("导出战术短语失败，请检查目标目录写入权限。", isError: true);
        }
    }

    private void RestoreCallouts_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            host.RestoreDefaultQuickCallouts();
            CalloutsBox.Text = string.Join(Environment.NewLine, host.Config.QuickCallouts);
            replyBarWindow.RefreshCallouts();
            replyBarWindow.QueueLayout();
            ShowFeedback("已恢复 6 条默认战术短语。");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShowFeedback("恢复默认战术短语失败，请稍后重试。", isError: true);
        }
    }

    private bool IsHotkeyRecorder(TextBox box) =>
        box == HkReplyBox || box == HkCalibrateBox || box == HkPauseBox || box == HkOverlayBox;

    internal string TrayTooltip => tray.Tooltip;

    private string KeyLabel(HotkeyAction action) => hotkeys?.ActiveBinding(action) ?? "（未绑定）";

    private void RefreshHotkeySummary()
    {
        DockReplyBtn.Content = $"回话 {KeyLabel(HotkeyAction.Reply)}";
        DockCalibrateBtn.Content = $"框选 {KeyLabel(HotkeyAction.Calibrate)}";
        string Part(HotkeyAction action, string label) =>
            hotkeys?.ActiveBinding(action) is { } active ? $"{active} {label}" : $"{label}未绑定";
        HotkeySummaryText.Text = string.Join(" · ", Part(HotkeyAction.Reply, "回话"),
            Part(HotkeyAction.Calibrate, "框选"), Part(HotkeyAction.Pause, "暂停"), Part(HotkeyAction.ToggleOverlay, "显隐"));
        tray.SetHotkeys(hotkeys?.ActiveBinding(HotkeyAction.Reply), hotkeys?.ActiveBinding(HotkeyAction.Calibrate),
            hotkeys?.ActiveBinding(HotkeyAction.Pause), hotkeys?.ActiveBinding(HotkeyAction.ToggleOverlay));
    }

    private void HotkeyRecorder_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var box = (TextBox)sender;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        var modifiers = Keyboard.Modifiers;
        if (key == Key.Tab && modifiers is ModifierKeys.None or ModifierKeys.Shift) return;
        if (key is Key.ImeProcessed or Key.DeadCharProcessed) return;
        e.Handled = true;
        if (!e.IsRepeat) RecordHotkey(box, key, modifiers);
    }

    internal void RecordHotkey(TextBox box, Key key, ModifierKeys modifiers)
    {
        if (key is Key.LeftAlt or Key.RightAlt or Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or
            Key.RightShift or Key.LWin or Key.RWin or Key.None) return;
        RecordHotkey(box, new HotkeyChord((uint)modifiers, (uint)KeyInterop.VirtualKeyFromKey(key)));
    }

    private void RecordHotkey(TextBox box, HotkeyChord chord)
    {
        if (chord is { Modifiers: 0, VirtualKey: 0x08 or 0x2e })
        {
            var saved = host.Config.Hotkeys;
            box.Text = box == HkReplyBox ? saved.Reply : box == HkCalibrateBox ? saved.Calibrate :
                box == HkPauseBox ? saved.Pause : saved.ToggleOverlay;
            HotkeyStatusText.Text = "已恢复为保存的快捷键。";
            return;
        }
        string label = GlobalHotkeyManager.FormatChord(chord);
        if (!GlobalHotkeyManager.TryParse(label, out _, out string? error))
        {
            HotkeyStatusText.Text = error;
            return;
        }
        box.Text = label;
        HotkeyStatusText.Text = "保存后应用新快捷键。";
    }

    // ==================== QUICK & DOCK ACTIONS ====================

    private void QuickMonitorButton_Click(object sender, RoutedEventArgs e)
    {
        if (host.Status.MonitoringState == MonitoringState.Stopped)
        {
            if (!HasActiveSelection(host.Config))
            {
                ShowFeedback($"请先按 {KeyLabel(HotkeyAction.Calibrate)} 或点击底栏「框选 {KeyLabel(HotkeyAction.Calibrate)}」标定聊天区域。", isError: true);
                return;
            }
            host.StartMonitoring();
            ShowFeedback("实时监控已启动");
        }
        else
        {
            host.StopMonitoring();
            ShowFeedback("实时监控已停止");
        }
    }

    private void PauseResumeButton_Click(object sender, RoutedEventArgs e)
    {
        if (host.Status is { MonitoringState: MonitoringState.Paused, PauseReason: not null }) LaunchCalibration();
        else TogglePauseAction();
    }

    private void TogglePauseAction()
    {
        var status = host.Status;
        if (status.MonitoringState == MonitoringState.Stopped) { host.StartMonitoring(); return; }
        if (status is { MonitoringState: MonitoringState.Paused, PauseReason: not null })
        {
            ShowFeedback($"请按 {KeyLabel(HotkeyAction.Calibrate)} 重新框选聊天区域");
            return;
        }
        host.TogglePause();
    }

    private void QuickOverlayToggleButton_Click(object sender, RoutedEventArgs e) => ToggleOverlayAction();

    private void ToggleOverlayAction()
    {
        bool next = !overlayWindow.IsUserVisible;
        overlayWindow.SetUserVisible(next);
        DockOverlayToggleBtn.Content = next ? "悬浮窗：开" : "悬浮窗：关";
        tray.UpdateLabels(host.Status is { MonitoringState: MonitoringState.Paused, PauseReason: null }, next, DockStatusTitle.Text);
    }

    private void QuickReplyButton_Click(object sender, RoutedEventArgs e) => OpenReplyAction();

    private void OpenReplyAction() => replyBarWindow.OpenBar();

    private void CalibrateButton_Click(object sender, RoutedEventArgs e) => LaunchCalibration();

    internal void LaunchCalibration()
    {
        if (calibration != null)
        {
            calibration.Activate();
            return;
        }
        var cal = new CalibrationOverlayWindow(host);
        calibration = cal;
        host.SetCalibrating(true);
        try
        {
            if (cal.ShowDialog() == true && cal.SelectedPhysicalRect is { } rect)
            {
                overlayWindow.UpdateCaptureRect(rect);
                UpdateCaptureTile(host.Config, rect);
                replyBarWindow.RefreshLayout();
                ShowFeedback($"已更新聊天选区：{rect.Width} × {rect.Height} px");
                if (host.Status.MonitoringState == MonitoringState.Stopped)
                    host.StartMonitoring();
            }
        }
        finally
        {
            calibration = null;
            host.SetCalibrating(false);
        }
    }

    private void ClearHistoryButton_Click(object sender, RoutedEventArgs e)
    {
        host.ClearHistory();
        RefreshView();
        HistorySearchBox.Clear();
        RefreshHistory();
        ShowFeedback("已清空历史记录与悬浮窗");
    }

    private void HistoryFilter_Changed(object sender, RoutedEventArgs e) => RefreshHistory();

    private void RefreshHistory()
    {
        if (HistoryList == null || HistorySearchBox == null || HistoryChannelCombo == null ||
            PageHistory.Visibility != Visibility.Visible) return;
        string query = HistorySearchBox.Text.Trim();

        var selected = (HistoryList.SelectedItem as HistoryRow)?.Entry;
        var rows = historyProjection.Filter(host.History, query, GetSelectedTag(HistoryChannelCombo));
        HistoryList.ItemsSource = rows;
        if (selected != null) HistoryList.SelectedItem = rows.FirstOrDefault(row => row.Entry == selected);
    }

    private async void CopyHistory_Click(object sender, RoutedEventArgs e)
    {
        if (HistoryList.SelectedItem is not HistoryRow selected)
        {
            ShowFeedback("请先选中一条记录。", isError: true);
            return;
        }
        bool copied;
        try { copied = await host.CopyHistoryAsync(selected.Entry, ((Button)sender).Tag is "Translation"); }
        catch (Exception) { copied = false; }
        ShowFeedback(copied ? "已复制所选内容" : "无法复制所选内容，请重试。", isError: !copied);
    }

    private void DashPosRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (loadingControls || !IsLoaded) return;
        var pos = ReadPosition(DashPosBelowRadio, DashPosRightRadio, DashPosLeftRadio);
        TryApplyConfig(host.Config with { OverlayPosition = pos }, "已更新悬浮窗首选位置", Section.Dashboard);
    }

    private void DashRunModeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (loadingControls) return;
        bool demo = DashDemoModeRadio.IsChecked == true;
        TryApplyConfig(host.Config with { DemoMode = demo }, demo ? "已切换至演示模式" : "已切换至游戏模式", Section.Dashboard);
    }

    private void ThemeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (loadingControls) return;
        var theme = ThemeLightRadio.IsChecked == true ? AppTheme.Light : AppTheme.Dark;
        if (TryApplyConfig(host.Config with { Theme = theme }, theme == AppTheme.Light ? "已切换至明亮模式" : "已切换至深色模式", Section.Theme))
            ThemeManager.Apply(theme);
    }

    private void ShowSuggestedName(AppRuntimeHost.ViewSnapshot view)
    {
        pendingSuggestion = view;
        var name = view.SuggestedName;
        SuggestedNameText.Text = $"检测到疑似本人的游戏显示名「{name}」，绑定后将精准屏蔽自身回话。";
        SuggestedNameBanner.Visibility = Visibility.Visible;
    }

    private void BindSuggestedName_Click(object sender, RoutedEventArgs e)
    {
        if (pendingSuggestion == null) return;
        try
        {
            if (host.TryBind(pendingSuggestion))
            {
                DisplayNameBox.Text = host.Config.Filters.DisplayName ?? "";
                ShowFeedback("已绑定显示名");
            }
            RefreshView(showSuggestion: true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceInformation("Suggested display name bind failed ({0}).", ex.GetType().Name);
            ShowFeedback("无法保存显示名，请稍后重试。", isError: true);
        }
    }

    private void DismissSuggestedName_Click(object sender, RoutedEventArgs e) => DismissSuggestion();

    private void DismissSuggestion()
    {
        pendingSuggestion = null;
        SuggestedNameText.Text = "";
        SuggestedNameBanner.Visibility = Visibility.Collapsed;
    }

    private async void SandboxRunButton_Click(object sender, RoutedEventArgs e) => await RunSandboxAsync();

    private async void SandboxInputBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; if (!e.IsRepeat) await RunSandboxAsync(); }
    }

    private CancellationTokenSource? sandboxRequest;

    private void CancelSandbox()
    {
        var current = sandboxRequest;
        sandboxRequest = null;
        current?.Cancel();
        SandboxRunButton.IsEnabled = true;
        SandboxResultText.Text = "";
    }

    internal async Task RunSandboxAsync(Func<string, CancellationToken, Task<SandboxTranslation>>? translate = null)
    {
        string input = SandboxInputBox.Text.Trim();
        if (sandboxRequest != null || string.IsNullOrWhiteSpace(input)) return;
        using var request = sandboxRequest = new CancellationTokenSource();

        SandboxRunButton.IsEnabled = false;
        bool isLight = ThemeManager.CurrentTheme == AppTheme.Light;
        SandboxAccentBar.Background = isLight ? LightBlueBrush : StatusBlueBrush;
        SandboxResultText.Foreground = (Brush)FindResource("TextSecondaryBrush");
        SandboxResultText.Text = "正在解析与试译…";
        try
        {
            var res = await (translate ?? host.SandboxTranslateAsync)(input, request.Token);
            if (isExiting || sandboxRequest != request) return;
            if (res.Parsed == null)
            {
                SandboxAccentBar.Background = isLight ? LightAmberBrush : StatusYellowBrush;
                SandboxResultText.Foreground = isLight ? LightAmberTextBrush : DarkAmberTextBrush;
                SandboxResultText.Text = "已按规则拦截（系统消息 / 语音轮盘 / 非有效聊天）。";
                return;
            }
            if (res.Parsed.Status == MessageStatus.SkippedLocal)
            {
                SandboxAccentBar.Background = NeutralGrayBrush;
                SandboxResultText.Foreground = (Brush)FindResource("TextSecondaryBrush");
                SandboxResultText.Text = $"仅本地处理：{res.Parsed.Body}";
                return;
            }
            if (res.Translation is { } tr && !string.IsNullOrWhiteSpace(tr.Text))
            {
                SandboxAccentBar.Background = isLight ? LightGreenBrush : StatusGreenBrush;
                SandboxResultText.Foreground = (Brush)FindResource("TextPrimaryBrush");
                string senderLabel = string.IsNullOrWhiteSpace(res.Parsed.SenderName) ? "" : $"[{res.Parsed.SenderName}] ";
                SandboxResultText.Text = $"{senderLabel}{tr.Text}   ({tr.Provider} · {res.Parsed.SourceLang})";
            }
            else
            {
                SandboxAccentBar.Background = isLight ? LightRedBrush : StatusRedBrush;
                SandboxResultText.Foreground = isLight ? LightRedTextBrush : DarkRedTextBrush;
                SandboxResultText.Text = host.Config.TranslationMode == TranslationMode.LocalOnly
                    ? $"离线模式未命中本地词典：{res.Parsed.Body}"
                    : "未取得译文，请检查网络、代理或 API Key。";
            }
        }
        catch (Exception ex)
        {
            if (isExiting || sandboxRequest != request) return;
            SandboxAccentBar.Background = isLight ? LightRedBrush : StatusRedBrush;
            SandboxResultText.Foreground = isLight ? LightRedTextBrush : DarkRedTextBrush;
            SandboxResultText.Text = $"试译失败（{ex.GetType().Name}）。";
        }
        finally
        {
            if (sandboxRequest == request)
            {
                sandboxRequest = null;
                if (!isExiting) SandboxRunButton.IsEnabled = true;
            }
        }
    }

    // ==================== PAGE 2: TRANSLATION ====================

    private void TransModeRadio_Changed(object sender, RoutedEventArgs e)
    {
        if (loadingControls) return;
        UpdateTranslationSectionsVisibility(SelectedTranslationMode, animate: true);
    }

    private void PresetDeepSeek_Click(object sender, RoutedEventArgs e)
    {
        AiBaseUrlBox.Text = AppConfig.DefaultApiBaseUrl;
        AiModelBox.Text = AppConfig.DefaultAiModel;
        AiTimeoutBox.Text = AppConfig.DefaultAiTimeoutMs.ToString(CultureInfo.InvariantCulture);
        DisableThinkingCheck.IsChecked = true;
        ModeAiRadio.IsChecked = true;
        ShowFeedback("已填入 DeepSeek 预设，关闭思考模式，超时 5 秒");
    }

    private void PresetOpenAi_Click(object sender, RoutedEventArgs e)
    {
        AiBaseUrlBox.Text = "https://api.openai.com";
        AiModelBox.Text = "gpt-4o-mini";
        DisableThinkingCheck.IsChecked = false;
        ModeAiRadio.IsChecked = true;
        ShowFeedback("已填入 OpenAI 预设");
    }

    private void PresetLocalLoopback_Click(object sender, RoutedEventArgs e)
    {
        AiBaseUrlBox.Text = "http://127.0.0.1:11434";
        AiModelBox.Text = "qwen2.5:7b";
        DisableThinkingCheck.IsChecked = false;
        ModeAiRadio.IsChecked = true;
        ShowFeedback("已填入本地回环预设（自动绕过代理）");
    }

    internal static string SavedKeyLabel(AppConfig config) =>
        config.HasUnreadableApiKey ? "API Key（无法解密 · 可替换或清除）"
        : string.IsNullOrWhiteSpace(config.ApiKey) ? "API Key（DPAPI 加密保存 · 未设置）"
        : "API Key（已加密保存 ✓ · 留空保持不变）";

    private void ApiKeyBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (loadingControls) return;
        clearApiKeyRequested = false;
        ApiKeyLabel.Text = string.IsNullOrWhiteSpace(AiApiKeyBox.Password)
            ? SavedKeyLabel(host.Config) : "API Key（保存后更新）";
    }

    private void ClearApiKeyButton_Click(object sender, RoutedEventArgs e)
    {
        AiApiKeyBox.Password = "";
        clearApiKeyRequested = true;
        draftRevision++;
        ConnectivityResultText.Text = "";
        ApiKeyLabel.Text = "API Key（已标记清除，保存后生效）";
    }

    private void ProxyModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        ProxyAddressBox.IsEnabled = GetSelectedTag(ProxyModeCombo) is "Http" or "Socks5";
    }

    private void SaveTranslationSettings_Click(object sender, RoutedEventArgs e) => SaveTranslationSettings();

    internal bool SaveTranslationSettings(Func<MessageBoxResult>? confirmKey = null)
    {
        var next = BuildTranslationConfig(confirmEndpoint: true, out string? error, confirmKey);
        if (next == null) { ShowFeedback(error ?? "配置格式有误", isError: true); return false; }
        return TryApplyConfig(next, "翻译与网络设置已保存并即时生效", next.TranslationMode switch
        {
            TranslationMode.Ai => Section.Translation | Section.Network,
            TranslationMode.Free => Section.Network,
            _ => 0
        });
    }

    private async void TestConnectivityBtn_Click(object sender, RoutedEventArgs e)
    {
        var next = BuildTranslationConfig(confirmEndpoint: false, out string? error);
        if (next == null) { ShowFeedback(error ?? "请先修正配置错误", isError: true); return; }
        if (!CanTestConnectivity(next.TranslationMode)) return;
        long revision = draftRevision;
        bool IsCurrent() => !isExiting && revision == draftRevision && next == BuildTranslationConfig(confirmEndpoint: false, out _);
        testingConnectivity = true;
        TestConnectivityBtn.IsEnabled = false;
        ConnectivityResultText.Foreground = StatusBlueBrush;
        ConnectivityResultText.Text = "探测主通道中…";
        var sw = Stopwatch.StartNew();
        try
        {
            bool ok = await host.TestDraftConnectivityAsync(next);
            if (!IsCurrent()) { if (!isExiting) ConnectivityResultText.Text = ""; return; }
            sw.Stop();
            ConnectivityResultText.Foreground = ok ? StatusGreenBrush : StatusRedBrush;
            ConnectivityResultText.Text = ok ? $"✓ 连通成功 ({sw.ElapsedMilliseconds} ms)" : $"✗ 探测失败 ({sw.ElapsedMilliseconds} ms)";
        }
        catch (Exception ex)
        {
            if (!IsCurrent()) { if (!isExiting) ConnectivityResultText.Text = ""; return; }
            sw.Stop();
            ConnectivityResultText.Foreground = StatusRedBrush;
            ConnectivityResultText.Text = $"连接失败（{ex.GetType().Name}）。";
        }
        finally
        {
            testingConnectivity = false;
            if (!isExiting) TestConnectivityBtn.IsEnabled = CanTestConnectivity(SelectedTranslationMode);
        }
    }

    private bool CanTestConnectivity(TranslationMode mode) =>
        !testingConnectivity && mode != TranslationMode.LocalOnly &&
        (mode != TranslationMode.Ai || !host.Config.HasUnreadableApiBaseUrl);

    private TranslationMode SelectedTranslationMode => ModeAiRadio.IsChecked == true ? TranslationMode.Ai
        : ModeLocalRadio.IsChecked == true ? TranslationMode.LocalOnly : TranslationMode.Free;

    private AppConfig? BuildTranslationConfig(bool confirmEndpoint, out string? error, Func<MessageBoxResult>? confirmKey = null) =>
        new TranslationDraft(SelectedTranslationMode, GetSelectedTag(ProxyModeCombo), ProxyAddressBox.Text,
            EnableGoogleCheck.IsChecked == true, AiTimeoutBox.Text, AiApiKeyBox.Password, clearApiKeyRequested,
            AiBaseUrlBox.Text, AiModelBox.Text, EnableAiContextCheck.IsChecked == true,
            DisableThinkingCheck.IsChecked == true, AllowAiFallbackCheck.IsChecked == true)
            .Build(host.Config, confirmEndpoint, confirmKey ?? (() => MessageBox.Show(this,
                    "恢复默认 DeepSeek 端点时，是否保留此前保存的 API Key？\n是：保留。否：清除。取消：返回修改。",
                    "确认默认端点和 API Key", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel)), out error);

    // ==================== PAGE 3: OVERLAY & FILTERS ====================

    private void OverlayPreviewCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (loadingControls) return;
        bool enabled = OverlayPreviewCheck.IsChecked == true;
        if (enabled)
        {
            overlayWindow.UpdateConfig(BuildLiveOverlayAppearanceConfig());
        }
        overlayWindow.SetPreviewMode(enabled);
        if (enabled && !overlayWindow.HasCaptureRect)
        {
            ShowFeedback("当前未框选聊天区，已在屏幕默认参考位置显示预览悬浮窗");
        }
    }

    private void OverlaySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateSliderLabels();
        if (loadingControls || !IsLoaded) return;
        ApplyLiveOverlayAppearance();
    }

    private void OverlayAppearance_Changed(object sender, RoutedEventArgs e)
    {
        UpdateSliderLabels();
        if (loadingControls || !IsLoaded) return;
        ApplyLiveOverlayAppearance();
    }

    private void OverlayAppearanceText_Changed(object sender, TextChangedEventArgs e)
    {
        if (loadingControls || !IsLoaded) return;
        ApplyLiveOverlayAppearance();
    }

    private void ApplyLiveOverlayAppearance()
    {
        var live = BuildLiveOverlayAppearanceConfig();
        overlayWindow.UpdateConfig(live);

        // Keep Dashboard quick-position pills synchronized without triggering recursive saves.
        bool prevLoading = loadingControls;
        loadingControls = true;
        try
        {
            DashPosAboveRadio.IsChecked = live.OverlayPosition == OverlayPosition.Above;
            DashPosBelowRadio.IsChecked = live.OverlayPosition == OverlayPosition.Below;
            DashPosRightRadio.IsChecked = live.OverlayPosition == OverlayPosition.Right;
            DashPosLeftRadio.IsChecked = live.OverlayPosition == OverlayPosition.Left;
        }
        finally
        {
            loadingControls = prevLoading;
        }

        settings.Schedule(CommitLiveOverlayAppearance);
    }

    private AppConfig BuildLiveOverlayAppearanceConfig()
    {
        var cfg = host.Config;
        var pos = ReadPosition(SetPosBelowRadio, SetPosRightRadio, SetPosLeftRadio);
        int maxLines = int.TryParse(MaxLinesBox.Text.Trim(), out int parsedLines) && parsedLines is >= 1 and <= 10
            ? parsedLines : cfg.MaxVisibleLines;
        double gap = double.TryParse(OverlayGapBox.Text.Trim(), CultureInfo.InvariantCulture, out double parsedGap) && parsedGap is >= 0 and <= 64
            ? parsedGap : cfg.OverlayGapDip;
        int fade = int.TryParse(IdleFadeBox.Text.Trim(), out int parsedFade) && parsedFade is >= 0 and <= 300
            ? parsedFade : cfg.IdleFadeSeconds;

        return cfg with
        {
            OverlayPosition = pos,
            ShowOriginalInOverlay = ShowOriginalCheck.IsChecked == true,
            MaxVisibleLines = maxLines,
            OverlayGapDip = gap,
            OverlayCompactWidth = WidthFitRadio.IsChecked != false,
            OverlayMaxWidthDip = Math.Round(OverlayWidthSlider.Value),
            FontSizeDip = Math.Round(FontSizeSlider.Value),
            OverlayOpacity = Math.Round(OpacitySlider.Value, 2),
            IdleFadeSeconds = fade,
            Filters = cfg.Filters with
            {
                EnableTeam = FilterTeamCheck.IsChecked == true,
                EnableAll = FilterAllCheck.IsChecked == true,
                EnableGroup = FilterGroupCheck.IsChecked == true,
                EnableWhisper = FilterWhisperCheck.IsChecked == true,
                EnableSystemFilter = FilterSystemCheck.IsChecked == true,
                EnableSelfEchoFilter = FilterSelfEchoCheck.IsChecked == true,
                DisplayName = string.IsNullOrWhiteSpace(DisplayNameBox.Text) ? null : DisplayNameBox.Text.Trim()
            }
        };
    }

    private void CommitLiveOverlayAppearance()
    {
        var live = BuildLiveOverlayAppearanceConfig();
        if (live == host.Config) return;
        try
        {
            host.UpdateConfig(live);
            overlayWindow.UpdateConfig(host.Config);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Keep live preview responsive; explicit Save button will surface validation errors.
            System.Diagnostics.Trace.TraceInformation("Live overlay auto-save deferred ({0}).", ex.GetType().Name);
        }
    }

    internal void UpdateSliderLabels()
    {
        if (FontSizeLabel == null || OpacityLabel == null || OverlayWidthLabel == null) return;
        string widthTitle = WidthFixedRadio?.IsChecked == true ? "背景条固定宽度" : "背景条最大宽度";
        OverlayWidthLabel.Text = $"{widthTitle}：{OverlayWidthSlider.Value:0} DIP";
        FontSizeLabel.Text = $"字号：{FontSizeSlider.Value:0} DIP";
        OpacityLabel.Text = $"背景不透明度：{OpacitySlider.Value * 100:0}%";
    }

    private void SaveOverlayFilterSettings_Click(object sender, RoutedEventArgs e)
    {
        settings.Cancel();
        if (!int.TryParse(MaxLinesBox.Text.Trim(), out int maxLines) || maxLines is < 1 or > 10)
        { ShowFeedback("最大显示条数需在 1–10 之间", isError: true); return; }
        if (!double.TryParse(OverlayGapBox.Text.Trim(), CultureInfo.InvariantCulture, out double gap) || gap is < 0 or > 64)
        { ShowFeedback("间距需在 0–64 之间", isError: true); return; }
        if (!int.TryParse(IdleFadeBox.Text.Trim(), out int fade) || fade is < 0 or > 300)
        { ShowFeedback("淡出秒数需在 0–300 之间（0 为常驻）", isError: true); return; }

        var nextHotkeys = new HotkeySettings(HkReplyBox.Text.Trim(), HkCalibrateBox.Text.Trim(), HkPauseBox.Text.Trim(), HkOverlayBox.Text.Trim());
        var pos = ReadPosition(SetPosBelowRadio, SetPosRightRadio, SetPosLeftRadio);
        var nextConfig = host.Config with
        {
            OverlayPosition = pos,
            ShowOriginalInOverlay = ShowOriginalCheck.IsChecked == true,
            MaxVisibleLines = maxLines,
            OverlayGapDip = gap,
            OverlayCompactWidth = WidthFitRadio.IsChecked != false,
            OverlayMaxWidthDip = Math.Round(OverlayWidthSlider.Value),
            FontSizeDip = Math.Round(FontSizeSlider.Value),
            OverlayOpacity = Math.Round(OpacitySlider.Value, 2),
            IdleFadeSeconds = fade,
            Hotkeys = nextHotkeys,
            Filters = host.Config.Filters with
            {
                EnableTeam = FilterTeamCheck.IsChecked == true,
                EnableAll = FilterAllCheck.IsChecked == true,
                EnableGroup = FilterGroupCheck.IsChecked == true,
                EnableWhisper = FilterWhisperCheck.IsChecked == true,
                EnableSystemFilter = FilterSystemCheck.IsChecked == true,
                EnableSelfEchoFilter = FilterSelfEchoCheck.IsChecked == true,
                DisplayName = string.IsNullOrWhiteSpace(DisplayNameBox.Text) ? null : DisplayNameBox.Text.Trim()
            }
        };

        SaveWithHotkeys(nextConfig, "悬浮窗、快捷键与过滤设置已保存");
    }

    private void ResetOverlayFilterSettings_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(
            this,
            "将把悬浮窗外观（位置、背景条长度与宽度、字号、不透明度、条数、间距、空闲淡出）、频道与过滤开关及快捷键恢复为默认值。\n\n已保存的翻译引擎、API Key、聊天选区和自定义词典不会被清除。确定继续？",
            "恢复默认设置",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.No);

        if (confirm != MessageBoxResult.Yes) return;
        ResetOverlayFilterToDefaults();
    }

    internal void ResetOverlayFilterToDefaults()
    {
        settings.Cancel();
        var defaults = new AppConfig();
        var nextConfig = host.Config with
        {
            OverlayPosition = defaults.OverlayPosition,
            ShowOriginalInOverlay = defaults.ShowOriginalInOverlay,
            OverlayCompactWidth = defaults.OverlayCompactWidth,
            OverlayMaxWidthDip = defaults.OverlayMaxWidthDip,
            MaxVisibleLines = defaults.MaxVisibleLines,
            OverlayGapDip = defaults.OverlayGapDip,
            FontSizeDip = defaults.FontSizeDip,
            OverlayOpacity = defaults.OverlayOpacity,
            IdleFadeSeconds = defaults.IdleFadeSeconds,
            Hotkeys = defaults.Hotkeys,
            Filters = defaults.Filters with { DisplayName = host.Config.Filters.DisplayName }
        };

        SaveWithHotkeys(nextConfig, "已恢复悬浮窗外观、过滤与快捷键默认设置");
    }

    internal void SaveWithHotkeys(AppConfig next, string message)
    {
        if (hotkeys == null)
        {
            TryApplyConfig(next, message, Section.Appearance);
            RefreshHotkeySummary();
            return;
        }

        hotkeys.TryRebind(next.Hotkeys, () =>
            TryApplyConfig(next, null, Section.Appearance), out string? error);

        HotkeyStatusText.Foreground = error == null ? StatusGreenBrush : StatusRedBrush;
        HotkeyStatusText.Text = error ?? $"✓ 已绑定：{next.Hotkeys.Reply} · {next.Hotkeys.Calibrate} · {next.Hotkeys.Pause} · {next.Hotkeys.ToggleOverlay}";
        RefreshHotkeySummary();
        ApplyStatus(host.Status);
        ShowFeedback(error ?? message, isError: error != null);
    }

    // ==================== PAGE 4: GLOSSARY & OCR ====================

    private void OcrModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (loadingControls) return;
        OcrEngineMode mode = Enum.TryParse(GetSelectedTag(OcrModeCombo), out OcrEngineMode selected)
            ? selected : OcrEngineMode.Auto;
        TryApplyConfig(host.Config with { OcrEngineMode = mode }, $"OCR 模式已切换为：{mode}", Section.Ocr);
    }

    private void RecoverSwitchOneOcr_Click(object sender, RoutedEventArgs e) =>
        TryApplyConfig(host.Config with { OcrEngineMode = OcrEngineMode.OneOcr }, "已切换至 OneOCR", Section.Ocr);

    private void RecoverSwitchWinOcr_Click(object sender, RoutedEventArgs e) =>
        TryApplyConfig(host.Config with { OcrEngineMode = OcrEngineMode.WindowsOcr }, "已切换至 Windows OCR", Section.Ocr);

    private async void RedetectOneOcrButton_Click(object sender, RoutedEventArgs e)
    {
        RedetectOneOcrBtn.IsEnabled = false;
        ShowFeedback("正在重新检测 OneOCR 运行时…");
        try
        {
            var state = await host.RedetectOneOcrAsync();
            ShowFeedback(state == OcrEngineState.Ready ? "OneOCR 隔离进程已就绪" : $"OneOCR 状态：{state}", isError: state != OcrEngineState.Ready);
        }
        catch (Exception)
        {
            ShowFeedback($"重新检测失败", isError: true);
        }
        finally
        {
            if (!isExiting) RedetectOneOcrBtn.IsEnabled = true;
        }
    }

    private bool rapidPackBusy;

    private void RefreshRapidOcrPackUi()
    {
        if (RapidPackStatusText == null || isExiting) return;
        var pack = host.GetRapidOcrPackStatus();
        RapidPackStatusText.Text = pack.State switch
        {
            OwTranslator.Ocr.RapidOcr.RapidOcrPackState.Installed => $"已安装 v{pack.Version}",
            OwTranslator.Ocr.RapidOcr.RapidOcrPackState.Corrupted => "校验失败",
            _ => "未安装"
        };
        RapidPackStatusText.Foreground = pack.State switch
        {
            OwTranslator.Ocr.RapidOcr.RapidOcrPackState.Installed => StatusGreenBrush,
            OwTranslator.Ocr.RapidOcr.RapidOcrPackState.Corrupted => StatusRedBrush,
            _ => StatusYellowBrush
        };
        if (!rapidPackBusy)
        {
            RapidPackDetailText.Text = pack.State switch
            {
                OwTranslator.Ocr.RapidOcr.RapidOcrPackState.Installed =>
                    $"安装路径：{pack.DirectoryPath}（仅在无 OneOCR 或强制增强模式时启动隔离进程）",
                OwTranslator.Ocr.RapidOcr.RapidOcrPackState.Corrupted =>
                    $"{pack.Detail} 请重新在线下载或导入离线 ZIP。",
                _ => "主程序保持零 ONNX 轻量化。Win10 用户可一键下载或导入 OWTranslator-ocr-pack-win-x64.zip 离线包以大幅提升韩/日/中/英游戏聊天识别率。"
            };
            RapidPackProgressBar.Visibility = Visibility.Collapsed;
        }
        RapidPackDownloadBtn.IsEnabled = !rapidPackBusy;
        RapidPackImportBtn.IsEnabled = !rapidPackBusy;
        RapidPackRefreshBtn.IsEnabled = !rapidPackBusy;
        RapidPackUninstallBtn.IsEnabled = !rapidPackBusy && pack.State != OwTranslator.Ocr.RapidOcr.RapidOcrPackState.NotInstalled;
    }

    private async void RapidPackDownload_Click(object sender, RoutedEventArgs e)
    {
        if (rapidPackBusy || isExiting) return;
        rapidPackBusy = true;
        RapidPackProgressBar.Visibility = Visibility.Visible;
        RapidPackProgressBar.IsIndeterminate = true;
        RefreshRapidOcrPackUi();
        var progress = new Progress<OwTranslator.Ocr.RapidOcr.PackInstallProgress>(p =>
        {
            if (isExiting) return;
            RapidPackDetailText.Text = p.TotalBytes is > 0
                ? $"{p.Stage} ({p.BytesReceived / 1048576.0:F1} / {p.TotalBytes.Value / 1048576.0:F1} MiB)"
                : p.Stage;
            if (p.Fraction is double f)
            {
                RapidPackProgressBar.IsIndeterminate = false;
                RapidPackProgressBar.Value = Math.Clamp(f * 100, 0, 100);
            }
        });
        try
        {
            var result = await host.DownloadAndInstallRapidOcrPackAsync(progress);
            if (!isExiting) ShowFeedback($"Win10 增强 OCR 扩展包 v{result.Version} 安装完成，已自动生效。");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (!isExiting) ShowFeedback($"在线下载失败（{ex.Message}）。可尝试配置代理或使用「导入离线 ZIP」。", isError: true);
        }
        finally
        {
            rapidPackBusy = false;
            RefreshRapidOcrPackUi();
        }
    }

    private async void RapidPackImport_Click(object sender, RoutedEventArgs e)
    {
        if (rapidPackBusy || isExiting) return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择 Win10 增强 OCR 扩展包（OWTranslator-ocr-pack-win-x64.zip）",
            Filter = "扩展包压缩文件 (*.zip)|*.zip"
        };
        if (dialog.ShowDialog(this) != true) return;
        rapidPackBusy = true;
        RapidPackProgressBar.Visibility = Visibility.Visible;
        RapidPackProgressBar.IsIndeterminate = true;
        RefreshRapidOcrPackUi();
        var progress = new Progress<OwTranslator.Ocr.RapidOcr.PackInstallProgress>(p =>
        {
            if (isExiting) return;
            RapidPackDetailText.Text = p.Stage;
            if (p.Fraction is double f)
            {
                RapidPackProgressBar.IsIndeterminate = false;
                RapidPackProgressBar.Value = Math.Clamp(f * 100, 0, 100);
            }
        });
        try
        {
            var result = await host.InstallRapidOcrPackFromZipAsync(dialog.FileName, progress);
            if (!isExiting) ShowFeedback($"已导入增强 OCR 扩展包 v{result.Version}，已热切换生效。");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            if (!isExiting) ShowFeedback($"导入扩展包失败：{ex.Message}", isError: true);
        }
        finally
        {
            rapidPackBusy = false;
            RefreshRapidOcrPackUi();
        }
    }

    private async void RapidPackRefresh_Click(object sender, RoutedEventArgs e)
    {
        if (rapidPackBusy || isExiting) return;
        rapidPackBusy = true;
        RefreshRapidOcrPackUi();
        try
        {
            var status = await host.RefreshRapidOcrPackAsync();
            if (!isExiting) ShowFeedback(status.IsInstalled ? $"增强 OCR 扩展包 v{status.Version} 校验通过。" : status.Detail ?? "未检测到扩展包。", isError: !status.IsInstalled);
        }
        finally
        {
            rapidPackBusy = false;
            RefreshRapidOcrPackUi();
        }
    }

    private async void RapidPackUninstall_Click(object sender, RoutedEventArgs e)
    {
        if (rapidPackBusy || isExiting) return;
        rapidPackBusy = true;
        RefreshRapidOcrPackUi();
        try
        {
            await host.UninstallRapidOcrPackAsync();
            if (!isExiting) ShowFeedback("已停止增强 OCR 子进程并卸载扩展包。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!isExiting) ShowFeedback($"卸载扩展包失败：{ex.Message}", isError: true);
        }
        finally
        {
            rapidPackBusy = false;
            RefreshRapidOcrPackUi();
        }
    }

    private void OcrInstallLangBtn_Click(object sender, RoutedEventArgs e)
    {
        NavGlossaryOcr.IsChecked = true;
    }

    private void OpenWindowsLanguageSettings_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("ms-settings:regionlanguage") { UseShellExecute = true }); }
        catch (Exception) { ShowFeedback($"无法打开系统语言设置", isError: true); }
    }

    private void RefreshWindowsOcrLanguages()
    {
        InstalledLangsList.Items.Clear();
        var installed = host.GetInstalledWindowsOcrLanguages();
        if (installed.Count == 0) InstalledLangsList.Items.Add("（未检测到可用语言包）");
        else foreach (string lang in installed) InstalledLangsList.Items.Add(lang);
        UpdateWindowsOcrLanguageWarning();
    }

    private void UpdateWindowsOcrLanguageWarning()
    {
        string? warning = host.GetWindowsOcrLanguageCoverage().SettingsWarning;
        WindowsOcrLangWarningText.Text = warning ?? "";
        WindowsOcrLangWarningText.Visibility = string.IsNullOrWhiteSpace(warning) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RefreshWindowsOcrLanguages_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            host.RefreshWindowsOcrLanguages();
            RefreshWindowsOcrLanguages();
        }
        catch (Exception)
        {
            ShowFeedback($"无法刷新 Windows OCR 语言包", isError: true);
        }
    }

    private void MoveLangUp_Click(object sender, RoutedEventArgs e)
    {
        int idx = PriorityLangsList.SelectedIndex;
        if (idx <= 0) return;
        object item = PriorityLangsList.Items[idx]!;
        PriorityLangsList.Items.RemoveAt(idx);
        PriorityLangsList.Items.Insert(idx - 1, item);
        PriorityLangsList.SelectedIndex = idx - 1;
    }

    private void MoveLangDown_Click(object sender, RoutedEventArgs e)
    {
        int idx = PriorityLangsList.SelectedIndex;
        if (idx < 0 || idx >= PriorityLangsList.Items.Count - 1) return;
        object item = PriorityLangsList.Items[idx]!;
        PriorityLangsList.Items.RemoveAt(idx);
        PriorityLangsList.Items.Insert(idx + 1, item);
        PriorityLangsList.SelectedIndex = idx + 1;
    }

    private void ApplyLangPriority_Click(object sender, RoutedEventArgs e)
    {
        var list = PriorityLangsList.Items.Cast<object>().Select(x => x.ToString()!).ToImmutableArray();
        if (list.Length > 0) TryApplyConfig(host.Config with { OcrLanguagePriority = list }, "Windows OCR 语言优先级已更新", Section.Ocr);
    }

    private void RefreshGlossary()
    {
        allGlossary = host.GetGlossaryEntries();
        GlossaryHeaderText.Text = $"OW 术语词典（{allGlossary.Count} 条 · 热更新即时生效）";
        ApplyGlossaryFilter();
    }

    private void GlossarySearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (glossarySearch == null) return;
        glossarySearch.Stop();
        glossarySearch.Start();
    }

    private void ApplyGlossaryFilter()
    {
        glossarySearch.Stop();
        string q = GlossarySearchBox.Text.Trim();
        var selected = GlossaryGrid.SelectedItem;
        GlossaryGrid.ItemsSource = q.Length == 0 ? allGlossary :
            allGlossary.Where(entry => entry.Source.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                entry.Translation.Contains(q, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (selected != null && GlossaryGrid.Items.Contains(selected)) GlossaryGrid.SelectedItem = selected;
    }

    private void GlossaryGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (GlossaryGrid.SelectedItem is not GlossaryEntry entry) return;
        GlossarySourceBox.Text = entry.Source;
        GlossaryTargetBox.Text = entry.Translation;
        GlossaryProtectInlineCheck.IsChecked = entry.ProtectInline;
        SelectTag(GlossarySrcLangCombo, entry.SourceLang.ToString());
        SelectTag(GlossaryDstLangCombo, entry.TargetLang.ToString());
    }

    private void SaveGlossaryEntry_Click(object sender, RoutedEventArgs e)
    {
        string src = GlossarySourceBox.Text.Trim();
        string dst = GlossaryTargetBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(src) || string.IsNullOrWhiteSpace(dst))
        { ShowFeedback("请填写完整的原文术语和目标译文", isError: true); return; }
        if (!Enum.TryParse<DetectedLanguage>(GetSelectedTag(GlossarySrcLangCombo), out var srcLang) ||
            !Enum.TryParse<DetectedLanguage>(GetSelectedTag(GlossaryDstLangCombo), out var dstLang) || srcLang == dstLang)
        { ShowFeedback("请选择两种不同的原文与目标语言", isError: true); return; }
        RunGlossaryOperation(() =>
        {
            host.UpsertGlossaryEntry(new GlossaryEntry(src, dst, srcLang, dstLang, GlossaryProtectInlineCheck.IsChecked == true));
            return "词条已保存并生效。";
        });
    }

    private void DeleteGlossaryEntry_Click(object sender, RoutedEventArgs e)
    {
        if (GlossaryGrid.SelectedItem is not GlossaryEntry entry)
        { ShowFeedback("请先选中要删除的词条", isError: true); return; }
        try
        {
            if (!host.RemoveGlossaryEntry(entry.Source, entry.SourceLang, entry.TargetLang))
            { ShowFeedback("未找到要删除的词条", isError: true); return; }
        }
        catch (Exception ex) when (ex is ArgumentException or System.IO.IOException or UnauthorizedAccessException)
        { ShowFeedback($"词条删除失败", isError: true); return; }
        RefreshGlossary();
        ShowFeedback($"已删除词条「{entry.Source}」");
    }

    private void ImportGlossary_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "JSON 词典 (*.json)|*.json" };
        if (dialog.ShowDialog(this) != true) return;
        var choice = MessageBox.Show(this, "若文件为改动补丁，是否同时删除补丁列出的内置词条（含本地覆盖）？选「否」仅合并新增与修改。旧版数组不会删除词条。",
            "导入词典", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.No);
        if (choice == MessageBoxResult.Yes)
            RunGlossaryOperation(() => $"已应用 {host.ImportGlossary(dialog.FileName, true)} 项改动。");
        else if (choice == MessageBoxResult.No) ImportGlossaryFile(dialog.FileName);
    }

    internal void ImportGlossaryFile(string path) =>
        RunGlossaryOperation(() => $"已合并 {host.ImportGlossary(path)} 条词条。");

    private void ExportGlossary_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "JSON 词典 (*.json)|*.json", DefaultExt = ".json", FileName = "OWTranslator-glossary.json"
        };
        if (dialog.ShowDialog(this) != true) return;
        bool changesOnly = ((Button)sender).Tag is "Changes";
        RunGlossaryOperation(() => $"已导出 {host.ExportGlossary(dialog.FileName, changesOnly)} 条词条。");
    }

    private void RestoreGlossary_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "恢复内置词典会移除自定义和改写词条。确定继续？", "恢复内置词典",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        RunGlossaryOperation(() => { host.RestoreGlossary(); return "已恢复内置词典。"; });
    }

    private void RestoreGlossaryEntry_Click(object sender, RoutedEventArgs e)
    {
        if (GlossaryGrid.SelectedItem is not GlossaryEntry entry || !host.GetGlossaryEntries().Contains(entry))
        {
            ShowFeedback("请先选中要还原的词条。", isError: true);
            return;
        }
        RunGlossaryOperation(() => host.RestoreGlossaryEntry(entry) ? "已还原所选内置词条。" : "所选词条为自定义项。");
    }

    private void RunGlossaryOperation(Func<string> operation)
    {
        try
        {
            string feedback = operation();
            RefreshGlossary();
            ShowFeedback(feedback);
        }
        catch (OwTranslator.Core.Storage.ManagedExportPathException)
        {
            ShowFeedback("不能导出到应用管理的配置或词典文件，请改选其他路径。", isError: true);
        }
        catch (Exception error) when (error is InvalidDataException or JsonException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShowFeedback("词典操作失败。请检查文件权限、2 MiB 上限和词条格式。", isError: true);
        }
    }

    // ==================== HELPERS & ANIMATED TOAST ====================

    private bool TryApplyConfig(AppConfig next, string? successMsg, Section sections = 0) =>
        settings.TryApplyConfig(next, successMsg, sections);

    internal void ShowFeedback(string message, bool isError = false)
    {
        if (isExiting) return;
        toastTimer.Stop();
        ToastDot.Fill = isError ? StatusRedBrush : StatusGreenBrush;
        FeedbackBannerText.Text = message;
        FeedbackToast.Visibility = Visibility.Visible;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        FeedbackToast.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        ToastSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-10, 0, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });
        toastTimer.Start();
    }

    private void HideToastAnimated()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease };
        fade.Completed += (_, _) =>
        {
            if (FeedbackToast.Opacity <= 0.01)
            {
                FeedbackToast.Visibility = Visibility.Collapsed;
                FeedbackBannerText.Text = "";
            }
        };
        FeedbackToast.BeginAnimation(OpacityProperty, fade);
        ToastSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, -8, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
    }

    internal static void SelectTag(ComboBox combo, string tag)
    {
        foreach (ComboBoxItem item in combo.Items)
        {
            if (string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                return;
            }
        }
    }

    private static string GetSelectedTag(ComboBox combo) =>
        (combo.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
}
