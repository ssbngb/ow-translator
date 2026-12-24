using OwTranslator.Core.Models;
using OwTranslator.Core.Parsing;
using OwTranslator.Core.Pipeline;
using Xunit;

namespace OwTranslator.Core.Tests;

public class ChatReplayTests
{
    [Theory]
    [InlineData("둘이방을잡아그냥", "o", false)]
    [InlineData("소리 ㅇㄷ", "소리 🙌", false)]
    [InlineData("소리ㅇㄷ", "소리", false)]
    [InlineData("소리ㅇㄷ", "소리 🙌", false)]
    [InlineData("ㅋㅋㅋㅋㅋㅋ=", "ㅋㅋㅋㅋㅋㅋㅋㅋ", true)]
    public void KoreanNeighborJitterDoesNotReplayAnchor(string initial, string noise, bool scroll)
    {
        var replay = new Replay();
        (string, int, ChatChannel)[] first = [($"[Alpha]:{initial}", 100, ChatChannel.All), ("[Beta]:오예", 140, ChatChannel.All)];
        Assert.Empty(replay.Observe(first));
        Assert.Equal(2, replay.Observe(first).Count);
        int shift = scroll ? 40 : 0;
        (string, int, ChatChannel)[] next = [($"[Alpha]:{noise}", 100 - shift, ChatChannel.All), ("[Beta]:오예", 140 - shift, ChatChannel.All)];
        if (scroll) next = [.. next, ("[Beta]:오예", 140, ChatChannel.All)];
        Assert.Empty(replay.Observe(next));
        var commits = replay.Observe(next);
        if (scroll) Assert.Equal(3, Assert.Single(commits).Message.Seq);
        else Assert.Empty(commits);
        Assert.Empty(replay.Observe(next));
    }

    [Fact]
    public void KoreanNeighborDoesNotHideANewPairEndingInADifferentChannel()
    {
        var replay = new Replay();
        var oldTop = ("[Alpha]:둘이방을잡아그냥", 100, ChatChannel.All);
        var oldTail = ("[Beta]:오예", 140, ChatChannel.Team);
        Assert.Empty(replay.Observe(oldTop, oldTail));
        Assert.Equal(2, replay.Observe(oldTop, oldTail).Count);

        var newTop = ("[Alpha]:o", 100, ChatChannel.All);
        var newTail = (oldTail.Item1, 140, ChatChannel.All);
        Assert.Empty(replay.Observe(newTop, newTail));
        Assert.Equal(new[] { ("o", ChatChannel.All), ("오예", ChatChannel.All) },
            replay.Observe(newTop, newTail).Select(c => (c.Message.Body, c.Message.Channel)));
    }

    [Fact]
    public void KoreanShortChatNeedsTwoRealReadingsButToleratesOneWrongScriptFrame()
    {
        var replay = new Replay();
        var correct = ("[玩家]:ㄲㅂ", 140, ChatChannel.All);
        var misread = ("[玩家]:1日", 140, ChatChannel.All);
        Assert.Empty(replay.Observe(correct));
        replay.Advance(150);
        Assert.Empty(replay.Observe(misread));
        replay.Advance(150);
        var confirmed = Assert.Single(replay.Observe(correct)).Message;
        Assert.Equal(("ㄲㅂ", 100L), (confirmed.Body, confirmed.FirstObservedAtMs));
        Assert.Empty(replay.Observe(correct));

        var date = new Replay();
        Assert.Empty(date.Observe(correct));
        Assert.Empty(date.Observe(misread));
        Assert.Empty(date.Observe(misread));
        Assert.Equal(MessageStatus.SkippedLocal, Assert.Single(date.Observe(misread)).Message.Status);
    }

    [Fact]
    public void KoreanShortBodyWithAClippedFirstGlyphUsesTheFullReading()
    {
        var replay = new Replay();
        var clipped = ("[Alpha]:H 길", 140, ChatChannel.All);
        Assert.Empty(replay.Observe(("[Alpha]:싸H 길", 140, ChatChannel.All)));
        Assert.Empty(replay.Observe(clipped));
        Assert.Equal("싸H 길", Assert.Single(replay.Observe(clipped)).Message.Body);
        Assert.Empty(replay.Observe(clipped));
    }

    [Theory]
    [InlineData("긍께", "긍꼐")]
    [InlineData("덜렝.", "덜렁.")]
    [InlineData("싸H 길", "H 길")]
    [InlineData("싸H 길", "싼H 길")]
    public void StationaryKoreanStrokeJitterRetainsFullReadingAndAllowsScroll(string original, string faded)
    {
        var replay = new Replay();
        var full = ($"[Alpha]:{original}", 140, ChatChannel.All);
        var variant = ($"[Alpha]:{faded}", 140, ChatChannel.All);
        Assert.Empty(replay.Observe(full));
        Assert.Empty(replay.Observe(variant));
        Assert.Equal(original, Assert.Single(replay.Observe(full)).Message.Body);
        Assert.Empty(replay.Observe(variant));
        Assert.Empty(replay.Observe(variant));
        var moved = (full.Item1, 100, ChatChannel.All);
        Assert.Empty(replay.Observe(moved, variant));
        Assert.Equal(faded, Assert.Single(replay.Observe(moved, variant)).Message.Body);
    }

