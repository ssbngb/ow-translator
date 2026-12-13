using OwTranslator.Core.Models;
using OwTranslator.Core.Parsing;
using OwTranslator.Core.Pipeline;
using Xunit;

namespace OwTranslator.Core.Tests;

public class ChatReplayTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConfirmedRowsRecoverAfterWholeViewDropout(bool addDuplicate)
    {
        var replay = new Replay();
        (string, int, ChatChannel) a = ("[One]: check the tunnel", 0, ChatChannel.Team);
        (string, int, ChatChannel) b = ("[Two]: help the tank", 25, ChatChannel.Team);
        (string, int, ChatChannel) c = ("[Three]: stay on point", 50, ChatChannel.Team);
        Assert.Empty(replay.Observe(a, b));
        Assert.Equal(2, replay.Observe(a, b).Count);
        Assert.Empty(replay.Observe(c));
        Assert.Equal(3, Assert.Single(replay.Observe(c)).Message.Seq);
        (string, int, ChatChannel)[] restored = addDuplicate ? [a, b, c, (c.Item1, 75, c.Item3)] : [a, b, c];
        Assert.Empty(replay.Observe(restored));
        var committed = replay.Observe(restored);
        if (addDuplicate)
            Assert.Equal(4, Assert.Single(committed).Message.Seq);
        else
            Assert.Empty(committed);
    }

    [Fact]
    public void ExactScrollPreservesNewRepeatWhenStationaryMatchWouldBeFuzzy()
    {
        var replay = new Replay();
        (string, int, ChatChannel) left = ("[Kim]: go left", 75, ChatChannel.Team);
        (string, int, ChatChannel) lift = ("[Kim]: go lift", 100, ChatChannel.Team);
        (string, int, ChatChannel) shifted = (lift.Item1, 75, lift.Item3);
        Assert.Empty(replay.Observe(left, lift));
        Assert.Equal(2, replay.Observe(left, lift).Count);
        Assert.Empty(replay.Observe(shifted, lift));
        var message = Assert.Single(replay.Observe(shifted, lift)).Message;
        Assert.Equal(3, message.Seq);
        Assert.Equal("go lift", message.Body);
        Assert.Empty(replay.Observe(shifted, lift));
    }

    [Theory]
    [InlineData("[Sc0ut]: hold the stairs", ChatChannel.Team)]
    [InlineData("[Scout]: hold the stairs", ChatChannel.All)]
    public void LoneDifferentSenderOrKnownChannelCanBeNew(string text, ChatChannel channel)
    {
        var replay = new Replay();
        (string, int, ChatChannel) old = ("[Scout]: hold the stairs", 75, ChatChannel.Team);
        (string, int, ChatChannel) current = (text, 75, channel);
        Assert.Empty(replay.Observe(old));
        Assert.Equal(1, Assert.Single(replay.Observe(old)).Message.Seq);
        Assert.Empty(replay.Observe(current));
        var message = Assert.Single(replay.Observe(current)).Message;
        Assert.Equal(2, message.Seq);
        Assert.Equal(channel, message.Channel);
        Assert.Equal(text[1..text.IndexOf(']')], message.SenderName);
    }

    [Fact]
    public void ScrollDoesNotHideNewRowsBeforeARepeatInTheOldBottomSlot()
    {
        var replay = new Replay();
        var a = ("[Kim]: group up", 75, ChatChannel.Team);
        var b = ("[Ana]: we can wait", 100, ChatChannel.Team);
        var moved = (a.Item1, 25, a.Item3);
        var intervening = ("[Peer]: take the stairs", 75, ChatChannel.Team);
        Assert.Empty(replay.Observe(a, b));
        Assert.Equal(2, replay.Observe(a, b).Count);
        Assert.Empty(replay.Observe(moved, intervening, b));
        var commits = replay.Observe(moved, intervening, b);
        Assert.Equal(new[] { (3L, "take the stairs"), (4L, "we can wait") },
            commits.Select(c => (c.Message.Seq, c.Message.Body)));
    }

    [Fact]
    public void NormalizedTextAnchorsShiftWhenTheOtherRowHasOcrJitter()
    {
        var replay = new Replay();
        (string, int, ChatChannel)[] initial =
            [("[Scout]: take the stairs", 75, ChatChannel.Team), ("[Kim]: wait for our team", 100, ChatChannel.Team)];
        (string, int, ChatChannel)[] moved =
            [("[Scout]: take  the stairs", 125, ChatChannel.Team), ("[Kim]: wait for oar team", 150, ChatChannel.Unknown)];
        Assert.Empty(replay.Observe(initial));
        Assert.Equal(2, replay.Observe(initial).Count);
        Assert.Empty(replay.Observe(moved));
        Assert.Empty(replay.Observe(moved));
        Assert.Empty(replay.Observe(initial));
        Assert.Empty(replay.Observe(initial));
    }

    [Fact]
    public void RestoredAndDamagedClosingBracketShareOnlyTheUniqueSameSlotHistory()
    {
        var replay = new Replay();
        (string, int, ChatChannel) player = ("[Kim]: hold near the bridge", 75, ChatChannel.Team);
        (string, int, ChatChannel) residual = ("]: hold near the bridge", 75, ChatChannel.Team);
        Assert.Empty(replay.Observe(player));
        Assert.Equal(1, Assert.Single(replay.Observe(player)).Message.Seq);
        Assert.Empty(replay.Observe(residual));
        Assert.Empty(replay.Observe(residual));
        Assert.Empty(replay.Observe(player));
        Assert.Empty(replay.Observe(player));
    }

    [Fact]
    public void ResidualHistoryDoesNotHideASecondKnownSenderInTheSameSlot()
    {
        var replay = new Replay();
        var residual = ("]: hold near the bridge", 75, ChatChannel.Team);
        var first = ("[Scout]: hold near the bridge", 75, ChatChannel.Team);
        var second = ("[Sc0ut]: hold near the bridge", 75, ChatChannel.Team);
        Assert.Empty(replay.Observe(residual));
        Assert.Null(Assert.Single(replay.Observe(residual)).Message.SenderName);
        Assert.Empty(replay.Observe(first));
        Assert.Empty(replay.Observe(first));
        Assert.Empty(replay.Observe(second));
        Assert.Equal("Sc0ut", Assert.Single(replay.Observe(second)).Message.SenderName);
        Assert.Null(replay.Consensus.Timeline.Messages[0].SenderName);
    }

    [Fact]
    public void IdenticalRowsBeyondCapacityRetainTheObservedPrefix()
    {
        var replay = new Replay();
        var rows = Enumerable.Range(0, 46).Select(i => ("[Kim]: group up", i * 25, ChatChannel.Team)).ToArray();
        Assert.Empty(replay.Observe(rows[..45]));
        Assert.Equal(45, replay.Observe(rows[..45]).Count);
        Assert.Empty(replay.Observe(rows));
        Assert.Equal(46, Assert.Single(replay.Observe(rows)).Message.Seq);
        Assert.Empty(replay.Observe(rows));
    }

    [Fact]
    public void UnmatchedFullHistoryAlignmentHasBoundedAllocations()
    {
        long now = 0;
        var consensus = new MultiFrameConsensus(() => now);
        ParsedMessage[] MakeRows(string body) => Enumerable.Range(0, TimelineAligner.Capacity).Select(i =>
            new ParsedMessage("Kim", $"{body} {i}", ChatChannel.Team, DetectedLanguage.English)
            {
                PlayerRowAnchor = new(0, i * 25, 150, i * 25 + 20)
            }).ToArray();
        var old = MakeRows("stay together by the objective");
        var unmatched = MakeRows("spread out around the bridge now");
        var settings = new FilterSettings();
        IReadOnlyList<CommitResult> Observe(ParsedMessage[] rows)
        {
            var frame = new CaptureFrame(1, 1, 4, new byte[4], now += 100, 0, 0);
            Assert.True(consensus.BeginFrame(frame));
            return consensus.CompleteFrame(frame, rows, settings);
        }

        Assert.Empty(Observe(old));
        Assert.Equal(TimelineAligner.Capacity, Observe(old).Count);
        for (int i = 0; i < 4; i++)
        {
            Assert.Empty(Observe(unmatched));
            Assert.Empty(Observe(old));
        }
        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Empty(Observe(unmatched));
        Assert.Empty(Observe(old));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 512 * 1024, $"Two observations allocated {allocated} bytes.");
    }

    [Theory]
    [InlineData(40, 0)]
    [InlineData(0, 20)]
    [InlineData(40, 25)]
    public void ARetainedRowWithOneOcrEditSurvivesChatMovement(int yOffset, int left)
    {
        var replay = new Replay();
        var first = new OcrLine("[推车公主]: 다음엔 천딜넣어봐", new(0, 75, 180, 93), ChatChannel.Team, 1);
        var second = new OcrLine("[봄속에]: 아무런 방법이 없네", new(0, 100, 180, 118), ChatChannel.Team, 1);
        Assert.Empty(replay.ObserveLines(first, second));
        Assert.Equal(2, replay.ObserveLines(first, second).Count);

        var movedFirst = first with { BBox = new(0, 75 + yOffset, 180, 93 + yOffset) };
        var movedSecond = second with
        {
            Text = "[봄속에]: 아무런 방밥이 없네",
            BBox = new(left, 100 + yOffset, 180, 118 + yOffset),
            Channel = ChatChannel.Unknown
        };
        Assert.Empty(replay.ObserveLines(movedFirst, movedSecond));
        Assert.Empty(replay.ObserveLines(movedFirst, movedSecond));
        Assert.Equal(new[] { "다음엔 천딜넣어봐", "아무런 방법이 없네" },
            replay.Consensus.Timeline.Messages.Select(message => message.Body));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void OneRetainedRowWithColorJitterDoesNotObscureItsNeighbors(bool topSurvives, bool extraSpace)
    {
        var replay = new Replay();
        var first = ("[推车公主]: 다음엔 천딜넣어봐", 75, ChatChannel.Team);
        var second = ("[봄속에]: 아무런 방법이 없네", 100, ChatChannel.Team);
        Assert.Empty(replay.Observe(first, second));
        Assert.Equal(2, replay.Observe(first, second).Count);

        var survivor = topSurvives ? first : second;
        string retainedText = extraSpace ? survivor.Item1.Replace("아무런 방법이", "아무런  방법이") : survivor.Item1;
        var shifted = (retainedText, survivor.Item2 + 40, ChatChannel.Unknown);
        var commits = replay.Observe(shifted).Concat(replay.Observe(shifted))
            .Concat(replay.Observe((shifted.Item1, shifted.Item2, ChatChannel.Team)))
            .Concat(replay.Observe((shifted.Item1, shifted.Item2, ChatChannel.Team)))
            .Concat(replay.Observe(first, second)).Concat(replay.Observe(first, second)).ToArray();
        Assert.Empty(commits);
        Assert.Equal(new long[] { 1, 2 }, replay.Consensus.Timeline.Messages.Select(message => message.Seq));
    }

    [Theory]
    [InlineData(ChatChannel.Unknown)]
    [InlineData(ChatChannel.All)]
    public void RepositionedChatStillPublishesAnIdenticalNewBottomRow(ChatChannel jitter)
    {
        var replay = new Replay();
        var first = ("[推车公主]: 다음엔 천딜넣어봐", 75, ChatChannel.Team);
        var second = ("[봄속에]: 아무런 방법이 없네", 100, ChatChannel.Team);
        Assert.Empty(replay.Observe(first, second));
        Assert.Equal(2, replay.Observe(first, second).Count);

        var shiftedFirst = (first.Item1, 125, ChatChannel.Team);
        var shiftedSecond = (second.Item1, 150, jitter);
        var newCopy = (second.Item1, 175, ChatChannel.Team);
        Assert.Empty(replay.Observe(shiftedFirst, shiftedSecond, newCopy));
        var commit = Assert.Single(replay.Observe(shiftedFirst, shiftedSecond, newCopy)).Message;
        Assert.Equal((3L, "봄속에", "아무런 방법이 없네", ChatChannel.Team),
            (commit.Seq, commit.SenderName, commit.Body, commit.Channel));
        Assert.Empty(replay.Observe(shiftedFirst, shiftedSecond, newCopy));
    }

    [Fact]
    public void UnconfirmedNoiseDoesNotEvictTheLastConfirmedView()
    {
        var replay = new Replay();
        var first = ("[Scout]: hold high ground", 0, ChatChannel.Team);
        var second = ("[Kim]: wait for our team", 25, ChatChannel.Team);
        Assert.Empty(replay.Observe(first, second));
        Assert.Equal(2, replay.Observe(first, second).Count);

        // A later OCR reading can be the only match for the next noisy spelling.
        Assert.Empty(replay.Observe(first, ("[Kim]: wait for oar team", 25, ChatChannel.All)));
        Assert.Empty(replay.Observe(("[Noise01]: red sign", 0, ChatChannel.Team)));
        Assert.Empty(replay.Observe(("[Noise02]: upper exit", 0, ChatChannel.All)));
        Assert.Empty(replay.Observe(("[Noise03]: take care", 0, ChatChannel.Group)));

        var changed = ("[Kim]: wait for oat team", 25, ChatChannel.All);
        Assert.Empty(replay.Observe(first, changed));
        Assert.Empty(replay.Observe(first, changed));
        Assert.False(replay.Consensus.HasPendingCandidates);
        Assert.Empty(replay.Observe(first, second));
        Assert.Equal(new long[] { 1, 2 }, replay.Consensus.Timeline.Messages.Select(message => message.Seq));
    }

    [Fact]
    public void ConfirmedHistorySpansMissingRowsAndColorJitterAfterFullViewAgesOut()
    {
        var replay = new Replay();
        var first = ("[Scout]: hold high ground", 0, ChatChannel.Team);
        var middle = ("[Lee]: wait for me", 25, ChatChannel.Team);
        var last = ("[Kim]: take the stairs", 50, ChatChannel.Team);
        Assert.Empty(replay.Observe(first, middle, last));
        Assert.Equal(3, replay.Observe(first, middle, last).Count);
        for (int i = 0; i < 4; i++)
            Assert.Empty(replay.Observe(first));

        var shiftedColor = (last.Item1, 50, ChatChannel.All);
        var added = ("[Peer]: cover the exit", 75, ChatChannel.Team);
        Assert.Empty(replay.Observe(first, shiftedColor, added));
        var commit = Assert.Single(replay.Observe(first, shiftedColor, added)).Message;
        Assert.Equal(4, commit.Seq);
        Assert.Equal("cover the exit", commit.Body);
        Assert.Empty(replay.Observe(first, middle, last, added));
        Assert.Equal(4, replay.Consensus.Timeline.Messages.Count);
    }

    [Fact]
    public void RestoringAnOlderSpellingAfterAConfirmedVariantDoesNotReplayTheRow()
    {
        var replay = new Replay();
        var first = ("[Scout]: hold high ground", 0, ChatChannel.Team);
        var second = ("[Kim]: regroup at the stairwell", 25, ChatChannel.Team);
        var distorted = ("[Kim]: reg up at stair way", 25, ChatChannel.All);
        Assert.Empty(replay.Observe(first, second));
        Assert.Equal(2, replay.Observe(first, second).Count);
        Assert.Empty(replay.Observe(first, distorted));
        Assert.Equal(3, Assert.Single(replay.Observe(first, distorted)).Message.Seq);
        for (int i = 0; i < 4; i++)
            Assert.Empty(replay.Observe(first, distorted));

        Assert.Empty(replay.Observe(first, second));
        Assert.Empty(replay.Observe(first, second));
        Assert.Equal(new long[] { 1, 2, 3 }, replay.Consensus.Timeline.Messages.Select(message => message.Seq));
    }

    [Theory]
    [InlineData("help!", "help", 0)]
    [InlineData("push.", "push", 0)]
    [InlineData("힐좀。", "힐좀", 0)]
    [InlineData("ana 1hp", "ana Ihp", 0)]
    [InlineData("g0!", "go!", 0)]
    [InlineData("I go", "l go", 0)]
    [InlineData("gO!", "go!", 0)]
    [InlineData("heal plz", "hea1 plz", 0)]
    [InlineData("go now", "go naw", 0)]
    [InlineData("回復して", "回復しで", 0)]
    [InlineData("タンク差", "タソク差", 0)]
    [InlineData("heal plz", "heal plz", 8)]
    public void ShortCommittedRowSurvivesOcrJitterAndRecovery(string original, string noisy, int offset)
    {
        var replay = new Replay();
        var first = ($"[Kim]: {original}", 25, ChatChannel.Team);
        var changed = ($"[Kim]: {noisy}", 25 + offset, ChatChannel.Unknown);
        Assert.Empty(replay.Observe(first));
        var committed = Assert.Single(replay.Observe(first)).Message;
        Assert.Equal(original, committed.Body);
        Assert.Empty(replay.Observe(changed));
        Assert.Empty(replay.Observe(changed));
        Assert.Empty(replay.Observe(first));
        Assert.Empty(replay.Observe(first));
        Assert.Equal(committed, Assert.Single(replay.Consensus.Timeline.Messages));

        // An independent row supports a color flip between two known channels.
        replay = new Replay();
        var anchor = ("[Scout]: stay with us", 0, ChatChannel.Team);
        var knownColorFlip = (changed.Item1, changed.Item2, ChatChannel.All);
        Assert.Empty(replay.Observe(anchor, first));
        Assert.Equal(2, replay.Observe(anchor, first).Count);
        Assert.Empty(replay.Observe(anchor, knownColorFlip));
        Assert.Empty(replay.Observe(anchor, knownColorFlip));
        Assert.Empty(replay.Observe(anchor, first));
        Assert.Empty(replay.Observe(anchor, first));
        Assert.Equal(new long[] { 1, 2 }, replay.Consensus.Timeline.Messages.Select(message => message.Seq));
    }

    [Theory]
    [InlineData("group up", "take the stairs")]
    [InlineData("group up", "group up")]
    [InlineData("gr0up up!", "group up")]
    public void OnlyTheBottomRowIsNewWhenTheRetainedRowScrollsAndChangesKnownChannel(string noisyBody, string newBody)
    {
        var replay = new Replay();
        var top = ("[Scout]: hold high ground", 75, ChatChannel.Team);
        var old = ("[Kim]: group up", 100, ChatChannel.Team);
        Assert.Empty(replay.Observe(top, old));
        Assert.Equal(2, replay.Observe(top, old).Count);

        var shifted = ($"[Kim]: {noisyBody}", 75, ChatChannel.All);
        var added = ($"[Kim]: {newBody}", 100, ChatChannel.Team);
        Assert.Empty(replay.Observe(shifted, added));
        var commit = Assert.Single(replay.Observe(shifted, added)).Message;
        Assert.Equal(3, commit.Seq);
        Assert.Equal(newBody, commit.Body);
        Assert.Empty(replay.Observe(shifted, added));
    }

    [Fact]
    public void BottomUpGrowthWithTwoNoisyIdenticalOldRowsKeepsTheThirdCopyNew()
    {
        var replay = new Replay();
        const string text = "[Kim]: group up";
        Assert.Empty(replay.Observe((text, 75, ChatChannel.Team), (text, 100, ChatChannel.Team)));
        Assert.Equal(2, replay.Observe((text, 75, ChatChannel.Team), (text, 100, ChatChannel.Team)).Count);
        (string, int, ChatChannel)[] grown = [(text, 50, ChatChannel.All), (text, 75, ChatChannel.All), (text, 100, ChatChannel.Team)];
        Assert.Empty(replay.Observe(grown));
        var added = Assert.Single(replay.Observe(grown)).Message;
        Assert.Equal(3, added.Seq);
        Assert.Equal("group up", added.Body);
        Assert.Empty(replay.Observe(grown));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10_000)]
    public void PartialBacklogThenFullBacklogOnlyAddsTheNewTail(int delay)
    {
        string[] previous = ["[Kim]: group up", "[Lee]: wait for me", "[Zoe]: take the stairs", "[Fox]: push now"];
        const string next = "[Zen]: need heals";
        var failures = new List<string>();
        for (int mask = 1; mask < 16; mask++)
        {
            var replay = new Replay();
            string[] partial = previous.Where((_, i) => (mask & (1 << i)) != 0).ToArray();
            string[] ObserveTwice(params string[] text)
            {
                var rows = text.Select((line, i) => (line, 100 + 25 * (i - text.Length), ChatChannel.Team)).ToArray();
                return replay.Observe(rows).Concat(replay.Observe(rows)).Select(c => c.Message.Body).ToArray();
            }
            Assert.Equal(4, ObserveTwice(previous).Length);
            Assert.Single(ObserveTwice("[Ray]: switch please"));
            replay.Advance(delay);
            var added = ObserveTwice(partial).Concat(ObserveTwice([.. previous, next])).ToArray();
            if (!added.SequenceEqual(["need heals"]))
                failures.Add($"{mask}: {string.Join(", ", added)}");
        }
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    [Theory]
    [InlineData("A B C ABC", "ABC")]
    [InlineData("AB C D ABCD", "ABCD")]
    [InlineData("ABC D ACD", "ABCD")]
    [InlineData("AB CD BD", "ABCD")]
    [InlineData("ABC D ACDD", "ABCDD")]
    [InlineData("AC ABC ABC", "ACB")]
    [InlineData("AD ABCD ABCD", "ADBC")]
    [InlineData("AC ABCD ABCD", "ACBD")]
    [InlineData("ABC AC ABC", "ABC")]
    [InlineData("AB ABB", "ABB")]
    [InlineData("AB C CA CAB", "ABCAB")]
    [InlineData("AC D ABCD ABCD", "ACDB")]
    [InlineData("AC ABC AC ABC", "ACB")]
    [InlineData("BAC BABC BABC", "BACB")]
    [InlineData("AC ABBC ABBC", "ACBB")]
    [InlineData("ABC ABBC ABBC", "ABCB")]
    public void PartialViewsCommitEachOccurrenceOnce(string views, string expected)
    {
        string[] text = ["[Alice]: group up", "[Bob]: wait for me", "[Cody]: take the stairs", "[Dan]: push now"];
        var replay = new Replay();
        var commits = new List<char>();
        foreach (var view in views.Split(' '))
        {
            var rows = view.Select((id, i) => (text[id - 'A'], i * 25, ChatChannel.Team)).ToArray();
            for (int i = 0; i < 3; i++)
                foreach (var item in replay.Observe(rows))
                    commits.Add(item.Message.SenderName![0]);
        }
        Assert.Equal(expected, new string(commits.ToArray()));
    }

    private sealed class Replay
    {
        private readonly FilterSettings settings = new();
        private long now;

        public Replay() => Consensus = new MultiFrameConsensus(() => now);

        public MultiFrameConsensus Consensus { get; }

        public void Advance(int milliseconds) => now += milliseconds;

        public IReadOnlyList<CommitResult> Observe(params (string Text, int Y, ChatChannel Channel)[] rows) =>
            ObserveLines(rows.Select(row => new OcrLine(row.Text, new(0, row.Y, 180, row.Y + 20), row.Channel, 1)).ToArray());

        public IReadOnlyList<CommitResult> ObserveLines(params OcrLine[] lines)
        {
            now += 100;
            var frame = new CaptureFrame(1, 1, 4, new byte[4], now, 0, 0);
            Assert.True(Consensus.BeginFrame(frame));
            var visible = LineMerger.Merge(lines).Select(line => OwChatParser.Parse(line, settings)).OfType<ParsedMessage>().ToArray();
            return Consensus.CompleteFrame(frame, visible, settings);
        }
    }

    [Fact]
    public void ColorChangeOnTheLastOldRowDoesNotReplayItWhenChatScrolls()
    {
        long capturedAt = 0;
        var consensus = new MultiFrameConsensus(() => capturedAt);
        var settings = new FilterSettings();

        IReadOnlyList<CommitResult> Observe(params (string Text, ChatChannel Channel)[] rows)
        {
            capturedAt += 100;
            var frame = new CaptureFrame(1, 1, 4, new byte[4], capturedAt, 0, 0);
            Assert.True(consensus.BeginFrame(frame));
            var visible = rows.Select((row, i) => OwChatParser.Parse(new(new(row.Text,
                new(0, i * 25, 180, i * 25 + 20), row.Channel, 1)), settings)).OfType<ParsedMessage>().ToArray();
            return consensus.CompleteFrame(frame, visible, settings);
        }

        const string retained = "[PrivateFox]: wait for our team";
        (string, ChatChannel)[] initial = [("[Scout]: head back", ChatChannel.Team), (retained, ChatChannel.Team)];
        (string, ChatChannel)[] scrolled = [(retained, ChatChannel.Unknown), ("[Peer]: take the stairs", ChatChannel.Team)];
        Assert.Empty(Observe(initial));
        Assert.Equal(2, Observe(initial).Count);
        Assert.Empty(Observe(scrolled));
        var added = Assert.Single(Observe(scrolled)).Message;
        Assert.Equal(3, added.Seq);
        Assert.Equal("take the stairs", added.Body);
    }

    [Fact]
    public void BottomUpChatGrowthWithJitterOnOlderRowDoesNotReplayOldRows()
    {
        long capturedAt = 0;
        var consensus = new MultiFrameConsensus(() => capturedAt);
        var settings = new FilterSettings();

        IReadOnlyList<CommitResult> Observe(params (string Text, int Y, ChatChannel Channel)[] rows)
        {
            capturedAt += 100;
            var frame = new CaptureFrame(1, 1, 4, new byte[4], capturedAt, 0, 0);
            Assert.True(consensus.BeginFrame(frame));
            var visible = rows.Select(row => OwChatParser.Parse(new(new(row.Text,
                new(0, row.Y, 180, row.Y + 20), row.Channel, 1)), settings)).OfType<ParsedMessage>().ToArray();
            return consensus.CompleteFrame(frame, visible, settings);
        }

        // Chat grows upward from the bottom before filling the box (prior[0] stays visible at index 0).
        (string, int, ChatChannel)[] initial =
        [
            ("[Scout]: hold the high ground", 75, ChatChannel.Team),
            ("[PrivateFox]: wait for our team", 100, ChatChannel.Team)
        ];
        (string, int, ChatChannel)[] grown =
        [
            ("[Scout]: hold the high ground", 50, ChatChannel.Team),
            ("[PrivateFox]: wait for oar team", 75, ChatChannel.All),
            ("[Peer]: take the stairs", 100, ChatChannel.Team)
        ];
        Assert.Empty(Observe(initial));
        Assert.Equal(2, Observe(initial).Count);
        Assert.Empty(Observe(grown));
        var added = Assert.Single(Observe(grown)).Message;
        Assert.Equal(3, added.Seq);
        Assert.Equal("take the stairs", added.Body);
    }

    [Fact]
    public void ScrollWithTopRowJitterStillAnchorsFromLowerExactRow()
    {
        long capturedAt = 0;
        var consensus = new MultiFrameConsensus(() => capturedAt);
        var settings = new FilterSettings();

        IReadOnlyList<CommitResult> Observe(params (string Text, int Y, ChatChannel Channel)[] rows)
        {
            capturedAt += 100;
            var frame = new CaptureFrame(1, 1, 4, new byte[4], capturedAt, 0, 0);
            Assert.True(consensus.BeginFrame(frame));
            var visible = rows.Select(row => OwChatParser.Parse(new(new(row.Text,
                new(0, row.Y, 180, row.Y + 20), row.Channel, 1)), settings)).OfType<ParsedMessage>().ToArray();
            return consensus.CompleteFrame(frame, visible, settings);
        }

        (string, int, ChatChannel)[] initial =
        [
            ("[Other]: regroup first", 25, ChatChannel.Team),
            ("[PrivateFox]: wait for our team", 50, ChatChannel.Team),
            ("[Scout]: hold the high ground", 75, ChatChannel.Team)
        ];
        (string, int, ChatChannel)[] scrolled =
        [
            ("[PrivateFox]: wait for oar team", 25, ChatChannel.Team),
            ("[Scout]: hold the high ground", 50, ChatChannel.Team),
            ("[Peer]: attack from the stairs", 75, ChatChannel.Team)
        ];
        Assert.Empty(Observe(initial));
        Assert.Equal(3, Observe(initial).Count);
        Assert.Empty(Observe(scrolled));
        var added = Assert.Single(Observe(scrolled)).Message;
        Assert.Equal(4, added.Seq);
        Assert.Equal("attack from the stairs", added.Body);
    }

    [Fact]
    public void ScrolledOffMessageCanBeRepeatedAfterAnotherLineRemainsVisible()
    {
        long capturedAt = 0;
        var consensus = new MultiFrameConsensus(() => capturedAt);
        var settings = new FilterSettings();
        IReadOnlyList<CommitResult> Observe(params string[] rows)
        {
            capturedAt += 100;
            var frame = new CaptureFrame(1, 1, 4, new byte[4], capturedAt, 0, 0);
            Assert.True(consensus.BeginFrame(frame));
            var parsed = rows.Select((text, i) => OwChatParser.Parse(new(new(text,
                new(0, i * 25, 150, i * 25 + 20), ChatChannel.Team, 1)), settings)!).ToArray();
            return consensus.CompleteFrame(frame, parsed, settings);
        }

        const string first = "[Kim]: group up";
        const string second = "[Lee]: wait for me";
        Observe(first, second);
        Assert.Equal(2, Observe(first, second).Count);
        Assert.Empty(Observe(second));
        Assert.Empty(Observe(second));
        capturedAt += 10_000;
        Assert.Empty(Observe(first));
        Assert.Equal(3, Assert.Single(Observe(first)).Message.Seq);
        Assert.Empty(Observe(first));
    }

    [Fact]
    public void PreviouslyCommittedTextReappearingAloneAfterAnUnrelatedViewIsNotReplayed()
    {
        long capturedAt = 0;
        var consensus = new MultiFrameConsensus(() => capturedAt);
        var settings = new FilterSettings();

        IReadOnlyList<CommitResult> Observe(string text)
        {
            capturedAt += 100;
            var frame = new CaptureFrame(1, 1, 4, new byte[4], capturedAt, 0, 0);
            Assert.True(consensus.BeginFrame(frame));
            var parsed = OwChatParser.Parse(new(new(text, new(0, 0, 150, 20), ChatChannel.Team, 1)), settings)!;
            return consensus.CompleteFrame(frame, [parsed], settings);
        }

        const string repeated = "[Kim]: group up";
        const string intervening = "[Lee]: take the right stairs";
        Assert.Empty(Observe(repeated));
        Assert.Equal(1, Assert.Single(Observe(repeated)).Message.Seq);
        Assert.Empty(Observe(intervening));
        Assert.Equal(2, Assert.Single(Observe(intervening)).Message.Seq);
        Assert.Empty(Observe(repeated));
        Assert.Empty(Observe(repeated));
        Assert.Equal(new long[] { 1, 2 }, consensus.Timeline.Messages.Select(message => message.Seq));
    }

    [Fact]
    public void PreviouslyCommittedTextAfterKnownAnchorIsARealNewMessage()
    {
        long capturedAt = 0;
        var consensus = new MultiFrameConsensus(() => capturedAt);
        var settings = new FilterSettings();

        IReadOnlyList<CommitResult> Observe(params (string Text, int Y)[] rows)
        {
            capturedAt += 100;
            var frame = new CaptureFrame(1, 1, 4, new byte[4], capturedAt, 0, 0);
            Assert.True(consensus.BeginFrame(frame));
            var visible = rows.Select(row => OwChatParser.Parse(new(new(row.Text,
                new(0, row.Y, 150, row.Y + 20), ChatChannel.Team, 1)), settings)).OfType<ParsedMessage>().ToArray();
            return consensus.CompleteFrame(frame, visible, settings);
        }

        const string repeated = "[Kim]: group up";
        const string anchor = "[Lee]: take the right stairs";
        (string, int)[] initial = [(repeated, 75)];
        (string, int)[] intervening = [(anchor, 75)];
        (string, int)[] repeatedAfterAnchor = [(anchor, 75), (repeated, 100)];

        Assert.Empty(Observe(initial));
        Assert.Equal(1, Assert.Single(Observe(initial)).Message.Seq);
        Assert.Empty(Observe(intervening));
        Assert.Equal(2, Assert.Single(Observe(intervening)).Message.Seq);
        Assert.Empty(Observe(repeatedAfterAnchor));
        var added = Assert.Single(Observe(repeatedAfterAnchor)).Message;
        Assert.Equal(3, added.Seq);
        Assert.Equal("group up", added.Body);
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ScrollOrExistingDuplicatesDoNotHideTheNewBottomRow(bool scroll)
    {
        long clock = 1000;
        var consensus = new MultiFrameConsensus(() => clock);
        var settings = new FilterSettings();

        IReadOnlyList<CommitResult> Observe(params string[] texts)
        {
            var frame = new CaptureFrame(1, 1, 4, new byte[4], clock, 0, 0);
            Assert.True(consensus.BeginFrame(frame));
            clock += 100;
            var lines = texts.Select((text, i) => new OcrLine(text, new(0, i * 25, 180, i * 25 + 20), ChatChannel.Team, 1));
            var visible = LineMerger.Merge(lines).Select(line => OwChatParser.Parse(line, settings)).OfType<ParsedMessage>().ToArray();
            return consensus.CompleteFrame(frame, visible, settings);
        }

        const string old = "[PrivateFox]: wait for our team";
        const string jitter = "[PrivateFox]: wait for oar team";
        const string anchor = "[Scout]: hold the high ground";
        const string newMessage = "[Peer]: attack from the stairs";
        string[] initial = scroll ? ["[Other]: regroup first", anchor, old] : [old, old];
        string[] next = scroll ? [anchor, jitter, newMessage] : [jitter, old, old];
        Assert.Empty(Observe(initial));
        Assert.Equal(initial.Length, Observe(initial).Count);
        Assert.Empty(Observe(next));
        var added = Assert.Single(Observe(next)).Message;
        Assert.Equal(initial.Length + 1, added.Seq);
        Assert.Equal(scroll ? "attack from the stairs" : "wait for our team", added.Body);
        Assert.Empty(Observe(next));
    }

    [Theory]
    [InlineData("[PrivateFox]: wait for our team", ChatChannel.Unknown, true)]
    [InlineData("[PrivateFox]: wait for our team", ChatChannel.All, true)]
    [InlineData("[PrivateF0x]: wait for our team", ChatChannel.Team, true)]
    [InlineData("[PrivateFox]: wait for oar team", ChatChannel.Team, true)]
    [InlineData("[ＰrivateFox]: wait  for our team", ChatChannel.Team, true)]
    [InlineData("[PrivateFox]: wait for our team", ChatChannel.Team, false)]
    public void StationaryPlayerRowSurvivesTwoNoisyFramesAndTheirRecovery(string changed, ChatChannel channel, bool tailVisible)
    {
        long clock = 1000;
        var consensus = new MultiFrameConsensus(() => clock);
        var settings = new FilterSettings();

        IReadOnlyList<CommitResult> Observe(string text, ChatChannel color, bool includeTail)
        {
            var frame = new CaptureFrame(1, 1, 4, new byte[4], clock, 0, 0);
            Assert.True(consensus.BeginFrame(frame));
            clock += 100;
            List<OcrLine> lines =
            [
                new("[Scout]: hold the high ground", new(0, 0, 180, 20), ChatChannel.Team, 1),
                new(text, new(0, 45, 180, 65), color, 1)
            ];
            if (includeTail) lines.Add(new("behind the wall", new(0, 68, 180, 88), color, 1));
            var visible = LineMerger.Merge(lines).Select(line => OwChatParser.Parse(line, settings)).OfType<ParsedMessage>().ToArray();
            return consensus.CompleteFrame(frame, visible, settings);
        }

        const string original = "[PrivateFox]: wait for our team";
        Assert.Empty(Observe(original, ChatChannel.Team, true));
        var first = Observe(original, ChatChannel.Team, true);
        Assert.Equal(new[] { "hold the high ground", "wait for our team behind the wall" }, first.Select(r => r.Message.Body));
        Assert.Empty(Observe(changed, channel, tailVisible));
        Assert.Empty(Observe(changed, channel, tailVisible));
        Assert.Empty(Observe(original, ChatChannel.Team, true));
        Assert.Empty(Observe(original, ChatChannel.Team, true));
        Assert.Equal(new long[] { 1, 2 }, consensus.Timeline.Messages.Select(m => m.Seq));
    }

    [Fact]
    public void RawOcrScrollsThroughMergeFilterConsensusAndEchoFinishingInSequenceOrder()
    {
        long clock = 1000;
        var consensus = new MultiFrameConsensus(() => clock);
        var settings = new FilterSettings { DisplayName = "Kim#1234" };
        consensus.SelfEchoFilter.RecordCopiedReply("group up now", clock);

        IReadOnlyList<CommitResult> Observe(params (string Text, int Y)[] screen)
        {
            var frame = new CaptureFrame(1, 1, 4, new byte[4], clock, 0, 0);
            Assert.True(consensus.BeginFrame(frame));
            clock += 100;
            var ocr = screen.Select(row => new OcrLine(row.Text,
                new RectD(0, row.Y, 80, row.Y + 20), ChatChannel.Team, 1));
            var visible = LineMerger.Merge(ocr)
                .Select(line => OwChatParser.Parse(line, settings)).OfType<ParsedMessage>().ToArray();
            return consensus.CompleteFrame(frame, visible, settings);
        }

        (string, int)[] first =
        [
            ("[Ren]: 快c9了", 65), ("Kim joined the team voice channel.", 45),
            ("up now", 25), ("[Kim]: group", 0)
        ];
        Assert.Empty(Observe(first));
        var commits = Observe(first);
        Assert.Equal(new[] { MessageStatus.SuppressedSelfEcho, MessageStatus.SkippedLocal },
            commits.Select(c => c.Message.Status));
        Assert.All(commits, c => Assert.Equal(1000L, c.Message.FirstObservedAtMs));

        (string, int)[] scrolled = [("[Ren]: 快c9了", 0), ("]: heal plz", 25)];
        Assert.Empty(Observe(scrolled));
        var anonymous = Assert.Single(Observe(scrolled)).Message;
        Assert.Null(anonymous.SenderName);
        Assert.Equal("heal plz", anonymous.Body);
        Assert.Equal(MessageStatus.Pending, anonymous.Status);
        Assert.Equal(1200, anonymous.FirstObservedAtMs);
        Assert.Equal(new long[] { 1, 2, 3 }, consensus.Timeline.Messages.Select(m => m.Seq));
        Assert.Empty(Observe(scrolled));
    }

    [Fact]
    public void StationaryShortHangulJamoJitterDoesNotReplayAndPreservesRealChanges()
    {
        long clock = 1000;
        var consensus = new MultiFrameConsensus(() => clock);
        var settings = new FilterSettings();

        IReadOnlyList<CommitResult> Observe(params (string Text, int Y)[] screen)
        {
            var frame = new CaptureFrame(1, 1, 4, new byte[4], clock, 0, 0);
            Assert.True(consensus.BeginFrame(frame));
            clock += 100;
            var ocr = screen.Select(row => new OcrLine(row.Text,
                new RectD(10, row.Y, 160, row.Y + 20), ChatChannel.Team, 1));
            var visible = LineMerger.Merge(ocr)
                .Select(line => OwChatParser.Parse(line, settings)).OfType<ParsedMessage>().ToArray();
            return consensus.CompleteFrame(frame, visible, settings);
        }

        // Real post-match OCR sequence for "[봄속에]: ㅈㅅ" oscillating in place.
        string[] jitterSequence = ["[봄속에]: ㅈ스", "[봄속에]: 즈스", "[봄속에]: 스", "[봄속에]: 즈스", "[봄속에]: ㅈㅅ", "[봄속에]: 즈스"];
        Assert.Empty(Observe((jitterSequence[0], 200)));
        Assert.Equal(1, Assert.Single(Observe((jitterSequence[0], 200))).Message.Seq);
        for (int i = 1; i < jitterSequence.Length; i++)
        {
            Assert.Empty(Observe((jitterSequence[i], 200)));
            Assert.Empty(Observe((jitterSequence[i], 200)));
        }

        // Scroll up + genuine new repeat at bottom must still commit.
        Assert.Empty(Observe(("[봄속에]: 즈스", 175), ("[봄속에]: ㅈㅅ", 200)));
        var scrolledRepeat = Assert.Single(Observe(("[봄속에]: 즈스", 175), ("[봄속에]: ㅈㅅ", 200))).Message;
        Assert.Equal(2, scrolledRepeat.Seq);
        Assert.Equal("ㅈㅅ", scrolledRepeat.Body);

        // Distinct Hangul consonants and distinct digits at the same slot remain separate messages.
        var distinctConsensus = new MultiFrameConsensus(() => clock);
        IReadOnlyList<CommitResult> ObserveDistinct(string text)
        {
            var frame = new CaptureFrame(1, 1, 4, new byte[4], clock, 0, 0);
            Assert.True(distinctConsensus.BeginFrame(frame));
            clock += 100;
            var ocr = new[] { new OcrLine(text, new RectD(10, 200, 160, 220), ChatChannel.Team, 1) };
            var visible = LineMerger.Merge(ocr)
                .Select(line => OwChatParser.Parse(line, settings)).OfType<ParsedMessage>().ToArray();
            return distinctConsensus.CompleteFrame(frame, visible, settings);
        }

        Assert.Empty(ObserveDistinct("[봄속에]: ㅈㅅ"));
        Assert.Equal(1, Assert.Single(ObserveDistinct("[봄속에]: ㅈㅅ")).Message.Seq);
        Assert.Empty(ObserveDistinct("[봄속에]: ㄱㄱ"));
        Assert.Equal(2, Assert.Single(ObserveDistinct("[봄속에]: ㄱㄱ")).Message.Seq);
        Assert.Empty(ObserveDistinct("[봄속에]: 1hp"));
        Assert.Equal(3, Assert.Single(ObserveDistinct("[봄속에]: 1hp")).Message.Seq);
        Assert.Empty(ObserveDistinct("[봄속에]: 2hp"));
        Assert.Equal(4, Assert.Single(ObserveDistinct("[봄속에]: 2hp")).Message.Seq);
    }

    [Fact]
    public void AmbiguousWheelRowAboveStationaryPlayerRowDoesNotReplayOrResetHistory()
    {
        long clock = 1000;
        var consensus = new MultiFrameConsensus(() => clock);
        var settings = new FilterSettings();

        IReadOnlyList<CommitResult> Observe(params (string Text, int Y)[] screen)
        {
            var frame = new CaptureFrame(1, 1, 4, new byte[4], clock, 0, 0);
            Assert.True(consensus.BeginFrame(frame));
            clock += 100;
            var ocr = screen.Select(row => new OcrLine(row.Text,
                new RectD(10, row.Y, 260, row.Y + 20), ChatChannel.Team, 1));
            var visible = LineMerger.Merge(ocr)
                .Select(line => OwChatParser.Parse(line, settings)).OfType<ParsedMessage>().ToArray();
            return consensus.CompleteFrame(frame, visible, settings);
        }

        // Initial lone player row commits once.
        Assert.Empty(Observe(("[봄속에]: 즈스", 200)));
        Assert.Equal(1, Assert.Single(Observe(("[봄속에]: 즈스", 200))).Message.Seq);

        // An Ambiguous colon-wheel line appears above and jitters across frames.
        Assert.Empty(Observe(("救星 (安娜)：敌方末日铁拳睡在这里！", 150), ("[봄속에]: 즈스", 200)));
        Assert.Empty(Observe(("救星 (安娜)：敌方末日铁拳睡在这里！", 150), ("[봄속에]: 즈스", 200)));
        Assert.Empty(Observe(("救星 (安娜)：敌方末日铁拳睡在这里!", 150), ("[봄속에]: 즈스", 200)));
        Assert.Empty(Observe(("救星 (安娜)：敌方末日铁拳睡在这里!", 150), ("[봄속에]: 즈스", 200)));

        // The player row briefly drops out for 2 frames while only the jittered Ambiguous line stays visible.
        Assert.Empty(Observe(("救星 (安娜)：敌方未日铁拳睡在这里！", 150)));
        var localOnly = Observe(("救星 (安娜)：敌方未日铁拳睡在这里！", 150));
        Assert.All(localOnly, commit => Assert.Equal(MessageStatus.SkippedLocal, commit.Message.Status));

        // The player row returns (and shifts downward in the post-match overlay with jamo jitter) — must NOT re-commit as Pending.
        Assert.Empty(Observe(("救星 (安娜)：敌方末日铁拳睡在这里！", 190), ("[봄속에]: ㅈ스", 240)));
        Assert.Empty(Observe(("救星 (安娜)：敌方末日铁拳睡在这里！", 190), ("[봄속에]: ㅈ스", 240)));
        Assert.Empty(Observe(("救星 (安娜)：敌方末日铁拳睡在这里！", 190), ("[봄속에]: 즈스", 240)));
        Assert.Empty(Observe(("救星 (安娜)：敌方末日铁拳睡在这里！", 190), ("[봄속에]: 즈스", 240)));

        var pending = consensus.Timeline.Messages.Where(m => m.Status == MessageStatus.Pending).ToArray();
        Assert.Single(pending);
        Assert.Equal("즈스", pending[0].Body);
    }

    [Fact]
    public void PunctuationSpaceJitterAndFadedUnknownReplayDoNotDuplicateLiveChat()
    {
        var replay = new Replay();
        // Initial chat box on snow map: "[봄속에]: gg", "i love you", "really ?" (with space before '?').
        (string, int, ChatChannel)[] initial =
        [
            ("[봄속에]: gg", 155, ChatChannel.Team),
            ("[봄속에]: i love you", 194, ChatChannel.Team),
            ("[봄속에]: really ?", 234, ChatChannel.Team)
        ];
        Assert.Empty(replay.Observe(initial));
        Assert.Equal(3, replay.Observe(initial).Count);

        // Background shifts and OneOCR drops the space before '?' ("really?") or drops '?' on bright sky ("really").
        (string, int, ChatChannel)[] noSpace =
        [
            ("[봄속에]: gg", 155, ChatChannel.Team),
            ("[봄속에]: i love you", 194, ChatChannel.Team),
            ("[봄속에]: really?", 234, ChatChannel.Team)
        ];
        Assert.Empty(replay.Observe(noSpace));
        Assert.Empty(replay.Observe(noSpace));

        (string, int, ChatChannel)[] droppedQuestion =
        [
            ("[봄속에]: really", 234, ChatChannel.Team)
        ];
        Assert.Empty(replay.Observe(droppedQuestion));
        Assert.Empty(replay.Observe(droppedQuestion));

        // 4 seconds pass while "i love you" faded out; then "i love you" briefly appears faded as Unknown (gray).
        replay.Advance(4000);
        Assert.Empty(replay.Observe(("[봄속에]: i love you", 194, ChatChannel.Unknown)));
        Assert.Empty(replay.Observe(("[봄속에]: i love you", 194, ChatChannel.Unknown)));

        // Chat box opens with Enter (all lines reappear + new Korean line at bottom; OneOCR reads "really?").
        (string, int, ChatChannel)[] reopened =
        [
            ("[봄속에]: gg", 155, ChatChannel.Team),
            ("[봄속에]: i love you", 194, ChatChannel.Team),
            ("[봄속에]: really?", 234, ChatChannel.Team),
            ("[봄속에]: 난 네가 좋아", 272, ChatChannel.Team)
        ];
        Assert.Empty(replay.Observe(reopened));
        var added = Assert.Single(replay.Observe(reopened)).Message;
        Assert.Equal(4, added.Seq);
        Assert.Equal("난 네가 좋아", added.Body);
        Assert.Empty(replay.Observe(reopened));
        Assert.Equal(4, replay.Consensus.Timeline.Messages.Count);
    }
}
