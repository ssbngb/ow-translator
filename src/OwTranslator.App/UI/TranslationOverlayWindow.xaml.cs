using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using OwTranslator.App.Overlay;
using OwTranslator.Core.Models;
using OwTranslator.Ocr.Capture;

namespace OwTranslator.App.UI;

public partial class TranslationOverlayWindow : Window
{
    public sealed record OverlayLineItem(
        string SenderPrefix,
        string TranslatedBody,
        Brush ChannelBrush,
        Brush SenderBrush,
        Brush CardBackground,
        double FontSize,
        double LineHeight);

    private readonly ObservableCollection<OverlayLineItem> items = [];
    private readonly DispatcherTimer idleFadeTimer;
    private readonly Action<nint> onHwndReady;
    private readonly Action<bool> onSuspendedNoSpaceChanged;
    private nint hwnd;
    private bool userVisible = true;
    private bool suspendedNoSpace;
    private bool previewMode;
    private AppConfig currentConfig = new();
    private PhysicalRect? currentCaptureRect;
    private IReadOnlyList<ChatMessage> latestMessages = [];

    public TranslationOverlayWindow(Action<nint> onHwndReady, Action<bool> onSuspendedNoSpaceChanged)
    {
        this.onHwndReady = onHwndReady;
        this.onSuspendedNoSpaceChanged = onSuspendedNoSpaceChanged;
        InitializeComponent();
        LinesList.ItemsSource = items;

        idleFadeTimer = new DispatcherTimer();
        idleFadeTimer.Tick += (_, _) =>
        {
            idleFadeTimer.Stop();
            if (!previewMode) AnimateOpacity(0.0, 450);
        };

        SourceInitialized += OnSourceInitialized;
    }

