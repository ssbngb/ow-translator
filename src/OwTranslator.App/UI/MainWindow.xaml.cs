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
    private readonly Func<bool, bool, Action> applyStartupRegistration;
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
    private bool testingConnectivity;
    private bool pulseRunning;
    private string? pendingSuggestedName;
    private IReadOnlyList<GlossaryEntry> allGlossary = [];

    private readonly bool startMinimized;
    private bool startupComplete;

    public MainWindow(AppRuntimeHost host, bool startMinimized = false)
        : this(host, startMinimized, StartupRegistration.Apply) { }

    internal MainWindow(AppRuntimeHost host, bool startMinimized, Func<bool, bool, Action> applyStartupRegistration)
    {
        this.applyStartupRegistration = applyStartupRegistration;
        this.host = host;
        this.startMinimized = startMinimized;
        InitializeComponent();
        if (host.Config.HasAcceptedPrivacyNotice && (startMinimized || host.Config.StartMinimizedToTray))
        {
            ShowInTaskbar = false;
            WindowState = WindowState.Minimized;
        }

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

        replyBarWindow = new ReplyBarWindow(host, () =>
            overlayWindow.ComputeLayout(replyHeight: width => ReplyBarWindow.HeightFor(host.Config, width)).ReplyBar);

        tray = new TrayIconService(
            onShowMain: () => QueueUi(RestoreFromTray),
            onTogglePause: () => QueueUi(() => { if (host.Config.HasAcceptedPrivacyNotice) TogglePauseAction(); }),
            onToggleOverlay: () => QueueUi(() => { if (host.Config.HasAcceptedPrivacyNotice) ToggleOverlayAction(); }),
            onOpenReply: () => QueueUi(() => { if (host.Config.HasAcceptedPrivacyNotice) OpenReplyAction(); }),
            onExit: () => QueueUi(ExitApplication));

        host.StatusSnapshotChanged += OnStatusChanged;
        host.VisibleLinesChanged += OnVisibleLinesChanged;
        host.HistoryChanged += OnHistoryChanged;
        host.ReplyBar.StateChanged += OnReplyChanged;
        host.SuggestedDisplayNameChanged += OnSuggestedDisplayNameChanged;

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        Closing += OnWindowClosing;

        LoadConfigIntoControls(host.Config);
        LoadExperienceControls(host.Config);
        RefreshHotkeySummary();
        RefreshGlossary();
        RefreshWindowsOcrLanguages();
        ApplyStatus(host.Status);
    }

    private void OnStatusChanged(RuntimeStatusSnapshot status) => QueueUi(() => ApplyStatus(status));
    private void OnVisibleLinesChanged(IReadOnlyList<ChatMessage> lines) => QueueUi(() => overlayWindow.UpdateMessages(lines));
    private void OnSuggestedDisplayNameChanged(string name) => QueueUi(() => ShowSuggestedName(name));
    private void OnHistoryChanged() => QueueUi(RefreshHistory);
    private void OnReplyChanged(ReplyBarSnapshot snapshot)
    {
        if (snapshot.State != ReplyBarState.CopiedToast || string.IsNullOrWhiteSpace(snapshot.LastTranslation)) return;
        QueueUi(() =>
        {
            if (IsVisible) ShowFeedback($"已复制：{ReplySummary(snapshot.LastTranslation)}");
        });
    }

    private static string ReplySummary(string text)
    {
        string singleLine = text.Replace('\r', ' ').Replace('\n', ' ');
        return singleLine.Length <= 72 ? singleLine : singleLine[..(char.IsHighSurrogate(singleLine[71]) ? 71 : 72)] + "…";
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
            HotkeyStatusText.Foreground = new SolidColorBrush(Color.FromRgb(255, 214, 10));
        }
        RefreshHotkeySummary();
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
                tray.ShowBalloon("OW Translator 已最小化到托盘", $"{HotkeySummaryText.Text}。双击托盘图标可重新打开。");
            }
            return;
        }

        toastTimer.Stop();
        overlayAutoSaveTimer.Stop();
        host.StatusSnapshotChanged -= OnStatusChanged;
        host.VisibleLinesChanged -= OnVisibleLinesChanged;
        host.HistoryChanged -= OnHistoryChanged;
        host.ReplyBar.StateChanged -= OnReplyChanged;
        HistoryList.ItemsSource = null;
        host.SuggestedDisplayNameChanged -= OnSuggestedDisplayNameChanged;
        hwndSource?.RemoveHook(WndProc);
        hotkeys?.Dispose();
        tray.Dispose();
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
        PageHistory.Visibility = Visibility.Collapsed;
        HistoryList.ItemsSource = null;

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
        else if (NavHistory.IsChecked == true)
        {
            PageHistory.Visibility = Visibility.Visible;
            RefreshHistory();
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
            DashPosRightRadio.IsChecked = cfg.OverlayPosition == OverlayPosition.Right;
            DashPosLeftRadio.IsChecked = cfg.OverlayPosition == OverlayPosition.Left;
            SetPosAboveRadio.IsChecked = cfg.OverlayPosition == OverlayPosition.Above;
            SetPosBelowRadio.IsChecked = cfg.OverlayPosition == OverlayPosition.Below;
            SetPosRightRadio.IsChecked = cfg.OverlayPosition == OverlayPosition.Right;
            SetPosLeftRadio.IsChecked = cfg.OverlayPosition == OverlayPosition.Left;
            ShowOriginalCheck.IsChecked = cfg.ShowOriginalInOverlay;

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
            ApiKeyLabel.Text = SavedKeyLabel(cfg);
            DisableThinkingCheck.IsChecked = cfg.DisableDeepSeekThinking;
            AiTimeoutBox.Text = cfg.AiTimeoutMs.ToString(CultureInfo.InvariantCulture);
            EnableAiContextCheck.IsChecked = cfg.EnableAiContext;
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
        DockPauseBtn.Content = needsCalibration ? "需重新框选 F6" : paused ? "继续 F7" : "暂停 F7";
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
                CaptureStatus.ClientSizeChanged => "游戏分辨率已变化，请按 F6 重新框选聊天区域。",
                CaptureStatus.DisplayChanged => "显示器配置已变化，请按 F6 重新确认选区。",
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
                ? "演示模式实时巡检中 · 悬浮窗严格零遮挡 · 按 F5 快速回话"
                : "已锁定 Overwatch.exe 客户区 · 按 F5 安全回话，按 F7 暂停",
            MonitoringState.WaitingForGame => "未检测到守望先锋窗口（无游戏调试可在右侧切「演示模式」）。",
            MonitoringState.WaitingForSelection => "点击底栏「框选 F6」标定聊天区域即可开始翻译。",
            MonitoringState.Paused => "按 F7 即可恢复监控，已有聊天历史不会重复翻译。",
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
            TileCaptureSub.Text = "按 F6 框选游戏聊天区域";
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

    private bool IsHotkeyRecorder(TextBox box) =>
        box == HkReplyBox || box == HkCalibrateBox || box == HkPauseBox || box == HkOverlayBox;

    internal string TrayTooltip => tray.Tooltip;

    private void RefreshHotkeySummary()
    {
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
                ShowFeedback("请先按 F6 或点击底栏「框选 F6」标定聊天区域。", isError: true);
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
            ShowFeedback("请按 F6 重新框选聊天区域");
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
        HistorySearchBox.Clear();
        RefreshHistory();
        ShowFeedback("已清空历史记录与悬浮窗");
    }

    private sealed record HistoryRow(TranslationHistoryEntry Entry, string Heading, Brush ChannelBrush);

    private void HistoryFilter_Changed(object sender, RoutedEventArgs e) => RefreshHistory();

    private void RefreshHistory()
    {
        if (HistoryList == null || HistorySearchBox == null || HistoryChannelCombo == null ||
            PageHistory.Visibility != Visibility.Visible) return;
        string query = HistorySearchBox.Text.Trim();
        bool filterChannel = Enum.TryParse(GetSelectedTag(HistoryChannelCombo), out ChatChannel channel);
        var selected = (HistoryList.SelectedItem as HistoryRow)?.Entry;
        var rows = host.History.Reverse().Where(entry =>
            (!filterChannel || entry.Message.Channel == channel) &&
            (query.Length == 0 || entry.Message.Body.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                entry.Message.TranslatedText?.Contains(query, StringComparison.OrdinalIgnoreCase) == true ||
                entry.Message.SenderName?.Contains(query, StringComparison.OrdinalIgnoreCase) == true))
            .Select(entry => new HistoryRow(entry,
                $"{entry.ObservedAt:HH:mm:ss}  {ChannelLabel(entry.Message.Channel)}  {entry.Message.SenderName ?? "未知发送者"}",
                TranslationOverlayWindow.GetChannelBrushes(entry.Message.Channel).Channel)).ToArray();
        HistoryList.ItemsSource = rows;
        if (selected != null) HistoryList.SelectedItem = rows.FirstOrDefault(row => row.Entry == selected);
    }

    private static string ChannelLabel(ChatChannel channel) => channel switch
    {
        ChatChannel.Team => "队伍", ChatChannel.All => "全局", ChatChannel.Group => "小队",
        ChatChannel.Whisper => "私聊", ChatChannel.SystemAlert => "系统", _ => "未知频道"
    };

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
        TryApplyConfig(host.Config with { OverlayPosition = pos }, "已更新悬浮窗首选位置");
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
                SandboxResultText.Text = $"仅本地处理：{res.Parsed.Body}";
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
        UpdateTranslationSectionsVisibility(SelectedTranslationMode, animate: true);
    }

    private void PresetDeepSeek_Click(object sender, RoutedEventArgs e)
    {
        AiBaseUrlBox.Text = AppConfig.DefaultApiBaseUrl;
        AiModelBox.Text = AppConfig.DefaultAiModel;
        DisableThinkingCheck.IsChecked = true;
        ModeAiRadio.IsChecked = true;
        ShowFeedback("已填入 DeepSeek 预设");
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

    private static string SavedKeyLabel(AppConfig config) =>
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
        testingConnectivity = true;
        TestConnectivityBtn.IsEnabled = false;
        ConnectivityResultText.Foreground = new SolidColorBrush(Color.FromRgb(100, 210, 255));
        ConnectivityResultText.Text = "探测主通道中…";
        var sw = Stopwatch.StartNew();
        try
        {
            bool ok = await host.TestDraftConnectivityAsync(next);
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
            testingConnectivity = false;
            if (!isExiting) TestConnectivityBtn.IsEnabled = CanTestConnectivity(SelectedTranslationMode);
        }
    }

    private bool CanTestConnectivity(TranslationMode mode) =>
        !testingConnectivity && mode != TranslationMode.LocalOnly &&
        (mode != TranslationMode.Ai || !host.Config.HasUnreadableApiBaseUrl);

    private TranslationMode SelectedTranslationMode => ModeAiRadio.IsChecked == true ? TranslationMode.Ai
        : ModeLocalRadio.IsChecked == true ? TranslationMode.LocalOnly : TranslationMode.Free;

    private AppConfig? BuildTranslationConfig(bool confirmEndpoint, out string? error, Func<MessageBoxResult>? confirmKey = null)
    {
        error = null;
        var mode = SelectedTranslationMode;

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
        if (!int.TryParse(AiTimeoutBox.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int timeout) ||
            timeout is < AppConfig.MinAiTimeoutMs or > AppConfig.MaxAiTimeoutMs)
        {
            error = "AI 超时须为 1500–8000 毫秒。";
            return null;
        }
        string key = AiApiKeyBox.Password.Trim();
        bool changesKey = clearApiKeyRequested || key.Length != 0;
        if (changesKey)
            config = config.WithApiKey(key);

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
            AiTimeoutMs = timeout,
            EnableAiContext = EnableAiContextCheck.IsChecked == true,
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
            DashPosRightRadio.IsChecked = live.OverlayPosition == OverlayPosition.Right;
            DashPosLeftRadio.IsChecked = live.OverlayPosition == OverlayPosition.Left;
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
        overlayAutoSaveTimer.Stop();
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
            TryApplyConfig(next, message);
            RefreshHotkeySummary();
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
        RefreshHotkeySummary();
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
        { ShowFeedback($"词条删除失败：{ex.Message}", isError: true); return; }
        RefreshGlossary();
        ShowFeedback($"已删除词条「{entry.Source}」");
    }

    private void ImportGlossary_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "JSON 词典 (*.json)|*.json" };
        if (dialog.ShowDialog(this) != true) return;
        ImportGlossaryFile(dialog.FileName);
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
            if (FeedbackToast.Opacity <= 0.01)
            {
                FeedbackToast.Visibility = Visibility.Collapsed;
                FeedbackBannerText.Text = "";
            }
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
