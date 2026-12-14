using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using OwTranslator.App.Overlay;
using OwTranslator.App.Runtime;
using OwTranslator.Core.Models;
using OwTranslator.Ocr.Capture;

namespace OwTranslator.App.UI;

public partial class CalibrationOverlayWindow : Window
{
    private static readonly SolidColorBrush AmberBorderBrush = Freeze(Color.FromRgb(245, 158, 11));
    private static readonly SolidColorBrush AmberTextBrush = Freeze(Color.FromRgb(251, 191, 36));
    private static readonly SolidColorBrush ValidAccentBrush = Freeze(Color.FromRgb(56, 189, 248));
    private static readonly SolidColorBrush InvalidAccentBrush = Freeze(Color.FromRgb(239, 68, 68));
    private static readonly SolidColorBrush ValidTextBrush = Freeze(Color.FromRgb(74, 222, 128));
    private static readonly SolidColorBrush ErrorTextBrush = Freeze(Color.FromRgb(248, 113, 113));

    private static SolidColorBrush Freeze(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private readonly AppRuntimeHost host;
    private readonly GameWindowLocator games = new();
    private readonly bool demoMode;
    private readonly PhysicalRect virtualDesktop;
    private bool isDragging;
    private Point startPhysical;
    private PhysicalRect? currentSelection;
    private bool currentValid;
    private readonly IReadOnlyList<PhysicalRect> monitors = Win32WindowMonitor.ReadMonitors();

    internal void InvalidateSelection()
    {
        isDragging = currentValid = false;
        if (IsMouseCaptured) ReleaseMouseCapture();
        ConfirmButton.IsEnabled = false;
        currentSelection = null;
        SelectionBorder.Visibility = SizeBadge.Visibility = Visibility.Collapsed;
        UpdateDimMasks(null);
        ValidationBanner.Text = "选区已失效，请重新框选。";
    }

    public PhysicalRect? SelectedPhysicalRect { get; private set; }

    public CalibrationOverlayWindow(AppRuntimeHost host)
    {
        this.host = host;
        var config = host.Config;
        demoMode = config.DemoMode;
        virtualDesktop = DisplayWorkAreaProvider.GetVirtualDesktopBounds();
        InitializeComponent();
        LostMouseCapture += (_, _) => { if (isDragging) InvalidateSelection(); };

        ModeHintText.Text = demoMode ? "[演示模式 · 任意桌面区域]" : "[游戏模式 · 相对 Overwatch.exe 客户区]";
        if (demoMode && config.TranslationMode != TranslationMode.LocalOnly)
            DemoWarningPill.Visibility = Visibility.Visible;

        SourceInitialized += (_, _) =>
        {
            nint hwnd = new WindowInteropHelper(this).Handle;
            Win32WindowStyles.ApplyTopmostToolWindowStyles(hwnd);
            Win32WindowStyles.MoveWindowPhysical(hwnd, virtualDesktop, noActivate: false, show: true);
        };

        Loaded += (_, _) =>
        {
            UpdateDimMasks(null);
            Activate();
            Focus();
        };

    }

    private void Canvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is FrameworkElement fe && IsInsideInteractiveButton(fe))
            return;

