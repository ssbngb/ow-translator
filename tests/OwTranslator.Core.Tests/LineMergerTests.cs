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

    [Fact]
    public void SplitPlayerDelimiterRequiresMatchingBracketsAndSameRowAndChannel()
    {
        foreach (var (name, delimiter) in new[] { ("[Kim]", ":"), ("【Kim】", "：") })
        {
            var row = Assert.Single(LineMerger.Merge([
                new(name, new(0, 1, 60, 21), ChatChannel.Team, 1),
                new(delimiter + " hold the", new(64, 0, 172, 20), ChatChannel.Team, 1),
                new("point", new(176, 0, 220, 20), ChatChannel.Team, 1)]));
            var player = Assert.IsType<ParsedMessage>(OwChatParser.Parse(row, new()));
            Assert.Equal("Kim", player.SenderName);
            Assert.Equal("hold the point", player.Body);
            Assert.True(player.MayTranslateRemotely);
            Assert.Equal(new RectD(0, 0, 220, 21), player.PlayerRowAnchor);
        }
        foreach (string name in new[] { "[System]", "[Kim] (Ana)", "Kim]", "(Kim]", "[Kim] more" })
            AssertNoPlayer(Line(name, 0), Line(": hold the point", 0, left: 104));
        AssertNoPlayer(Line("[Kim]", 0), Line(": hold the point", 21));
        AssertNoPlayer(Line("[Kim]", 0), Line(": hold the point", 0, ChatChannel.All, 104));

        static void AssertNoPlayer(params OcrLine[] lines) => Assert.DoesNotContain(LineMerger.Merge(lines),
            row => OwChatParser.Parse(row, new())?.MayTranslateRemotely == true);
    }

    [Fact]
    public void SamePhysicalRowIsReadLeftToRightDespiteTopEdgeJitter()
    {
        var rows = LineMerger.Merge([
            new("[Kim]: push", new(0, 1, 100, 21), ChatChannel.Team, 1),
            new("left", new(110, 0, 145, 20), ChatChannel.Team, 1),
            new("now", new(170, 2, 205, 22), ChatChannel.Team, 1)
        ]);
        Assert.Equal("push left now", OwChatParser.Parse(Assert.Single(rows), new())?.Body);
    }

    [Fact]
    public void AThirdWrappedRowCannotMovePastTheOriginalAlignmentAnchor()
    {
        var rows = LineMerger.Merge([
            Line("[Kim]: push", 0, left: 80),
            Line("left", 22, left: 41),
            Line("CAFE", 44, left: 2)
        ]);
        Assert.Equal(2, rows.Count);
        Assert.Equal("push left", OwChatParser.Parse(rows[0], new())?.Body);
        Assert.Null(OwChatParser.Parse(rows[1], new()));
    }

    [Theory]
    [InlineData(20, 12, 18)]
    [InlineData(24, 25, 10)]
    public void AlignedWrapSurvivesUnevenHeightsAndModerateOverlap(double firstHeight, double nextTop, double nextHeight)
    {
        var rows = LineMerger.Merge([Line("[Kim]: hold", 0, height: firstHeight),
            Line("the point", nextTop, height: nextHeight)]);
        Assert.Equal("hold the point", OwChatParser.Parse(Assert.Single(rows), new())?.Body);
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.333)]
    [InlineData(2.0)]
    public void ProportionalMapOffsetDoesNotDependOnAnAbsolutePixelFloor(double scale)
    {
        var rows = LineMerger.Merge([Line("[Kim]: push", 0, height: 10 * scale),
            Line("CAFE", 11 * scale, left: 36 * scale, height: 10 * scale)]);
        Assert.Equal(2, rows.Count);
        Assert.Equal("push", OwChatParser.Parse(rows[0], new())?.Body);
    }

    [Fact]
    public void DistantSideBySideOrMisalignedOrOversizedMapTextDoesNotMergeIntoPlayerChat()
    {
        var chat = Line("[Kim]: push left", top: 0, left: 10, height: 20);
        var sideSign = new OcrLine("CAFE", new RectD(260, 0, 340, 20), ChatChannel.Team, 1);
        var shiftedBelow = new OcrLine("EXIT", new RectD(220, 22, 280, 42), ChatChannel.Team, 1);
        var giantBelow = new OcrLine("BUSAN", new RectD(10, 22, 200, 82), ChatChannel.Team, 1);

        Assert.Equal(2, LineMerger.Merge([chat, sideSign]).Count);
        Assert.Equal(2, LineMerger.Merge([chat, shiftedBelow]).Count);
        Assert.Equal(2, LineMerger.Merge([chat, giantBelow]).Count);
    }

    [Fact]
    public void LeftColumnDoesNotInterruptPlayerWrapInTheRightColumn()
    {
        var rows = LineMerger.Merge([
            Line("ON THE AIR", 0, left: 8),
            Line("[Kim]: help the tank", 3, left: 240),
            Line("do not overextend", 25, left: 240),
            Line("second col", 29, left: 5)
        ]);
        var parsed = Assert.Single(rows.Select(row => OwChatParser.Parse(row, new())).OfType<ParsedMessage>());
        Assert.Equal("help the tank do not overextend", parsed.Body);
    }

    [Theory]
    [InlineData("PUSH LEFT NOW")]
    [InlineData("WELCOME TO OUR TEAM")]
    public void MapWelcomeSignDoesNotMergeButAnUppercasePlayerCallCanWrap(string call)
    {
        var rows = LineMerger.Merge([Line("[Kim]: push left", 0), Line("WELCOME TO BUSAN", 21)]);
        Assert.Equal(2, rows.Count);
        Assert.Equal("push left", OwChatParser.Parse(rows[0], new())?.Body);
        Assert.Null(OwChatParser.Parse(rows[1], new()));

        rows = LineMerger.Merge([Line("[Kim]: please", 0), Line(call, 21)]);
        Assert.Equal("please " + call, OwChatParser.Parse(Assert.Single(rows), new())?.Body);
    }

    [Fact]
    public void HorizontalSignStaysOutsidePlayerBody()
    {
        var lines = LineMerger.Merge([Line("[K]: push", 0), Line("ON THE AIR", 0, left: 110)]);
        Assert.Equal("push", lines.First().Prefix.Body);
        Assert.Single(LineMerger.Merge([Line("[K]: push", 0), Line("the point", 0, left: 110)]));
        Assert.Equal(2, LineMerger.Merge([Line("ON THE AIR", 0, left: 0), Line("the point", 0, left: 110)]).Count);
        Assert.Equal(2, LineMerger.Merge([Line("WELCOME TO BUSAN", 0), Line("the point", 21)]).Count);
    }
}
