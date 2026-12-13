using System.ComponentModel;
using System.Runtime.InteropServices;

namespace OwTranslator.Ocr.Capture;

internal sealed class Win32CaptureDesktop : ICaptureDesktop
{
    public byte[] CopyPixels(PhysicalRect rect) => CopyPixels(rect, null);

    internal byte[] CopyPixels(PhysicalRect rect, byte[]? reusable)
    {
        nint screen = GetDC(0);
        if (screen == 0) throw LastError();
        nint memory = 0, bitmap = 0, previous = 0;
        try
        {
            memory = CreateCompatibleDC(screen);
            if (memory == 0) throw LastError();
            BitmapInfo info = new() { Size = 40, Width = rect.Width, Height = -rect.Height, Planes = 1, BitCount = 32 };
            bitmap = CreateDIBSection(memory, ref info, 0, out nint bits, 0, 0);
            if (bitmap == 0) throw LastError();
            previous = SelectObject(memory, bitmap);
            if (previous == 0 || previous == -1) throw LastError();
            if (!BitBlt(memory, 0, 0, rect.Width, rect.Height, screen, rect.X, rect.Y, 0x00CC0020 /* SRCCOPY */) ||
                !GdiFlush()) throw LastError();
            int length = checked(rect.Width * 4 * rect.Height);
            byte[] bytes = reusable?.Length == length ? reusable : GC.AllocateUninitializedArray<byte>(length);
            Marshal.Copy(bits, bytes, 0, bytes.Length);
            return bytes;
        }
        finally
        {
            if (previous != 0 && previous != -1) SelectObject(memory, previous);
            if (memory != 0) DeleteDC(memory);
            if (bitmap != 0) DeleteObject(bitmap);
            ReleaseDC(0, screen);
        }
    }

    private static Win32Exception LastError() => new(Marshal.GetLastPInvokeError());

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitCount;
        public uint Compression, SizeImage;
        public int XPelsPerMeter, YPelsPerMeter;
        public uint ClrUsed, ClrImportant, FirstColor;
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern nint CreateCompatibleDC(nint source);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern nint CreateDIBSection(nint dc, ref BitmapInfo info, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool BitBlt(nint dest, int dx, int dy, int width, int height, nint src, int sx, int sy, uint rop);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
}