    public bool IsUserVisible => userVisible;
    public bool IsSuspendedNoSpace => suspendedNoSpace;
    public nint WindowHandle => hwnd;

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        hwnd = new WindowInteropHelper(this).Handle;
        Win32WindowStyles.ApplyClickThroughOverlayStyles(hwnd);
        onHwndReady(hwnd);
        Reposition();
    }

    public void SetUserVisible(bool visible)
    {
        userVisible = visible;
        RefreshVisibility();
    }

    public void SetPreviewMode(bool enabled)
    {
        previewMode = enabled;
        if (enabled)
        {
            idleFadeTimer.Stop();
            RebuildItems(
            [
                new ChatMessage(1, "Kim", "탱차이 힐좀", ChatChannel.Team, DetectedLanguage.Korean, 0, 0, MessageStatus.Translated, "坦克差距，求奶一口"),
                new ChatMessage(2, "Kenji", "ナイスウルト！", ChatChannel.All, DetectedLanguage.Japanese, 0, 0, MessageStatus.Translated, "大招放得漂亮！"),
                new ChatMessage(3, null, "heal plz", ChatChannel.Team, DetectedLanguage.English, 0, 0, MessageStatus.Translated, "求治疗（未知发送者示例）")
            ]);
            AnimateOpacity(1.0, 150);
        }
        else
        {
            RebuildItems(latestMessages);
        }
        Reposition();
        RefreshVisibility();
    }

    public void UpdateConfig(AppConfig config)
    {
        currentConfig = config;
        if (!previewMode) RebuildItems(latestMessages);
        else SetPreviewMode(true);
        Reposition();
        RestartIdleTimerIfNeeded();
    }

    public void UpdateCaptureRect(PhysicalRect? captureRect)
    {
        currentCaptureRect = captureRect;
        Reposition();
    }

    public void UpdateMessages(IReadOnlyList<ChatMessage> messages)
    {
        latestMessages = messages;
        if (previewMode) return;

        bool hadContent = items.Count > 0;
        RebuildItems(messages);
        Reposition();

        if (items.Count > 0)
        {
            AnimateOpacity(1.0, 120);
            RestartIdleTimerIfNeeded();
        }
        else if (hadContent)
        {
            idleFadeTimer.Stop();
        }
        RefreshVisibility();
    }

    public (OverlayLayoutResult? Overlay, ReplyBarLayoutResult? ReplyBar) ComputeLayout(double replyWidthDip = 460, double replyHeightDip = 94)
    {
        if (currentCaptureRect is not { Width: > 0, Height: > 0 } rect)
            return (null, null);

        try
        {
            var display = DisplayWorkAreaProvider.GetFor(rect);
            double desiredHeight = EstimateDesiredHeightDip();
            var result = OverlayLayoutCalculator.Calculate(
                rect,
                display.WorkArea,
                display.DpiScaleX,
                display.DpiScaleY,
                currentConfig.OverlayPosition,
                desiredHeight,
                replyWidthDip,
                replyHeightDip,
                currentConfig.OverlayGapDip);
            return (result.Overlay, result.ReplyBar);
        }
        catch
        {
            return (null, null);
        }
    }

    private void Reposition()
    {
        var (layout, _) = ComputeLayout();
        if (layout == null)
        {
            SetSuspendedNoSpace(false);
            RefreshVisibility();
            return;
        }

        if (layout.SuspendedNoSpace)
        {
            SetSuspendedNoSpace(true);
            Hide();
            return;
        }

        SetSuspendedNoSpace(false);
        RootGrid.VerticalAlignment = layout.ActualPosition == LayoutSide.Below
            ? VerticalAlignment.Top
            : VerticalAlignment.Bottom;
        MaxHeight = layout.MaxHeightDip;

        if (hwnd != 0)
        {
            Win32WindowStyles.MoveWindowPhysical(hwnd, layout.PhysicalBounds, noActivate: true);
        }
        RefreshVisibility();
    }

    private void RefreshVisibility()
    {
        bool shouldShow = userVisible && !suspendedNoSpace && currentCaptureRect.HasValue && (items.Count > 0 || previewMode);
        if (shouldShow)
        {
            if (!IsVisible)
            {
                Show();
                if (hwnd != 0)
                {
                    Win32WindowStyles.ApplyClickThroughOverlayStyles(hwnd);
                    var (layout, _) = ComputeLayout();
                    if (layout is { SuspendedNoSpace: false })
                        Win32WindowStyles.MoveWindowPhysical(hwnd, layout.PhysicalBounds, noActivate: true);
                }
            }
        }
        else if (IsVisible)
        {
            Hide();
        }
    }

    private void SetSuspendedNoSpace(bool value)
    {
        if (suspendedNoSpace == value) return;
        suspendedNoSpace = value;
        onSuspendedNoSpaceChanged(value);
    }

    private void RebuildItems(IReadOnlyList<ChatMessage> messages)
    {
        items.Clear();
        byte alphaLeft = (byte)Math.Clamp((int)Math.Round(currentConfig.OverlayOpacity * 224), 45, 240);
        byte alphaRight = (byte)Math.Clamp((int)Math.Round(alphaLeft * 0.78), 35, 220);
        var cardBg = new LinearGradientBrush(
            Color.FromArgb(alphaLeft, 20, 20, 22),
            Color.FromArgb(alphaRight, 20, 20, 22),
            new Point(0, 0.5),
            new Point(1, 0.5));
        cardBg.Freeze();

        double fontSize = Math.Clamp(currentConfig.FontSizeDip, 11, 30);
        double lineHeight = Math.Round(fontSize * 1.4, 1);

        foreach (var msg in messages)
        {
            if (msg.Status != MessageStatus.Translated || string.IsNullOrWhiteSpace(msg.TranslatedText))
                continue;

            var (channelBrush, senderBrush) = GetChannelBrushes(msg.Channel);
            string prefix = string.IsNullOrWhiteSpace(msg.SenderName) ? "" : $"[{msg.SenderName}] ";
            items.Add(new OverlayLineItem(prefix, msg.TranslatedText, channelBrush, senderBrush, cardBg, fontSize, lineHeight));
        }
    }

    private double EstimateDesiredHeightDip()
    {
        int count = Math.Max(1, Math.Min(currentConfig.MaxVisibleLines, Math.Max(items.Count, previewMode ? 3 : 1)));
        double rowHeight = Math.Clamp(currentConfig.FontSizeDip, 11, 30) * 1.65 + 15;
        return Math.Max(48, count * rowHeight + 8);
    }

    private void RestartIdleTimerIfNeeded()
    {
        idleFadeTimer.Stop();
        if (previewMode || currentConfig.IdleFadeSeconds <= 0 || items.Count == 0)
        {
            AnimateOpacity(1.0, 120);
            return;
        }
        idleFadeTimer.Interval = TimeSpan.FromSeconds(currentConfig.IdleFadeSeconds);
        idleFadeTimer.Start();
    }

    private void AnimateOpacity(double target, int durationMs)
    {
        var anim = new DoubleAnimation(target, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        RootGrid.BeginAnimation(OpacityProperty, anim);
    }

    private static (Brush Channel, Brush Sender) GetChannelBrushes(ChatChannel channel) => channel switch
    {
        ChatChannel.Team => (FreezeBrush(56, 189, 248), FreezeBrush(125, 211, 252)),
        ChatChannel.All => (FreezeBrush(249, 115, 22), FreezeBrush(253, 186, 116)),
        ChatChannel.Group => (FreezeBrush(74, 222, 128), FreezeBrush(134, 239, 172)),
        ChatChannel.Whisper => (FreezeBrush(244, 114, 182), FreezeBrush(249, 168, 212)),
        _ => (FreezeBrush(148, 163, 184), FreezeBrush(203, 213, 225))
    };

    private static SolidColorBrush FreezeBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
