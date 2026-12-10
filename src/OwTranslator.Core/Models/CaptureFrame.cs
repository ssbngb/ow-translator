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

        for (int y = 0; y < height; y++)
        {
            int row = y * stride;
            for (int x = 0; x < width; x++)
                bgraData[row + x * 4 + 3] = 255;
        }
    }
}
