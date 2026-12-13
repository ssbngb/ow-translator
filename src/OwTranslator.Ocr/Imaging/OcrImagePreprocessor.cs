using OwTranslator.Core.Models;

namespace OwTranslator.Ocr.Imaging;

public sealed record ScaledOcrImage(int Width, int Height, int Stride, byte[] BgraData);

public static class OcrImagePreprocessor
{
    public static (int Width, int Height) GetScaledDimensions(int width, int height, double scale)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (!double.IsFinite(scale) || scale <= 0) throw new ArgumentOutOfRangeException(nameof(scale));
        return (Dimension(width, scale), Dimension(height, scale));
    }

    private static int Dimension(int original, double scale)
    {
        double size = Math.Round(original * scale, MidpointRounding.AwayFromZero);
        if (size < 1 || size > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(scale));
        return (int)size;
    }

    public static ScaledOcrImage Resize(CaptureFrame frame, double scale) => ResizeInto(frame, scale, null);

    internal static ScaledOcrImage ResizeInto(CaptureFrame frame, double scale, byte[]? reusable)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var (width, height) = GetScaledDimensions(frame.Width, frame.Height, scale);
        int stride = checked(width * 4);
        int length = checked(stride * height);
        var data = reusable?.Length == length ? reusable : GC.AllocateUninitializedArray<byte>(length);
        if (width == frame.Width && height == frame.Height)
        {
            for (int row = 0; row < height; row++)
            {
                frame.BgraData.AsSpan(row * frame.Stride, stride).CopyTo(data.AsSpan(row * stride));
                for (int i = row * stride + 3; i < (row + 1) * stride; i += 4) data[i] = 255;
            }
            return new(width, height, stride, data);
        }

        Span<AxisSample> columns = width <= 1024 ? stackalloc AxisSample[width] : new AxisSample[width];
        for (int x = 0; x < width; x++) columns[x] = SampleAxis(x, width, frame.Width, 4);
        for (int y = 0; y < height; y++)
        {
            var rows = SampleAxis(y, height, frame.Height, frame.Stride);
            for (int x = 0; x < width; x++)
            {
                var cols = columns[x];
                int topLeft = rows.First + cols.First, topRight = rows.First + cols.Second;
                int bottomLeft = rows.Second + cols.First, bottomRight = rows.Second + cols.Second;
                int dest = y * stride + 4 * x;
                for (int c = 0; c < 3; c++)
                {
                    var src = frame.BgraData;
                    double top = src[topLeft + c] + (src[topRight + c] - src[topLeft + c]) * cols.Weight;
                    double bottom = src[bottomLeft + c] + (src[bottomRight + c] - src[bottomLeft + c]) * cols.Weight;
                    data[dest + c] = (byte)Math.Round(top + (bottom - top) * rows.Weight, MidpointRounding.AwayFromZero);
                }
                data[dest + 3] = 255;
            }
        }
        return new(width, height, stride, data);
    }

    private readonly record struct AxisSample(int First, int Second, double Weight);

    private static AxisSample SampleAxis(int index, int scaled, int original, int step)
    {
        double position = Math.Clamp((index + 0.5) * original / scaled - 0.5, 0, original - 1);
        int first = (int)position;
        return new(first * step, Math.Min(first + 1, original - 1) * step, position - first);
    }
}
