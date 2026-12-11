using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using OwTranslator.App.Runtime;
using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using OwTranslator.Core.Translation;
using OwTranslator.Ocr.Capture;

namespace OwTranslator.App.UI;

public partial class MainWindow : Window
{
    private readonly AppRuntimeHost host;
    private readonly TranslationOverlayWindow overlayWindow;
    private readonly ReplyBarWindow replyBarWindow;
    private readonly TrayIconService tray;
    private readonly DispatcherTimer toastTimer;
    private readonly DispatcherTimer overlayAutoSaveTimer;
    private readonly ObservableCollection<GlossaryEntry> filteredGlossary = [];
    private GlobalHotkeyManager? hotkeys;
    private CalibrationOverlayWindow? calibration;
    private HwndSource? hwndSource;
    private volatile bool isExiting;
    private bool loadingControls;
    private bool shownTrayHint;
    private bool clearApiKeyRequested;
    private bool pulseRunning;
    private string? pendingSuggestedName;
    private IReadOnlyList<GlossaryEntry> allGlossary = [];

    public MainWindow(AppRuntimeHost host)
    {
        this.host = host;
        InitializeComponent();

        GlossaryGrid.ItemsSource = filteredGlossary;

        toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.2) };
        toastTimer.Tick += (_, _) =>
        {
            toastTimer.Stop();
            HideToastAnimated();
        };

        overlayAutoSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        overlayAutoSaveTimer.Tick += (_, _) =>
        {
            overlayAutoSaveTimer.Stop();
            CommitLiveOverlayAppearance();
        };

        overlayWindow = new TranslationOverlayWindow(
            hwnd => host.SetOverlayHwnd(hwnd),
            suspended => QueueUi(() =>
            {
                NoSpaceWarningBanner.Visibility = suspended ? Visibility.Visible : Visibility.Collapsed;
            }));

        replyBarWindow = new ReplyBarWindow(host, () => overlayWindow.ComputeLayout().ReplyBar);

        tray = new TrayIconService(
            onShowMain: () => QueueUi(RestoreFromTray),
            onTogglePause: () => QueueUi(() => { if (host.Config.HasAcceptedPrivacyNotice) TogglePauseAction(); }),
            onToggleOverlay: () => QueueUi(() => { if (host.Config.HasAcceptedPrivacyNotice) ToggleOverlayAction(); }),
            onOpenReply: () => QueueUi(() => { if (host.Config.HasAcceptedPrivacyNotice) OpenReplyAction(); }),
            onExit: () => QueueUi(ExitApplication));

        host.StatusSnapshotChanged += OnStatusChanged;
        host.VisibleLinesChanged += OnVisibleLinesChanged;
        host.SuggestedDisplayNameChanged += OnSuggestedDisplayNameChanged;

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        Closing += OnWindowClosing;

        LoadConfigIntoControls(host.Config);
        RefreshGlossary();
        RefreshWindowsOcrLanguages();
        ApplyStatus(host.Status);
    }

    private void OnStatusChanged(RuntimeStatusSnapshot status) => QueueUi(() => ApplyStatus(status));
    private void OnVisibleLinesChanged(IReadOnlyList<ChatMessage> lines) => QueueUi(() => overlayWindow.UpdateMessages(lines));
    private void OnSuggestedDisplayNameChanged(string name) => QueueUi(() => ShowSuggestedName(name));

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
            HotkeyStatusText.Foreground = new SolidColorBrush(Color.FromRgb(255, 214, 10));
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        AnimatePageEnter(PageDashboardBody, PageDashboardSlide);

        if (!host.Config.HasAcceptedPrivacyNotice)
        {
            var notice = new PrivacyNoticeWindow { Owner = this };
            if (HandlePrivacyDecision(notice.ShowDialog()) && notice.ShouldLaunchCalibration)
                LaunchCalibration();
        }
        else if (HasActiveSelection(host.Config))
        {
            host.StartMonitoring();
        }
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
        if (msg == GlobalHotkeyManager.WmHotkey && !isExiting && host.Config.HasAcceptedPrivacyNotice &&
            hotkeys != null && hotkeys.TryGetAction(wParam, out var action))
        {
            handled = true;
            switch (action)
            {
                case HotkeyAction.Reply: OpenReplyAction(); break;
                case HotkeyAction.Calibrate: LaunchCalibration(); break;
                case HotkeyAction.Pause: TogglePauseAction(); break;
                case HotkeyAction.ToggleOverlay: ToggleOverlayAction(); break;
            }
        }
        else if (msg == Win32WindowStyles.WmDisplayChange)
        {
            host.NotifyDisplayChanged();
            overlayWindow.UpdateCaptureRect(host.CurrentCaptureRect, displayChanged: true);
            replyBarWindow.RefreshLayout();
        }
        return 0;
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (overlayAutoSaveTimer.IsEnabled)
        {
            overlayAutoSaveTimer.Stop();
            CommitLiveOverlayAppearance();
        }

        if (!isExiting)
        {
            e.Cancel = true;
            Hide();
            if (!shownTrayHint)
            {
                shownTrayHint = true;
                tray.ShowBalloon("OW Translator 已最小化到托盘", "快捷键 F6–F9 持续生效，双击托盘图标可重新打开。");
            }
            return;
        }

        toastTimer.Stop();
        overlayAutoSaveTimer.Stop();
        host.StatusSnapshotChanged -= OnStatusChanged;
        host.VisibleLinesChanged -= OnVisibleLinesChanged;
        host.SuggestedDisplayNameChanged -= OnSuggestedDisplayNameChanged;
        hwndSource?.RemoveHook(WndProc);
        hotkeys?.Dispose();
        tray.Dispose();
        overlayWindow.Close();
        calibration?.Close();
        replyBarWindow.Close();
    }

    private void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    internal void ExitApplication()
    {
        if (isExiting) return;
        isExiting = true;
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

        if (NavDashboard.IsChecked == true)
        {
            PageDashboard.Visibility = Visibility.Visible;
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

    private void LoadConfigIntoControls(AppConfig cfg)
    {
        loadingControls = true;
        try
        {
            DashPosAboveRadio.IsChecked = cfg.OverlayPosition == OverlayPosition.Above;
            DashPosBelowRadio.IsChecked = cfg.OverlayPosition == OverlayPosition.Below;
            SetPosAboveRadio.IsChecked = cfg.OverlayPosition == OverlayPosition.Above;
            SetPosBelowRadio.IsChecked = cfg.OverlayPosition == OverlayPosition.Below;

            DashGameModeRadio.IsChecked = !cfg.DemoMode;
            DashDemoModeRadio.IsChecked = cfg.DemoMode;

            ThemeDarkRadio.IsChecked = cfg.Theme == AppTheme.Dark;
            ThemeLightRadio.IsChecked = cfg.Theme == AppTheme.Light;

            ModeFreeRadio.IsChecked = cfg.TranslationMode == TranslationMode.Free;
            ModeAiRadio.IsChecked = cfg.TranslationMode == TranslationMode.Ai;
            ModeLocalRadio.IsChecked = cfg.TranslationMode == TranslationMode.LocalOnly;
            UpdateTranslationSectionsVisibility(cfg.TranslationMode, animate: false);

            AiBaseUrlBox.Text = cfg.HasUnreadableApiBaseUrl ? "" : cfg.ApiBaseUrl;
            AiModelBox.Text = cfg.Model;
            AiApiKeyBox.Password = "";
            clearApiKeyRequested = false;
            ApiKeyLabel.Text = cfg.HasUnreadableApiKey ? "API Key（无法解密 · 可替换或清除）"
                : string.IsNullOrWhiteSpace(cfg.ApiKey)
                ? "API Key（DPAPI 加密保存 · 未设置）"
                : "API Key（已加密保存 ✓ · 留空保持不变）";
            DisableThinkingCheck.IsChecked = cfg.DisableDeepSeekThinking;
            AllowAiFallbackCheck.IsChecked = cfg.AllowAiFallback;
            EnableGoogleCheck.IsChecked = cfg.EnableGoogleFallback;

            SelectTag(ProxyModeCombo, cfg.Proxy.Mode.ToString());
            ProxyAddressBox.Text = cfg.Proxy.Address?.ToString() ?? "";
            ProxyAddressBox.IsEnabled = cfg.Proxy.Mode is ProxyMode.Http or ProxyMode.Socks5;

            MaxLinesBox.Text = cfg.MaxVisibleLines.ToString(CultureInfo.InvariantCulture);
            OverlayGapBox.Text = cfg.OverlayGapDip.ToString("0.#", CultureInfo.InvariantCulture);
            WidthFitRadio.IsChecked = cfg.OverlayCompactWidth;
            WidthFixedRadio.IsChecked = !cfg.OverlayCompactWidth;
            OverlayWidthSlider.Value = Math.Clamp(cfg.OverlayMaxWidthDip, 180, 720);
            FontSizeSlider.Value = Math.Clamp(cfg.FontSizeDip, 12, 26);
            OpacitySlider.Value = Math.Clamp(cfg.OverlayOpacity, 0.3, 1.0);
            IdleFadeBox.Text = cfg.IdleFadeSeconds.ToString(CultureInfo.InvariantCulture);
            UpdateSliderLabels();

            HkReplyBox.Text = cfg.Hotkeys.Reply;
            HkCalibrateBox.Text = cfg.Hotkeys.Calibrate;
            HkPauseBox.Text = cfg.Hotkeys.Pause;
            HkOverlayBox.Text = cfg.Hotkeys.ToggleOverlay;

            FilterTeamCheck.IsChecked = cfg.Filters.EnableTeam;
            FilterAllCheck.IsChecked = cfg.Filters.EnableAll;
            FilterGroupCheck.IsChecked = cfg.Filters.EnableGroup;
            FilterWhisperCheck.IsChecked = cfg.Filters.EnableWhisper;
            FilterSystemCheck.IsChecked = cfg.Filters.EnableSystemFilter;
            FilterSelfEchoCheck.IsChecked = cfg.Filters.EnableSelfEchoFilter;
            DisplayNameBox.Text = cfg.Filters.DisplayName ?? "";

            SelectTag(OcrModeCombo, cfg.OcrEngineMode.ToString());

            PriorityLangsList.Items.Clear();
            foreach (string lang in cfg.OcrLanguagePriority) PriorityLangsList.Items.Add(lang);

            UpdateDemoWarningBanner(cfg);
            string? recovery = host.StartupRecoveryNotice;
            RecoveryNoticeText.Text = recovery ?? "";
            RecoveryNoticeBanner.Visibility = recovery != null ? Visibility.Visible : Visibility.Collapsed;
            UpdateCaptureTile(cfg, host.CurrentCaptureRect);
            overlayWindow.UpdateConfig(cfg);
        }
        finally
        {
            loadingControls = false;
        }
    }

    private void UpdateTranslationSectionsVisibility(TranslationMode mode, bool animate)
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
        DockPauseBtn.Content = needsCalibration ? "需重新框选 F7" : paused ? "继续 F8" : "暂停 F8";
        DockPauseBtn.IsEnabled = status.MonitoringState != MonitoringState.Calibrating;

        var (dockTitle, heroHeadline, color) = status.MonitoringState switch
        {
            MonitoringState.Monitoring => ("实时监控中", "正在实时翻译", Color.FromRgb(48, 209, 88)),
            MonitoringState.Paused when needsCalibration => ("待重新框选", "请重新框选聊天区域", Color.FromRgb(255, 214, 10)),
            MonitoringState.Paused => ("已暂停监控", "监控已暂停", Color.FromRgb(255, 214, 10)),
            MonitoringState.Calibrating => ("框选区域中", "正在框选聊天区域", Color.FromRgb(100, 210, 255)),
            MonitoringState.WaitingForGame => ("等待游戏窗口", "等待 Overwatch.exe 启动", Color.FromRgb(155, 176, 201)),
            MonitoringState.WaitingForSelection => ("待框选区域", "请先框选聊天区域", Color.FromRgb(255, 94, 58)),
            MonitoringState.Blocked => ("抓屏暂缓中", "抓屏已自动暂缓", Color.FromRgb(255, 214, 10)),
            _ => ("未启动监控", "准备就绪", Color.FromRgb(120, 120, 128))
        };

        DockStatusTitle.Text = dockTitle;
        DockStatusDot.Fill = new SolidColorBrush(color);
        UpdatePulseAnimation(status.MonitoringState == MonitoringState.Monitoring);
        HeroStateHeadline.Text = heroHeadline;
        MonitorDetailText.Text = DescribeStatusDetail(status, cfg);

        string ocrName = status.ActiveOcr switch
        {
            OcrEngineMode.OneOcr => "OneOCR",
            OcrEngineMode.WindowsOcr => "Windows OCR",
            _ => "OCR 未就绪"
        };
        OcrActiveBackendText.Text = ocrName;
        OcrHealthStateText.Text = status.OcrState switch
        {
            OcrEngineState.Ready => "· 就绪",
            OcrEngineState.Recovering => "· 准备中",
            OcrEngineState.OcrEngineStalled => "· 卡死",
            OcrEngineState.OcrUnavailable => "· 不可用",
            _ => $"· {status.OcrState}"
        };
        OcrHealthStateText.Foreground = new SolidColorBrush(status.OcrState switch
        {
            OcrEngineState.Ready => Color.FromRgb(48, 209, 88),
            OcrEngineState.Recovering => Color.FromRgb(255, 214, 10),
            _ => Color.FromRgb(255, 69, 58)
        });
        OcrDiagnosticText.Text = string.IsNullOrWhiteSpace(status.OcrFailure)
            ? (status.ActiveOcr == OcrEngineMode.OneOcr ? "独立隔离进程运行" : "系统原生兜底")
            : status.OcrFailure;
        OcrRecoveryPanel.Visibility = status.OcrState is OcrEngineState.OcrEngineStalled or OcrEngineState.OcrUnavailable
            ? Visibility.Visible
            : Visibility.Collapsed;

        string modeLabel = status.TranslationMode switch
        {
            TranslationMode.Free => "免费直连 · Bing",
            TranslationMode.Ai => $"AI · {cfg.Model}",
            TranslationMode.LocalOnly => "纯本地词典",
            _ => status.TranslationMode.ToString()
        };
        TransModeSummaryText.Text = modeLabel;
        ProviderHealthSummaryText.Text = status.TranslationMode switch
        {
            TranslationMode.LocalOnly => "完全离线 · 零网络外发",
            TranslationMode.Ai => $"AI：{FormatProvider(status.Providers.Ai)} · Bing：{FormatProvider(status.Providers.Edge)}",
            _ => $"Bing：{FormatProvider(status.Providers.Edge)} · MyMemory：{FormatProvider(status.Providers.MyMemory)}"
        };

        string rectBrief = status.CaptureRect is { Width: > 0, Height: > 0 } r ? $"{r.Width}×{r.Height}" : "未选区";
        DockStatusSub.Text = $"{rectBrief} · {ocrName} · {modeLabel}";

        UpdateDemoWarningBanner(cfg);
        UpdateCaptureTile(cfg, status.CaptureRect);
        overlayWindow.UpdateCaptureRect(status.CaptureRect ?? FallbackRectFromConfig(cfg));
        replyBarWindow.QueueLayout();
        tray.UpdateLabels(paused && !needsCalibration, overlayWindow.IsUserVisible, dockTitle);
    }

    private static string DescribeStatusDetail(RuntimeStatusSnapshot status, AppConfig cfg)
    {
        if (status.PauseReason is { } reason)
        {
            return reason switch
            {
                CaptureStatus.ClientSizeChanged => "游戏分辨率已变化，请按 F7 重新框选聊天区域。",
                CaptureStatus.DisplayChanged => "显示器配置已变化，请按 F7 重新确认选区。",
                CaptureStatus.GameMinimized => "游戏已最小化，恢复窗口后自动继续（历史已保留）。",
                CaptureStatus.InvalidSelection => "当前选区超出边界或尺寸限制，请重新框选。",
                CaptureStatus.ReplyBarIntersects => "回话条弹出期间已自动暂停抓屏。",
                CaptureStatus.ExternalForeground => "当前前台非游戏窗口，已低开销挂起（CPU < 0.5%）。",
                CaptureStatus.Occluded => "检测到其他窗口遮挡聊天区，本轮已自动跳过。",
                CaptureStatus.DesktopUnavailable => "桌面抓屏暂时不可用，恢复后会自动重试。",
                _ => $"暂缓原因：{reason}"
            };
        }

        return status.MonitoringState switch
        {
            MonitoringState.Monitoring => cfg.DemoMode
                ? "演示模式实时巡检中 · 悬浮窗严格零遮挡 · 按 F6 快速回话"
                : "已锁定 Overwatch.exe 客户区 · 按 F6 安全回话，按 F8 暂停",
            MonitoringState.WaitingForGame => "未检测到守望先锋窗口（无游戏调试可在右侧切「演示模式」）。",
            MonitoringState.WaitingForSelection => "点击底栏「框选 F7」标定聊天区域即可开始翻译。",
            MonitoringState.Paused => "按 F8 即可恢复监控，已有聊天历史不会重复翻译。",
            _ => "框选聊天区域后点击下方「启动监控」，即可自动翻译队友发言。"
        };
    }

    private static string FormatProvider(ProviderStatus status)
    {
        if (status.LastOutcome is { } outcome && outcome != ProviderOutcome.Succeeded)
            return outcome == ProviderOutcome.CoolingDown ? "冷却中" : "失败";
        if (status.LastTransport is { } diag)
            return diag.StatusCode is int code ? $"HTTP {code} ({diag.LatencyMs}ms)" : $"网络异常 ({diag.LatencyMs}ms)";
        return "待机";
    }

    private void UpdateDemoWarningBanner(AppConfig cfg) =>
        DemoWarningBanner.Visibility = cfg.DemoMode && cfg.TranslationMode != TranslationMode.LocalOnly
            ? Visibility.Visible
            : Visibility.Collapsed;

    private void UpdateCaptureTile(AppConfig cfg, PhysicalRect? liveRect)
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
            TileCaptureSub.Text = "按 F7 框选游戏聊天区域";
        }
    }

    private static PhysicalRect? FallbackRectFromConfig(AppConfig cfg) =>
        cfg.DemoMode && cfg.DemoCaptureRect is { Width: > 0, Height: > 0 } d
            ? new PhysicalRect(d.X, d.Y, d.Width, d.Height)
            : null;

    private static bool HasActiveSelection(AppConfig cfg) =>
        cfg.DemoMode ? cfg.DemoCaptureRect != null : cfg.CaptureAnchor != null;

    // ==================== QUICK & DOCK ACTIONS ====================

    private void QuickMonitorButton_Click(object sender, RoutedEventArgs e)
    {
        if (host.Status.MonitoringState == MonitoringState.Stopped)
        {
            if (!HasActiveSelection(host.Config))
            {
                ShowFeedback("请先按 F7 或点击底栏「框选 F7」标定聊天区域。", isError: true);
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
            ShowFeedback("请按 F7 重新框选聊天区域");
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
        ShowFeedback("已清空历史记录与悬浮窗");
    }

    private void DashPosRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (loadingControls) return;
        var pos = DashPosBelowRadio.IsChecked == true ? OverlayPosition.Below : OverlayPosition.Above;
        TryApplyConfig(host.Config with { OverlayPosition = pos }, pos == OverlayPosition.Above ? "悬浮窗已设为聊天框上方" : "悬浮窗已设为聊天框下方");
    }

    private void DashRunModeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (loadingControls) return;
        bool demo = DashDemoModeRadio.IsChecked == true;
        TryApplyConfig(host.Config with { DemoMode = demo }, demo ? "已切换至演示模式" : "已切换至游戏模式");
    }

    private void ThemeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (loadingControls) return;
        var theme = ThemeLightRadio.IsChecked == true ? AppTheme.Light : AppTheme.Dark;
        ThemeManager.Apply(theme);
        TryApplyConfig(host.Config with { Theme = theme }, theme == AppTheme.Light ? "已切换至明亮模式" : "已切换至深色模式");
    }

    private void ShowSuggestedName(string name)
    {
        pendingSuggestedName = name;
        SuggestedNameText.Text = $"检测到疑似本人的游戏显示名「{name}」，绑定后将精准屏蔽自身回话。";
        SuggestedNameBanner.Visibility = Visibility.Visible;
    }

    private void BindSuggestedName_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(pendingSuggestedName)) return;
        string name = pendingSuggestedName;
        pendingSuggestedName = null;
        SuggestedNameBanner.Visibility = Visibility.Collapsed;
        host.BindSuggestedDisplayName(name);
        LoadConfigIntoControls(host.Config);
        ShowFeedback($"已绑定显示名：{name}");
    }

    private void DismissSuggestedName_Click(object sender, RoutedEventArgs e)
    {
        pendingSuggestedName = null;
        SuggestedNameBanner.Visibility = Visibility.Collapsed;
    }

    private async void SandboxRunButton_Click(object sender, RoutedEventArgs e) => await RunSandboxAsync();

    private async void SandboxInputBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; await RunSandboxAsync(); }
    }

    private async Task RunSandboxAsync()
    {
        string input = SandboxInputBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(input)) return;

        SandboxRunButton.IsEnabled = false;
        bool isLight = ThemeManager.CurrentTheme == AppTheme.Light;
        SandboxAccentBar.Background = new SolidColorBrush(isLight ? Color.FromRgb(0, 122, 255) : Color.FromRgb(100, 210, 255));
        SandboxResultText.Foreground = (Brush)FindResource("TextSecondaryBrush");
        SandboxResultText.Text = "正在解析与试译…";
        try
        {
            var res = await host.SandboxTranslateAsync(input);
            if (isExiting) return;
            if (res.Parsed == null)
            {
                SandboxAccentBar.Background = new SolidColorBrush(isLight ? Color.FromRgb(230, 162, 0) : Color.FromRgb(255, 214, 10));
                SandboxResultText.Foreground = new SolidColorBrush(isLight ? Color.FromRgb(140, 88, 0) : Color.FromRgb(255, 230, 128));
                SandboxResultText.Text = "已按规则拦截（系统消息 / 语音轮盘 / 非有效聊天）。";
                return;
            }
            if (res.Parsed.Status == MessageStatus.SkippedLocal)
            {
                SandboxAccentBar.Background = new SolidColorBrush(Color.FromRgb(142, 142, 147));
                SandboxResultText.Foreground = (Brush)FindResource("TextSecondaryBrush");
                SandboxResultText.Text = $"SkippedLocal（中文或中文主体黑话，免外发）：{res.Parsed.Body}";
                return;
            }
            if (res.Translation is { } tr && !string.IsNullOrWhiteSpace(tr.Text))
            {
                SandboxAccentBar.Background = new SolidColorBrush(isLight ? Color.FromRgb(36, 138, 61) : Color.FromRgb(48, 209, 88));
                SandboxResultText.Foreground = (Brush)FindResource("TextPrimaryBrush");
                string senderLabel = string.IsNullOrWhiteSpace(res.Parsed.SenderName) ? "" : $"[{res.Parsed.SenderName}] ";
                SandboxResultText.Text = $"{senderLabel}{tr.Text}   ({tr.Provider} · {res.Parsed.SourceLang})";
            }
            else
            {
                SandboxAccentBar.Background = new SolidColorBrush(isLight ? Color.FromRgb(215, 0, 21) : Color.FromRgb(255, 69, 58));
                SandboxResultText.Foreground = new SolidColorBrush(isLight ? Color.FromRgb(196, 30, 30) : Color.FromRgb(255, 180, 174));
                SandboxResultText.Text = host.Config.TranslationMode == TranslationMode.LocalOnly
                    ? $"离线模式未命中本地词典：{res.Parsed.Body}"
                    : "未取得译文，请检查网络、代理或 API Key。";
            }
        }
        catch (Exception ex)
        {
            if (isExiting) return;
            SandboxAccentBar.Background = new SolidColorBrush(isLight ? Color.FromRgb(215, 0, 21) : Color.FromRgb(255, 69, 58));
            SandboxResultText.Foreground = new SolidColorBrush(isLight ? Color.FromRgb(196, 30, 30) : Color.FromRgb(255, 180, 174));
            SandboxResultText.Text = $"试译失败（{ex.GetType().Name}）。";
        }
        finally
        {
            if (!isExiting) SandboxRunButton.IsEnabled = true;
        }
    }

    // ==================== PAGE 2: TRANSLATION ====================

    private void TransModeRadio_Changed(object sender, RoutedEventArgs e)
    {
        if (loadingControls) return;
        var mode = ModeAiRadio.IsChecked == true ? TranslationMode.Ai
            : ModeLocalRadio.IsChecked == true ? TranslationMode.LocalOnly
            : TranslationMode.Free;
        UpdateTranslationSectionsVisibility(mode, animate: true);
    }

    private void PresetDeepSeek_Click(object sender, RoutedEventArgs e)
    {
        AiBaseUrlBox.Text = AppConfig.DefaultApiBaseUrl;
        AiModelBox.Text = "deepseek-flash";
        DisableThinkingCheck.IsChecked = true;
        ModeAiRadio.IsChecked = true;
        ShowFeedback("已填入 DeepSeek 预设（deepseek-flash）");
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

    private void ClearApiKeyButton_Click(object sender, RoutedEventArgs e)
    {
        AiApiKeyBox.Password = "";
        clearApiKeyRequested = true;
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
        return TryApplyConfig(next, "翻译与网络设置已保存并即时生效");
    }

    private async void TestConnectivityBtn_Click(object sender, RoutedEventArgs e)
    {
        var next = BuildTranslationConfig(confirmEndpoint: false, out string? error);
        if (next == null) { ShowFeedback(error ?? "请先修正配置错误", isError: true); return; }
        if (!CanTestConnectivity(next.TranslationMode)) return;
        if (!TryApplyConfig(next, null)) return;

        TestConnectivityBtn.IsEnabled = false;
        ConnectivityResultText.Foreground = new SolidColorBrush(Color.FromRgb(100, 210, 255));
        ConnectivityResultText.Text = "探测主通道中…";
        var sw = Stopwatch.StartNew();
        try
        {
            bool ok = await host.TestConnectivityAsync();
            if (isExiting) return;
            sw.Stop();
            ConnectivityResultText.Foreground = new SolidColorBrush(ok ? Color.FromRgb(48, 209, 88) : Color.FromRgb(255, 69, 58));
            ConnectivityResultText.Text = ok ? $"✓ 连通成功 ({sw.ElapsedMilliseconds} ms)" : $"✗ 探测失败 ({sw.ElapsedMilliseconds} ms)";
        }
        catch (Exception ex)
        {
            if (isExiting) return;
            sw.Stop();
            ConnectivityResultText.Foreground = new SolidColorBrush(Color.FromRgb(255, 69, 58));
            ConnectivityResultText.Text = $"连接失败（{ex.GetType().Name}）。";
        }
        finally
        {
            if (!isExiting) TestConnectivityBtn.IsEnabled = CanTestConnectivity(host.Config.TranslationMode);
        }
    }

    private bool CanTestConnectivity(TranslationMode mode) =>
        mode != TranslationMode.LocalOnly && (mode != TranslationMode.Ai || !host.Config.HasUnreadableApiBaseUrl);

    private AppConfig? BuildTranslationConfig(bool confirmEndpoint, out string? error, Func<MessageBoxResult>? confirmKey = null)
    {
        error = null;
        var mode = ModeAiRadio.IsChecked == true ? TranslationMode.Ai
            : ModeLocalRadio.IsChecked == true ? TranslationMode.LocalOnly
            : TranslationMode.Free;

        var proxyMode = GetSelectedTag(ProxyModeCombo) switch
        {
            "System" => ProxyMode.System,
            "Http" => ProxyMode.Http,
            "Socks5" => ProxyMode.Socks5,
            _ => ProxyMode.Direct
        };

        Uri? proxyUri = null;
        if (proxyMode is ProxyMode.Http or ProxyMode.Socks5 &&
            !Uri.TryCreate(ProxyAddressBox.Text.Trim(), UriKind.Absolute, out proxyUri))
        {
            error = "代理地址格式无效，请填写完整 URL（如 http://127.0.0.1:7890）";
            return null;
        }

        var config = host.Config;
        bool changesKey = clearApiKeyRequested || !string.IsNullOrEmpty(AiApiKeyBox.Password);
        if (changesKey)
            config = config.WithApiKey(clearApiKeyRequested ? "" : AiApiKeyBox.Password.Trim());

        string endpoint = AiBaseUrlBox.Text.Trim();
        if (!config.HasUnreadableApiBaseUrl)
            config = config.WithApiBaseUrl(endpoint);
        else if (confirmEndpoint && endpoint.Length != 0)
        {
            if (!changesKey && (!string.IsNullOrWhiteSpace(config.ApiKey) || config.HasUnreadableApiKey) &&
                OpenAiCompatibleTranslator.IsDefaultEndpoint(endpoint))
            {
                var answer = confirmKey?.Invoke() ?? MessageBox.Show(this,
                    "恢复默认 DeepSeek 端点时，是否保留此前保存的 API Key？\n是：保留。否：清除。取消：返回修改。",
                    "确认默认端点和 API Key", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
                if (answer == MessageBoxResult.Cancel)
                {
                    error = "已取消端点更改。";
                    return null;
                }
                if (answer == MessageBoxResult.No) config = config.WithApiKey("");
            }
            config = config.WithApiBaseUrl(endpoint);
        }

        return config with
        {
            TranslationMode = mode,
            Model = AiModelBox.Text.Trim(),
            DisableDeepSeekThinking = DisableThinkingCheck.IsChecked == true,
            AllowAiFallback = AllowAiFallbackCheck.IsChecked == true,
            EnableGoogleFallback = EnableGoogleCheck.IsChecked == true,
            Proxy = new ProxyConfig(proxyMode, proxyUri)
        };
    }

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
        }
        finally
        {
            loadingControls = prevLoading;
        }

        overlayAutoSaveTimer.Stop();
        overlayAutoSaveTimer.Start();
    }

    private AppConfig BuildLiveOverlayAppearanceConfig()
    {
        var cfg = host.Config;
        var pos = SetPosBelowRadio.IsChecked == true ? OverlayPosition.Below : OverlayPosition.Above;
        int maxLines = int.TryParse(MaxLinesBox.Text.Trim(), out int parsedLines) && parsedLines is >= 1 and <= 10
            ? parsedLines : cfg.MaxVisibleLines;
        double gap = double.TryParse(OverlayGapBox.Text.Trim(), CultureInfo.InvariantCulture, out double parsedGap) && parsedGap is >= 0 and <= 64
            ? parsedGap : cfg.OverlayGapDip;
        int fade = int.TryParse(IdleFadeBox.Text.Trim(), out int parsedFade) && parsedFade is >= 0 and <= 300
            ? parsedFade : cfg.IdleFadeSeconds;

        return cfg with
        {
            OverlayPosition = pos,
            MaxVisibleLines = maxLines,
            OverlayGapDip = gap,
            OverlayCompactWidth = WidthFitRadio.IsChecked != false,
            OverlayMaxWidthDip = Math.Round(OverlayWidthSlider.Value),
            FontSizeDip = Math.Round(FontSizeSlider.Value),
            OverlayOpacity = Math.Round(OpacitySlider.Value, 2),
            IdleFadeSeconds = fade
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
        catch
        {
            // Keep live preview responsive; explicit Save button will surface validation errors.
        }
    }

    private void UpdateSliderLabels()
    {
        if (FontSizeLabel == null || OpacityLabel == null || OverlayWidthLabel == null) return;
        string widthTitle = WidthFixedRadio?.IsChecked == true ? "背景条固定宽度" : "背景条最大宽度";
        OverlayWidthLabel.Text = $"{widthTitle}：{OverlayWidthSlider.Value:0} DIP";
        FontSizeLabel.Text = $"字号：{FontSizeSlider.Value:0} DIP";
        OpacityLabel.Text = $"背景不透明度：{OpacitySlider.Value * 100:0}%";
    }

    private void SaveOverlayFilterSettings_Click(object sender, RoutedEventArgs e)
    {
        overlayAutoSaveTimer.Stop();
        if (!int.TryParse(MaxLinesBox.Text.Trim(), out int maxLines) || maxLines is < 1 or > 10)
        { ShowFeedback("最大显示条数需在 1–10 之间", isError: true); return; }
        if (!double.TryParse(OverlayGapBox.Text.Trim(), CultureInfo.InvariantCulture, out double gap) || gap is < 0 or > 64)
        { ShowFeedback("间距需在 0–64 之间", isError: true); return; }
        if (!int.TryParse(IdleFadeBox.Text.Trim(), out int fade) || fade is < 0 or > 300)
        { ShowFeedback("淡出秒数需在 0–300 之间（0 为常驻）", isError: true); return; }

        var nextHotkeys = new HotkeySettings(HkReplyBox.Text.Trim(), HkCalibrateBox.Text.Trim(), HkPauseBox.Text.Trim(), HkOverlayBox.Text.Trim());
        var pos = SetPosBelowRadio.IsChecked == true ? OverlayPosition.Below : OverlayPosition.Above;
        var nextConfig = host.Config with
        {
            OverlayPosition = pos,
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
        overlayAutoSaveTimer.Stop();
        var defaults = new AppConfig();
        var nextConfig = host.Config with
        {
            OverlayPosition = defaults.OverlayPosition,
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
            TryApplyConfig(next, message);
            return;
        }

        bool attemptedWrite = false;
        bool applied = hotkeys.TryRebind(next.Hotkeys, () =>
        {
            attemptedWrite = true;
            return TryApplyConfig(next, null);
        }, out string? error);
        if (!applied && !attemptedWrite)
            TryApplyConfig(next with { Hotkeys = host.Config.Hotkeys }, null);

        HotkeyStatusText.Foreground = new SolidColorBrush(error == null
            ? Color.FromRgb(48, 209, 88) : Color.FromRgb(255, 69, 58));
        HotkeyStatusText.Text = error ?? $"✓ 已绑定：{next.Hotkeys.Reply} · {next.Hotkeys.Calibrate} · {next.Hotkeys.Pause} · {next.Hotkeys.ToggleOverlay}";
        ShowFeedback(error ?? message, isError: error != null);
    }

    // ==================== PAGE 4: GLOSSARY & OCR ====================

    private void OcrModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (loadingControls) return;
        var mode = GetSelectedTag(OcrModeCombo) switch
        {
            "OneOcr" => OcrEngineMode.OneOcr,
            "WindowsOcr" => OcrEngineMode.WindowsOcr,
            _ => OcrEngineMode.Auto
        };
        TryApplyConfig(host.Config with { OcrEngineMode = mode }, $"OCR 模式已切换为：{mode}");
    }

    private void RecoverSwitchOneOcr_Click(object sender, RoutedEventArgs e) =>
        TryApplyConfig(host.Config with { OcrEngineMode = OcrEngineMode.OneOcr }, "已切换至 OneOCR");

    private void RecoverSwitchWinOcr_Click(object sender, RoutedEventArgs e) =>
        TryApplyConfig(host.Config with { OcrEngineMode = OcrEngineMode.WindowsOcr }, "已切换至 Windows OCR");

    private async void RedetectOneOcrButton_Click(object sender, RoutedEventArgs e)
    {
        RedetectOneOcrBtn.IsEnabled = false;
        ShowFeedback("正在重新检测 OneOCR 运行时…");
        try
        {
            var state = await host.RedetectOneOcrAsync();
            ShowFeedback(state == OcrEngineState.Ready ? "OneOCR 隔离进程已就绪" : $"OneOCR 状态：{state}", isError: state != OcrEngineState.Ready);
        }
        catch (Exception ex)
        {
            ShowFeedback($"重新检测失败：{ex.Message}", isError: true);
        }
        finally
        {
            if (!isExiting) RedetectOneOcrBtn.IsEnabled = true;
        }
    }

    private void OpenWindowsLanguageSettings_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("ms-settings:regionlanguage") { UseShellExecute = true }); }
        catch (Exception ex) { ShowFeedback($"无法打开系统语言设置：{ex.Message}", isError: true); }
    }

    private void RefreshWindowsOcrLanguages()
    {
        InstalledLangsList.Items.Clear();
        var installed = host.GetInstalledWindowsOcrLanguages();
        if (installed.Count == 0) InstalledLangsList.Items.Add("（未检测到可用语言包）");
        else foreach (string lang in installed) InstalledLangsList.Items.Add(lang);
    }

    private void RefreshWindowsOcrLanguages_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            host.RefreshWindowsOcrLanguages();
            RefreshWindowsOcrLanguages();
        }
        catch (Exception ex)
        {
            ShowFeedback($"无法刷新 Windows OCR 语言包：{ex.Message}", isError: true);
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
        if (list.Length > 0) TryApplyConfig(host.Config with { OcrLanguagePriority = list }, "Windows OCR 语言优先级已更新");
    }

    private void RefreshGlossary()
    {
        allGlossary = host.GetGlossaryEntries();
        GlossaryHeaderText.Text = $"OW 术语词典（{allGlossary.Count} 条 · 热更新即时生效）";
        ApplyGlossaryFilter();
    }

    private void GlossarySearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyGlossaryFilter();

    private void ApplyGlossaryFilter()
    {
        string q = GlossarySearchBox.Text.Trim();
        filteredGlossary.Clear();
        foreach (var entry in allGlossary)
        {
            if (q.Length == 0 ||
                entry.Source.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                entry.Translation.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                filteredGlossary.Add(entry);
            }
        }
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
        try
        {
            host.UpsertGlossaryEntry(new GlossaryEntry(src, dst, srcLang, dstLang, GlossaryProtectInlineCheck.IsChecked == true));
        }
        catch (Exception ex) when (ex is ArgumentException or System.IO.IOException or UnauthorizedAccessException)
        { ShowFeedback($"词条保存失败：{ex.Message}", isError: true); return; }
        RefreshGlossary();
        ShowFeedback($"词条「{src} → {dst}」已热生效");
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
        { ShowFeedback($"词条删除失败：{ex.Message}", isError: true); return; }
        RefreshGlossary();
        ShowFeedback($"已删除词条「{entry.Source}」");
    }

    // ==================== HELPERS & ANIMATED TOAST ====================

    private bool TryApplyConfig(AppConfig next, string? successMsg)
    {
        try
        {
            host.UpdateConfig(next);
            LoadConfigIntoControls(host.Config);
            if (!string.IsNullOrWhiteSpace(successMsg)) ShowFeedback(successMsg);
            return true;
        }
        catch (Exception ex)
        {
            ShowFeedback($"保存配置失败（{ex.GetType().Name}）。", isError: true);
            LoadConfigIntoControls(host.Config);
            return false;
        }
    }

    private void ShowFeedback(string message, bool isError = false)
    {
        if (isExiting) return;
        toastTimer.Stop();
        ToastDot.Fill = new SolidColorBrush(isError ? Color.FromRgb(255, 69, 58) : Color.FromRgb(48, 209, 88));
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
            if (FeedbackToast.Opacity <= 0.01) FeedbackToast.Visibility = Visibility.Collapsed;
        };
        FeedbackToast.BeginAnimation(OpacityProperty, fade);
        ToastSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, -8, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
    }

    private static void SelectTag(ComboBox combo, string tag)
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
