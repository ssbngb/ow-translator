using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using OwTranslator.Core.Models;

namespace OwTranslator.Ocr.Imaging;

public sealed record ScaledOcrImage(int Width, int Height, int Stride, byte[] BgraData);

public static class OcrImagePreprocessor
{
    // The unique IEEE-754 double in [0, 255] where (x + 0.5) rounds up past an integer boundary.
    private const double BelowHalf = 0.49999999999999994;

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
                frame.BgraData.AsSpan(row * frame.Stride, stride).CopyTo(data.AsSpan(row * stride));
            ForceOpaqueAlpha(data);
            return new(width, height, stride, data);
        }

        byte[] src = frame.BgraData;
        Span<AxisSample> columns = width <= 1024 ? stackalloc AxisSample[width] : new AxisSample[width];
        for (int x = 0; x < width; x++) columns[x] = SampleAxis(x, width, frame.Width, 4);

        if (Avx.IsSupported && Sse41.IsSupported && BitConverter.IsLittleEndian)
        {
            ResizeAvx(src, frame.Height, frame.Stride, data, width, height, stride, columns);
            return new(width, height, stride, data);
        }

        ResizeScalar(src, frame.Height, frame.Stride, data, width, height, stride, columns);
        return new(width, height, stride, data);
    }

    private static void ResizeAvx(byte[] src, int srcHeight, int srcStride, byte[] data,
        int width, int height, int stride, ReadOnlySpan<AxisSample> columns)
    {
        ref byte srcBase = ref MemoryMarshal.GetArrayDataReference(src);
        ref byte dstBase = ref MemoryMarshal.GetArrayDataReference(data);
        ref AxisSample colBase = ref MemoryMarshal.GetReference(columns);
        var vHalf = Vector256.Create(0.5);
        var vBelowHalf = Vector256.Create(BelowHalf);

        for (int y = 0; y < height; y++)
        {
            var rows = SampleAxis(y, height, srcHeight, srcStride);
            ref byte row0 = ref Unsafe.Add(ref srcBase, rows.First);
            ref byte row1 = ref Unsafe.Add(ref srcBase, rows.Second);
            var vrw = Vector256.Create(rows.Weight);
            ref byte dst = ref Unsafe.Add(ref dstBase, y * stride);

            for (int x = 0; x < width; x++)
            {
                var cols = Unsafe.Add(ref colBase, x);
                int c0 = cols.First, c1 = cols.Second;
                var vcw = Vector256.Create(cols.Weight);

                var vtl = LoadPixelDoubles(ref Unsafe.Add(ref row0, c0));
                var vtr = LoadPixelDoubles(ref Unsafe.Add(ref row0, c1));
                var vbl = LoadPixelDoubles(ref Unsafe.Add(ref row1, c0));
                var vbr = LoadPixelDoubles(ref Unsafe.Add(ref row1, c1));

                var top = Avx.Add(vtl, Avx.Multiply(Avx.Subtract(vtr, vtl), vcw));
                var bot = Avx.Add(vbl, Avx.Multiply(Avx.Subtract(vbr, vbl), vcw));
                var val = Avx.Add(top, Avx.Multiply(Avx.Subtract(bot, top), vrw));
                var adjusted = Vector256.ConditionalSelect(
                    Vector256.Equals(val, vBelowHalf), Vector256<double>.Zero, Avx.Add(val, vHalf));
                var rounded = Avx.ConvertToVector128Int32WithTruncation(adjusted);
                uint pixel = (uint)rounded.GetElement(0) |
                    ((uint)rounded.GetElement(1) << 8) |
                    ((uint)rounded.GetElement(2) << 16) |
                    0xFF000000u;
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, x * 4), pixel);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> LoadPixelDoubles(ref byte pixelRef)
    {
        uint raw = Unsafe.ReadUnaligned<uint>(ref pixelRef);
        return Avx.ConvertToVector256Double(Sse41.ConvertToVector128Int32(Vector128.CreateScalarUnsafe(raw).AsByte()));
    }

    internal static void ResizeScalar(byte[] src, int srcWidth, int srcHeight, int srcStride, byte[] data,
        int width, int height, int stride)
    {
        Span<AxisSample> columns = width <= 1024 ? stackalloc AxisSample[width] : new AxisSample[width];
        for (int x = 0; x < width; x++) columns[x] = SampleAxis(x, width, srcWidth, 4);
        ResizeScalar(src, srcHeight, srcStride, data, width, height, stride, columns);
    }

    private static void ResizeScalar(byte[] src, int srcHeight, int srcStride, byte[] data,
        int width, int height, int stride, ReadOnlySpan<AxisSample> columns)
    {
        ref byte srcBase = ref MemoryMarshal.GetArrayDataReference(src);
        ref byte dstBase = ref MemoryMarshal.GetArrayDataReference(data);
        ref AxisSample colBase = ref MemoryMarshal.GetReference(columns);

        for (int y = 0; y < height; y++)
        {
            var rows = SampleAxis(y, height, srcHeight, srcStride);
            ref byte row0 = ref Unsafe.Add(ref srcBase, rows.First);
            ref byte row1 = ref Unsafe.Add(ref srcBase, rows.Second);
            double rw = rows.Weight;
            ref byte dst = ref Unsafe.Add(ref dstBase, y * stride);

            for (int x = 0; x < width; x++)
            {
                var cols = Unsafe.Add(ref colBase, x);
                int c0 = cols.First, c1 = cols.Second;
                double cw = cols.Weight;
                ref byte tl = ref Unsafe.Add(ref row0, c0);
                ref byte tr = ref Unsafe.Add(ref row0, c1);
                ref byte bl = ref Unsafe.Add(ref row1, c0);
                ref byte br = ref Unsafe.Add(ref row1, c1);

                double top0 = tl + (tr - tl) * cw;
                double bot0 = bl + (br - bl) * cw;
                Unsafe.Add(ref dst, x * 4) = RoundChannel(top0 + (bot0 - top0) * rw);

                byte tl1 = Unsafe.Add(ref tl, 1), tr1 = Unsafe.Add(ref tr, 1);
                byte bl1 = Unsafe.Add(ref bl, 1), br1 = Unsafe.Add(ref br, 1);
                double top1 = tl1 + (tr1 - tl1) * cw;
                double bot1 = bl1 + (br1 - bl1) * cw;
                Unsafe.Add(ref dst, x * 4 + 1) = RoundChannel(top1 + (bot1 - top1) * rw);

                byte tl2 = Unsafe.Add(ref tl, 2), tr2 = Unsafe.Add(ref tr, 2);
                byte bl2 = Unsafe.Add(ref bl, 2), br2 = Unsafe.Add(ref br, 2);
                double top2 = tl2 + (tr2 - tl2) * cw;
                double bot2 = bl2 + (br2 - bl2) * cw;
                Unsafe.Add(ref dst, x * 4 + 2) = RoundChannel(top2 + (bot2 - top2) * rw);

                Unsafe.Add(ref dst, x * 4 + 3) = 255;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte RoundChannel(double value) =>
        value == BelowHalf ? (byte)0 : (byte)(int)(value + 0.5);

    private static void ForceOpaqueAlpha(byte[] tightBgra)
    {
        if (BitConverter.IsLittleEndian)
        {
            const uint alphaMask = 0xFF000000u;
            var pixels = MemoryMarshal.Cast<byte, uint>(tightBgra.AsSpan());
            int x = 0;
            if (Vector.IsHardwareAccelerated)
            {
                var alphaVec = Vector.Create(alphaMask);
                int vecCount = Vector<uint>.Count;
                int limit = pixels.Length - vecCount;
                for (; x <= limit; x += vecCount)
                    (Vector.LoadUnsafe(ref pixels[x]) | alphaVec).StoreUnsafe(ref pixels[x]);
            }
            for (; x < pixels.Length; x++) pixels[x] |= alphaMask;
            return;
        }
        for (int i = 3; i < tightBgra.Length; i += 4) tightBgra[i] = 255;
    }

    private readonly record struct AxisSample(int First, int Second, double Weight);

    private static AxisSample SampleAxis(int index, int scaled, int original, int step)
    {
        double position = Math.Clamp((index + 0.5) * original / scaled - 0.5, 0, original - 1);
        int first = (int)position;
        return new(first * step, Math.Min(first + 1, original - 1) * step, position - first);
    }
}
