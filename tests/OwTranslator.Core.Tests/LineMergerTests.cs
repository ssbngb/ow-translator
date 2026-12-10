using OwTranslator.Core.Models;
using OwTranslator.Core.Parsing;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class LineMergerTests
{
    private static OcrLine Line(string text, double top, ChatChannel channel = ChatChannel.Team,
        double left = 0, double height = 20) =>
        new(text, new RectD(left, top, left + 100, top + height), channel, 1);

    [Theory]
    [InlineData(": help", 8, true)]
    [InlineData(": help", 9, true)]
    [InlineData(": help", 10, false)]
    [InlineData("： help", 8, true)]
    [InlineData("： help", 9, true)]
    [InlineData("： help", 10, false)]
    [InlineData("help", 8, true)]
    [InlineData("help", 9, true)]
    [InlineData("help", 10, false)]
    public void GapUsesInclusiveRoundedThreshold(string continuation, double gap, bool merge)
    {
        var rows = LineMerger.Merge([Line(continuation, 20 + gap), Line("[A]: go", 0)]);
        Assert.Equal(merge ? 1 : 2, rows.Count);
        if (merge)
        {
            Assert.Equal("[A]: go " + continuation, rows[0].Line.Text);
        }
        else
        {
            Assert.False(rows[1].HadSameColorAdjacentPrev);
            Assert.Equal(continuation, rows[1].Line.Text);
        }
    }

    [Theory]
    [InlineData("[A]: hi")]
    [InlineData("[A]：hi")]
    [InlineData("[A: hi")]
    [InlineData("(A]: hi")]
    [InlineData("[A): hi")]
    [InlineData("(A): hi")]
    [InlineData("]: heal plz")]
    [InlineData("): heal plz")]
    [InlineData(" ) ：안녕")]
    [InlineData("[System]: joined voice chat")]
    [InlineData("Kim joined the game.")]
    [InlineData("[Kim] (Ana): I need healing")]
    public void StrongBoundarySurvivesAdjacentPredecessor(string text)
    {
        var rows = LineMerger.Merge([Line("[A]: go", 0), Line(text, 21)]);
        Assert.Equal(2, rows.Count);
        Assert.Equal(text, rows[1].Line.Text);
        Assert.True(rows[1].HadSameColorAdjacentPrev);
    }

    [Theory]
    [InlineData(ChatChannel.Unknown, ChatChannel.Unknown, 1)]
    [InlineData(ChatChannel.Unknown, ChatChannel.Team, 2)]
    [InlineData(ChatChannel.Team, ChatChannel.Unknown, 2)]
    [InlineData(ChatChannel.All, ChatChannel.Group, 2)]
    public void AdjacentLinesRequireIdenticalChannels(ChatChannel previous, ChatChannel current, int count)
    {
        var rows = LineMerger.Merge([Line("first", 0, previous), Line("second", 20, current)]);
        Assert.Equal(count, rows.Count);
        if (count == 2) Assert.False(rows[1].HadSameColorAdjacentPrev);
    }

    [Fact]
    public void WrappedBlockUsesPreviousPhysicalLineForNextGap()
    {
        var rows = LineMerger.Merge([Line("third", 49.5), Line("[A]: first", 0), Line("second", 20)]);
        Assert.Equal(2, rows.Count);
        Assert.Equal("[A]: first second", rows[0].Line.Text);
        Assert.Equal(new RectD(0, 0, 100, 40), rows[0].Line.BBox);
        Assert.Equal("third", rows[1].Line.Text);
    }

    [Theory]
    [InlineData(9.00004)]
    [InlineData(9.00006)]
    public void GapIsComparedAgainstFourDecimalRoundedAverageHeight(double gap)
    {
        // avgH = 20.00012, so the unrounded threshold is 9.000054, rounded to 9.0001.
        var rows = LineMerger.Merge([Line("[A]: first", 0, height: 20.00024), Line("second", 20.00024 + gap)]);
        Assert.Single(rows);
        // avgH = 20.00010, so the unrounded threshold is 9.000045, rounded to 9.0000.
        var tighter = LineMerger.Merge([Line("[A]: first", 0, height: 20.00020), Line("second", 20.00020 + gap)]);
        Assert.Equal(2, tighter.Count);
    }

    [Fact]
    public void SortingUsesLeftAsTieBreaker()
    {
        var rows = LineMerger.Merge([Line("[Right]: right", 5, left: 80), Line("[Left]: left", 5, left: 10)]);
        Assert.Equal("[Left]: left", rows[0].Line.Text);
        Assert.Equal("[Right]: right", rows[1].Line.Text);
    }
}
