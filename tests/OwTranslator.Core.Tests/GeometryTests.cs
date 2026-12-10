using OwTranslator.Core.Models;
using Xunit;

namespace OwTranslator.Core.Tests;

public class GeometryTests
{
    [Fact]
    public void ContinuousIntersectionPrecedesDiscreteRounding()
    {
        var a = new RectD(-1.3, 2.05, 7.9, 9.2);
        var clipped = a.IntersectWith(new RectD(0, 1, 6.15, 12));
        Assert.Equal(new RectD(0, 2.05, 6.15, 9.2), clipped);
        Assert.Equal((0, 2, 7, 10), clipped.ToDiscretePixelBounds(10, 20));
        Assert.Equal((0, 2, 5, 5), a.ToDiscretePixelBounds(5, 5));
        Assert.Equal((1, 2, 5, 6), new RectD(1, 2, 5, 6).ToDiscretePixelBounds(9, 9));
    }

    [Fact]
    public void TouchingInvertedAndOffscreenBoxesProduceNoPixels()
    {
        Assert.True(new RectD(0, 0, 2.5, 1).IntersectWith(new(2.5, 0, 3, 1)).IsEmpty);
        Assert.Equal((8, 2, 8, 6), new RectD(10, 2.2, 12, 5.2).ToDiscretePixelBounds(8, 8));
        Assert.Equal((1, 0, 3, 0), new RectD(1.2, -5, 2.2, -1).ToDiscretePixelBounds(8, 8));
        foreach (var box in new[] { new RectD(1.1, 0, 1.1, 4), new RectD(2, 0, 1, 4),
                                    new RectD(9.1, 3, 10, 6), new RectD(2, -3, 6, -1) })
        {
            var bounds = box.ToDiscretePixelBounds(8, 8);
            Assert.True(bounds.Right <= bounds.Left || bounds.Bottom <= bounds.Top);
        }
    }

    [Fact]
    public void VerticalIoUUsesOnlyContinuousYIntervals()
    {
        var a = new RectD(0, 0.5, 2, 10.5);
        var b = new RectD(40, 5.5, 42, 15.5);
        Assert.Equal(1.0 / 3, a.ComputeYIoU(b), 12);
        Assert.Equal(a.ComputeYIoU(b), b.ComputeYIoU(a));
        Assert.Equal(1, a.ComputeYIoU(a));
        Assert.Equal(0, a.ComputeYIoU(new(0, 10.5, 2, 18)));
        Assert.Equal(0, a.ComputeYIoU(default));
    }

    [Fact]
    public void CaptureFrameSetsPixelAlphaWithoutTouchingPaddingOrColors()
    {
        byte[] bytes = Enumerable.Range(0, 24).Select(i => (byte)i).ToArray();
        var expected = (byte[])bytes.Clone();
        foreach (var i in new[] { 3, 7, 15, 19 }) expected[i] = 255;
        var frame = new CaptureFrame(2, 2, 12, bytes, 1000, 3, 4);
        Assert.Equal(expected, frame.BgraData);
        Assert.Equal((2, 2, 12, 1000L, 3L, 4L),
            (frame.Width, frame.Height, frame.Stride, frame.CapturedAtMs, frame.CaptureGeneration, frame.TimelineEpoch));
    }

    [Theory]
    [InlineData(2, 1, 7, 7)]
    [InlineData(1, 2, 4, 7)]
    [InlineData(0, 1, 4, 4)]
    [InlineData(1, 0, 4, 4)]
    [InlineData(int.MaxValue, 1, 4, 4)]
    [InlineData(1, int.MaxValue, 4, 4)]
    public void InvalidFrameLayoutIsRejected(int w, int h, int stride, int length)
    {
        Assert.ThrowsAny<ArgumentException>(() => new CaptureFrame(w, h, stride, new byte[length], 0, 0, 0));
    }
}
