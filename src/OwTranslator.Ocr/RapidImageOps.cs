using OwTranslator.Core.Models;

namespace OwTranslator.Ocr;

// Pure-managed image cropping, bilinear resampling, NCHW normalization, and
// OW chat foreground-channel classification. Replaces SkiaSharp (~11 MiB native).
internal static class RapidImageOps
{
    internal static (int Width, int Height) ComputeDetDimensions(int origWidth, int origHeight, int maxSide = 640)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(origWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(origHeight);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSide);
        double ratio = Math.Min(1.5, maxSide / (double)Math.Max(origWidth, origHeight));
        int w = Math.Max(32, (int)Math.Round(origWidth * ratio / 32.0) * 32);
        int h = Math.Max(32, (int)Math.Round(origHeight * ratio / 32.0) * 32);
        return (w, h);
    }

    internal static void CropResizeToNchw(
        byte[] bgra, int srcWidth, int srcHeight, int srcStride,
        double cropLeft, double cropTop, double cropRight, double cropBottom,
        int dstWidth, int dstHeight, Span<float> dstNchw,
        ReadOnlySpan<float> mean, ReadOnlySpan<float> norm,
        int batchIndex = 0, int batchWidth = 0, bool useBicubic = false)
    {
        int rowWidth = batchWidth > 0 ? batchWidth : dstWidth;
        int plane = checked(dstHeight * rowWidth);
        int sampleBase = checked(batchIndex * plane * 3);

        double left = Math.Clamp(cropLeft, 0, srcWidth - 1);
        double top = Math.Clamp(cropTop, 0, srcHeight - 1);
        double right = Math.Clamp(cropRight, left + 1, srcWidth);
        double bottom = Math.Clamp(cropBottom, top + 1, srcHeight);
        double cropW = right - left;
        double cropH = bottom - top;
        double maxX = right - 1.0;
        double maxY = bottom - 1.0;

        float m0 = mean[0], m1 = mean[1], m2 = mean[2];
        float n0 = norm[0], n1 = norm[1], n2 = norm[2];

        if (dstWidth > 0 && dstHeight > 0 && useBicubic)
        {
            CropResizeBicubicToNchw(bgra, srcWidth, srcHeight, srcStride,
                left, top, right, bottom, dstWidth, dstHeight, dstNchw,
                m0, m1, m2, n0, n1, n2, sampleBase, plane, rowWidth);
            return;
        }

        Span<int> x0s = dstWidth <= 2048 ? stackalloc int[dstWidth] : new int[dstWidth];
        Span<int> x1s = dstWidth <= 2048 ? stackalloc int[dstWidth] : new int[dstWidth];
        Span<float> wxs = dstWidth <= 2048 ? stackalloc float[dstWidth] : new float[dstWidth];

        for (int x = 0; x < dstWidth; x++)
        {
            double sx = Math.Clamp(left + (x + 0.5) * cropW / dstWidth - 0.5, left, maxX);
            int ix0 = (int)Math.Floor(sx);
            int ix1 = Math.Min(ix0 + 1, srcWidth - 1);
            x0s[x] = ix0 * 4;
            x1s[x] = ix1 * 4;
            wxs[x] = (float)(sx - ix0);
        }

        int p0Base = sampleBase;
        int p1Base = sampleBase + plane;
        int p2Base = sampleBase + 2 * plane;

        for (int y = 0; y < dstHeight; y++)
        {
            double sy = Math.Clamp(top + (y + 0.5) * cropH / dstHeight - 0.5, top, maxY);
            int iy0 = (int)Math.Floor(sy);
            int iy1 = Math.Min(iy0 + 1, srcHeight - 1);
            float wy = (float)(sy - iy0);
            float invWy = 1f - wy;
            int row0 = iy0 * srcStride;
            int row1 = iy1 * srcStride;
            int dstRow = y * rowWidth;

            for (int x = 0; x < dstWidth; x++)
            {
                int o0 = x0s[x], o1 = x1s[x];
                float wx = wxs[x], invWx = 1f - wx;
                float w00 = invWx * invWy, w10 = wx * invWy, w01 = invWx * wy, w11 = wx * wy;
                int p00 = row0 + o0, p10 = row0 + o1, p01 = row1 + o0, p11 = row1 + o1;

                float b = bgra[p00] * w00 + bgra[p10] * w10 + bgra[p01] * w01 + bgra[p11] * w11;
                float g = bgra[p00 + 1] * w00 + bgra[p10 + 1] * w10 + bgra[p01 + 1] * w01 + bgra[p11 + 1] * w11;
                float r = bgra[p00 + 2] * w00 + bgra[p10 + 2] * w10 + bgra[p01 + 2] * w01 + bgra[p11 + 2] * w11;

                int idx = dstRow + x;
                dstNchw[p0Base + idx] = (b - m0) * n0;
                dstNchw[p1Base + idx] = (g - m1) * n1;
                dstNchw[p2Base + idx] = (r - m2) * n2;
            }

            if (rowWidth > dstWidth)
            {
                int padLen = rowWidth - dstWidth;
                dstNchw.Slice(p0Base + dstRow + dstWidth, padLen).Clear();
                dstNchw.Slice(p1Base + dstRow + dstWidth, padLen).Clear();
                dstNchw.Slice(p2Base + dstRow + dstWidth, padLen).Clear();
            }
        }
    }

    private static float MitchellWeight(float x)
    {
        x = MathF.Abs(x);
        if (x < 1f) return ((7f * x - 12f) * x * x + 16f / 3f) / 6f;
        if (x < 2f) return (((-7f / 3f * x + 12f) * x - 20f) * x + 32f / 3f) / 6f;
        return 0f;
    }

    private static void CropResizeBicubicToNchw(
        byte[] bgra, int srcWidth, int srcHeight, int srcStride,
        double left, double top, double right, double bottom,
        int dstWidth, int dstHeight, Span<float> dstNchw,
        float m0, float m1, float m2, float n0, float n1, float n2,
        int sampleBase, int plane, int rowWidth)
    {
        double cropW = right - left, cropH = bottom - top;
        int minX = Math.Clamp((int)Math.Floor(left), 0, srcWidth - 1);
        int maxX = Math.Clamp((int)Math.Ceiling(right) - 1, minX, srcWidth - 1);
        int minY = Math.Clamp((int)Math.Floor(top), 0, srcHeight - 1);
        int maxY = Math.Clamp((int)Math.Ceiling(bottom) - 1, minY, srcHeight - 1);

        int[] xIdx = new int[dstWidth * 4];
        float[] xW = new float[dstWidth * 4];
        for (int x = 0; x < dstWidth; x++)
        {
            double sx = left + (x + 0.5) * cropW / dstWidth - 0.5;
            int cx = (int)Math.Floor(sx);
            float frac = (float)(sx - cx);
            float wSum = 0;
            int baseK = x * 4;
            for (int k = 0; k < 4; k++)
            {
                int ix = Math.Clamp(cx - 1 + k, minX, maxX);
                float w = MitchellWeight(k - 1 - frac);
                xIdx[baseK + k] = ix * 4;
                xW[baseK + k] = w;
                wSum += w;
            }
            float inv = 1f / wSum;
            for (int k = 0; k < 4; k++) xW[baseK + k] *= inv;
        }

        int p0Base = sampleBase, p1Base = sampleBase + plane, p2Base = sampleBase + 2 * plane;
        Span<int> yRows = stackalloc int[4];
        Span<float> yW = stackalloc float[4];

        for (int y = 0; y < dstHeight; y++)
        {
            double sy = top + (y + 0.5) * cropH / dstHeight - 0.5;
            int cy = (int)Math.Floor(sy);
            float frac = (float)(sy - cy);
            float wSum = 0;
            for (int k = 0; k < 4; k++)
            {
                yRows[k] = Math.Clamp(cy - 1 + k, minY, maxY) * srcStride;
                yW[k] = MitchellWeight(k - 1 - frac);
                wSum += yW[k];
            }
            float invY = 1f / wSum;
            for (int k = 0; k < 4; k++) yW[k] *= invY;

            int dstRow = y * rowWidth;
            for (int x = 0; x < dstWidth; x++)
            {
                int bk = x * 4;
                int x0 = xIdx[bk], x1 = xIdx[bk + 1], x2 = xIdx[bk + 2], x3 = xIdx[bk + 3];
                float wx0 = xW[bk], wx1 = xW[bk + 1], wx2 = xW[bk + 2], wx3 = xW[bk + 3];
                float b = 0, g = 0, r = 0;
                for (int ky = 0; ky < 4; ky++)
                {
                    float wy = yW[ky];
                    int row = yRows[ky];
                    int o0 = row + x0, o1 = row + x1, o2 = row + x2, o3 = row + x3;
                    b += wy * (bgra[o0] * wx0 + bgra[o1] * wx1 + bgra[o2] * wx2 + bgra[o3] * wx3);
                    g += wy * (bgra[o0 + 1] * wx0 + bgra[o1 + 1] * wx1 + bgra[o2 + 1] * wx2 + bgra[o3 + 1] * wx3);
                    r += wy * (bgra[o0 + 2] * wx0 + bgra[o1 + 2] * wx1 + bgra[o2 + 2] * wx2 + bgra[o3 + 2] * wx3);
                }
                int idx = dstRow + x;
                dstNchw[p0Base + idx] = (Math.Clamp(b, 0f, 255f) - m0) * n0;
                dstNchw[p1Base + idx] = (Math.Clamp(g, 0f, 255f) - m1) * n1;
                dstNchw[p2Base + idx] = (Math.Clamp(r, 0f, 255f) - m2) * n2;
            }
            if (rowWidth > dstWidth)
            {
                int padLen = rowWidth - dstWidth;
                dstNchw.Slice(p0Base + dstRow + dstWidth, padLen).Clear();
                dstNchw.Slice(p1Base + dstRow + dstWidth, padLen).Clear();
                dstNchw.Slice(p2Base + dstRow + dstWidth, padLen).Clear();
            }
        }
    }

    internal static ChatChannel ClassifyChatInk(int r, int g, int b, int minHigh = 120, int minChroma = 36)
    {
        int high = Math.Max(r, Math.Max(g, b));
        int low = Math.Min(r, Math.Min(g, b));
        int chroma = high - low;
        if (high < minHigh || chroma < minChroma) return ChatChannel.Unknown;
        double hue = high == r ? (g - b) * 60.0 / chroma :
            high == g ? 120 + (b - r) * 60.0 / chroma : 240 + (r - g) * 60.0 / chroma;
        if (hue < 0) hue += 360;
        return hue switch
        {
            >= 175 and <= 245 => ChatChannel.Team,
            >= 16 and <= 53 => ChatChannel.All,
            >= 75 and <= 165 => ChatChannel.Group,
            >= 275 and <= 345 => ChatChannel.Whisper,
            < 16 or > 345 => ChatChannel.SystemAlert,
            _ => ChatChannel.Unknown
        };
    }

    internal static ChatChannel DominantChatChannel(CaptureFrame frame, RectD box, out int coloredPixels)
    {
        coloredPixels = 0;
        var (left, top, right, bottom) = box.ToDiscretePixelBounds(frame.Width, frame.Height);
        if (right <= left || bottom <= top) return ChatChannel.Unknown;

        Span<int> counts = stackalloc int[(int)ChatChannel.SystemAlert + 1];
        counts.Clear();
        var data = frame.BgraData;
        for (int y = top; y < bottom; y++)
        {
            int row = y * frame.Stride;
            for (int x = left; x < right; x++)
            {
                int p = row + x * 4;
                var ch = ClassifyChatInk(data[p + 2], data[p + 1], data[p]);
                if (ch is ChatChannel.Team or ChatChannel.All or ChatChannel.Group or ChatChannel.Whisper)
                {
                    counts[(int)ch]++;
                    coloredPixels++;
                }
            }
        }
        ChatChannel best = ChatChannel.Unknown;
        int bestCount = 0;
        for (int i = 1; i <= (int)ChatChannel.Whisper; i++)
            if (counts[i] > bestCount) { bestCount = counts[i]; best = (ChatChannel)i; }
        return bestCount >= 10 && bestCount * 2 >= coloredPixels ? best : ChatChannel.Unknown;
    }

    // Extract a clean dark-text-on-white crop of a chat body using its OW channel color.
    // Strips translucent moving 3D backdrops and adds generous horizontal/vertical padding
    // so short Hangul syllables and bare jamo (e.g. ㄲㅂ, ㄹㅇ, ㅇㅈ, ㅈㅂ, ㄴㅇㅅ, ㅅㄱ, ㅇㄷ)
    // match PP-OCRv5's expected input geometry without any word allowlist.
    internal static CaptureFrame? TryBuildChannelMatteCrop(CaptureFrame frame, RectD bodyBounds, ChatChannel channel)
    {
        if (channel is not (ChatChannel.Team or ChatChannel.All or ChatChannel.Group or ChatChannel.Whisper))
            return null;
        var (left, top, right, bottom) = bodyBounds.ToDiscretePixelBounds(frame.Width, frame.Height);
        if (right <= left || bottom <= top) return null;

        int minX = right, maxX = left - 1, minY = bottom, maxY = top - 1, count = 0;
        var data = frame.BgraData;
        for (int y = top; y < bottom; y++)
        {
            int row = y * frame.Stride;
            for (int x = left; x < right; x++)
            {
                int p = row + x * 4;
                if (ClassifyChatInk(data[p + 2], data[p + 1], data[p], minHigh: 105, minChroma: 30) != channel) continue;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
                count++;
            }
        }
        if (count < 6 || maxX <= minX || maxY <= minY) return null;

        int inkW = maxX - minX + 1;
        int inkH = maxY - minY + 1;
        // Bare Korean jamo occupy ~40-50% of normal line height; give them taller vertical
        // margin so PP-OCRv5 sees them at natural bare-consonant scale, while normal syllables
        // get moderate vertical margin and clean horizontal padding.
        bool shortJamoHeight = inkH <= bodyBounds.Height * 0.52 && inkW <= bodyBounds.Height * 3.0;
        int padY = shortJamoHeight
            ? Math.Max(5, (int)Math.Round(inkH * 0.72))
            : Math.Max(4, (int)Math.Round(inkH * 0.30));
        int padX = Math.Max(8, (int)Math.Round(Math.Max(inkH * 0.85, bodyBounds.Height * 0.50)));
        int outW = inkW + padX * 2;
        int outH = inkH + padY * 2;
        int outStride = outW * 4;
        var matte = new byte[outStride * outH];
        Array.Fill(matte, (byte)255);

        for (int y = minY; y <= maxY; y++)
        {
            int srcRow = y * frame.Stride;
            int dstRow = (y - minY + padY) * outStride;
            for (int x = minX; x <= maxX; x++)
            {
                int sp = srcRow + x * 4;
                int b = data[sp], g = data[sp + 1], r = data[sp + 2];
                if (ClassifyChatInk(r, g, b, minHigh: 90, minChroma: 24) != channel) continue;
                int high = Math.Max(r, Math.Max(g, b));
                int chroma = high - Math.Min(r, Math.Min(g, b));
                // Push anti-aliased thin Hangul strokes to crisp dark ink against pure white.
                double strength = Math.Clamp((chroma - 20) / 36.0, 0.35, 1.0) * Math.Clamp((high - 80) / 85.0, 0.45, 1.0);
                byte gray = (byte)Math.Clamp((int)Math.Round(255.0 * (1.0 - strength)), 0, 255);
                int dp = dstRow + (x - minX + padX) * 4;
                matte[dp] = gray;
                matte[dp + 1] = gray;
                matte[dp + 2] = gray;
                matte[dp + 3] = 255;
            }
        }
        return new CaptureFrame(outW, outH, outStride, matte, frame.CapturedAtMs, frame.CaptureGeneration, frame.TimelineEpoch);
    }
}
