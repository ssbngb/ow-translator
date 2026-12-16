using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using OwTranslator.App.Overlay;
using OwTranslator.App.Reply;
using OwTranslator.App.Runtime;
using OwTranslator.Core.Models;

namespace OwTranslator.App.UI;

public partial class ReplyBarWindow : Window
{
    public const double PreferredWidthDip = 504;
    public const double PreferredHeightDip = 104;
    private const double StackedStatusThresholdDip = 480;
    private readonly AppRuntimeHost host;
    private readonly Func<ReplyBarLayoutResult?> layoutProvider;
    private nint hwnd;
    private bool suppressingTextEvent;
    private bool isShowingIntersects;
    private volatile bool closed;
    private int layoutQueued;
    private bool enterHeld, composingText;
    private long displayedPendingSession = -1;
    private RadioButton? selectedLanguage;
    private const double CalloutColumnWidth = 108;
    private const int MaxCalloutRowsVisible = 4;
    private const double CalloutRowHeight = 29;

    private static int CalloutColumnsFor(double widthDip) =>
        Math.Clamp((int)((widthDip - 44) / CalloutColumnWidth), 1, 4);

    internal static double HeightFor(AppConfig config, double widthDip = PreferredWidthDip)
    {
        double baseHeight = PreferredHeightDip + (widthDip < StackedStatusThresholdDip ? 26 : 0);
        if (!config.ShowQuickCallouts || config.QuickCallouts.Length == 0) return baseHeight;
        int columns = CalloutColumnsFor(widthDip);
        int rows = (config.QuickCallouts.Length + columns - 1) / columns;
        return baseHeight + 6 + CalloutRowHeight * Math.Min(MaxCalloutRowsVisible, rows);
    }

    public ReplyBarWindow(AppRuntimeHost host, Func<ReplyBarLayoutResult?> layoutProvider)
    {
        this.host = host;
        this.layoutProvider = layoutProvider;
        InitializeComponent();
        TextCompositionManager.AddPreviewTextInputStartHandler(InputBox, (_, _) => composingText = true);
        TextCompositionManager.AddPreviewTextInputUpdateHandler(InputBox,
            (_, e) => composingText = !string.IsNullOrEmpty(e.TextComposition.CompositionText));
        TextCompositionManager.AddPreviewTextInputHandler(InputBox, (_, _) => composingText = false);
        InputBox.LostKeyboardFocus += (_, _) => composingText = false;
        InputBox.CommandBindings.Add(new CommandBinding(ApplicationCommands.Copy, BlockDirectClipboard, BlockDirectClipboard));
        InputBox.CommandBindings.Add(new CommandBinding(ApplicationCommands.Cut, BlockDirectClipboard, BlockDirectClipboard));

        SourceInitialized += (_, _) =>
        {
            hwnd = new WindowInteropHelper(this).Handle;
            Win32WindowStyles.ApplyTopmostToolWindowStyles(hwnd);
            HwndSource.FromHwnd(hwnd)?.AddHook(WindowMessage);
        };

        Deactivated += (_, _) =>
        {
            enterHeld = composingText = false;
            if (!closed && IsVisible && host.ReplyBar.Snapshot.IsVisible)
                host.ReplyBar.OnExternalDeactivate();
        };
        DpiChanged += (_, _) => QueueLayout();
        LocationChanged += (_, _) => QueueLayout();
        SizeChanged += (_, _) => QueueLayout();
        SystemParameters.StaticPropertyChanged += OnSystemParameterChanged;

        host.ReplyBar.StateChanged += OnStateChanged;
        Closing += (_, e) =>
        {
            if (!closed)
            {
                e.Cancel = true;
                host.ReplyBar.CancelByEsc();
                return;
            }
            host.ReplyBar.StateChanged -= OnStateChanged;
            SystemParameters.StaticPropertyChanged -= OnSystemParameterChanged;
            if (hwnd != 0) HwndSource.FromHwnd(hwnd)?.RemoveHook(WindowMessage);
        };
        Closed += (_, _) => host.SetReplyBarState(0, false, false);
    }

    internal void CloseForExit()
    {
        closed = true;
        Close();
    }

    private static void BlockDirectClipboard(object sender, RoutedEventArgs e) => e.Handled = true;

