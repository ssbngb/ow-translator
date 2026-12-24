using OwTranslator.Core.Models;
using OwTranslator.Ocr.Imaging;
using Xunit;

namespace OwTranslator.Core.Tests;

public class OcrImagingTests
{
    [Fact]
    public void OddDimensionsRoundAwayFromZeroAndUseTightScaledStride()
    {
        var image = OcrImagePreprocessor.Resize(Frame(501, 251), 1.5);
        Assert.Equal((752, 377, 3008), (image.Width, image.Height, image.Stride));
        Assert.Equal(3008 * 377, image.BgraData.Length);
    }

    [Fact]
    public void BilinearSamplesPixelCentersInBothAxesAndIgnoresAlphaAndRowPadding()
    {
        var frame = Frame(2, 2, 12);
        frame.BgraData.AsSpan().Fill(233);
        SetPixel(frame, 0, 0, 0, 12, 10);
        SetPixel(frame, 1, 0, 80, 12, 10);
        SetPixel(frame, 0, 1, 160, 12, 10);
        SetPixel(frame, 1, 1, 240, 12, 10);
        var image = OcrImagePreprocessor.Resize(frame, 1.5);
        Assert.Equal(new byte[] { 10, 12, 120, 255 }, image.BgraData[16..20]);
        Assert.Equal(new byte[] { 10, 12, 240, 255 }, image.BgraData[^4..]);
        Assert.Equal(0, frame.BgraData[3]);
    }

    [Fact]
    public void ScalingMayExceedTheOriginalFramePayloadLimit()
    {
        var image = OcrImagePreprocessor.Resize(Frame(1025, 1024), 2);
        Assert.Equal(2050 * 2048 * 4, image.BgraData.Length);
    }

    [Theory]
    [InlineData(501, 251)]
    [InlineData(752, 377)]
    [InlineData(1002, 502)]
    public void BoxesMapByActualAxisRatiosAndClipWithoutQuantizing(int scaledW, int scaledH)
    {
        var box = new RectD(-5, scaledH * .25, scaledW * .375, scaledH + 8);
        Assert.Equal(new RectD(0, 62.75, 187.875, 251),
            BBoxNormalizer.ToOriginal(box, 501, 251, scaledW, scaledH));
        var empty = BBoxNormalizer.ToOriginal(new(scaledW + 1, 3, scaledW + 6, 7), 501, 251, scaledW, scaledH);
        Assert.True(empty.IsEmpty);
        Assert.Equal(501, empty.Right);
    }

    [Fact]
    public void RotatedPolygonIncludesAllFourCornersInItsEnvelope()
    {
        Assert.Equal(new RectD(-.5, 1.25, 8.75, 10.5),
            BBoxNormalizer.FromPolygon((3.2,1.25), (8.75,7.2), (6.4,10.5), (-.5,5.0)));
    }

    [Theory]
    [InlineData(56,189,248,ChatChannel.Team)]
    [InlineData(249,115,22,ChatChannel.All)]
    [InlineData(74,222,128,ChatChannel.Group)]
    [InlineData(244,114,182,ChatChannel.Whisper)]
    [InlineData(244,60,50,ChatChannel.SystemAlert)]
    public void SamplingUsesHalfOpenFloorCeilingBoundsAndOpaqueOrZeroAlphaEqually(int r,int g,int b,ChatChannel channel)
    {
        var frame = Frame(4, 3, 24);
        for (int y = 0; y < 3; ++y)
            for (int x = 0; x < 4; ++x) SetPixel(frame, x, y, 74, 222, 128);
        SetPixel(frame, 1, 1, r, g, b);
        SetPixel(frame, 2, 1, r, g, b);
        SetPixel(frame, 2, 2, r, g, b);
        SetPixel(frame, 1, 2, r, g, b);
        var sample = ChannelColorSampler.Sample(frame, new(1.9,1.9,3,3));
        Assert.Equal((channel,1.0), sample);
        Assert.Equal((ChatChannel.Unknown,0.0), ChannelColorSampler.Sample(frame,new(3.5,1,3.5,2)));
    }

    [Fact]
    public void IsolatedColoredNoiseHasLowConfidenceAndTiedEvidenceIsUnknown()
    {
        var frame = Frame(32, 1);
        var box = new RectD(0, 0, 32, 1);
        Assert.Equal((ChatChannel.Unknown, 0.0), ChannelColorSampler.Sample(frame, box));
        SetPixel(frame, 0, 0, 56, 189, 248);
        Assert.InRange(ChannelColorSampler.Sample(frame, box).Confidence, 0.01, 0.79);
        SetPixel(frame, 1, 0, 74, 222, 128);
        Assert.Equal((ChatChannel.Unknown, 0.0), ChannelColorSampler.Sample(frame, box));
    }