    [Fact]
    public void SamePlayersCanSendANewPairEndingWithTheSameCallout()
    {
        var replay = new Replay();
        var tail = ("[Beta]:gg", 140, ChatChannel.All);
        var old = ("[Alpha]:left door", 100, ChatChannel.All);
        var fresh = ("[Alpha]:switch tank", 100, ChatChannel.All);
        Assert.Empty(replay.Observe(old, tail));
        Assert.Equal(2, replay.Observe(old, tail).Count);
        Assert.Empty(replay.Observe(fresh, tail));
        Assert.Equal(new[] { "switch tank", "gg" }, replay.Observe(fresh, tail).Select(c => c.Message.Body));
    }

    [Theory]
    [InlineData("ㄴㅇㅅ", "ㄴ0")]
    [InlineData("소리ㅇㄷ", "소리 0")]
    public void KoreanJamoTailLossDoesNotSubmitTruncatedBody(string body, string truncated)
    {
        var replay = new Replay();
        var original = ($"[Alpha]:{body}", 140, ChatChannel.All);
        var faded = ($"[Alpha]:{truncated}", 140, ChatChannel.All);
        Assert.Empty(replay.Observe(original));
        Assert.Single(replay.Observe(original));
        Assert.Empty(replay.Observe(faded));
        Assert.Empty(replay.Observe(faded));
        var next = ("[Alpha]:궁 0", 140, ChatChannel.All);
        Assert.Empty(replay.Observe(next));
        Assert.Equal("궁 0", Assert.Single(replay.Observe(next)).Message.Body);
    }

    [Theory]
    [InlineData("uckyFox")]
    [InlineData("IuckyFox")]
    public void StationaryNarrowInitialDoesNotReplaySamePlayerChat(string variant)
    {
        var replay = new Replay();
        var first = new OcrLine("[luckyFox]:까빙", new(55, 304, 209, 341), ChatChannel.Team, 1);
        var faded = new OcrLine($"[{variant}]: 까빙", new(53, 302, 209, 343), ChatChannel.Team, 1);
        Assert.Empty(replay.ObserveLines(first));
        Assert.Single(replay.ObserveLines(first));
        Assert.Empty(replay.ObserveLines(first with { Text = "[luckyFox]:까빙 0" }));
        Assert.Empty(replay.ObserveLines(first));
        Assert.Empty(replay.ObserveLines(faded));
        Assert.Empty(replay.ObserveLines(faded));
        Assert.Empty(replay.ObserveLines(first));
        var next = faded with { BBox = new(53, 352, 209, 393) };
        Assert.Empty(replay.ObserveLines(first, next));
        Assert.Equal(variant, Assert.Single(replay.ObserveLines(first, next)).Message.SenderName);
    }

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
    public void UnmatchedInteriorRowBeforeAnOldBottomAnchorIsHistoricalBrowsing()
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
        Assert.Empty(commits);
        Assert.Equal(["group up", "we can wait"], replay.Consensus.Timeline.Messages.Select(m => m.Body));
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
    public void ResidualUpgradesOnceAndDoesNotHideASecondKnownSenderInTheSameSlot()
    {
        var replay = new Replay();
        var residual = ("]: hold near the bridge", 75, ChatChannel.Team);
        var first = ("[Scout]: hold near the bridge", 75, ChatChannel.Team);
        var second = ("[Sc0ut]: hold near the bridge", 75, ChatChannel.Team);
        Assert.Empty(replay.Observe(residual));
        var original = Assert.Single(replay.Observe(residual)).Message;
        Assert.Null(original.SenderName);
        Assert.Empty(replay.Observe(first));
        Assert.True(replay.Consensus.HasPendingCandidates);
        var restored = Assert.Single(replay.Observe(first)).Message;
        Assert.Equal((original.Seq, original.FirstObservedAtMs, "Scout"),
            (restored.Seq, restored.FirstObservedAtMs, restored.SenderName));
        Assert.True(restored.MayTranslateRemotely);
        Assert.False(replay.Consensus.HasPendingCandidates);
        Assert.Empty(replay.Observe(first));
        Assert.Empty(replay.Observe(second));
        Assert.Equal("Sc0ut", Assert.Single(replay.Observe(second)).Message.SenderName);
        Assert.Equal(["Scout", "Sc0ut"], replay.Consensus.Timeline.Messages.Select(m => m.SenderName));
    }