    private void OnStateChanged(ReplyBarSnapshot snapshot)
    {
        if (closed || Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (!closed && snapshot == host.ReplyBar.Snapshot) ApplySnapshot(snapshot);
        });
    }

    public void OpenBar()
    {
        if (!IsVisible) enterHeld = composingText = false;
        RefreshCallouts();
        nint previousHwnd = Win32WindowStyles.GetCurrentForegroundWindow();
        hwnd = new WindowInteropHelper(this).EnsureHandle();
        host.SetReplyBarState(hwnd, true, host.CurrentCaptureRect.HasValue);
        host.ReplyBar.Open(previousHwnd);

        if (!IsVisible) Show();
        RefreshLayout();
        Activate();
        Win32WindowStyles.TryActivateWindow(hwnd);
        if (Win32WindowStyles.GetCurrentForegroundWindow() == hwnd)
            host.ReplyBar.SetForegroundState(ForegroundState.ReplyBarForeground);
        PlayOpenAnimation();
        ApplySnapshot(host.ReplyBar.Snapshot);

        InputBox.Focus();
        InputBox.CaretIndex = InputBox.Text.Length;
    }

    private void OnSystemParameterChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.WorkArea)) QueueLayout();
    }

    private nint WindowMessage(nint handle, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int wmSettingChange = 0x001a, wmDisplayChange = 0x007e;
        if (message is wmSettingChange or wmDisplayChange) QueueLayout();
        return 0;
    }

    internal void QueueLayout()
    {
        if (closed || Dispatcher.HasShutdownStarted || Interlocked.Exchange(ref layoutQueued, 1) != 0) return;
        Dispatcher.BeginInvoke(() =>
        {
            Interlocked.Exchange(ref layoutQueued, 0);
            RefreshLayout();
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    internal void RefreshLayout()
    {
        if (closed || !IsVisible || !host.ReplyBar.Snapshot.IsVisible) return;
        var layout = layoutProvider();
        if (layout != null)
        {
            Width = layout.WorkAreaBoundsDip.Width;
            Height = layout.WorkAreaBoundsDip.Height;
            if (!Win32WindowStyles.HasPhysicalBounds(hwnd, layout.PhysicalBounds))
                Win32WindowStyles.MoveWindowPhysical(hwnd, layout.PhysicalBounds, noActivate: true);
        }
        else
        {
            var work = SystemParameters.WorkArea;
            Width = Math.Min(PreferredWidthDip, work.Width);
            Height = Math.Min(HeightFor(host.Config, Width), work.Height);
            Left = work.Left + (work.Width - Width) / 2;
            Top = Math.Max(work.Top, work.Bottom - Height - 84);
        }

        // Keep validation feedback readable beside the language selector on small work areas.
        bool stacked = Width < StackedStatusThresholdDip;
        Grid.SetRow(StatusText, stacked ? 1 : 0);
        Grid.SetRow(RetryCopyButton, stacked ? 1 : 0);
        Grid.SetColumn(StatusText, stacked ? 0 : 2);
        Grid.SetColumnSpan(StatusText, stacked ? 3 : 1);
        StatusText.Margin = stacked ? new Thickness(0, 3, 0, 0) : new Thickness(10, 0, 6, 0);
        CalloutButtons.Columns = CalloutColumnsFor(Width);
        bool intersects = host.CurrentCaptureRect is { } capture &&
            (Win32WindowStyles.GetPhysicalBounds(hwnd)?.Intersects(capture) ?? true);
        host.SetReplyBarState(hwnd, true, intersects);
        if (isShowingIntersects == intersects) return;
        isShowingIntersects = intersects;
        ApplySnapshot(host.ReplyBar.Snapshot);
    }

    private void PlayOpenAnimation()
    {
        var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
        CardRoot.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
        CardScale.BeginAnimation(ScaleTransform.ScaleXProperty, new System.Windows.Media.Animation.DoubleAnimation(0.95, 1.0, TimeSpan.FromMilliseconds(170)) { EasingFunction = ease });
        CardScale.BeginAnimation(ScaleTransform.ScaleYProperty, new System.Windows.Media.Animation.DoubleAnimation(0.95, 1.0, TimeSpan.FromMilliseconds(170)) { EasingFunction = ease });
    }

    private void ApplySnapshot(ReplyBarSnapshot snapshot)
    {
        displayedPendingSession = snapshot.State is ReplyBarState.Preview or ReplyBarState.ClipboardFailed ? snapshot.SessionId : -1;
        LangAutoRadio.Content = $"自动 ({ShortLang(snapshot.AutoTarget)})";

        if (!snapshot.IsVisible)
        {
            isShowingIntersects = false;
            if (IsVisible) Hide();
            host.SetReplyBarState(hwnd, false, false);
            return;
        }

        bool preview = snapshot.State == ReplyBarState.Preview;
        bool copied = snapshot.State == ReplyBarState.CopiedToast;
        string display = preview ? snapshot.RetryText ?? "" : copied ? snapshot.LastTranslation ?? "" : snapshot.Draft;
        if (InputBox.Text != display)
        {
            suppressingTextEvent = true;
            InputBox.Text = display;
            InputBox.CaretIndex = copied ? 0 : InputBox.Text.Length;
            if (copied) InputBox.ScrollToHorizontalOffset(0);
            suppressingTextEvent = false;
        }

        RetryCopyButton.Visibility = snapshot.State == ReplyBarState.ClipboardFailed ? Visibility.Visible : Visibility.Collapsed;
        RetryCopyButton.IsEnabled = snapshot.CanConfirm;
        bool busy = snapshot.State is ReplyBarState.Translating or ReplyBarState.Copying;
        if (busy && IsKeyboardFocusWithin) CardRoot.Focus();
        LanguageChoices.IsEnabled = !busy && !copied;
        SendButton.IsEnabled = !busy && !copied && (!preview || snapshot.CanConfirm);
        SendButton.Content = preview ? "确认复制" : host.Config.ReplyConfirmBeforeCopy ? "翻译" : "译并复制";
        InputBox.IsEnabled = !busy;
        InputBox.IsReadOnly = copied;
        CalloutButtons.IsEnabled = !busy && !copied && !preview;

        switch (snapshot.State)
        {
            case ReplyBarState.Editing:
                StatusText.Foreground = (Brush)FindResource("TextSecondaryBrush");
                StatusText.Text = isShowingIntersects
                    ? "空间受限已暂缓抓屏"
                    : host.Config.ReplyConfirmBeforeCopy ? "Enter 翻译 · Ctrl+Tab 切语种" : "Enter 译并复制 · Ctrl+Tab 切语种";
                break;
            case ReplyBarState.Translating:
                StatusText.Foreground = (Brush)FindResource("AccentCyanTextBrush");
                StatusText.Text = "正在翻译…（Esc 取消）";
                break;
            case ReplyBarState.Copying:
                StatusText.Foreground = (Brush)FindResource("AccentCyanTextBrush");
                StatusText.Text = "正在写入剪贴板…（Esc 仅取消尚未提交的写入）";
                break;
            case ReplyBarState.CopiedToast:
                StatusText.Foreground = (Brush)FindResource("AccentGreenTextBrush");
                StatusText.Text = "✓ 已复制！请在游戏中 Ctrl+V 粘贴";
                break;
            case ReplyBarState.Preview:
                StatusText.Foreground = (Brush)FindResource(snapshot.CanConfirm ? "AccentCyanTextBrush" : "DangerBtnTextBrush");
                StatusText.Text = snapshot.ValidationMessage ?? "Enter 确认 · 切语种会重新翻译";
                if (!InputBox.IsKeyboardFocusWithin) InputBox.Focus();
                break;
            case ReplyBarState.TranslationFailed:
                StatusText.Foreground = (Brush)FindResource("DangerBtnTextBrush");
                StatusText.Text = "翻译失败或离线未命中词典";
                InputBox.Focus();
                break;
            case ReplyBarState.ClipboardFailed:
                StatusText.Foreground = (Brush)FindResource("BannerDemoTextBrush");
                StatusText.Text = $"待复制 ({ShortLang(snapshot.PendingTarget ?? snapshot.AutoTarget)}) · {snapshot.RetryText}";
                if (!InputBox.IsKeyboardFocusWithin) InputBox.Focus();
                break;
        }
    }

    private void InputBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (suppressingTextEvent) return;
        if (host.ReplyBar.Snapshot.State != ReplyBarState.Preview)
        {
            host.ReplyBar.SetDraft(InputBox.Text);
            return;
        }
        host.ReplyBar.SetPreviewText(InputBox.Text, displayedPendingSession);
        var updated = host.ReplyBar.Snapshot;
        if (updated.State == ReplyBarState.Preview && updated.SessionId == displayedPendingSession)
            ApplySnapshot(updated);
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.ImeProcessed or Key.DeadCharProcessed || composingText) return;
        var modifiers = Keyboard.Modifiers;
        if (e.Key == Key.Enter && modifiers == ModifierKeys.None && (enterHeld || InputBox.IsKeyboardFocusWithin || e.OriginalSource == InputBox))
        {
            e.Handled = true;
            if (e.IsRepeat || enterHeld) return;
            enterHeld = true;
            SubmitCurrentText();
            return;
        }
        if (e.Key == Key.Escape && modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            host.ReplyBar.CancelByEsc();
            return;
        }
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Tab && modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            SelectLanguage((LanguageIndex + 1) % 4);
        }
        else if (modifiers == ModifierKeys.Alt && key is >= Key.D1 and <= Key.D4)
        {
            e.Handled = true;
            SelectLanguage(key - Key.D1);
        }
        else if (modifiers == ModifierKeys.Alt && key is >= Key.D5 and <= Key.D9 &&
            host.Config is { ShowQuickCallouts: true } config && key - Key.D5 < config.QuickCallouts.Length)
        {
            e.Handled = true;
            if (!e.IsRepeat) SubmitCallout(config.QuickCallouts[key - Key.D5]);
        }
    }

    private void Window_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter || e.Key == Key.ImeProcessed && e.ImeProcessedKey == Key.Enter) enterHeld = false;
    }

    private void SendButton_Click(object sender, RoutedEventArgs e) => SubmitCurrentText();

    private void RetryCopyButton_Click(object sender, RoutedEventArgs e) => _ = host.ReplyBar.RetryCopy(displayedPendingSession);

    private void LangPill_Checked(object sender, RoutedEventArgs e)
    {
        if (IsLoaded && host.ReplyBar.Snapshot.State is
            ReplyBarState.Translating or ReplyBarState.Copying or ReplyBarState.CopiedToast)
        {
            // A checked event may arrive before the queued busy-state UI update.
            if (selectedLanguage != null && sender != selectedLanguage) selectedLanguage.IsChecked = true;
            return;
        }
        selectedLanguage = (RadioButton)sender;
        if (!IsLoaded || !IsVisible) return;
        if (InputBox.IsEnabled) InputBox.Focus();
        if (host.ReplyBar.Snapshot.State is ReplyBarState.Preview or ReplyBarState.ClipboardFailed)
            _ = host.ReplyBar.RetranslatePreviewAsync(ExplicitTarget);
    }

    private void SubmitCurrentText()
    {
        var snapshot = host.ReplyBar.Snapshot;
        if (snapshot.State == ReplyBarState.Preview)
        {
            if (displayedPendingSession != snapshot.SessionId) return;
            if (snapshot.CanConfirm) _ = host.ReplyBar.ConfirmPreviewAsync(snapshot.SessionId);
            else ApplySnapshot(snapshot);
        }
        else Submit(InputBox.Text.Trim());
    }

    private void Submit(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || host.ReplyBar.Snapshot.State is
            ReplyBarState.Hidden or ReplyBarState.Translating or ReplyBarState.Copying or ReplyBarState.CopiedToast) return;
        _ = host.ReplyBar.SubmitAsync(text, ExplicitTarget, host.Config.ReplyConfirmBeforeCopy);
    }

    private void SubmitCallout(string text)
    {
        if (host.ReplyBar.Snapshot.State is ReplyBarState.Editing or ReplyBarState.TranslationFailed or ReplyBarState.ClipboardFailed)
            _ = host.ReplyBar.SubmitCalloutAsync(text, ExplicitTarget, host.Config.ReplyConfirmBeforeCopy);
    }

    private DetectedLanguage? ExplicitTarget => LangEnRadio.IsChecked == true ? DetectedLanguage.English
        : LangKoRadio.IsChecked == true ? DetectedLanguage.Korean
        : LangJaRadio.IsChecked == true ? DetectedLanguage.Japanese : null;

    private int LanguageIndex => LangEnRadio.IsChecked == true ? 1 : LangKoRadio.IsChecked == true ? 2 :
        LangJaRadio.IsChecked == true ? 3 : 0;

    internal void SelectLanguage(int index)
    {
        if (index == LanguageIndex || host.ReplyBar.Snapshot.State is
            ReplyBarState.Translating or ReplyBarState.Copying or ReplyBarState.CopiedToast) return;
        RadioButton[] choices = [LangAutoRadio, LangEnRadio, LangKoRadio, LangJaRadio];
        choices[index].IsChecked = true;
    }

    internal void RefreshCallouts()
    {
        var config = host.Config;
        CalloutButtons.Children.Clear();
        CalloutScroll.Visibility = config.ShowQuickCallouts && config.QuickCallouts.Length > 0
            ? Visibility.Visible : Visibility.Collapsed;
        if (CalloutScroll.Visibility != Visibility.Visible) return;
        foreach (string callout in config.QuickCallouts)
        {
            var button = new Button
            {
                Style = (Style)FindResource("SecondaryButton"), Margin = new Thickness(2, 1, 2, 1),
                Height = CalloutRowHeight - 2, Padding = new Thickness(8, 2, 8, 2), FontSize = 11.5,
                ToolTip = callout, Content = new TextBlock { Text = callout, TextTrimming = TextTrimming.CharacterEllipsis }
            };
            button.Click += (_, _) => SubmitCallout(callout);
            CalloutButtons.Children.Add(button);
        }
    }

    private static string ShortLang(DetectedLanguage lang) => lang switch
    {
        DetectedLanguage.Korean => "KO",
        DetectedLanguage.Japanese => "JA",
        _ => "EN"
    };
}
