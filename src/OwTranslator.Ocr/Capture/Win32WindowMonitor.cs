using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace OwTranslator.Ocr.Capture;

internal sealed class WindowStackChangedException : Exception;

public sealed class Win32WindowMonitor : IWindowMonitor
{
    public DesktopCaptureState ReadState(CaptureSelection selection)
    {
        var desktop = new PhysicalRect(GetSystemMetrics(76), GetSystemMetrics(77),
            GetSystemMetrics(78), GetSystemMetrics(79)); // SM_*VIRTUALSCREEN
        var windows = new List<CaptureWindow>();
        AddVisibleWindow(windows, selection.ReplyBarWindow, useExtendedFrameBounds: false);
        AddVisibleWindow(windows, selection.TranslationOverlayWindow, useExtendedFrameBounds: false);
        nint game = selection.GameWindow;
        uint pid = 0;
        PhysicalRect client = default;
        bool identified = false, minimized = false, visible = false;
        if (!selection.DemoMode && game != 0 && GetAncestor(game, 2 /* GA_ROOT */) == game)
        {
            GetWindowThreadProcessId(game, out pid);
            identified = pid != 0 && pid == selection.GameProcessId && IsOverwatchProcess(pid);
            minimized = IsIconic(game);
            visible = IsWindowVisible(game) && !IsCloaked(game);
            if (identified && !minimized && visible)
            {
                if (!GetClientRect(game, out var bounds)) throw WindowError(game);
                Point origin = new();
                if (!ClientToScreen(game, ref origin)) throw WindowError(game);
                client = new(origin.X, origin.Y, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top);
                var visited = new HashSet<nint> { game };
                for (nint hwnd = GetPreviousWindow(game); hwnd != 0; hwnd = GetPreviousWindow(hwnd))
                {
                    if (!visited.Add(hwnd) || visited.Count > 4096)
                        throw new WindowStackChangedException();
                    if (hwnd != selection.ReplyBarWindow && hwnd != selection.TranslationOverlayWindow)
                        AddVisibleWindow(windows, hwnd, useExtendedFrameBounds: true);
                }
            }
        }
        var monitors = GetSystemMetrics(80 /* SM_CMONITORS */) > 1 ? ReadMonitors() : null;
        return new(GetForegroundWindow(), pid, identified, minimized, client, desktop, windows, visible, monitors);
    }

    private static bool IsOverwatchProcess(uint pid) =>
        string.Equals(TryGetProcessFileName(pid), "Overwatch.exe", StringComparison.OrdinalIgnoreCase);