    [Fact]
    public void ResidualNeedsTwoConsecutiveMatchingNamesWithinTheConfirmationWindow()
    {
        var replay = new Replay();
        var partial = ("]: hold near the bridge", 75, ChatChannel.Team);
        var player = ("[Scout]: hold near the bridge", 75, ChatChannel.Team);
        Assert.Empty(replay.Observe(partial));
        Assert.Single(replay.Observe(partial));
        Assert.Empty(replay.Observe(player));
        replay.Advance(450);
        Assert.False(replay.Consensus.HasPendingCandidates);
        Assert.Empty(replay.Observe(player));
        Assert.Empty(replay.Observe(partial));
        Assert.False(replay.Consensus.HasPendingCandidates);
        Assert.Empty(replay.Observe(("[Bob]: hold near the bridge", 75, ChatChannel.Team)));
        Assert.Empty(replay.Observe(player));
        Assert.Null(Assert.Single(replay.Consensus.Timeline.Messages).SenderName);
        Assert.Equal("Scout", Assert.Single(replay.Observe(player)).Message.SenderName);
        Assert.Equal(1, Assert.Single(replay.Consensus.Timeline.Messages).Seq);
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
    [InlineData("AC ABC ABC", "AC")]
    [InlineData("AD ABCD ABCD", "AD")]
    [InlineData("AC ABCD ABCD", "ACD")]
    [InlineData("ABC AC ABC", "ABC")]
    [InlineData("AB ABB", "ABB")]
    [InlineData("AB C CA CAB", "ABCAB")]
    [InlineData("AC D ABCD ABCD", "ACD")]
    [InlineData("AC ABC AC ABC", "AC")]
    [InlineData("BAC BABC BABC", "BAC")]
    [InlineData("AC ABBC ABBC", "AC")]
    [InlineData("ABC ABBC ABBC", "ABC")]
    // Unmatched rows before the last historical anchor are browsing, including interior copies.
    public void PartialViewsCommitOnlyNewBottomOccurrences(string views, string expected)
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
    public void IsolatedRetainedTextRemainsHistoryAfterAnotherLineWasVisible()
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
        Assert.Empty(Observe(first));
        Assert.Empty(Observe(first));
        Assert.Equal(2, consensus.Timeline.Messages.Count);
    }

    [Fact]
    public void ReopenedChatWithShiftedAndClippedHistoryDoesNotReplayOldRows()
    {
        var replay = new Replay();
        (string, int, ChatChannel)[] original =
        [
            ("[STARLING]: i have ult", 100, ChatChannel.Team),
            ("[STARLING]: go ana", 125, ChatChannel.Team),
            ("[STARLING]: go kiri", 150, ChatChannel.Team)
        ];
        (string, int, ChatChannel)[] reopened =
        [
            ("[STARLING]: i", 138, ChatChannel.Team),
            ("[STARLING]: • go ana", 163, ChatChannel.Team),
            ("[STARLING]: go ki 「i", 188, ChatChannel.Team)
        ];

        Assert.Empty(replay.Observe(original));
        Assert.Equal(3, replay.Observe(original).Count);

        Assert.Empty(replay.Observe(reopened));
        Assert.Empty(replay.Observe(reopened));
        Assert.Equal(new long[] { 1, 2, 3 }, replay.Consensus.Timeline.Messages.Select(message => message.Seq));

        var withNewMessage = reopened.Append(("[STARLING]: recontest left", 213, ChatChannel.Team)).ToArray();
        Assert.Empty(replay.Observe(withNewMessage));
        var added = Assert.Single(replay.Observe(withNewMessage)).Message;
        Assert.Equal((4L, "recontest left"), (added.Seq, added.Body));
    }

    [Fact]
    public void ReopenedChatWithSamePositionGlyphNoiseDoesNotReplayOldRows()
    {
        var replay = new Replay();
        (string, int, ChatChannel)[] original =
        [
            ("[STARLING]: i have ult", 100, ChatChannel.Team),
            ("[STARLING]: go ana", 125, ChatChannel.Team),
            ("[STARLING]: go kiri", 150, ChatChannel.Team)
        ];
        (string, int, ChatChannel)[] noisy =
        [
            ("[STARLING]: i", 100, ChatChannel.Team),
            ("[STARLING]: • go ana", 125, ChatChannel.Team),
            ("[STARLING]: go ki 「i", 150, ChatChannel.Team)
        ];

        Assert.Empty(replay.Observe(original));
        Assert.Equal(3, replay.Observe(original).Count);
        Assert.Empty(replay.Observe(noisy));
        Assert.Empty(replay.Observe(noisy));
        Assert.Equal(new long[] { 1, 2, 3 }, replay.Consensus.Timeline.Messages.Select(message => message.Seq));
    }

    [Theory]
    [InlineData("STARLING")]
    [InlineData("STARIJING")]
    public void AmbiguousReopenedChatDoesNotTranslateClippedOldRowsAgain(string recognizedName)
    {
        var replay = new Replay();
        (string, int, ChatChannel)[] original =
        [
            ("[STARLING]: i have ult", 100, ChatChannel.Team),
            ("[STARLING]: just push left now", 125, ChatChannel.Team),
            ("[STARLING]: go ana", 150, ChatChannel.Team)
        ];
        (string, int, ChatChannel)[] ambiguous =
        [
            ($"[{recognizedName}]: I have", 200, ChatChannel.Team),
            ("[STARLING]: just p.l", 225, ChatChannel.Team)
        ];

        Assert.Empty(replay.Observe(original));
        Assert.Equal(3, replay.Observe(original).Count);
        Assert.Empty(replay.Observe(ambiguous));
        Assert.Empty(replay.Observe(ambiguous));
        Assert.Equal(new long[] { 1, 2, 3 }, replay.Consensus.Timeline.Messages.Select(message => message.Seq));
    }

