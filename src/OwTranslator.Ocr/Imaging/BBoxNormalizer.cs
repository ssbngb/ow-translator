using OwTranslator.Core.Models;

namespace OwTranslator.Ocr.Imaging;

public static class BBoxNormalizer
{
    public static RectD FromPolygon((double X, double Y) p0, (double X, double Y) p1,
        (double X, double Y) p2, (double X, double Y) p3) =>
        new(Math.Min(Math.Min(p0.X, p1.X), Math.Min(p2.X, p3.X)),
            Math.Min(Math.Min(p0.Y, p1.Y), Math.Min(p2.Y, p3.Y)),
            Math.Max(Math.Max(p0.X, p1.X), Math.Max(p2.X, p3.X)),
            Math.Max(Math.Max(p0.Y, p1.Y), Math.Max(p2.Y, p3.Y)));

    public static RectD ToOriginal(RectD scaled, int origW, int origH, int scaledW, int scaledH)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(origW);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(origH);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(scaledW);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(scaledH);
        double sx = scaledW / (double)origW, sy = scaledH / (double)origH;
        double left = Math.Clamp(scaled.Left / sx, 0, origW);
        double top = Math.Clamp(scaled.Top / sy, 0, origH);
        return new(left, top, Math.Clamp(scaled.Right / sx, left, origW), Math.Clamp(scaled.Bottom / sy, top, origH));
    }
}