    [Fact]
    public void BrightNeutralHudTextWithMinorColoredEdgeBleedIsNotClassifiedAsChatChannel()
    {
        // Reproduces real 11384108.png: white rank HUD ("翡翠1") on dark background with 5 stray cyan border pixels.
        var hudFrame = Frame(120, 40);
        for (int y = 6; y < 30; y++)
        for (int x = 10; x < 90; x += 2)
            SetPixel(hudFrame, x, y, 235, 235, 235);
        for (int x = 10; x < 15; x++)
            SetPixel(hudFrame, x, 5, 56, 189, 248);
        var hudLine = ChannelColorSampler.Apply(hudFrame, new OcrLine("翡翠1", new RectD(8, 4, 96, 34)));
        Assert.Equal(ChatChannel.Unknown, hudLine.Channel);

        // Genuine Team-blue chat text over a bright white sunlit sky (bright neutral outer ring) must still classify as Team.
        var skyFrame = Frame(120, 40);
        Array.Fill(skyFrame.BgraData, (byte)235);
        for (int y = 10; y < 26; y++)
        for (int x = 12; x < 50; x += 2)
            SetPixel(skyFrame, x, y, 56, 189, 248);
        var skyLine = ChannelColorSampler.Apply(skyFrame, new OcrLine("[Fox]: hi", new RectD(8, 6, 96, 32)));
        Assert.Equal(ChatChannel.Team, skyLine.Channel);
    }

    [Fact]
    public void PresenceHeuristicRequiresBrightPixelsInTheSameHorizontalBand()
    {
        var frame = Frame(8, 6, 40);
        for (int y = 0; y < 6; ++y) SetPixel(frame,y,y,255,255,255);
        Assert.False(TextPresenceHeuristic.HasBrightTextBand(frame));
        SetPixel(frame, 0,2,250,250,250);
        SetPixel(frame, 4,2,250,250,250);
        Assert.True(TextPresenceHeuristic.HasBrightTextBand(frame));
    }

    [Fact]
    public void PresenceHeuristicRejectsBrightFlatBackgroundAndAcceptsColoredStrokes()
    {
        var frame = Frame(8, 6);
        Array.Fill(frame.BgraData, (byte)240);
        Assert.False(TextPresenceHeuristic.HasBrightTextBand(frame));
        Array.Clear(frame.BgraData);
        foreach (int x in new[] { 1, 3, 5 }) SetPixel(frame, x, 2, 56, 189, 248);
        Assert.True(TextPresenceHeuristic.HasBrightTextBand(frame));
    }

    private static CaptureFrame Frame(int width, int height, int? stride = null)
    {
        int pitch = stride ?? width * 4;
        return new(width,height,pitch,new byte[pitch * height],123,1,2);
    }

    private static void SetPixel(CaptureFrame frame, int x, int y, int r, int g, int b)
    {
        var pixel = frame.BgraData.AsSpan(y * frame.Stride + 4 * x, 4);
        pixel[0] = (byte)b;
        pixel[1] = (byte)g;
        pixel[2] = (byte)r;
        pixel[3] = 0;
    }

    [Fact]
    public void TwoColumnsAreNotLanguageAlternatives()
    {
        var fusion = new OwTranslator.Ocr.WinOcr.WindowsOcrLineFusion();
        fusion.AddLanguage("en", 0, [new("hello", new(0, 0, 100, 20))]);
        fusion.AddLanguage("ko", 1, [new("안녕", new(500, 0, 620, 20))]);
        Assert.Equal(2, fusion.Result().Count);
    }

    [Fact]
    public void BackgroundVotesCannotOutvoteInteriorInk()
    {
        var frame = Frame(34, 14);
        for (int y = 0; y < 14; y++)
            for (int x = 0; x < 34; x++)
                if (x >= 7 && x < 27 && y >= 5 && y < 10) SetPixel(frame, x, y, 56, 189, 248);
                else SetPixel(frame, x, y, 255, 170, 0);
        var line = ChannelColorSampler.Apply(frame, new("hello", new(2, 2, 32, 12)));
        Assert.Equal(ChatChannel.Team, line.Channel);
        Assert.Equal(new RectD(2, 2, 32, 12), line.BBox);
        Assert.Equal(new RectD(7, 5, 27, 10), line.InkBox);
        Assert.Equal(ChatChannel.All, ChannelColorSampler.Apply(frame, line, false, false).Channel);
    }