    [Fact]
    public void ShorterCalloutWithTheSameOpeningWordIsStillNew()
    {
        var replay = new Replay();
        var first = ("[Scout]: go kiriko", 100, ChatChannel.Team);
        var next = ("[Scout]: go ana", 160, ChatChannel.Team);
        Assert.Empty(replay.Observe(first));
        Assert.Single(replay.Observe(first));
        Assert.Empty(replay.Observe(next));
        Assert.Equal("go ana", Assert.Single(replay.Observe(next)).Message.Body);
    }

    [Fact]
    public void ALongerNameContainingAnOldNameCanRepeatTheSameCallout()
    {
        var replay = new Replay();
        var first = ("[Scout]: guard the bridge", 100, ChatChannel.Team);
        var next = ("[Scout_99]: guard the bridge", 100, ChatChannel.Team);
        Assert.Empty(replay.Observe(first));
        Assert.Single(replay.Observe(first));
        Assert.Empty(replay.Observe(next));
        Assert.Equal("Scout_99", Assert.Single(replay.Observe(next)).Message.SenderName);
    }

    [Theory]
    [InlineData("go ana now", "go ana")]
    [InlineData("wait for rein", "rein")]
    [InlineData("wait 2.5", "wait 2.1")]
    public void APartialTextMatchAloneDoesNotSuppressAFreshCallout(string previous, string fresh)
    {
        var replay = new Replay();
        var first = ($"[Scout]: {previous}", 100, ChatChannel.Team);
        var next = ($"[Scout]: {fresh}", 100, ChatChannel.Team);
        Assert.Empty(replay.Observe(first));
        Assert.Single(replay.Observe(first));
        Assert.Empty(replay.Observe(next));
        Assert.Equal(fresh, Assert.Single(replay.Observe(next)).Message.Body);
    }

