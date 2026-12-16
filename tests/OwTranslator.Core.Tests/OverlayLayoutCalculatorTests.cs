using OwTranslator.App.Overlay;
using OwTranslator.Core.Models;
using OwTranslator.Ocr.Capture;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class OverlayLayoutCalculatorTests
{
    private static readonly PhysicalRect Work = new(0, 0, 800, 600);

    [Theory]
    [InlineData(OverlayPosition.Right, 200, LayoutSide.Right)]
    [InlineData(OverlayPosition.Left, 300, LayoutSide.Left)]
    [InlineData(OverlayPosition.Right, 550, LayoutSide.Left)]
    [InlineData(OverlayPosition.Right, 630, LayoutSide.Left)]
    [InlineData(OverlayPosition.Left, 5, LayoutSide.Right)]
    public void LateralPreferenceFlipsWithoutCoveringTheSource(OverlayPosition preference, int x, LayoutSide expected)
    {
        var capture = new PhysicalRect(x, 175, 150, 150);
        var (overlay, reply) = OverlayLayoutCalculator.Calculate(capture, Work, 1.25, 1.5,
            preference, 110, 200, 135, preferredWidthDip: 180);
        Assert.Equal(expected, overlay.ActualPosition);
        Assert.False(capture.Intersects(overlay.PhysicalBounds));
        Assert.True(Work.Contains(overlay.PhysicalBounds));
        Assert.Equal(capture.Intersects(reply.PhysicalBounds), reply.IntersectsCaptureRect);
    }

    [Theory]
    [InlineData(OverlayPosition.Above, LayoutSide.Above, 132)]
    [InlineData(OverlayPosition.Below, LayoutSide.Below, 308)]
    public void PreferredSideFitsWithExactGap(OverlayPosition preference, LayoutSide side, int y)
    {
        var capture = new PhysicalRect(100, 200, 320, 100);
        var result = OverlayLayoutCalculator.Calculate(capture, Work, 1, 1, preference, 60, 160, 34);
        Assert.Equal(side, result.Overlay.ActualPosition);
        Assert.Equal(new PhysicalRect(100, y, 320, 60), result.Overlay.PhysicalBounds);
        Assert.False(result.Overlay.SuspendedNoSpace);
        Assert.False(capture.Intersects(result.Overlay.PhysicalBounds));
    }

    [Theory]
    [InlineData(55, LayoutSide.Below)]
    [InlineData(56, LayoutSide.Above)]
    public void ExactMinimumCountsAfterGap(int y, LayoutSide expected)
    {
        var capture = new PhysicalRect(100, y, 300, 100);
        var result = OverlayLayoutCalculator.Calculate(capture, Work, 1, 1, OverlayPosition.Above, 48, 90, 20);
        Assert.Equal(expected, result.Overlay.ActualPosition);
    }

    [Fact]
    public void TallContentPicksLargerVerticalSideAndClampsMaxHeight()
    {
        var capture = new PhysicalRect(80, 200, 400, 110);
        var (overlay, _) = OverlayLayoutCalculator.Calculate(capture, Work, 1, 1, OverlayPosition.Above, 900, 100, 24);
        Assert.Equal(LayoutSide.Below, overlay.ActualPosition);
        Assert.Equal(282, overlay.MaxHeightDip);
        Assert.Equal(282, overlay.PhysicalBounds.Height);
        Assert.False(capture.Intersects(overlay.PhysicalBounds));
    }

    [Fact]
    public void SideSpaceCanFitAfterBothVerticalSidesFail()
    {
        var capture = new PhysicalRect(30, 20, 500, 560);
        var (overlay, reply) = OverlayLayoutCalculator.Calculate(capture, Work, 1, 1, OverlayPosition.Above, 180, 100, 34);
        Assert.Equal(LayoutSide.Right, overlay.ActualPosition);
        Assert.Equal(538, overlay.PhysicalBounds.X);
        Assert.False(capture.Intersects(overlay.PhysicalBounds));
        Assert.False(reply.IntersectsCaptureRect);
        Assert.True(reply.PhysicalBounds.X >= 538);
    }

    [Fact]
    public void FourNarrowSidesSuspendOverlayAndFlagActualReplyIntersection()
    {
        var capture = new PhysicalRect(42, 32, 720, 540);
        var (overlay, reply) = OverlayLayoutCalculator.Calculate(capture, Work, 1, 1, OverlayPosition.Below, 220, 220, 50);
        Assert.True(overlay.SuspendedNoSpace);
        Assert.Null(overlay.ActualPosition);
        Assert.Equal(0, overlay.MaxHeightDip);
        Assert.False(capture.Intersects(overlay.PhysicalBounds));
        Assert.True(reply.IntersectsCaptureRect);
        Assert.True(Work.Contains(reply.PhysicalBounds));
        Assert.True(capture.Intersects(reply.PhysicalBounds));
    }

    [Theory]
    [InlineData(1.0, 1.0, 92, 8)]
    [InlineData(1.5, 1.5, 138, 12)]
    [InlineData(1.25, 1.5, 138, 12)]
    public void PerMonitorScalingUsesWorkAreaOriginAndRoundsOutward(double sx, double sy, int pixels, int gap)
    {
        var work = new PhysicalRect(-1920, -250, 1900, 1000);
        var capture = new PhysicalRect(-1700, 160, 520, 200);
        var (overlay, reply) = OverlayLayoutCalculator.Calculate(capture, work, sx, sy, OverlayPosition.Above, 92, 300, 42);
        Assert.Equal(new PhysicalRect(-1700, 160 - pixels - gap, 520, pixels), overlay.PhysicalBounds);
        Assert.Equal(220 / sx, overlay.WorkAreaBoundsDip.X, 10);
        Assert.Equal((410 - pixels - gap) / sy, overlay.WorkAreaBoundsDip.Y, 10);
        Assert.Equal(520 / sx, overlay.WorkAreaBoundsDip.Width, 10);
        Assert.Equal(92, overlay.WorkAreaBoundsDip.Height, 10);
        Assert.True(work.Contains(reply.PhysicalBounds));
        Assert.Equal(reply.PhysicalBounds.Width / sx, reply.WorkAreaBoundsDip.Width, 10);
    }

    [Fact]
    public void FractionalGapAndCrossMonitorCaptureKeepWindowInsideSelectedWorkArea()
    {
        var work = new PhysicalRect(-500, 20, 500, 400);
        var capture = new PhysicalRect(-200, 70, 320, 55);
        var (overlay, reply) = OverlayLayoutCalculator.Calculate(capture, work, 1.25, 1.5, OverlayPosition.Above,
            73.5, 105.5, 31.5, gapDip: 4.5);
        Assert.Equal(LayoutSide.Below, overlay.ActualPosition);
        Assert.Equal(132, overlay.PhysicalBounds.Y);
        Assert.True(work.Contains(overlay.PhysicalBounds));
        Assert.False(capture.Intersects(overlay.PhysicalBounds));
        Assert.True(work.Contains(reply.PhysicalBounds));
    }

    [Fact]
    public void ReplyMovesHorizontallyOnlyWhileTheTallerHudBlocksTheOuterEdgeAcrossDpis()
    {
        foreach (var (sx, sy) in new[] { (1d, 1d), (1.25, 1.5), (1.5, 1.5), (2d, 2d) })
        {
            var work = new PhysicalRect(-(int)(1024 * sx), -240, (int)(1024 * sx), (int)(600 * sy));
            var capture = new PhysicalRect(work.X, work.Y + (int)(256 * sy), work.Width, (int)(320 * sy));
            (OverlayLayoutResult Overlay, ReplyBarLayoutResult ReplyBar) Place(int height) =>
                OverlayLayoutCalculator.Calculate(capture, work, sx, sy, OverlayPosition.Above, height,
                    504, 168, preferredWidthDip: 240);

            var (small, initial) = Place(48);
            var (tall, moved) = Place(200);
            Assert.Equal(LayoutSide.Above, small.ActualPosition);
            Assert.Equal(LayoutSide.Above, tall.ActualPosition);
            Assert.False(small.PhysicalBounds.Intersects(initial.PhysicalBounds));
            Assert.True(tall.PhysicalBounds.Intersects(initial.PhysicalBounds));
            Assert.False(tall.PhysicalBounds.Intersects(moved.PhysicalBounds));
            Assert.False(capture.Intersects(moved.PhysicalBounds));
            Assert.True(work.Contains(moved.PhysicalBounds));
            Assert.Equal(0, moved.WorkAreaBoundsDip.Y);
            Assert.Equal(520, moved.WorkAreaBoundsDip.X);
            Assert.Equal(initial, Place(48).ReplyBar);
        }
    }

    [Fact]
    public void ReplyPrefersOuterWorkAreaEdgeInsteadOfCoveringThePreferredOverlay()
    {
        var capture = new PhysicalRect(200, 240, 300, 100);
        var (overlay, reply) = OverlayLayoutCalculator.Calculate(capture, Work, 1, 1, OverlayPosition.Above, 60, 180, 32);
        Assert.Equal(568, reply.PhysicalBounds.Y);
        Assert.False(reply.IntersectsCaptureRect);
        Assert.False(overlay.PhysicalBounds.Intersects(reply.PhysicalBounds));
    }

    [Fact]
    public void ReplyUsesTheFarEdgeEvenWhenTheNearEdgeWouldAlsoFit()
    {
        var capture = new PhysicalRect(200, 470, 300, 60);
        var (overlay, reply) = OverlayLayoutCalculator.Calculate(capture, Work, 1, 1,
            OverlayPosition.Above, 60, 180, 32);
        Assert.Equal(0, reply.PhysicalBounds.Y);
        Assert.False(overlay.PhysicalBounds.Intersects(reply.PhysicalBounds));
    }

    [Fact]
    public void ReplyCanRemainSafeWhenOnlyAZeroGapSideFits()
    {
        var capture = new PhysicalRect(20, 25, 720, 555);
        var (_, reply) = OverlayLayoutCalculator.Calculate(capture, Work, 1, 1,
            OverlayPosition.Above, 60, 60, 45);
        Assert.False(reply.IntersectsCaptureRect);
        Assert.Equal(740, reply.PhysicalBounds.X);
    }

    [Fact]
    public void ZeroOverlapInvariantAcrossRelativeOffsetsAndDpis()
    {
        var work = new PhysicalRect(-420, -300, 602, 398);
        foreach (double scale in new[] { 1, 1.25, 1.5, 2 })
        foreach (int x in new[] { -480, -420, -380, -160, 40 })
        foreach (int y in new[] { -340, -292, -110, 60 })
        foreach (int width in new[] { 60, 280, 580 })
        {
            var capture = new PhysicalRect(x, y, width, 200);
            var (overlay, reply) = OverlayLayoutCalculator.Calculate(capture, work, scale, scale, OverlayPosition.Above,
                320, 240, 42);
            if (!overlay.SuspendedNoSpace) Assert.True(work.Contains(overlay.PhysicalBounds));
            Assert.False(capture.Intersects(overlay.PhysicalBounds));
            Assert.True(work.Contains(reply.PhysicalBounds));
            Assert.Equal(capture.Intersects(reply.PhysicalBounds), reply.IntersectsCaptureRect);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void InvalidDpiIsRejected(double dpi)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => OverlayLayoutCalculator.Calculate(Work, Work, dpi, 1,
            OverlayPosition.Above, 60, 100, 48));
    }

    [Theory]
    [InlineData(240, 240)]
    [InlineData(520, 520)]
    [InlineData(1200, 800)]
    public void PreferredWidthRespectsCustomWidthAndClampsToWorkArea(double preferredWidthDip, int expectedWidthPx)
    {
        var capture = new PhysicalRect(100, 200, 320, 100);
        var (overlay, _) = OverlayLayoutCalculator.Calculate(capture, Work, 1, 1,
            OverlayPosition.Above, 60, 160, 34, preferredWidthDip: preferredWidthDip);
        Assert.False(overlay.SuspendedNoSpace);
        Assert.Equal(expectedWidthPx, overlay.PhysicalBounds.Width);
        Assert.True(Work.Contains(overlay.PhysicalBounds));
        Assert.False(capture.Intersects(overlay.PhysicalBounds));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2)]
    public void ReplyUsesClearUpperEdge(double scale)
    {
        int Px(int value) => (int)(value * scale);
        int x = scale == 1 ? 0 : -Px(1920);
        var work = new PhysicalRect(x, 0, Px(1920), Px(1080));
        var capture = new PhysicalRect(x + Px(100), Px(400), Px(500), Px(240));
        var (hud, reply) = OverlayLayoutCalculator.Calculate(capture, work, scale, scale,
            OverlayPosition.Below, 280, 504, 168, preferredWidthDip: 420);
        Assert.False(capture.Intersects(hud.PhysicalBounds));
        Assert.False(hud.PhysicalBounds.Intersects(reply.PhysicalBounds));
        Assert.True(reply.PhysicalBounds.Bottom <= capture.Y);
    }
}