        isDragging = true;
        startPhysical = PointToScreen(e.GetPosition(this));
        Mouse.Capture(this);
        UpdateSelectionFromPhysical(startPhysical, startPhysical);
    }

    private void Canvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (!isDragging) return;
        Point nowPhysical = PointToScreen(e.GetPosition(this));
        UpdateSelectionFromPhysical(startPhysical, nowPhysical);
    }

    private void Canvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!isDragging) return;
        isDragging = false;
        Mouse.Capture(null);
        Point endPhysical = PointToScreen(e.GetPosition(this));
        UpdateSelectionFromPhysical(startPhysical, endPhysical);
    }

    private void UpdateSelectionFromPhysical(Point p1, Point p2)
    {
        int x = (int)Math.Round(Math.Min(p1.X, p2.X));
        int y = (int)Math.Round(Math.Min(p1.Y, p2.Y));
        int right = (int)Math.Round(Math.Max(p1.X, p2.X));
        int bottom = (int)Math.Round(Math.Max(p1.Y, p2.Y));
        int width = Math.Max(0, right - x);
        int height = Math.Max(0, bottom - y);

        var rect = new PhysicalRect(x, y, width, height);
        currentSelection = rect;

        Point topLeftLocal = PointFromScreen(new Point(x, y));
        Point bottomRightLocal = PointFromScreen(new Point(right, bottom));
        var localRect = new Rect(
            Math.Min(topLeftLocal.X, bottomRightLocal.X),
            Math.Min(topLeftLocal.Y, bottomRightLocal.Y),
            Math.Abs(bottomRightLocal.X - topLeftLocal.X),
            Math.Abs(bottomRightLocal.Y - topLeftLocal.Y));

        if (width < 20 || height < 20)
        {
            currentValid = false;
            ConfirmButton.IsEnabled = false;
            SelectionBorder.Visibility = Visibility.Visible;
            Canvas.SetLeft(SelectionBorder, localRect.X);
            Canvas.SetTop(SelectionBorder, localRect.Y);
            SelectionBorder.Width = Math.Max(2, localRect.Width);
            SelectionBorder.Height = Math.Max(2, localRect.Height);
            SelectionBorder.BorderBrush = AmberBorderBrush;
            SizeBadge.Visibility = Visibility.Collapsed;
            UpdateDimMasks(localRect);
            ValidationBanner.Foreground = AmberTextBrush;
            ValidationBanner.Text = $"选区过小（{width} × {height} px），请拖拽覆盖完整聊天区域";
            return;
        }

        bool sizeOk = host.ValidateSelectionRect(rect, monitors);
        string? errorMsg = null;
        if (!sizeOk)
        {
            errorMsg = $"选区 {width} × {height} px 包含屏幕空洞或超过 OCR 尺寸、16 MB 传输限制";
        }
        else if (!demoMode)
        {
            var game = games.Find();
            if (game == null || game.IsMinimized)
                errorMsg = "未检测到可见的 Overwatch.exe 游戏窗口（如无游戏调试，请先在仪表盘切换「演示模式」）";
            else if (!game.ClientRect.Contains(rect))
                errorMsg = "游戏模式下选区必须完全位于 Overwatch.exe 客户区内部";
        }

        currentValid = errorMsg == null;
        ConfirmButton.IsEnabled = currentValid;

        var accentBrush = currentValid ? ValidAccentBrush : InvalidAccentBrush;
        SelectionBorder.Visibility = Visibility.Visible;
        SelectionBorder.BorderBrush = accentBrush;
        Canvas.SetLeft(SelectionBorder, localRect.X);
        Canvas.SetTop(SelectionBorder, localRect.Y);
        SelectionBorder.Width = localRect.Width;
        SelectionBorder.Height = localRect.Height;

        SizeBadge.Visibility = Visibility.Visible;
        SizeBadge.BorderBrush = accentBrush;
        SizeBadgeText.Text = currentValid
            ? $"✓ {width} × {height} px · 坐标 ({x}, {y})"
            : $"✗ {width} × {height} px · 不合规";
        Canvas.SetLeft(SizeBadge, Math.Max(8, localRect.X));
        Canvas.SetTop(SizeBadge, Math.Max(8, localRect.Y - 30));

        UpdateDimMasks(localRect);

        if (currentValid)
        {
            ValidationBanner.Foreground = ValidTextBrush;
            ValidationBanner.Text = $"✓ 选区合规（{width} × {height} px），按 Enter 或点击「确认选区」保存";
        }
        else
        {
            ValidationBanner.Foreground = ErrorTextBrush;
            ValidationBanner.Text = errorMsg;
        }
    }

    private void UpdateDimMasks(Rect? hole)
    {
        double w = ActualWidth > 0 ? ActualWidth : SystemParameters.VirtualScreenWidth;
        double h = ActualHeight > 0 ? ActualHeight : SystemParameters.VirtualScreenHeight;
        if (hole is not { Width: > 0, Height: > 0 } r)
        {
            Canvas.SetLeft(DimTop, 0); Canvas.SetTop(DimTop, 0); DimTop.Width = w; DimTop.Height = h;
            DimBottom.Width = DimLeft.Width = DimRight.Width = 0;
            return;
        }

        double left = Math.Clamp(r.Left, 0, w);
        double top = Math.Clamp(r.Top, 0, h);
        double right = Math.Clamp(r.Right, 0, w);
        double bottom = Math.Clamp(r.Bottom, 0, h);

        Canvas.SetLeft(DimTop, 0); Canvas.SetTop(DimTop, 0); DimTop.Width = w; DimTop.Height = top;
        Canvas.SetLeft(DimBottom, 0); Canvas.SetTop(DimBottom, bottom); DimBottom.Width = w; DimBottom.Height = Math.Max(0, h - bottom);
        Canvas.SetLeft(DimLeft, 0); Canvas.SetTop(DimLeft, top); DimLeft.Width = left; DimLeft.Height = Math.Max(0, bottom - top);
        Canvas.SetLeft(DimRight, right); Canvas.SetTop(DimRight, top); DimRight.Width = Math.Max(0, w - right); DimRight.Height = Math.Max(0, bottom - top);
    }

    private void ConfirmSelection()
    {
        if (!currentValid || currentSelection is not { } rect) return;
        try
        {
            if (demoMode) host.SaveDemoCaptureRect(rect);
            else host.SaveGameCaptureAnchor(rect);
            SelectedPhysicalRect = rect;
            DialogResult = true;
            Close();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Trace.TraceInformation("Calibration save rejected ({0}).", ex.GetType().Name);
            ValidationBanner.Foreground = ErrorTextBrush;
            ValidationBanner.Text = "保存选区失败，请检查显示器布局和配置目录权限。";
        }
    }

    private void ConfirmButton_Click(object sender, RoutedEventArgs e) => ConfirmSelection();
    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            DialogResult = false;
            Close();
        }
        else if (e.Key == Key.Enter && currentValid)
        {
            e.Handled = true;
            ConfirmSelection();
        }
    }

    private static bool IsInsideInteractiveButton(DependencyObject? source)
    {
        while (source != null)
        {
            if (source is Button) return true;
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
    }
}
