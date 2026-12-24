using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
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
            ChatChannel channel,
            string senderPrefix,
            string translatedBody,
            string? originalBody,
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
            Channel = channel;
            SenderPrefix = senderPrefix;
            TranslatedBody = translatedBody;
            OriginalBody = originalBody;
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
        public ChatChannel Channel { get; }
        public string SenderPrefix { get; }
        public string TranslatedBody { get; }
        public string? OriginalBody { get; }
        public double OriginalFontSize => Math.Max(10, FontSize * .78);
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
            private set
            {
                if (Math.Abs(fontSize - value) <= 0.01) return;
                fontSize = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(OriginalFontSize));
            }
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
    private readonly DispatcherTimer noticeTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private long? lastNoticeMs;
    private readonly Action<nint> onHwndReady;
    private readonly Action<bool> onSuspendedNoSpaceChanged;
    private nint hwnd;
    private bool userVisible = true;
    private bool suspendedNoSpace;
    private bool previewMode;
    private bool closed;
    private bool repositionQueued;
    private (PhysicalRect? Bounds, bool Suspended) lastPlacement;
    private OverlayLayoutResult? currentLayout;
    private (double Opacity, Brush Background, Brush Border)? cardBrushes;
    private AppConfig currentConfig = new();
    private PhysicalRect? currentCaptureRect;
    private IReadOnlyList<ChatMessage> latestMessages = [];

    public TranslationOverlayWindow(Action<nint> onHwndReady, Action<bool> onSuspendedNoSpaceChanged)
    {
        this.onHwndReady = onHwndReady;
        this.onSuspendedNoSpaceChanged = onSuspendedNoSpaceChanged;
        InitializeComponent();
        LinesList.ItemsSource = items;
        noticeTimer.Tick += (_, _) => HideTimeoutNotice();

        idleFadeTimer = new DispatcherTimer();
        idleFadeTimer.Tick += (_, _) =>
        {
            idleFadeTimer.Stop();
            if (!previewMode) AnimateOpacity(0.0, 450);
        };

        SourceInitialized += OnSourceInitialized;
        IsVisibleChanged += (_, _) => { if (!previewMode) VisibilityRecorded?.Invoke(IsVisible, false); };
        DpiChanged += (_, _) => QueueReposition();
        Closed += (_, _) =>
        {
            closed = true;
            noticeTimer.Stop();
            idleFadeTimer.Stop();
            hwnd = 0;
            onHwndReady(0);
        };
    }

    public bool IsUserVisible => userVisible;
    internal event Action? PlacementChanged;
    internal event Action<bool, bool>? VisibilityRecorded;
    public bool IsSuspendedNoSpace => suspendedNoSpace;
    public bool IsPreviewMode => previewMode;
    public bool HasCaptureRect => currentCaptureRect is { Width: > 0, Height: > 0 };
    public nint WindowHandle => hwnd;

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        hwnd = new WindowInteropHelper(this).Handle;
        Win32WindowStyles.ApplyClickThroughOverlayStyles(hwnd);
        onHwndReady(hwnd);
    }

    public void SetUserVisible(bool visible)
    {
        userVisible = visible;
        if (!visible) HideTimeoutNotice();
        RefreshVisibility();
    }

    internal void ShowTimeoutNotice()
    {
        if (closed || previewMode || !userVisible || !HasCaptureRect ||
            lastNoticeMs is long last && Environment.TickCount64 - last < 15000) return;
        lastNoticeMs = Environment.TickCount64;
        TimeoutNotice.Visibility = Visibility.Visible;
        noticeTimer.Start();
        Reposition();
    }

    internal void HideTimeoutNotice()
    {
        if (!noticeTimer.IsEnabled) return;
        noticeTimer.Stop();
        TimeoutNotice.Visibility = Visibility.Collapsed;
        Reposition();
    }

    public void SetPreviewMode(bool enabled)
    {
        previewMode = enabled;
        if (enabled)
        {
            HideTimeoutNotice();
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
    }

    public void UpdateConfig(AppConfig config)
    {
        currentConfig = config;
        SyncItems(previewMode ? PreviewSamples : latestMessages, animateNew: false);
        Reposition();
        RestartIdleTimerIfNeeded();
    }

    public void UpdateCaptureRect(PhysicalRect? captureRect, bool displayChanged = false)
    {
        if (!displayChanged && captureRect == currentCaptureRect) return;
        currentCaptureRect = captureRect;
        Reposition();
    }

    public void UpdateMessages(IReadOnlyList<ChatMessage> messages)
    {
        latestMessages = messages;
        if (previewMode) return;

        bool hadContent = items.Count > 0;
        if (!SyncItems(messages, animateNew: true)) return;
        HideTimeoutNotice();

        if (items.Count > 0)
        {
            // ItemsControl can still report the previous height until WPF lays out the new rows.
            QueueReposition();
            AnimateOpacity(1.0, 120);
            RestartIdleTimerIfNeeded();
        }
        else if (hadContent)
        {
            idleFadeTimer.Stop();
            RefreshVisibility();
        }
    }

    public (OverlayLayoutResult? Overlay, ReplyBarLayoutResult? ReplyBar) ComputeLayout(
        double replyWidthDip = ReplyBarWindow.PreferredWidthDip, Func<double, double>? replyHeight = null)
    {
        var effectiveRect = GetEffectiveCaptureRect();
        if (effectiveRect is not { Width: > 0, Height: > 0 } rect)
            return (null, null);

        try
        {
            var display = DisplayWorkAreaProvider.GetFor(rect);
            double preferredWidthDip = Math.Clamp(currentConfig.OverlayMaxWidthDip, 180, 720);
            double width = Math.Min(preferredWidthDip, display.WorkArea.Width / display.DpiScaleX);
            var result = Calculate(width);
            if (result.Overlay is { SuspendedNoSpace: false } overlay && overlay.WorkAreaBoundsDip.Width < width)
                result = Calculate(overlay.WorkAreaBoundsDip.Width);
            return result;

            (OverlayLayoutResult Overlay, ReplyBarLayoutResult ReplyBar) Calculate(double availableWidth) =>
                OverlayLayoutCalculator.Calculate(
                rect,
                display.WorkArea,
                display.DpiScaleX,
                display.DpiScaleY,
                currentConfig.OverlayPosition,
                MeasureDesiredHeight(availableWidth),
                replyWidthDip,
                replyHeight?.Invoke(Math.Min(replyWidthDip, display.WorkArea.Width / display.DpiScaleX)) ??
                    ReplyBarWindow.PreferredHeightDip,
                currentConfig.OverlayGapDip,
                preferredWidthDip: preferredWidthDip, overlayVisible: IsVisible);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or OverflowException)
        {
            System.Diagnostics.Trace.TraceInformation("Overlay layout deferred ({0}).", ex.GetType().Name);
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
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or OverflowException)
        {
            System.Diagnostics.Trace.TraceInformation("Preview display query deferred ({0}).", ex.GetType().Name);
            return new PhysicalRect(48, 420, 480, 120);
        }
    }

    private void QueueReposition()
    {
        if (closed || repositionQueued || Dispatcher.HasShutdownStarted) return;
        repositionQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            repositionQueued = false;
            Reposition();
        });
    }

    private void Reposition()
    {
        if (closed) return;
        currentLayout = ComputeLayout().Overlay;
        SetSuspendedNoSpace(currentLayout?.SuspendedNoSpace == true);
        RefreshVisibility();
    }

    private long placementVersion;

    private void ReportPlacement(PhysicalRect? bounds)
    {
        if (lastPlacement == (bounds, suspendedNoSpace)) return;
        lastPlacement = (bounds, suspendedNoSpace);
        PlacementChanged?.Invoke();
    }

    private void HideOverlay()
    {
        if (IsVisible) Hide();
        ReportPlacement(null);
    }

    private void RefreshVisibility()
    {
        if (closed) return;
        long version = ++placementVersion;
        if (!(userVisible || previewMode) || currentLayout is not { SuspendedNoSpace: false } layout ||
            (items.Count == 0 && !noticeTimer.IsEnabled) || GetEffectiveCaptureRect() is not { } capture)
        {
            HideOverlay();
            return;
        }
        if (IsVisible && (hwnd == 0 || Win32WindowStyles.GetPhysicalBounds(hwnd) is not { } old ||
            capture.Intersects(old)))
        {
            Hide();
            if (hwnd == 0) { ReportPlacement(null); return; }
        }
        if (!IsVisible) hwnd = new WindowInteropHelper(this).EnsureHandle();
        // The previous slot's height limit also constrains the native move. Lift it
        // before verifying a taller placement, or the clipped window stays hidden.
        if (MaxHeight < layout.WorkAreaBoundsDip.Height) MaxHeight = layout.MaxHeightDip;
        bool Verify() => TryPlaceAndVerify(layout.PhysicalBounds, capture,
            () => Win32WindowStyles.GetPhysicalBounds(hwnd),
            () => Win32WindowStyles.MoveWindowPhysical(hwnd, layout.PhysicalBounds, noActivate: true));
        if (!Verify()) { HideOverlay(); return; }
        RootGrid.VerticalAlignment = layout.ActualPosition == LayoutSide.Below ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        MaxHeight = layout.MaxHeightDip;
        Width = layout.WorkAreaBoundsDip.Width;
        Height = layout.WorkAreaBoundsDip.Height;
        if (!Verify()) { HideOverlay(); return; }
        void Recheck()
        {
            if (closed || placementVersion != version || !IsVisible) return;
            if (Verify()) ReportPlacement(layout.PhysicalBounds);
            else HideOverlay();
        }
        if (!IsVisible)
        {
            Show();
            Recheck();
        }
        else ReportPlacement(layout.PhysicalBounds);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, Recheck);
    }

    internal static bool TryPlaceAndVerify(PhysicalRect target, PhysicalRect capture,
        Func<PhysicalRect?> read, Func<bool> move)
    {
        if (target.Width <= 0 || target.Height <= 0 || capture.Intersects(target)) return false;
        bool Safe() => read() is { } actual && actual == target && !capture.Intersects(actual);
        if (Safe()) return true;
        for (int i = 0; i < 2; i++)
            if (move() && Safe()) return true;
        return false;
    }

    private void LinesScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentHeightChange != 0 || e.ViewportHeightChange != 0)
            LinesScroll.ScrollToEnd();
    }

    private void SetSuspendedNoSpace(bool value)
    {
        if (suspendedNoSpace == value) return;
        suspendedNoSpace = value;
        onSuspendedNoSpaceChanged(value);
    }

    private bool SyncItems(IReadOnlyList<ChatMessage> messages, bool animateNew)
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

        var desiredSeqs = desired.Select(m => m.Seq).ToHashSet();
        bool changed = false;
        for (int i = items.Count - 1; i >= 0; i--)
        {
            if (desiredSeqs.Contains(items[i].Seq)) continue;
            items.RemoveAt(i);
            changed = true;
        }
        for (int i = 0; i < desired.Count; i++)
        {
            var msg = desired[i];
            string prefix = string.IsNullOrWhiteSpace(msg.SenderName) ? "" : $"[{msg.SenderName}] ";
            string? original = currentConfig.ShowOriginalInOverlay
                ? msg.Body.Replace('\r', ' ').Replace('\n', ' ') : null;
            int index = i;
            while (index < items.Count && items[index].Seq != msg.Seq) index++;
            bool isNew = index == items.Count;
            if (!isNew)
            {
                if (index != i) { items.Move(index, i); changed = true; }
                var existing = items[i];
                if (existing.Channel == msg.Channel && existing.SenderPrefix == prefix &&
                    existing.TranslatedBody == msg.TranslatedText && existing.OriginalBody == original)
                {
                    existing.ApplyStyle(cardBg, cardBorder, fontSize, lineHeight, alignment, maxWidth);
                    continue;
                }
            }
            var (channelBrush, senderBrush) = GetChannelBrushes(msg.Channel);
            var item = new OverlayLineItem(msg.Seq, msg.Channel, prefix, msg.TranslatedText!, original, channelBrush, senderBrush,
                cardBg, cardBorder, fontSize, lineHeight, alignment, maxWidth, animateNew && isNew);
            if (isNew) items.Insert(i, item);
            else items[i] = item;
            changed = true;
        }
        return changed;
    }

    private (Brush CardBg, Brush CardBorder, double FontSize, double LineHeight, HorizontalAlignment Alignment, double MaxWidth) BuildStyleBrushes()
    {
        double opacity = Math.Clamp(currentConfig.OverlayOpacity, 0.3, 1.0);
        if (cardBrushes?.Opacity != opacity) cardBrushes = BuildCardBrushes(opacity);
        double fontSize = Math.Clamp(currentConfig.FontSizeDip, 11, 30);
        double lineHeight = Math.Round(fontSize * 1.4, 1);
        var alignment = currentConfig.OverlayCompactWidth ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
        double maxWidth = Math.Clamp(currentConfig.OverlayMaxWidthDip, 180, 720);
        return (cardBrushes.Value.Background, cardBrushes.Value.Border, fontSize, lineHeight, alignment, maxWidth);
    }

    private static (double Opacity, Brush Background, Brush Border) BuildCardBrushes(double opacity)
    {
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

        return (opacity, cardBg, cardBorder);
    }

    internal double MeasureDesiredHeight(double availableWidth)
    {
        LinesList.Measure(new Size(availableWidth, double.PositiveInfinity));
        TimeoutNotice.Measure(new Size(availableWidth, double.PositiveInfinity));
        return Math.Max(48, LinesList.DesiredSize.Height + TimeoutNotice.DesiredSize.Height);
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
        if (!previewMode) VisibilityRecorded?.Invoke(IsVisible, target == 0);
        var anim = new DoubleAnimation(target, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        LinesScroll.BeginAnimation(OpacityProperty, anim);
    }

    internal static (Brush Channel, Brush Sender) GetChannelBrushes(ChatChannel channel) =>
        ChannelPalette.GetValueOrDefault(channel, ChannelPalette[ChatChannel.Unknown]);

    private static readonly Dictionary<ChatChannel, (Brush Channel, Brush Sender)> ChannelPalette =
        Enum.GetValues<ChatChannel>().ToDictionary(channel => channel, CreateChannelBrushes);

    private static (Brush Channel, Brush Sender) CreateChannelBrushes(ChatChannel channel) => channel switch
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
