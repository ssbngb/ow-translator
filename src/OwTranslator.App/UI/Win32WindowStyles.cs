using System.Runtime.InteropServices;
using OwTranslator.Ocr.Capture;

namespace OwTranslator.App.UI;

internal static class Win32WindowStyles
{
    public const int WmDisplayChange = 0x007E;
    private const int GwlExStyle = -20;
    private const nint WsExTransparent = 0x00000020;
    private const nint WsExToolWindow = 0x00000080;
    private const nint WsExTopmost = 0x00000008;
    private const nint WsExLayered = 0x00080000;
    private const nint WsExNoActivate = 0x08000000;

    private static readonly nint HwndTopmost = -1;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNoOwnerZOrder = 0x0200;
    private const uint SwpFrameChanged = 0x0020;
    private const uint SwpShowWindow = 0x0040;
    private const int DwmwaUseImmersiveDarkMode = 20;

    public static void ApplyClickThroughOverlayStyles(nint hwnd)
    {
        if (hwnd == 0) return;
        nint style = GetWindowLongPtr(hwnd, GwlExStyle);
        style |= WsExLayered | WsExTransparent | WsExNoActivate | WsExTopmost | WsExToolWindow;
        SetWindowLongPtr(hwnd, GwlExStyle, style);
        SetWindowPos(hwnd, HwndTopmost, 0, 0, 0, 0, 0x0001 | 0x0002 | SwpNoActivate | SwpFrameChanged);
    }

    public static void ApplyTopmostToolWindowStyles(nint hwnd)
    {
        if (hwnd == 0) return;
        nint style = GetWindowLongPtr(hwnd, GwlExStyle);
        style |= WsExToolWindow | WsExTopmost;
        SetWindowLongPtr(hwnd, GwlExStyle, style);
        SetWindowPos(hwnd, HwndTopmost, 0, 0, 0, 0, 0x0001 | 0x0002 | SwpNoActivate | SwpFrameChanged);
    }

    public static void ApplyDarkTitleBar(nint hwnd) => ApplyTitleBarTheme(hwnd, dark: true);

    public static void ApplyTitleBarTheme(nint hwnd, bool dark)
    {
        if (hwnd == 0) return;
        int flag = dark ? 1 : 0;
        _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref flag, sizeof(int));
    }

    public static bool MoveWindowPhysical(nint hwnd, PhysicalRect bounds, bool noActivate, bool show = false)
    {
        if (hwnd == 0 || bounds.Width <= 0 || bounds.Height <= 0) return false;
        uint flags = SwpNoOwnerZOrder | (noActivate ? SwpNoActivate : 0u) | (show ? SwpShowWindow : 0u);
        return SetWindowPos(hwnd, HwndTopmost, bounds.X, bounds.Y, bounds.Width, bounds.Height, flags);
    }

    public static nint GetCurrentForegroundWindow() => GetForegroundWindow();

    public static bool HasPhysicalBounds(nint hwnd, PhysicalRect bounds) =>
        GetPhysicalBounds(hwnd) == bounds;

    public static PhysicalRect? GetPhysicalBounds(nint hwnd) => GetWindowRect(hwnd, out var rect)
        ? new(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top) : null;

    public static bool TryActivateWindow(nint hwnd) => hwnd != 0 && SetForegroundWindow(hwnd);

    private static nint GetWindowLongPtr(nint hwnd, int index) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hwnd, index) : GetWindowLong32(hwnd, index);

    private static nint SetWindowLongPtr(nint hwnd, int index, nint value) =>
        IntPtr.Size == 8 ? SetWindowLongPtr64(hwnd, index, value) : SetWindowLong32(hwnd, index, value);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern nint GetWindowLong32(nint hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr64(nint hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern nint SetWindowLong32(nint hwnd, int index, nint value);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr64(nint hwnd, int index, nint value);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hwnd, nint hwndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hwnd, out NativeRect rect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hwnd);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
}