    [Theory]
    [InlineData(2, 2, 12, 1.5)]
    [InlineData(17, 13, 80, 1.0)]
    [InlineData(501, 251, 2016, 1.5)]
    [InlineData(600, 180, 2412, 2.0)]
    [InlineData(123, 77, 492, 0.75)]
    public void ResizeMatchesReferenceDoubleBilinearBitForBitAndPreservesPadding(int w, int h, int stride, double scale)
    {
        var raw = new byte[stride * h];
        var rng = new Random(w * 997 + h * 31 + (int)(scale * 100));
        rng.NextBytes(raw);
        var originalPadding = new byte[h * (stride - w * 4)];
        int padLen = stride - w * 4;
        for (int y = 0; y < h; y++)
            Array.Copy(raw, y * stride + w * 4, originalPadding, y * padLen, padLen);

        var frame = new CaptureFrame(w, h, stride, raw, 0, 0, 0);
        // Verify alpha = 255 on all pixels and padding untouched.
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++) Assert.Equal(255, frame.BgraData[y * stride + x * 4 + 3]);
            Assert.True(frame.BgraData.AsSpan(y * stride + w * 4, padLen)
                .SequenceEqual(originalPadding.AsSpan(y * padLen, padLen)));
        }

        var actual = OcrImagePreprocessor.Resize(frame, scale);
        var expected = ReferenceResize(frame, scale);
        Assert.Equal(expected.Length, actual.BgraData.Length);
        Assert.True(expected.AsSpan().SequenceEqual(actual.BgraData),
            $"Pixel mismatch for {w}x{h} (stride={stride}) @ {scale}x");

        if (actual.Width != frame.Width || actual.Height != frame.Height)
        {
            var scalar = new byte[actual.BgraData.Length];
            OcrImagePreprocessor.ResizeScalar(frame.BgraData, frame.Width, frame.Height, frame.Stride,
                scalar, actual.Width, actual.Height, actual.Stride);
            Assert.True(expected.AsSpan().SequenceEqual(scalar),
                $"Scalar fallback pixel mismatch for {w}x{h} (stride={stride}) @ {scale}x");
        }
    }

    private static byte[] ReferenceResize(CaptureFrame frame, double scale)
    {
        var (width, height) = OcrImagePreprocessor.GetScaledDimensions(frame.Width, frame.Height, scale);
        int stride = width * 4;
        var dst = new byte[stride * height];
        byte[] src = frame.BgraData;
        if (width == frame.Width && height == frame.Height)
        {
            for (int y = 0; y < height; y++)
            {
                src.AsSpan(y * frame.Stride, stride).CopyTo(dst.AsSpan(y * stride));
                for (int i = y * stride + 3; i < (y + 1) * stride; i += 4) dst[i] = 255;
            }
            return dst;
        }
        for (int y = 0; y < height; y++)
        {
            double py = Math.Clamp((y + 0.5) * frame.Height / height - 0.5, 0, frame.Height - 1);
            int y0 = (int)py, y1 = Math.Min(y0 + 1, frame.Height - 1);
            double rw = py - y0;
            for (int x = 0; x < width; x++)
            {
                double px = Math.Clamp((x + 0.5) * frame.Width / width - 0.5, 0, frame.Width - 1);
                int x0 = (int)px, x1 = Math.Min(x0 + 1, frame.Width - 1);
                double cw = px - x0;
                int tl = y0 * frame.Stride + x0 * 4, tr = y0 * frame.Stride + x1 * 4;
                int bl = y1 * frame.Stride + x0 * 4, br = y1 * frame.Stride + x1 * 4;
                int o = y * stride + x * 4;
                for (int c = 0; c < 3; c++)
                {
                    double top = src[tl + c] + (src[tr + c] - src[tl + c]) * cw;
                    double bot = src[bl + c] + (src[br + c] - src[bl + c]) * cw;
                    dst[o + c] = (byte)Math.Round(top + (bot - top) * rw, MidpointRounding.AwayFromZero);
                }
                dst[o + 3] = 255;
            }
        }
        return dst;
    }

    [Fact]
    public void ReusableScaleBufferPreservesEveryPixel()
    {
        var frame = Frame(501, 251, 2016);
        new Random(71).NextBytes(frame.BgraData);
        var expected = OcrImagePreprocessor.Resize(frame, 1.5);
        var buffer = new byte[expected.BgraData.Length];
        var actual = OcrImagePreprocessor.ResizeInto(frame, 1.5, buffer);
        Assert.Same(buffer, actual.BgraData);
        Assert.Equal(expected.BgraData, actual.BgraData);
    }
}
