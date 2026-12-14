using System.Numerics;
using System.Runtime.InteropServices;

namespace OwTranslator.Core.Models;

/// <summary>Owns a top-down BGRA8888 buffer. The producer transfers ownership at construction.</summary>
public sealed class CaptureFrame
{
    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public byte[] BgraData { get; }
    public long CapturedAtMs { get; }
    public long CaptureGeneration { get; }
    public long TimelineEpoch { get; }

    public CaptureFrame(int width, int height, int stride, byte[] bgraData,
        long capturedAtMs, long captureGeneration, long timelineEpoch)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentNullException.ThrowIfNull(bgraData);
        if (stride < (long)width * 4)
            throw new ArgumentOutOfRangeException(nameof(stride), "Each row needs at least four bytes per pixel.");
        long byteCount = (long)stride * height;
        if (byteCount > 16 * 1024 * 1024 || byteCount != bgraData.Length)
            throw new ArgumentException("The buffer must contain stride × height bytes, up to 16 MiB.", nameof(bgraData));

        Width = width;
        Height = height;
        Stride = stride;
        BgraData = bgraData;
        CapturedAtMs = capturedAtMs;
        CaptureGeneration = captureGeneration;
        TimelineEpoch = timelineEpoch;

        ForceOpaqueAlpha(bgraData, width, height, stride);
    }

    internal static void ForceOpaqueAlpha(byte[] bgraData, int width, int height, int stride)
    {
        if (BitConverter.IsLittleEndian)
        {
            const uint alphaMask = 0xFF000000u;
            var alphaVec = Vector.Create(alphaMask);
            int vecCount = Vector<uint>.Count;
            int rowBytes = width * 4;
            for (int y = 0; y < height; y++)
            {
                var pixels = MemoryMarshal.Cast<byte, uint>(bgraData.AsSpan(y * stride, rowBytes));
                int x = 0;
                if (Vector.IsHardwareAccelerated)
                {
                    int limit = pixels.Length - vecCount;
                    for (; x <= limit; x += vecCount)
                        (Vector.LoadUnsafe(ref pixels[x]) | alphaVec).StoreUnsafe(ref pixels[x]);
                }
                for (; x < pixels.Length; x++)
                    pixels[x] |= alphaMask;
            }
            return;
        }

        for (int y = 0; y < height; y++)
        {
            int row = y * stride;
            for (int x = 0; x < width; x++)
                bgraData[row + x * 4 + 3] = 255;
        }
    }
}
