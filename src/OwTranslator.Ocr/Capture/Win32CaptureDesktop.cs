using System.ComponentModel;
using System.Runtime.InteropServices;

namespace OwTranslator.Ocr.Capture;

internal sealed class Win32CaptureDesktop : ICaptureDesktop, IDisposable
{
    private readonly object surfaceLock = new();
    private nint memoryDc, dibBitmap, previousBitmap, dibBits;
    private int cachedWidth, cachedHeight;
    private long cachedGeneration = -1;
    private volatile bool disposed;

    public byte[] CopyPixels(PhysicalRect rect) => CopyPixels(rect, null, 0);

    internal byte[] CopyPixels(PhysicalRect rect, byte[]? reusable, long displayGeneration = 0)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (rect.Width <= 0 || rect.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(rect), "Capture rectangle must have positive dimensions.");
        nint screen = GetDC(0);
        if (screen == 0) throw LastError();
        try
        {
            lock (surfaceLock)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (memoryDc == 0 || cachedWidth != rect.Width || cachedHeight != rect.Height ||
                    cachedGeneration != displayGeneration)
                {
                    ReleaseSurfaceLocked();
                    nint memory = CreateCompatibleDC(screen);
                    if (memory == 0) throw LastError();
                    nint bitmap = 0, previous = 0;
                    try
                    {
                        BitmapInfo info = new() { Size = 40, Width = rect.Width, Height = -rect.Height, Planes = 1, BitCount = 32 };
                        bitmap = CreateDIBSection(memory, ref info, 0, out nint bits, 0, 0);
                        if (bitmap == 0 || bits == 0) throw LastError();
                        previous = SelectObject(memory, bitmap);
                        if (previous == 0 || previous == -1) throw LastError();
                        memoryDc = memory;
                        dibBitmap = bitmap;
                        previousBitmap = previous;
                        dibBits = bits;
                        cachedWidth = rect.Width;
                        cachedHeight = rect.Height;
                        cachedGeneration = displayGeneration;
                    }
                    catch
                    {
                        if (previous != 0 && previous != -1) SelectObject(memory, previous);
                        DeleteDC(memory);
                        if (bitmap != 0) DeleteObject(bitmap);
                        throw;
                    }
                }

                if (!BitBlt(memoryDc, 0, 0, rect.Width, rect.Height, screen, rect.X, rect.Y, 0x00CC0020 /* SRCCOPY */) ||
                    !GdiFlush())
                {
                    int error = Marshal.GetLastPInvokeError();
                    ReleaseSurfaceLocked();
                    throw new Win32Exception(error);
                }

                int length = checked(rect.Width * 4 * rect.Height);
                byte[] bytes = reusable?.Length == length ? reusable : GC.AllocateUninitializedArray<byte>(length);
                Marshal.Copy(dibBits, bytes, 0, bytes.Length);
                return bytes;
            }
        }
        finally
        {
            ReleaseDC(0, screen);
        }
    }

    internal void InvalidateSurface()
    {
        lock (surfaceLock) ReleaseSurfaceLocked();
    }

    private void ReleaseSurfaceLocked()
    {
        if (memoryDc != 0)
        {
            if (previousBitmap != 0 && previousBitmap != -1) SelectObject(memoryDc, previousBitmap);
            DeleteDC(memoryDc);
            memoryDc = 0;
            previousBitmap = 0;
        }
        if (dibBitmap != 0)
        {
            DeleteObject(dibBitmap);
            dibBitmap = 0;
        }
        dibBits = 0;
        cachedWidth = cachedHeight = 0;
        cachedGeneration = -1;
    }

    public void Dispose()
    {
        lock (surfaceLock)
        {
            if (disposed) return;
            disposed = true;
            ReleaseSurfaceLocked();
        }
        GC.SuppressFinalize(this);
    }

    ~Win32CaptureDesktop() => ReleaseSurfaceLocked();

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
    [DllImport("gdi32.dll", SetLastError = true)] private static extern bool GdiFlush();
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
}
