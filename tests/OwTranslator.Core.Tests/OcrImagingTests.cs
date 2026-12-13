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
