using OwTranslator.Core.Models;

namespace OwTranslator.Core.Pipeline;

public static class PixelDiffDetector
{
    // Fixed sampling cost even for a very large region. Padding and alpha are never read.
    public static ulong Signature(CaptureFrame frame)
    {
        const ulong prime = 1099511628211UL;
        ulong hash = (14695981039346656037UL ^ (uint)frame.Width) * prime;
        hash = (hash ^ (uint)frame.Height) * prime;
        int cols = Math.Min(frame.Width, 32), rows = Math.Min(frame.Height, 16);
        for (int row = 0; row < rows; row++)
        {
            int offset = (row * (frame.Height - 1) / Math.Max(1, rows - 1)) * frame.Stride;
            for (int col = 0; col < cols; col++)
            {
                int pixel = offset + col * (frame.Width - 1) / Math.Max(1, cols - 1) * 4;
                uint bgr = (uint)(frame.BgraData[pixel] | frame.BgraData[pixel + 1] << 8 | frame.BgraData[pixel + 2] << 16);
                hash = (hash ^ bgr) * prime;
            }
        }
        return hash;
    }

    internal static bool SameBgr(CaptureFrame a, CaptureFrame b)
    {
        if (a.Width != b.Width || a.Height != b.Height) return false;
        for (int y = 0; y < a.Height; y++)
        {
            var left = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(a.BgraData.AsSpan(y * a.Stride, a.Width * 4));
            var right = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(b.BgraData.AsSpan(y * b.Stride, b.Width * 4));
            for (int x = 0; x < left.Length; x++)
                if (((left[x] ^ right[x]) & 0x00ffffff) != 0) return false;
        }
        return true;
    }
}