    public static string? DescribeWindowProcess(nint hwnd)
    {
        if (hwnd == 0) return null;
        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0) return null;
        if (pid == (uint)Environment.ProcessId) return "本软件窗口";
        return TryGetProcessFileName(pid);
    }

    private static string? TryGetProcessFileName(uint pid)
    {
        using var process = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (process.IsInvalid) return null;
        int size = 512;
        var path = new StringBuilder(size);
        if (!QueryFullProcessImageName(process, 0, path, ref size))
        {
            if (Marshal.GetLastPInvokeError() != 122 /* ERROR_INSUFFICIENT_BUFFER */) return null;
            size = 32768;
            path.EnsureCapacity(size);
            if (!QueryFullProcessImageName(process, 0, path, ref size)) return null;
        }
        string name = Path.GetFileName(path.ToString());
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    public static List<PhysicalRect> ReadMonitors()
    {
        var monitors = new List<PhysicalRect>();
        bool Collect(nint monitor, nint dc, ref NativeRect bounds, nint data)
        {
            monitors.Add(new(bounds.Left, bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top));
            return true;
        }
        if (!EnumDisplayMonitors(0, 0, Collect, 0)) throw LastError();
        return monitors;
    }

    internal static PhysicalRect ResolveWindowBounds(PhysicalRect windowRect, PhysicalRect? extendedFrameBounds,
        bool useExtendedFrameBounds) =>
        useExtendedFrameBounds && extendedFrameBounds is { Width: > 0, Height: > 0 } visible
            ? visible : windowRect;

    internal static bool TryGetWindowBounds(nint hwnd, bool useExtendedFrameBounds, out PhysicalRect bounds)
    {
        bounds = default;
        if (!GetWindowRect(hwnd, out var raw)) return false;
        var windowRect = new PhysicalRect(raw.Left, raw.Top, raw.Right - raw.Left, raw.Bottom - raw.Top);
        PhysicalRect? extended = null;
        if (useExtendedFrameBounds &&
            DwmGetWindowAttribute(hwnd, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out NativeRect frame,
                Marshal.SizeOf<NativeRect>()) == 0)
        {
            extended = new(frame.Left, frame.Top, frame.Right - frame.Left, frame.Bottom - frame.Top);
        }
        bounds = ResolveWindowBounds(windowRect, extended, useExtendedFrameBounds);
        return true;
    }

    private static void AddVisibleWindow(List<CaptureWindow> windows, nint hwnd, bool useExtendedFrameBounds)
    {
        if (hwnd == 0 || !IsWindowVisible(hwnd) || IsIconic(hwnd)) return;
        if (IsCloaked(hwnd)) return;
        if (!TryGetWindowBounds(hwnd, useExtendedFrameBounds, out var bounds)) throw WindowError(hwnd);
        // GetWindowLongW does not clear LastError when returning 0 for a valid window with no extended styles.
        Marshal.SetLastPInvokeError(0);
        int style = GetWindowLong(hwnd, -20 /* GWL_EXSTYLE */);
        if (style == 0 && Marshal.GetLastPInvokeError() != 0) throw WindowError(hwnd);
        byte alpha = 255;
        uint flags = 0;
        bool queried = (style & CaptureWindow.LayeredStyle) != 0 &&
            GetLayeredWindowAttributes(hwnd, out _, out alpha, out flags);
        windows.Add(CaptureWindow.FromLayerAttributes(hwnd, bounds, style, queried, flags, alpha));
    }

    private static Win32Exception LastError() => new(Marshal.GetLastPInvokeError());

    internal static nint GetPreviousWindow(nint hwnd)
    {
        // GetWindow does not clear LastError when legitimately returning NULL for the topmost window.
        Marshal.SetLastPInvokeError(0);
        nint previous = GetWindow(hwnd, 3 /* GW_HWNDPREV */);
        if (previous == 0)
        {
            int error = Marshal.GetLastPInvokeError();
            if (error == 1400 || !IsWindow(hwnd)) throw new WindowStackChangedException();
            if (error != 0) throw new Win32Exception(error);
        }
        return previous;
    }

    private static Exception WindowError(nint hwnd)
    {
        int error = Marshal.GetLastPInvokeError();
        return error == 1400 /* ERROR_INVALID_WINDOW_HANDLE */ || !IsWindow(hwnd)
            ? new WindowStackChangedException() : new Win32Exception(error);
    }

    private static bool IsCloaked(nint hwnd) =>
        DwmGetWindowAttribute(hwnd, 14 /* DWMWA_CLOAKED */, out int cloaked, sizeof(int)) == 0 && cloaked != 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    private delegate bool MonitorCallback(nint monitor, nint dc, ref NativeRect bounds, nint data);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorCallback callback, nint data);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll", SetLastError = true)] private static extern nint GetWindow(nint hwnd, uint command);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetClientRect(nint hwnd, out NativeRect rect);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool ClientToScreen(nint hwnd, ref Point point);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetWindowRect(nint hwnd, out NativeRect rect);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)] private static extern int GetWindowLong(nint hwnd, int index);
    [DllImport("user32.dll")] private static extern bool GetLayeredWindowAttributes(nint hwnd, out uint key, out byte alpha, out uint flags);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, uint attribute, out int value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, uint attribute, out NativeRect value, int size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder path, ref int size);
}
