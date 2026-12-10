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
    private readonly AppRuntimeHost host;
    private readonly Func<ReplyBarLayoutResult?> layoutProvider;
    private nint hwnd;
    private bool suppressingTextEvent;
    private bool isShowingIntersects;

    public ReplyBarWindow(AppRuntimeHost host, Func<ReplyBarLayoutResult?> layoutProvider)
    {
        this.host = host;
        this.layoutProvider = layoutProvider;
        InitializeComponent();

        SourceInitialized += (_, _) =>
        {
            hwnd = new WindowInteropHelper(this).Handle;
            Win32WindowStyles.ApplyTopmostToolWindowStyles(hwnd);
            host.SetReplyBarState(hwnd, IsVisible, isShowingIntersects);
        };

        Deactivated += (_, _) =>
        {
            if (IsVisible && host.ReplyBar.Snapshot.IsVisible)
                host.ReplyBar.OnExternalDeactivate();
        };

        host.ReplyBar.StateChanged += snapshot => Dispatcher.BeginInvoke(() => ApplySnapshot(snapshot));
    }

    public void OpenBar()
    {
        nint previousHwnd = Win32WindowStyles.GetCurrentForegroundWindow();
        if (previousHwnd == hwnd) previousHwnd = 0;

        var layout = layoutProvider();
        isShowingIntersects = layout?.IntersectsCaptureRect ?? false;

        if (!IsVisible) Show();
        if (hwnd == 0) hwnd = new WindowInteropHelper(this).Handle;

        if (layout != null)
        {
            Win32WindowStyles.MoveWindowPhysical(hwnd, layout.PhysicalBounds, noActivate: false, show: true);
        }
        else
        {
            var work = SystemParameters.WorkArea;
            Left = work.Left + (work.Width - Width) / 2;
            Top = work.Bottom - Height - 84;
        }

        host.SetReplyBarState(hwnd, true, isShowingIntersects);
        Activate();
        Win32WindowStyles.TryActivateWindow(hwnd);
        host.ReplyBar.Open(previousHwnd);
        PlayOpenAnimation();

        InputBox.Focus();
        InputBox.CaretIndex = InputBox.Text.Length;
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
        LangAutoRadio.Content = $"自动 ({ShortLang(snapshot.AutoTarget)})";

        if (!snapshot.IsVisible)
        {
            isShowingIntersects = false;
            host.SetReplyBarState(hwnd, false, false);
            if (IsVisible) Hide();
            return;
        }

        if (InputBox.Text != snapshot.Draft && snapshot.State is ReplyBarState.Editing or ReplyBarState.ClipboardFailed or ReplyBarState.TranslationFailed)
        {
            suppressingTextEvent = true;
            InputBox.Text = snapshot.Draft;
            InputBox.CaretIndex = InputBox.Text.Length;
            suppressingTextEvent = false;
        }

        RetryCopyButton.Visibility = snapshot.State == ReplyBarState.ClipboardFailed ? Visibility.Visible : Visibility.Collapsed;
        bool busy = snapshot.State is ReplyBarState.Translating or ReplyBarState.Copying;
        SendButton.IsEnabled = !busy;
        InputBox.IsEnabled = !busy;

        switch (snapshot.State)
        {
            case ReplyBarState.Editing:
                StatusText.Foreground = (Brush)FindResource("TextSecondaryBrush");
                StatusText.Text = isShowingIntersects
                    ? "空间受限已暂缓抓屏 · Enter 译并复制"
                    : "Enter 译并复制 · Esc 关闭";
                break;
            case ReplyBarState.Translating:
                StatusText.Foreground = (Brush)FindResource("AccentCyanTextBrush");
                StatusText.Text = "正在翻译…（Esc 取消）";
                break;
            case ReplyBarState.Copying:
                StatusText.Foreground = (Brush)FindResource("AccentCyanTextBrush");
                StatusText.Text = "正在写入剪贴板…";
                break;
            case ReplyBarState.CopiedToast:
                StatusText.Foreground = (Brush)FindResource("AccentGreenTextBrush");
                StatusText.Text = "✓ 已复制！请在游戏中 Ctrl+V 粘贴";
                break;
            case ReplyBarState.TranslationFailed:
                StatusText.Foreground = (Brush)FindResource("DangerBtnTextBrush");
                StatusText.Text = "翻译失败或离线未命中词典";
                InputBox.Focus();
                break;
            case ReplyBarState.ClipboardFailed:
                StatusText.Foreground = (Brush)FindResource("BannerDemoTextBrush");
                StatusText.Text = $"剪贴板占用：{snapshot.RetryText}";
                break;
        }
    }

    private void InputBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (suppressingTextEvent) return;
        host.ReplyBar.SetDraft(InputBox.Text);
    }

    private void InputBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            host.ReplyBar.CancelByEsc();
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            SubmitCurrentText();
        }
    }

    private void SendButton_Click(object sender, RoutedEventArgs e) => SubmitCurrentText();

    private void RetryCopyButton_Click(object sender, RoutedEventArgs e) => _ = host.ReplyBar.RetryCopy();

    private void LangPill_Checked(object sender, RoutedEventArgs e)
    {
        if (IsLoaded && InputBox.IsEnabled) InputBox.Focus();
    }

    private void SubmitCurrentText()
    {
        string text = InputBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(text)) return;

        DetectedLanguage? explicitTarget = LangEnRadio.IsChecked == true ? DetectedLanguage.English
            : LangKoRadio.IsChecked == true ? DetectedLanguage.Korean
            : LangJaRadio.IsChecked == true ? DetectedLanguage.Japanese
            : null;
        _ = host.ReplyBar.SubmitAsync(text, explicitTarget);
    }

    private static string ShortLang(DetectedLanguage lang) => lang switch
    {
        DetectedLanguage.Korean => "KO",
        DetectedLanguage.Japanese => "JA",
        _ => "EN"
    };
}
