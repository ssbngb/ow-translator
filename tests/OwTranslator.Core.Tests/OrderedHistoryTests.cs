using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using System.Text.Json;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class OrderedHistoryTests
{
    private long now;
    private readonly MultiFrameConsensus consensus;
    public OrderedHistoryTests() => consensus = new(() => now);

    private static ParsedMessage Player(string body, int y, string sender = "Player") =>
        new(sender, body, ChatChannel.Team, DetectedLanguage.English)
            { PlayerRowAnchor = new(60, y, 420, y + 27), MayTranslateRemotely = true };
    private static ParsedMessage Prompt =>
        new(null, "[队伍]", ChatChannel.Team, DetectedLanguage.Chinese, MessageStatus.SkippedLocal);
    private IReadOnlyList<CommitResult> Observe(params ParsedMessage[] rows)
    {
        var frame = new CaptureFrame(1, 1, 4, new byte[4], now += 250, 0, 0);
        Assert.True(consensus.BeginFrame(frame));
        return consensus.CompleteFrame(frame, rows, new());
    }
    private void Commit(params ParsedMessage[] rows) { Observe(rows); Observe(rows); }

    [Fact]
    public void LocalPromptAtCapacityDoesNotEvictTheVisiblePlayerAboveIt()
    {
        var first = Player("change kiri", 73);
        var last = Player("change rein", 103);
        var noise = Enumerable.Range(0, TimelineAligner.Capacity - 2)
            .Select(i => Prompt with { Body = $"input {i}" });
        Commit([first, .. noise, last]);
        Commit(first, last, Prompt);
        Assert.Equal(TimelineAligner.Capacity, consensus.Timeline.Messages.Count);
        Assert.Empty(Observe(first));
        Assert.Empty(Observe(first));
    }

    [Fact]
    public void ShorterOcrBoxAfterChatMovesDoesNotReplaceTheFullSpelling()
    {
        var line = Player("i have ult", 87);
        Commit(line, Player("just push left now", 117));
        var clipped = Player("I have", 133) with { PlayerRowAnchor = new(60, 133, 330, 160) };
        Assert.Empty(Observe(clipped));
        Assert.Empty(Observe(clipped));
        Assert.Empty(Observe(line));
        Assert.Empty(Observe(line));
    }

    [Fact]
    public void IconAndScatteredGlyphsInAStationaryHistoryBlockDoNotReplayItsLastLine()
    {
        Commit(Player("change kiri", 73), Player("change rein", 103), Player("just go genji", 253));
        var damaged = new[] { Player("change kid", 73), Player("rein", 103),
            Player("ル 叩 い", 253) with { PlayerRowAnchor = new(15, 253, 400, 280) } };
        Assert.Empty(Observe(damaged));
        Assert.Empty(Observe(damaged));
        var fresh = Player("こんにちは", 253);
        Assert.Empty(Observe(fresh));
        Assert.Equal("こんにちは", Assert.Single(Observe(fresh)).Message.Body);
    }

    [Fact]
    public void FieldTrace_InputPromptDisappearsWhenSending_OnlyTheNewBottomIsCommitted()
    {
        // Reduced from the 2026-12-17 field recording. Coordinates retain the actual chat movement.
        Commit(Prompt);
        Commit(Player("meet me near the bridge", 387));
        Commit(Player("meet me near the bridge", 325), Prompt);
        var sent = new[] { Player("meet me near the bridge", 347), Player("look at the tracer", 387) };
        Assert.Empty(Observe(sent));
        Assert.Equal("look at the tracer", Assert.Single(Observe(sent)).Message.Body);
        Assert.Equal(1, consensus.Timeline.Messages.Count(m => m.Body == "meet me near the bridge"));
    }

    [Fact]
    public void AnonymizedFieldRecordingProducesExactlyFivePlayerMessagesIncludingTheRealRepeat()
    {
        CaptureFrame? frame = null;
        var commits = new List<ChatMessage>();
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "field-chat-20261217.jsonl");
        foreach (string line in File.ReadLines(path))
        {
            using var doc = JsonDocument.Parse(line);
            var e = doc.RootElement;
            now = e[0].GetInt64();
            switch (e[1].GetString())
            {
                case "tick": _ = consensus.HasPendingCandidates; break;
                case "invalidate": consensus.OnCaptureGenerationChanged(); frame = null; break;
                case "begin":
                    frame = new(1, 1, 4, new byte[4], e[2].GetInt64(), consensus.CaptureGeneration, 0);
                    Assert.True(consensus.BeginFrame(frame));
                    break;
                case "rows":
                    var rows = e[2].EnumerateArray().Select(r => new ParsedMessage(r[0].GetString(), r[1].GetString()!,
                        Enum.Parse<ChatChannel>(r[2].GetString()!), DetectedLanguage.English,
                        Enum.Parse<MessageStatus>(r[3].GetString()!))
                    {
                        PlayerRowAnchor = new(r[4].GetDouble(), r[5].GetDouble(), r[6].GetDouble(), r[7].GetDouble()),
                        MayTranslateRemotely = r[0].ValueKind != JsonValueKind.Null
                    }).ToArray();
                    commits.AddRange(consensus.CompleteFrame(frame!, rows, new()).Select(c => c.Message));
                    break;
            }
        }
        Assert.Equal(new[] { "hold up near the bridge", "stay at the marker", "help the team first",
            "hold up near the tower", "hold up near the tower" }, commits.Where(m => m.SenderName != null).Select(m => m.Body));
    }

    [Theory]
    [InlineData(1, 2, false)]
    [InlineData(2, 0, false)]
    [InlineData(3, 0, false)]
    [InlineData(1, 2, true)]
    [InlineData(2, 0, true)]
    [InlineData(3, 0, true)]
    public void SingleAnchorDistinguishesOneAmbiguousPredecessorFromHistoryExpansion(int above, int expected, bool blankFrame)
    {
        Commit(Player("nt", 387, "Bob"));
        if (blankFrame) Observe();
        var expanded = Enumerable.Range(0, above).Select(i => Player($"previous line {i}", 200 + i * 40, "Charlie"))
            .Append(Player("nt", 387, "Bob")).ToArray();
        Assert.Empty(Observe(expanded));
        Assert.Equal(expected, Observe(expanded).Count);
    }

    [Fact]
    public void OneUnmatchedPlayerAboveTheOnlyVisibleAnchorRemainsAmbiguousWithMultipleHistoryRows()
    {
        Commit(Player("older line", 347, "Alice"), Player("nt", 387, "Bob"));
        var rows = new[] { Player("nice", 347, "Charlie"), Player("nt", 387, "Bob") };
        Assert.Empty(Observe(rows));
        Assert.Equal(new[] { "nice", "nt" }, Observe(rows).Select(c => c.Message.Body));
    }

    [Fact]
    public void ExpansionAboveOneAnchorWithoutABlankFrameStillCommitsTheFreshBottomRow()
    {
        Commit(Player("nt", 387, "Bob"));
        var rows = new[] { Player("older first", 267), Player("older second", 307),
            Player("nt", 347, "Bob"), Player("fresh tail", 387, "Charlie") };
        Assert.Empty(Observe(rows));
        Assert.Equal("fresh tail", Assert.Single(Observe(rows)).Message.Body);
        Assert.Equal(new[] { "nt", "fresh tail" }, consensus.Timeline.Messages.Select(m => m.Body));
    }

    [Fact]
    public void UnmatchedRowsBetweenOldAnchorsAreHistoricalAndNeverEnqueued()
    {
        Commit(Player("top", 300), Player("bottom", 380));
        var expanded = new[] { Player("top", 300), Player("newly revealed old row", 340), Player("bottom", 380), Player("fresh tail", 420) };
        Assert.Empty(Observe(expanded));
        Assert.Equal("fresh tail", Assert.Single(Observe(expanded)).Message.Body);
    }

    [Fact]
    public void SingleOldRowAtTheTopCanMatchBeforeAnUnrelatedHistoryTail()
    {
        Commit(Player("older retained line", 387));
        Commit(Player("unrelated newer line", 387));
        var expanded = new[] { Player("older retained line", 347), Player("fresh tail", 387) };
        Assert.Empty(Observe(expanded));
        Assert.Equal("fresh tail", Assert.Single(Observe(expanded)).Message.Body);
    }

    [Fact]
    public void FieldTrace_TwoRobotRowsAreTwoOccurrencesAndTheBottomRepeatIsPreserved()
    {
        Commit(Player("meet me near the robot", 387));
        var repeated = new[] { Player("meet me near the robot", 347), Player("meet me near the robot", 387) };
        Assert.Empty(Observe(repeated));
        Assert.Equal("meet me near the robot", Assert.Single(Observe(repeated)).Message.Body);
        Assert.Empty(Observe(repeated));
    }

    [Fact]
    public void CanonicalSpellingStillExplainsAlternatingOcrEditsAfterTheObservationChanges()
    {
        Commit(Player("hold near the bridge", 387));
        Commit(Player("hold near the bridqe", 387));
        Commit(Player("hoId near the bridge", 387));
        Assert.Single(consensus.Timeline.Messages);
    }

    [Fact]
    public void FullHistoryReturnsIndividualOrderedMappingsAcrossUnmatchedRowsAndAnUnrelatedTail()
    {
        Commit(Player("old top", 300), Player("old bottom", 380));
        Commit(Player("unrelated tail", 387));
        var decisions = consensus.Timeline.AlignRows([
            Player("revealed older row", 220), Player("old top", 260),
            Player("two character OCR changes", 300), Player("old bottom", 340), Player("fresh tail", 380)]);
        Assert.Equal(new[] { TimelineAligner.RowKind.HistoricalExpansion, TimelineAligner.RowKind.History,
            TimelineAligner.RowKind.HistoricalExpansion, TimelineAligner.RowKind.History, TimelineAligner.RowKind.New },
            decisions.Select(d => d.Kind));
        Assert.Equal(new long?[] { null, 1, null, 2, null }, decisions.Select(d => d.MatchedSeq));
    }
}
