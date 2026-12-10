using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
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
    public sealed class OverlayLineItem : INotifyPropertyChanged
    {
        private Brush cardBackground;
        private Brush cardBorderBrush;
        private double fontSize;
        private double lineHeight;
        private HorizontalAlignment cardHorizontalAlignment;
        private double cardMaxWidth;

        public OverlayLineItem(
            long seq,
            string senderPrefix,
            string translatedBody,
            Brush channelBrush,
            Brush senderBrush,
            Brush cardBackground,
            Brush cardBorderBrush,
            double fontSize,
            double lineHeight,
            HorizontalAlignment cardHorizontalAlignment,
            double cardMaxWidth,
            bool animateEntrance)
        {
            Seq = seq;
            SenderPrefix = senderPrefix;
            TranslatedBody = translatedBody;
            ChannelBrush = channelBrush;
            SenderBrush = senderBrush;
            this.cardBackground = cardBackground;
            this.cardBorderBrush = cardBorderBrush;
            this.fontSize = fontSize;
            this.lineHeight = lineHeight;
            this.cardHorizontalAlignment = cardHorizontalAlignment;
            this.cardMaxWidth = cardMaxWidth;
            AnimateEntrance = animateEntrance;
        }

        public long Seq { get; }
        public string SenderPrefix { get; }
        public string TranslatedBody { get; }
        public Brush ChannelBrush { get; }
        public Brush SenderBrush { get; }
        public bool AnimateEntrance { get; }

        public Brush CardBackground
        {
            get => cardBackground;
            private set { if (!ReferenceEquals(cardBackground, value)) { cardBackground = value; OnPropertyChanged(); } }
        }

        public Brush CardBorderBrush
        {
            get => cardBorderBrush;
            private set { if (!ReferenceEquals(cardBorderBrush, value)) { cardBorderBrush = value; OnPropertyChanged(); } }
        }

        public double FontSize
        {
            get => fontSize;
            private set { if (Math.Abs(fontSize - value) > 0.01) { fontSize = value; OnPropertyChanged(); } }
        }

        public double LineHeight
        {
            get => lineHeight;
            private set { if (Math.Abs(lineHeight - value) > 0.01) { lineHeight = value; OnPropertyChanged(); } }
        }

        public HorizontalAlignment CardHorizontalAlignment
        {
            get => cardHorizontalAlignment;
            private set { if (cardHorizontalAlignment != value) { cardHorizontalAlignment = value; OnPropertyChanged(); } }
        }

        public double CardMaxWidth
        {
            get => cardMaxWidth;
            private set { if (Math.Abs(cardMaxWidth - value) > 0.5) { cardMaxWidth = value; OnPropertyChanged(); } }
        }

        public void ApplyStyle(Brush bg, Brush border, double newFontSize, double newLineHeight,
            HorizontalAlignment alignment, double maxWidth)
        {
            CardBackground = bg;
            CardBorderBrush = border;
            FontSize = newFontSize;
            LineHeight = newLineHeight;
            CardHorizontalAlignment = alignment;
            CardMaxWidth = maxWidth;
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private static readonly ChatMessage[] PreviewSamples =
    [
        new(1, "Kim", "탱차이 힐좀", ChatChannel.Team, DetectedLanguage.Korean, 0, 0, MessageStatus.Translated, "坦克差距，求奶一口"),
        new(2, "Kenji", "ナイスウルト！そのまま押そう", ChatChannel.All, DetectedLanguage.Japanese, 0, 0, MessageStatus.Translated, "大招放得漂亮！直接往前压"),
        new(3, "MercyMain", "c9!! get on point", ChatChannel.Team, DetectedLanguage.English, 0, 0, MessageStatus.Translated, "C9 了！！快踩点"),
        new(4, "Minji", "들어가서 궁 쓰자", ChatChannel.Group, DetectedLanguage.Korean, 0, 0, MessageStatus.Translated, "进点开大吧"),
        new(5, "Sora", "後ろにトレーサーいるよ", ChatChannel.Team, DetectedLanguage.Japanese, 0, 0, MessageStatus.Translated, "后排有猎空注意保一下"),
        new(6, "Alex", "ana 1hp behind", ChatChannel.Team, DetectedLanguage.English, 0, 0, MessageStatus.Translated, "安娜残血在后方"),
        new(7, "Jisoo", "나노 줄게 들어가", ChatChannel.Whisper, DetectedLanguage.Korean, 0, 0, MessageStatus.Translated, "给你纳米激素，冲吧"),
        new(8, "Haru", "回復ありがとう！", ChatChannel.Team, DetectedLanguage.Japanese, 0, 0, MessageStatus.Translated, "谢谢治疗！"),
        new(9, "Nova", "group up before push", ChatChannel.Team, DetectedLanguage.English, 0, 0, MessageStatus.Translated, "先集合再一起推进"),
        new(10, null, "heal plz", ChatChannel.Team, DetectedLanguage.English, 0, 0, MessageStatus.Translated, "求治疗（未知发送者示例）")
    ];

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
    public bool IsPreviewMode => previewMode;
    public bool HasCaptureRect => currentCaptureRect is { Width: > 0, Height: > 0 };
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
            SyncItems(PreviewSamples, animateNew: false);
            AnimateOpacity(1.0, 120);
        }
        else
        {
            SyncItems(latestMessages, animateNew: false);
            RestartIdleTimerIfNeeded();
        }
        Reposition();
        RefreshVisibility();
    }

    public void UpdateConfig(AppConfig config)
    {
        currentConfig = config;
        SyncItems(previewMode ? PreviewSamples : latestMessages, animateNew: false);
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
        SyncItems(messages, animateNew: true);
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
        var effectiveRect = GetEffectiveCaptureRect();
        if (effectiveRect is not { Width: > 0, Height: > 0 } rect)
            return (null, null);

        try
        {
            var display = DisplayWorkAreaProvider.GetFor(rect);
            double desiredHeight = EstimateDesiredHeightDip();
            double preferredWidthDip = Math.Clamp(currentConfig.OverlayMaxWidthDip, 180, 720);
            var result = OverlayLayoutCalculator.Calculate(
                rect,
                display.WorkArea,
                display.DpiScaleX,
                display.DpiScaleY,
                currentConfig.OverlayPosition,
                desiredHeight,
                replyWidthDip,
                replyHeightDip,
                currentConfig.OverlayGapDip,
                preferredWidthDip: preferredWidthDip);
            return (result.Overlay, result.ReplyBar);
        }
        catch
        {
            return (null, null);
        }
    }

    private PhysicalRect? GetEffectiveCaptureRect()
    {
        if (currentCaptureRect is { Width: > 0, Height: > 0 } rect)
            return rect;

        if (!previewMode)
            return null;

        // When previewing without a calibrated capture box yet, anchor to a virtual
        // reference box on the primary monitor with ample room both above and below.
        try
        {
            var display = DisplayWorkAreaProvider.GetFor(new PhysicalRect(0, 0, 1, 1));
            int w = Math.Min((int)Math.Round(480 * display.DpiScaleX), Math.Max(260, display.WorkArea.Width / 2));
            int h = Math.Min((int)Math.Round(120 * display.DpiScaleY), Math.Max(80, display.WorkArea.Height / 6));
            int x = display.WorkArea.X + (int)Math.Round(48 * display.DpiScaleX);
            int y = display.WorkArea.Y + (display.WorkArea.Height - h) / 2;
            return new PhysicalRect(x, y, w, h);
        }
        catch
        {
            return new PhysicalRect(48, 420, 480, 120);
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
            if (IsVisible) Hide();
            return;
        }

        SetSuspendedNoSpace(false);
        RootGrid.VerticalAlignment = layout.ActualPosition == LayoutSide.Below
            ? VerticalAlignment.Top
            : VerticalAlignment.Bottom;

        MaxHeight = layout.MaxHeightDip;
        Width = Math.Max(120, layout.WorkAreaBoundsDip.Width);
        Height = Math.Max(48, layout.WorkAreaBoundsDip.Height);

        if (hwnd != 0)
        {
            Win32WindowStyles.MoveWindowPhysical(hwnd, layout.PhysicalBounds, noActivate: true);
        }
        RefreshVisibility();
    }

    private void RefreshVisibility()
    {
        bool hasAnchor = GetEffectiveCaptureRect().HasValue;
        bool shouldShow = (userVisible || previewMode) && !suspendedNoSpace && hasAnchor && (items.Count > 0 || previewMode);
        if (shouldShow)
        {
            if (!IsVisible)
            {
                Show();
                if (hwnd == 0) hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd != 0)
                {
                    Win32WindowStyles.ApplyClickThroughOverlayStyles(hwnd);
                    ApplyPhysicalPlacement();
                    // Re-apply once after WPF completes first-show layout so WPF never overrides Win32 bounds.
                    Dispatcher.BeginInvoke(DispatcherPriority.Loaded, ApplyPhysicalPlacement);
                }
            }
            else if (hwnd != 0)
            {
                ApplyPhysicalPlacement();
            }
        }
        else if (IsVisible)
        {
            Hide();
        }
    }

    private void ApplyPhysicalPlacement()
    {
        if (hwnd == 0) return;
        var (layout, _) = ComputeLayout();
        if (layout is { SuspendedNoSpace: false })
        {
            MaxHeight = layout.MaxHeightDip;
            Width = Math.Max(120, layout.WorkAreaBoundsDip.Width);
            Height = Math.Max(48, layout.WorkAreaBoundsDip.Height);
            Win32WindowStyles.MoveWindowPhysical(hwnd, layout.PhysicalBounds, noActivate: true);
        }
    }

    private void SetSuspendedNoSpace(bool value)
    {
        if (suspendedNoSpace == value) return;
        suspendedNoSpace = value;
        onSuspendedNoSpaceChanged(value);
    }

    private void SyncItems(IReadOnlyList<ChatMessage> messages, bool animateNew)
    {
        int maxLines = Math.Clamp(currentConfig.MaxVisibleLines, 1, 10);
        var (cardBg, cardBorder, fontSize, lineHeight, alignment, maxWidth) = BuildStyleBrushes();

        // Filter translated lines and keep only the latest maxLines entries.
        var desired = new List<ChatMessage>(Math.Min(messages.Count, maxLines));
        for (int i = 0; i < messages.Count; i++)
        {
            var msg = messages[i];
            if (msg.Status == MessageStatus.Translated && !string.IsNullOrWhiteSpace(msg.TranslatedText))
                desired.Add(msg);
        }
        if (desired.Count > maxLines)
            desired.RemoveRange(0, desired.Count - maxLines);

        // Fast path: identical message sequence -> update styles in-place with zero flicker.
        if (desired.Count == items.Count)
        {
            bool same = true;
            for (int i = 0; i < desired.Count; i++)
            {
                string expectedPrefix = string.IsNullOrWhiteSpace(desired[i].SenderName) ? "" : $"[{desired[i].SenderName}] ";
                if (items[i].Seq != desired[i].Seq ||
                    items[i].SenderPrefix != expectedPrefix ||
                    items[i].TranslatedBody != desired[i].TranslatedText)
                {
                    same = false;
                    break;
                }
            }

            if (same)
            {
                for (int i = 0; i < items.Count; i++)
                    items[i].ApplyStyle(cardBg, cardBorder, fontSize, lineHeight, alignment, maxWidth);
                return;
            }
        }

        var existingSeqs = new HashSet<long>();
        foreach (var item in items) existingSeqs.Add(item.Seq);

        items.Clear();
        foreach (var msg in desired)
        {
            var (channelBrush, senderBrush) = GetChannelBrushes(msg.Channel);
            string prefix = string.IsNullOrWhiteSpace(msg.SenderName) ? "" : $"[{msg.SenderName}] ";
            bool shouldAnimate = animateNew && !existingSeqs.Contains(msg.Seq);
            items.Add(new OverlayLineItem(msg.Seq, prefix, msg.TranslatedText!, channelBrush, senderBrush,
                cardBg, cardBorder, fontSize, lineHeight, alignment, maxWidth, shouldAnimate));
        }
    }

    private (Brush CardBg, Brush CardBorder, double FontSize, double LineHeight, HorizontalAlignment Alignment, double MaxWidth) BuildStyleBrushes()
    {
        double opacity = Math.Clamp(currentConfig.OverlayOpacity, 0.3, 1.0);
        byte alphaLeft = (byte)Math.Clamp((int)Math.Round(opacity * 242), 55, 245);
        byte alphaRight = (byte)Math.Clamp((int)Math.Round(opacity * 204), 40, 215);
        var cardBg = new LinearGradientBrush(
            Color.FromArgb(alphaLeft, 18, 18, 22),
            Color.FromArgb(alphaRight, 18, 18, 22),
            new Point(0, 0.5),
            new Point(1, 0.5));
        cardBg.Freeze();

        byte borderAlpha = (byte)Math.Clamp((int)Math.Round(opacity * 54), 16, 60);
        var cardBorder = new SolidColorBrush(Color.FromArgb(borderAlpha, 255, 255, 255));
        cardBorder.Freeze();

        double fontSize = Math.Clamp(currentConfig.FontSizeDip, 11, 30);
        double lineHeight = Math.Round(fontSize * 1.4, 1);
        var alignment = currentConfig.OverlayCompactWidth ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
        double maxWidth = Math.Clamp(currentConfig.OverlayMaxWidthDip, 180, 720);
        return (cardBg, cardBorder, fontSize, lineHeight, alignment, maxWidth);
    }

    private double EstimateDesiredHeightDip()
    {
        int maxLines = Math.Clamp(currentConfig.MaxVisibleLines, 1, 10);
        double fontSize = Math.Clamp(currentConfig.FontSizeDip, 11, 30);
        double lineHeight = Math.Round(fontSize * 1.4, 1);
        double maxWidth = Math.Clamp(currentConfig.OverlayMaxWidthDip, 180, 720);
        double charsPerRow = Math.Max(6, (maxWidth - 36) / (fontSize * 0.92));

        if (items.Count > 0)
        {
            double total = 8;
            int shown = Math.Min(maxLines, items.Count);
            for (int i = 0; i < shown; i++)
            {
                int textLen = items[i].SenderPrefix.Length + items[i].TranslatedBody.Length;
                int wrappedRows = Math.Max(1, (int)Math.Ceiling(textLen / charsPerRow));
                total += wrappedRows * lineHeight + 19;
            }
            return Math.Max(48, total);
        }

        int count = Math.Max(1, Math.Min(maxLines, previewMode ? Math.Min(maxLines, PreviewSamples.Length) : 1));
        double rowHeight = fontSize * 1.55 + 22;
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
