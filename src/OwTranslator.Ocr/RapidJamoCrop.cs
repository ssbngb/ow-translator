using OwTranslator.Core.Models;
using SkiaSharp;

namespace OwTranslator.Ocr;

// A Chinese player name can dominate the score for a whole line of tiny Korean
// consonants. Isolate two short ink clusters at native resolution, excluding the
// separator. Full-height digits and Han characters must keep their original read.
internal static class RapidJamoCrop
{
    internal static SKBitmap? TryCreate(CaptureFrame frame, RectD bounds, string text)
    {
        int separator = text.AsSpan().IndexOfAny(':', '：');
        if (separator < 3 || text[0] != '[' || text[separator - 1] != ']') return null;
        var body = text.AsSpan(separator + 1).Trim();
        if (body.Length is < 1 or > 3 || !body.ContainsAnyInRange('一', '鿿')) return null;

        int top = Math.Max(0, (int)bounds.Top), bottom = Math.Min(frame.Height, (int)Math.Ceiling(bounds.Bottom));
        int h = bottom - top;
        if (h is < 14 or > 100) return null;
        int right = Math.Min(frame.Width, (int)Math.Ceiling(bounds.Right));
        int left = Math.Max((int)bounds.Left, right - 2 * h);
        int Brightness(int x, int y)
        {
            int i = frame.Stride * y + 4 * x;
            var data = frame.BgraData;
            return Math.Max(data[i], Math.Max(data[i + 1], data[i + 2]));
        }
        int peak = 0;
        for (int y = top; y < bottom; y++)
        for (int x = left; x < right; x++) peak = Math.Max(peak, Brightness(x, y));
        if (peak < 90) return null;
        int threshold = (peak * 3 + 2) / 5;
        int x1 = right, x2 = left, y1 = bottom, y2 = top, clusters = 0;
        for (int x = right - 1; x >= left; x--)
        {
            for (int y = top; y < bottom; y++)
            {
                if (Brightness(x, y) < threshold) continue;
                if (clusters == 0 || x1 - x > h / 7)
                {
                    if (++clusters == 3) break;
                }
                x1 = x;
                x2 = Math.Max(x2, x);
                y1 = Math.Min(y1, y);
                y2 = Math.Max(y2, y);
            }
            if (clusters == 3) break;
        }
        int width = x2 - x1 + 1, height = y2 - y1 + 1;
        if (clusters != 3 || height < h * .18 || height > h * .45 || width < h * .85 || width > h * 1.6 ||
            Math.Abs(y1 + y2 - top - bottom) > h * .35) return null;

        // Bare consonants occupy roughly 40% of the model's line height.
        int pad = (int)Math.Round(height * .75);
        var mask = new SKBitmap(width + pad * 2, height + pad * 2, SKColorType.Bgra8888, SKAlphaType.Opaque);
        mask.Erase(SKColors.White);
        for (int y = y1; y <= y2; y++)
        for (int x = x1; x <= x2; x++)
            if (Brightness(x, y) >= threshold) mask.SetPixel(x - x1 + pad, y - y1 + pad, SKColors.Black);
        return mask;
    }
}