    [Fact]
    public void ReopeningDoesNotReplayAnOldRowWhenOnlyTheNameBreaksUp()
    {
        var replay = new Replay();
        var first = ("[STARLING]: i have ult", 207, ChatChannel.Team);
        var moved = ("[S ・ARLIN]: i have ult", 223, ChatChannel.Team);
        var next = ("[S ARLING]: just push left now", 253, ChatChannel.Team);
        Assert.Empty(replay.Observe(first));
        Assert.Single(replay.Observe(first));
        Assert.Empty(replay.Observe(moved));
        Assert.Empty(replay.Observe(moved, next));
        Assert.Equal("just push left now", Assert.Single(replay.Observe(next)).Message.Body);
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
        Assert.Equal(MessageStatus.SkippedLocal, anonymous.Status);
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
    public void KoreanGgJamoAndReportBracketJitterDoNotReplay()
    {
        long clock = 1000;
        var consensus = new MultiFrameConsensus(() => clock);
        var settings = new FilterSettings();

        IReadOnlyList<CommitResult> Observe(params (string Text, int Y, ChatChannel Channel)[] screen)
        {
            var frame = new CaptureFrame(1, 1, 4, new byte[4], clock, 0, 0);
            Assert.True(consensus.BeginFrame(frame));
            clock += 200;
            var ocr = screen.Select(row => new OcrLine(row.Text,
                new RectD(10, row.Y, 220, row.Y + 20), row.Channel, 1));
            var visible = LineMerger.Merge(ocr)
                .Select(line => OwChatParser.Parse(line, settings)).OfType<ParsedMessage>().ToArray();
            return consensus.CompleteFrame(frame, visible, settings);
        }

        // Real log #60/#61: "[노루원숭이두창]: ㅈㅈ" scrolls up and jitters to "지지" over bright map text.
        Assert.Empty(Observe(("[노루원숭이두창]: ㅈㅈ", 240, ChatChannel.All)));
        Assert.Equal(1, Assert.Single(Observe(("[노루원숭이두창]: ㅈㅈ", 240, ChatChannel.All))).Message.Seq);
        Assert.Empty(Observe(("[노루원숭이두창]: 지지", 200, ChatChannel.All), ("[PINEAPPLE]: 캐리", 240, ChatChannel.All)));
        var second = Assert.Single(Observe(("[노루원숭이두창]: 지지", 200, ChatChannel.All), ("[PINEAPPLE]: 캐리", 240, ChatChannel.All))).Message;
        Assert.Equal("캐리", second.Body);

        // Real log #119/#120: OW2 "[[举报]](report)" bracket jitter when Korean OCR drops "举报".
        var reportConsensus = new MultiFrameConsensus(() => clock);
        IReadOnlyList<CommitResult> ObserveReport(string text)
        {
            var frame = new CaptureFrame(1, 1, 4, new byte[4], clock, 0, 0);
            Assert.True(reportConsensus.BeginFrame(frame));
            clock += 200;
            var ocr = new[] { new OcrLine(text, new RectD(10, 200, 260, 220), ChatChannel.Team, 1) };
            var visible = LineMerger.Merge(ocr)
                .Select(line => OwChatParser.Parse(line, settings)).OfType<ParsedMessage>().ToArray();
            return reportConsensus.CompleteFrame(frame, visible, settings);
        }

        Assert.Empty(ObserveReport("[我常听人说]: 시발[]](report)"));
        Assert.Equal(1, Assert.Single(ObserveReport("[我常听人说]: 시발[]](report)")).Message.Seq);
        Assert.Empty(ObserveReport("[我常听人说]: 시발[[]]report)"));
        Assert.Empty(ObserveReport("[我常听人说]: 시발[[]]report)"));
        Assert.Empty(ObserveReport("[我常听人说]: 시발[](report)"));
        Assert.Empty(ObserveReport("[我常听人说]: 시발[](report)"));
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

    [Fact]
    public void CrossScriptAndShortSenderJitterNeverDuplicatesStationaryOrScrolledRows()
    {
        var replay = new Replay();

        // 1) Initial rows: "[てんい]: djdj" + "[Tht]: lonely night" (OneOCR Latin bias on short Japanese ID).
        Assert.Empty(replay.Observe(("[てんい]: djdj", 200, ChatChannel.Team), ("[Tht]: lonely night", 240, ChatChannel.Team)));
        var first = replay.Observe(("[てんい]: djdj", 200, ChatChannel.Team), ("[Tht]: lonely night", 240, ChatChannel.Team));
        Assert.Equal(new[] { "djdj", "lonely night" }, first.Select(c => c.Message.Body));

        // 2) Bottom row sender jitters across short/multi-edit/cross-script readings at the exact same slot.
        foreach (string sender in new[] { "Thl", "Thti", "Thty", "てんい", "Tht" })
        {
            Assert.Empty(replay.Observe(("[てんい]: djdj", 200, ChatChannel.Team), ($"[{sender}]: lonely night", 240, ChatChannel.Team)));
            Assert.Empty(replay.Observe(("[てんい]: djdj", 200, ChatChannel.Team), ($"[{sender}]: lonely night", 240, ChatChannel.Team)));
        }

        // 3) User sends "67" (SkippedLocal) and "caonima" while confirmation oscillates "[Thl]" <-> "[てんい]".
        Assert.Empty(replay.Observe(
            ("[てんい]: djdj", 200, ChatChannel.Team),
            ("[Tht]: lonely night", 240, ChatChannel.Team),
            ("[てんい]: 67", 279, ChatChannel.Team),
            ("[Thl]: caonima", 318, ChatChannel.Team)));
        var confirmed = replay.Observe(
            ("[てんい]: djdj", 200, ChatChannel.Team),
            ("[Tht]: lonely night", 240, ChatChannel.Team),
            ("[てんい]: 67", 279, ChatChannel.Team),
            ("[てんい]: caonima", 318, ChatChannel.Team));
        Assert.Equal(new[] { "67", "caonima" }, confirmed.Select(c => c.Message.Body));
        Assert.Equal("てんい", confirmed[^1].Message.SenderName);

        // 4) Interior row ("lonely night") and bottom row ("caonima") jitter in place across multiple frames.
        foreach (var (mid, bot) in new[] { ("Thl", "てんい"), ("Thti", "Thl"), ("Thty", "Thl"), ("てんい", "てんい") })
        {
            var frame = new[]
            {
                ("[てんい]: djdj", 200, ChatChannel.Team),
                ($"[{mid}]: lonely night", 240, ChatChannel.Team),
                ("[てんい]: 67", 279, ChatChannel.Team),
                ($"[{bot}]: caonima", 318, ChatChannel.Team)
            };
            Assert.Empty(replay.Observe(frame));
            Assert.Empty(replay.Observe(frame));
        }

        // 5) Chat scrolls up by 80px as two Korean messages arrive, while old rows still jitter sender names.
        var scrolled = new[]
        {
            ("[てんい]: djdj", 120, ChatChannel.Team),
            ("[Thty]: lonely night", 160, ChatChannel.Team),
            ("[てんい]: 67", 199, ChatChannel.Team),
            ("[Thl]: caonima", 238, ChatChannel.Team),
            ("[てんい]: DJ DJ 외로운 밤", 278, ChatChannel.Team),
            ("[てんい]: 나한테 종 줘", 318, ChatChannel.Team)
        };
        Assert.Empty(replay.Observe(scrolled));
        var added = replay.Observe(scrolled);
        Assert.Equal(new[] { "DJ DJ 외로운 밤", "나한테 종 줘" }, added.Select(c => c.Message.Body));
        Assert.Empty(replay.Observe(scrolled));
        Assert.Equal(6, replay.Consensus.Timeline.Messages.Count);
    }

    [Fact]
    public void ScrolledSameBodyDifferentSendersStillCommitNewBottomPlayer()
    {
        // Case A: 2-row box scrolls with zero stationary exact anchors: [Kim, Ana] -> [Ana, Bob].
        var replayA = new Replay();
        Assert.Empty(replayA.Observe(("[Kim]: gg", 75, ChatChannel.Team), ("[Ana]: gg", 100, ChatChannel.Team)));
        Assert.Equal(2, replayA.Observe(("[Kim]: gg", 75, ChatChannel.Team), ("[Ana]: gg", 100, ChatChannel.Team)).Count);
        Assert.Empty(replayA.Observe(("[Ana]: gg", 75, ChatChannel.Team), ("[Bob]: gg", 100, ChatChannel.Team)));
        var bobA = Assert.Single(replayA.Observe(("[Ana]: gg", 75, ChatChannel.Team), ("[Bob]: gg", 100, ChatChannel.Team))).Message;
        Assert.Equal((3L, "Bob", "gg"), (bobA.Seq, bobA.SenderName, bobA.Body));

        // Case B: 3-row box with duplicate top sender scrolls by 1 row: [Scout, Scout, Kim] -> [Scout, Kim, Bob].
        var replayB = new Replay();
        (string, int, ChatChannel)[] before =
        [
            ("[Scout]: gg", 50, ChatChannel.Team),
            ("[Scout]: gg", 75, ChatChannel.Team),
            ("[Kim]: gg", 100, ChatChannel.Team)
        ];
        (string, int, ChatChannel)[] after =
        [
            ("[Scout]: gg", 50, ChatChannel.Team),
            ("[Kim]: gg", 75, ChatChannel.Team),
            ("[Bob]: gg", 100, ChatChannel.Team)
        ];
        Assert.Empty(replayB.Observe(before));
        Assert.Equal(3, replayB.Observe(before).Count);
        Assert.Empty(replayB.Observe(after));
        var bobB = Assert.Single(replayB.Observe(after)).Message;
        Assert.Equal((4L, "Bob", "gg"), (bobB.Seq, bobB.SenderName, bobB.Body));
    }

    [Fact]
    public void PunctuationOnlyDifferentBodiesDoNotCollapseAcrossSenders()
    {
        var replay = new Replay();
        Assert.Empty(replay.Observe(("[Scout]: hold", 50, ChatChannel.Team), ("[Kim]: ?", 75, ChatChannel.Team)));
        Assert.Equal(2, replay.Observe(("[Scout]: hold", 50, ChatChannel.Team), ("[Kim]: ?", 75, ChatChannel.Team)).Count);
        Assert.Empty(replay.Observe(("[Scout]: hold", 50, ChatChannel.Team), ("[Bob]: !", 75, ChatChannel.Team)));
        var added = Assert.Single(replay.Observe(("[Scout]: hold", 50, ChatChannel.Team), ("[Bob]: !", 75, ChatChannel.Team))).Message;
        Assert.Equal((3L, "Bob", "!"), (added.Seq, added.SenderName, added.Body));
    }

    [Fact]
    public void CjkSenderSpaceCaseJitterCombinedBodyJitterAndAllSenderJitterNeverDuplicate()
    {
        // 1) Lone row CJK sender space jitter + case jitter must never duplicate
        var lone = new Replay();
        Assert.Empty(lone.Observe(("[てんい]: lonely night", 200, ChatChannel.Team)));
        Assert.Equal(1, Assert.Single(lone.Observe(("[てんい]: lonely night", 200, ChatChannel.Team))).Message.Seq);
        foreach (string variant in new[]
        {
            "[てん い]: lonely night",
            "[て ん い]: lonely night",
            "[てんい]: Lonely Night",
            "[てんい]: LONELY NIGHT"
        })
        {
            Assert.Empty(lone.Observe((variant, 200, ChatChannel.Team)));
            Assert.Empty(lone.Observe((variant, 200, ChatChannel.Team)));
        }

        // 2) Multi-row: ALL rows jitter sender simultaneously (on distinct bodies) + combined sender+body jitter
        var replay = new Replay();
        Assert.Empty(replay.Observe(
            ("[Tht]: djdj", 200, ChatChannel.Team),
            ("[Tht]: lonely night", 240, ChatChannel.Team)));
        Assert.Equal(2, replay.Observe(
            ("[Tht]: djdj", 200, ChatChannel.Team),
            ("[Tht]: lonely night", 240, ChatChannel.Team)).Count);

        // Both senders change simultaneously across distinct bodies -> must still align (0 duplicates)
        Assert.Empty(replay.Observe(
            ("[Thl]: djdj", 200, ChatChannel.Team),
            ("[Thti]: lonely night", 240, ChatChannel.Team)));
        Assert.Empty(replay.Observe(
            ("[Thl]: djdj", 200, ChatChannel.Team),
            ("[Thti]: lonely night", 240, ChatChannel.Team)));

        // Combined sender jitter + 1-letter body jitter / case flip while anchored
        Assert.Empty(replay.Observe(
            ("[てんい]: djdj", 200, ChatChannel.Team),
            ("[Thty]: Lonely nlght", 240, ChatChannel.Team)));
        Assert.Empty(replay.Observe(
            ("[てんい]: djdj", 200, ChatChannel.Team),
            ("[Thty]: Lonely nlght", 240, ChatChannel.Team)));
        Assert.Equal(2, replay.Consensus.Timeline.Messages.Count);
    }

    [Fact]
    public void RedChannelBleedTrackScrolledReplayAndBlockedConsensusJitterNeverDuplicate()
    {
        var replay = new Replay();

        // 1) All-chat orange row bleeds to red SystemAlert over explosion and back -> 0 duplicates
        Assert.Empty(replay.Observe(
            ("[Scout]: hold left", 160, ChatChannel.Team),
            ("[てんい]: nice shot", 200, ChatChannel.All)));
        Assert.Equal(2, replay.Observe(
            ("[Scout]: hold left", 160, ChatChannel.Team),
            ("[てんい]: nice shot", 200, ChatChannel.All)).Count);
        Assert.Empty(replay.Observe(
            ("[Scout]: hold left", 160, ChatChannel.Team),
            ("[てんい]: nice shot", 200, ChatChannel.SystemAlert)));
        Assert.Empty(replay.Observe(
            ("[Scout]: hold left", 160, ChatChannel.Team),
            ("[てんい]: nice shot", 200, ChatChannel.SystemAlert)));

        // 2) Visible row with jittered sender stays visible >4s, then becomes lone survivor (TrackScrolledRows must NOT age it out!)
        Assert.Empty(replay.Observe(
            ("[Scout]: hold left", 160, ChatChannel.Team),
            ("[Thl]: nice shot", 200, ChatChannel.All),
            ("[てんい]: push now", 240, ChatChannel.Team)));
        Assert.Equal(3, Assert.Single(replay.Observe(
            ("[Scout]: hold left", 160, ChatChannel.Team),
            ("[Thl]: nice shot", 200, ChatChannel.All),
            ("[てんい]: push now", 240, ChatChannel.Team))).Message.Seq);
        replay.Advance(4000);
        // "nice shot" was STILL visible the whole time; becoming the sole surviving row must NOT re-commit it!
        Assert.Empty(replay.Observe(("[てんい]: nice shot", 200, ChatChannel.All)));
        Assert.Empty(replay.Observe(("[てんい]: nice shot", 200, ChatChannel.All)));

        // 3) Disjoint view advances historyStart, then old backlog reappears with sender jitter on interior row + 1 new line
        Assert.Empty(replay.Observe(("[Peer]: flank right", 240, ChatChannel.Team)));
        Assert.Equal(4, Assert.Single(replay.Observe(("[Peer]: flank right", 240, ChatChannel.Team))).Message.Seq);
        var reopened = new[]
        {
            ("[Scout]: hold left", 160, ChatChannel.Team),
            ("[Thti]: nice shot", 200, ChatChannel.All),
            ("[てんい]: push now", 240, ChatChannel.Team),
            ("[Peer]: flank right", 280, ChatChannel.Team),
            ("[あおい]: group up", 320, ChatChannel.Team)
        };
        Assert.Empty(replay.Observe(reopened));
        var added = Assert.Single(replay.Observe(reopened)).Message;
        Assert.Equal((5L, "あおい", "group up"), (added.Seq, added.SenderName, added.Body));

        // 4) Blocked confirmed candidate whose sender & channel jitter before the blocker clears must commit ONCE
        var blocked = new Replay();
        Assert.Empty(blocked.Observe(
            ("[Ana]: wait one", 160, ChatChannel.Team),
            ("[てんい]: caonima", 200, ChatChannel.Team)));
        // Frame 2: top row changes body (stays unconfirmed), bottom row confirms as "[てんい]: caonima" (blocked behind top!)
        Assert.Empty(blocked.Observe(
            ("[Ana]: wait two", 160, ChatChannel.Team),
            ("[てんい]: caonima", 200, ChatChannel.Team)));
        // Frame 3: top row confirms, while already-confirmed bottom row jitters sender to "[Thl]" and channel to Unknown!
        var flushed = blocked.Observe(
            ("[Ana]: wait two", 160, ChatChannel.Team),
            ("[Thl]: caonima", 200, ChatChannel.Unknown));
        Assert.Equal(new[] { "wait two", "caonima" }, flushed.Select(c => c.Message.Body));
        Assert.Equal("てんい", flushed[^1].Message.SenderName);
        Assert.Empty(blocked.Observe(
            ("[Ana]: wait two", 160, ChatChannel.Team),
            ("[てんい]: caonima", 200, ChatChannel.Team)));
        Assert.Equal(2, blocked.Consensus.Timeline.Messages.Count);
    }

    [Fact]
    public void MultiJitterChaosGameplaySessionHasZeroDuplicatesAndZeroMisses()
    {
        var replay = new Replay();
        var committed = new List<ChatMessage>();
        void Feed(params (string Text, int Y, ChatChannel Channel)[] rows) =>
            committed.AddRange(replay.Observe(rows).Select(c => c.Message));

        // 1) Initial 3-row JP/KR/EN chat with cross-script Latin bias + 【】 bracket + CJK space jitter during confirmation.
        Feed(
            ("[Tht]: djdj", 160, ChatChannel.Team),
            ("【소 라】: heal plz", 200, ChatChannel.Team),
            ("[てん い]: lonely night", 240, ChatChannel.All));
        Feed(
            ("[てんい]: djdj", 160, ChatChannel.Team),
            ("[소라]: heal plz", 200, ChatChannel.Team),
            ("[Thl]: lonely night", 240, ChatChannel.SystemAlert));

        // 2) Chaos frames: simultaneous all-sender jitter, case flips, combined sender+body 1-char jitter, channel bleed, 【】 brackets.
        (string, int, ChatChannel)[][] chaosFrames =
        [
            [("[Thl]: DJDJ", 160, ChatChannel.Team), ("[소 라]: Heal plz", 200, ChatChannel.Unknown), ("[Thti]: lonely nlght", 240, ChatChannel.All)],
            [("【てんい】: djdj", 160, ChatChannel.Unknown), ("[소라]: heal plz", 200, ChatChannel.Team), ("[てん い]: Lonely Night", 240, ChatChannel.SystemAlert)],
            [("[Thty]: djdj", 160, ChatChannel.Team), ("[50ra]: heal plz", 200, ChatChannel.Team), ("[Tht]: lonely night", 240, ChatChannel.All)],
            [("[てんい]: djdj", 160, ChatChannel.Team), ("[소라]: heal plz", 200, ChatChannel.Team), ("[てんい]: lonely night", 240, ChatChannel.All)]
        ];
        foreach (var frame in chaosFrames)
        {
            Feed(frame);
            Feed(frame);
        }

        // 3) Chat fades out partially for 4.5s while jittered row stays visible, then new ZH & JP messages scroll in.
        replay.Advance(4500);
        Feed(("[Thl]: lonely night", 240, ChatChannel.All));
        Feed(("[Thl]: lonely night", 240, ChatChannel.All));

        var scrolled1 = new[]
        {
            ("[てんい]: djdj", 120, ChatChannel.Team),
            ("[소 라]: heal plz", 160, ChatChannel.Team),
            ("[Thti]: lonely night", 200, ChatChannel.All),
            ("[小明]: 上车", 240, ChatChannel.Team),
            ("[あおい]: nice ult", 280, ChatChannel.Team)
        };
        Feed(scrolled1);
        Feed(scrolled1);

        // 4) More jitter on scrolled rows (including garbage symbol in sender during confirmation of a new row).
        Feed(
            ("[Thl]: djdj", 120, ChatChannel.Team),
            ("[소라]: heal plz", 160, ChatChannel.Team),
            ("[てんい]: lonely night", 200, ChatChannel.SystemAlert),
            ("[小 明]: 上车", 240, ChatChannel.Team),
            ("[あおい]: nice ult", 280, ChatChannel.Unknown),
            ("[はる\\]: group up", 320, ChatChannel.Team));
        Feed(
            ("[てんい]: djdj", 120, ChatChannel.Team),
            ("[소라]: heal plz", 160, ChatChannel.Team),
            ("[Tht]: lonely night", 200, ChatChannel.All),
            ("[小明]: 上车", 240, ChatChannel.Team),
            ("[あおい]: nice ult", 280, ChatChannel.Team),
            ("[はる]: group up", 320, ChatChannel.Team));

        // 5) Genuine repeat by another player after scroll ("[あおい]: gg" then "[Kim]: gg").
        var gg1 = new[]
        {
            ("[あおい]: nice ult", 240, ChatChannel.Team),
            ("[はる]: group up", 280, ChatChannel.Team),
            ("[あおい]: gg", 320, ChatChannel.All)
        };
        Feed(gg1);
        Feed(gg1);
        var gg2 = new[]
        {
            ("[はる]: group up", 240, ChatChannel.Team),
            ("[あおい]: gg", 280, ChatChannel.All),
            ("[Kim]: gg", 320, ChatChannel.All)
        };
        Feed(gg2);
        Feed(gg2);

        // Exact 8 unique messages, zero duplicates, zero misses, clean canonical senders!
        Assert.Equal(
            new (string?, string, ChatChannel)[]
            {
                ("てんい", "djdj", ChatChannel.Team),
                ("소라", "heal plz", ChatChannel.Team),
                ("てん い", "lonely night", ChatChannel.All),
                ("小明", "上车", ChatChannel.Team),
                ("あおい", "nice ult", ChatChannel.Team),
                ("はる", "group up", ChatChannel.Team),
                ("あおい", "gg", ChatChannel.All),
                ("Kim", "gg", ChatChannel.All)
            },
            committed.Select(m => (m.SenderName, m.Body, m.Channel)));
        Assert.Equal(Enumerable.Range(1, 8).Select(i => (long)i), committed.Select(m => m.Seq));

        // Guardrail: a short common lone reply ("gg") from a different cross-script player MUST still commit.
        var shortReply = new Replay();
        Assert.Empty(shortReply.Observe(("[てんい]: gg", 240, ChatChannel.All)));
        Assert.Equal(1, Assert.Single(shortReply.Observe(("[てんい]: gg", 240, ChatChannel.All))).Message.Seq);
        Assert.Empty(shortReply.Observe(("[Bob]: gg", 240, ChatChannel.All)));
        var bobGg = Assert.Single(shortReply.Observe(("[Bob]: gg", 240, ChatChannel.All))).Message;
        Assert.Equal((2L, "Bob", "gg"), (bobGg.Seq, bobGg.SenderName, bobGg.Body));
    }
}
