using System.ComponentModel;
using System.Runtime.InteropServices;
using OwTranslator.Ocr.Capture;

namespace OwTranslator.App.Overlay;

public sealed record DisplayWorkArea(PhysicalRect MonitorBounds, PhysicalRect WorkArea,
    double DpiScaleX, double DpiScaleY);

/// <summary>Call from the application's Per-Monitor V2 DPI context. All Win32 bounds use desktop pixels.</summary>
public static class DisplayWorkAreaProvider
{
    public static DisplayWorkArea GetFor(PhysicalRect captureRect)
    {
        if (captureRect.Width <= 0 || captureRect.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(captureRect));
        var center = new NativePoint
        {
            X = checked(captureRect.X + captureRect.Width / 2),
            Y = checked(captureRect.Y + captureRect.Height / 2)
        };
        nint monitor = MonitorFromPoint(center, 0); // MONITOR_DEFAULTTONULL
        if (monitor == 0) throw new InvalidOperationException("The capture center is outside the attached displays.");

        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfoW(monitor, ref info)) throw new Win32Exception(Marshal.GetLastWin32Error());
        int hr = GetDpiForMonitor(monitor, 0, out uint dpiX, out uint dpiY); // MDT_EFFECTIVE_DPI
        Marshal.ThrowExceptionForHR(hr);
        if (dpiX == 0 || dpiY == 0) throw new InvalidOperationException("Monitor DPI is unavailable.");
        return new(info.Monitor.ToPhysical(), info.Work.ToPhysical(), dpiX / 96d, dpiY / 96d);
    }

    public static PhysicalRect GetVirtualDesktopBounds()
    {
        const int xVirtualScreen = 76, yVirtualScreen = 77, cxVirtualScreen = 78, cyVirtualScreen = 79;
        var bounds = new PhysicalRect(GetSystemMetrics(xVirtualScreen), GetSystemMetrics(yVirtualScreen),
            GetSystemMetrics(cxVirtualScreen), GetSystemMetrics(cyVirtualScreen));
        if (bounds.Width <= 0 || bounds.Height <= 0)
            throw new InvalidOperationException("Virtual desktop bounds are unavailable.");
        return bounds;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
        public readonly PhysicalRect ToPhysical() => new(Left, Top, checked(Right - Left), checked(Bottom - Top));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public uint Size;
        public NativeRect Monitor, Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(NativePoint point, uint flags);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(nint monitor, int type, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}
