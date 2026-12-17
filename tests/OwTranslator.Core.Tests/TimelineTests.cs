using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class TimelineTests
{
    private readonly FilterSettings settings = new();
    private readonly MultiFrameConsensus consensus;
    private long now;

    public TimelineTests() => consensus = new MultiFrameConsensus(() => now);

    [Fact]
    public void HealthyScrollingReplayPreservesOrderAndMultiplicity()
    {
        Observe("push", "push");
        Observe("push", "push");
        Observe("push", "push", "need heals");
        Observe("push", "need heals", "group up");
        Observe("need heals", "group up");
        Observe("group up", "group up");
        Observe("group up", "group up");

        Assert.Equal(new[] { "push", "push", "need heals", "group up", "group up" },
            consensus.Timeline.Messages.Select(m => m.Body));
        Assert.Equal(new long[] { 1, 2, 3, 4, 5 }, consensus.Timeline.Messages.Select(m => m.Seq));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MissingRowsCanReturnWithoutReplayingTheWindow(bool middleMissing)
    {
        Observe("top", "middle", "bottom");
        Assert.Equal(3, Observe("top", "middle", "bottom").Count);
        string[] obscured = middleMissing ? ["top", "bottom"] : ["top", "middle"];
        Assert.Empty(Observe(obscured));
        Assert.Empty(Observe(obscured));
        Assert.Empty(Observe("top", "middle", "bottom"));
        Assert.Empty(Observe("top", "middle", "bottom"));
        Assert.Equal(new long[] { 1, 2, 3 }, consensus.Timeline.Messages.Select(m => m.Seq));
    }

    [Fact]
    public void GapInTheOldRowsDoesNotHideASecondCopyAtTheBottom()
    {
        Observe("take cover", "middle", "gg");
        Assert.Equal(3, Observe("take cover", "middle", "gg").Count);
        Assert.Empty(Observe("take cover", "gg", "gg"));
        var next = Assert.Single(Observe("take cover", "gg", "gg")).Message;
        Assert.Equal("gg", next.Body);
        Assert.Equal(4, next.Seq);
        Assert.Empty(Observe("take cover", "middle", "gg", "gg"));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(12)]
    public void BlankFramesDoNotReplayTheSameVisibleChat(int blanks)
    {
        Observe("group up");
        Assert.Equal(1, Assert.Single(Observe("group up")).Message.Seq);
        for (int i = 0; i < blanks; i++)
        {
            now += 1000;
            Assert.Empty(Observe());
        }
        Assert.Empty(Observe("group up"));
        Assert.Empty(Observe("group up"));
        Assert.Equal(1, Assert.Single(consensus.Timeline.Messages).Seq);
    }

    [Fact]
    public void IsolatedRetainedTextAfterOtherChatDoesNotBecomeNewByElapsedTime()
    {
        Observe("group up");
        Observe("group up");
        Observe("take the right stairs");
        Observe("take the right stairs");
        now += 10_000;
        Assert.Empty(Observe("group up"));
        Assert.Empty(Observe("group up"));
        Assert.Empty(Observe("group up"));
        Assert.Equal(2, consensus.Timeline.Messages.Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10_000)]
    public void GraduallyRestoredHistoryOnlyCommitsTheNewTail(int delay)
    {
        Observe("group up", "wait for me");
        Observe("group up", "wait for me");
        Observe("take the stairs");
        Observe("take the stairs");
        now += delay;
        Assert.Empty(Observe("group up"));
        Assert.Empty(Observe("group up"));
        Assert.Empty(Observe("group up", "wait for me", "push now"));
        var added = Assert.Single(Observe("group up", "wait for me", "push now"));
        Assert.Equal("push now", added.Message.Body);
    }

    [Fact]
    public void IsolatedTextFromAnOlderBlockStaysHistoricalWithoutNewOccurrenceEvidence()
    {
        Observe("group up", "wait for me");
        Observe("group up", "wait for me");
        Observe("take the stairs");
        Observe("take the stairs");
        now += 10_000;
        Assert.Empty(Observe("group up"));
        Assert.Empty(Observe("group up"));
        Assert.Empty(Observe("group up"));
        Assert.Equal(3, consensus.Timeline.Messages.Count);
    }

    [Fact]
    public void OldMultiLineViewReturningAfterUnrelatedChatOnlyCommitsNewTail()
    {
        Observe("group up", "wait for me");
        Observe("group up", "wait for me");
        Observe("take the right stairs");
        Observe("take the right stairs");
        now += 10_000;
        Assert.Empty(Observe("group up", "wait for me", "go now"));
        var added = Assert.Single(Observe("group up", "wait for me", "go now")).Message;
        Assert.Equal("go now", added.Body);
        Assert.Equal(4, added.Seq);
    }

    [Fact]
    public void NoOverlapJumpAppendsFromTopAndMarksAmbiguity()
    {
        Observe("old message");
        Observe("old message");
        Observe("new top", "new bottom");
        Assert.True(consensus.Timeline.LastObservationAmbiguous);
        Observe("new top", "new bottom");
        Assert.Equal(new[] { "old message", "new top", "new bottom" }, consensus.Timeline.Messages.Select(m => m.Body));
        Observe("new bottom", "another");
        Assert.False(consensus.Timeline.LastObservationAmbiguous);
    }

    [Fact]
    public void ScrollBetweenEvidenceAndConfirmationCanRemoveOneCandidate()
    {
        Observe("disappears", "still here");
        var result = Assert.Single(Observe("still here", "new line"));
        Assert.Equal("still here", result.Message.Body);
        Assert.Equal(100, result.Message.FirstObservedAtMs);
        Assert.Equal("new line", Assert.Single(Observe("still here", "new line")).Message.Body);
    }

    [Fact]
    public void NewlyVisiblePredecessorCannotBeCommittedAfterItsSuccessor()
    {
        Observe("bottom");
        Observe("top", "bottom");
        Observe("top", "bottom");
        Assert.Equal(new[] { "top", "bottom" }, consensus.Timeline.Messages.Select(m => m.Body));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void ConfirmedRowBehindAnUnconfirmedPredecessorSurvivesDeadlineAndDisappearance(bool topVisible, bool bottomVisible)
    {
        LateConfirmationBehindPredecessor();
        now = 650;
        var visible = new List<string>();
        if (topVisible) visible.Add("top");
        if (bottomVisible) visible.Add("bottom");
        var current = Frame(now);
        Assert.True(consensus.BeginFrame(current));
        var results = Complete(current, visible.ToArray());
        var expected = topVisible ? new[] { "top", "bottom" } : new[] { "bottom" };
        Assert.Equal(expected, results.Select(result => result.Message.Body));
        Assert.Equal(100, results[^1].Message.FirstObservedAtMs);
        Assert.Equal(expected, consensus.Timeline.Messages.Select(message => message.Body));
        Assert.Empty(Observe(visible.ToArray()));
        Assert.Empty(Observe(visible.ToArray()));
    }

    [Fact]
    public void ExpiringUnconfirmedPredecessorReleasesPriorConfirmationExactlyOnce()
    {
        LateConfirmationBehindPredecessor();
        now = 750;
        var result = Assert.Single(consensus.CheckDeadline());
        Assert.Equal("bottom", result.Message.Body);
        Assert.Equal(100, result.Message.FirstObservedAtMs);
        Assert.Empty(consensus.CheckDeadline());
        Assert.Empty(Observe("bottom"));
        Assert.Empty(Observe("bottom"));
        Assert.Single(consensus.Timeline.Messages);
    }

    private void LateConfirmationBehindPredecessor()
    {
        Observe("bottom");
        now = 200;
        var reserved = Start();
        now = 600;
        consensus.CheckDeadline();
        Assert.Empty(Complete(reserved, "top", "bottom"));
    }

    [Fact]
    public void GenerationChangeCannotPublishBlockedConfirmation()
    {
        LateConfirmationBehindPredecessor();
        consensus.OnCaptureGenerationChanged();
        Assert.Empty(Observe());
        Assert.Empty(consensus.Timeline.Messages);
    }

    [Fact]
    public void CommittedSuffixAtScreenStartWinsOverEqualInteriorAnchorFromPriorView()
    {
        Observe("gone one", "gone two");
        Observe("top", "middle", "gone one", "gone two");
        Observe("top", "middle");
        Observe("gone one", "gone two", "top", "middle");
        var commits = Observe("gone one", "gone two", "top", "middle");
        Assert.Equal(new[] { "top", "middle" }, commits.Select(result => result.Message.Body));
    }

    [Fact]
    public void CapturePauseInvalidatesInFlightAndCandidatesButRetainsHistory()
    {
        Observe("committed");
        Observe("committed");
        Observe("committed", "candidate");
        var oldConfirmation = Start();
        consensus.OnCaptureGenerationChanged();
        var resumed = Start();
        Assert.Empty(Complete(oldConfirmation, "committed", "candidate"));
        Assert.Empty(Complete(resumed, "committed", "candidate"));
        Assert.Equal("candidate", Assert.Single(Observe("committed", "candidate")).Message.Body);
        Assert.Equal(new long[] { 1, 2 }, consensus.Timeline.Messages.Select(m => m.Seq));
    }

    [Fact]
    public void ResetDropsOldEpochCompletionWithoutDisturbingNewFrame()
    {
        Observe("old committed");
        Observe("old committed");
        Observe("old candidate");
        var oldConfirmation = Start();
        consensus.Reset(12);
        Assert.Empty(consensus.Timeline.Messages);
        var newFrame = Start();
        Assert.Empty(Complete(oldConfirmation, "old candidate"));
        Assert.Empty(Complete(newFrame, "epoch twelve"));
        var message = Assert.Single(Observe("epoch twelve")).Message;
        Assert.Equal(12, message.TimelineEpoch);
        Assert.Equal(newFrame.CapturedAtMs, message.FirstObservedAtMs);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyReservedConfirmationCanReturnPastDeadline(bool stillVisible)
    {
        Observe("evidence");
        var confirmation = Start();
        now = 2000;
        consensus.CheckDeadline();
        var result = stillVisible ? Complete(confirmation, "evidence") : Complete(confirmation);
        if (stillVisible)
            Assert.Equal(100, Assert.Single(result).Message.FirstObservedAtMs);
        else
            Assert.Empty(consensus.Timeline.Messages);
        Assert.Empty(Complete(confirmation, "evidence"));
    }

    [Fact]
    public void UnreservedLateFrameBeginsANewCandidate()
    {
        Observe("evidence");
        now = 550;
        consensus.CheckDeadline();
        Assert.False(consensus.HasPendingCandidates);
        Assert.Empty(Observe("evidence"));
        Assert.Equal(650, Assert.Single(Observe("evidence")).Message.FirstObservedAtMs);
    }

    [Fact]
    public void DuplicateOrOutOfOrderCaptureCannotConfirmItself()
    {
        var frame = Start();
        Complete(frame, "evidence");
        Assert.False(consensus.BeginFrame(frame));
        Assert.False(consensus.BeginFrame(Frame(frame.CapturedAtMs - 1)));
        Assert.Empty(Complete(frame, "evidence"));
        Assert.Empty(consensus.Timeline.Messages);
    }

    [Fact]
    public void CancelledConfirmationBreaksConsecutiveEvidence()
    {
        Observe("evidence");
        var abandoned = Start();
        consensus.CancelFrame(abandoned);
        Assert.Empty(Observe("evidence"));
        Assert.Equal(300, Assert.Single(Observe("evidence")).Message.FirstObservedAtMs);
    }

    [Fact]
    public void OtherFrameCannotStealReservationEvenWithIdenticalGenerationAndTimestamp()
    {
        Observe("evidence");
        var reserved = Start();
        now = 850;
        var imposter = Frame(reserved.CapturedAtMs);
        Assert.Empty(Complete(imposter, "evidence"));
        consensus.CancelFrame(imposter);
        Assert.True(consensus.HasPendingCandidates);
        Assert.Equal(100, Assert.Single(Complete(reserved, "evidence")).Message.FirstObservedAtMs);
    }

    [Theory]
    [InlineData("healing please", "heaIing please")]
    [InlineData("우리팀을 도와주세요", "우리팀을 도와주세오")]
    public void AcceptedOcrSpellingJitterDoesNotReenterTimeline(string first, string second)
    {
        Observe(first);
        var confirmed = Assert.Single(Observe(second));
        Assert.Equal(100, confirmed.Message.FirstObservedAtMs);
        Assert.Empty(Observe(first));
        Assert.Empty(Observe(first));
        Assert.Single(consensus.Timeline.Messages);
    }

    [Fact]
    public void SimilarShortWordsAndDifferentSendersDoNotShareEvidence()
    {
        Observe("team");
        Assert.Empty(Observe("teem"));
        var other = Start();
        Assert.Empty(consensus.CompleteFrame(other, [Row("teem") with { SenderName = "Another" }], settings));
    }

    [Theory]
    [InlineData("push point 1", "push point 2")]
    [InlineData("push point!", "push point?")]
    [InlineData("push point", "push point!")]
    public void NumbersAndPunctuationStayDistinctDuringOcrConsensus(string first, string second)
    {
        Observe(first);
        Assert.Empty(Observe(second));
        var message = Assert.Single(Observe(second)).Message;
        Assert.Equal(second, message.Body);
        Assert.Equal(200, message.FirstObservedAtMs);
    }

    [Fact]
    public void WideUnchangedFrameBeyondHistoryCapacityDoesNotReenter()
    {
        var lines = Enumerable.Range(0, 45).Select(i => $"message {i}").ToArray();
        Observe(lines);
        Assert.Equal(45, Observe(lines).Count);
        Assert.Equal(40, consensus.Timeline.Messages.Count);
        Assert.Equal(6, consensus.Timeline.Messages[0].Seq);
        Assert.Empty(Observe(lines));
        Assert.Empty(Observe(lines));
        Assert.Equal(45, consensus.Timeline.Messages[^1].Seq);
    }

    [Fact]
    public void OlderRowsReappearingAboveHistoryDoNotDuplicateCommittedMessages()
    {
        Observe("known top", "known bottom");
        Observe("known top", "known bottom");
        consensus.OnCaptureGenerationChanged();
        Observe("previously cropped", "known top", "known bottom", "new message");
        var result = Assert.Single(Observe("previously cropped", "known top", "known bottom", "new message"));
        Assert.Equal("new message", result.Message.Body);
        Assert.Equal(3, result.Message.Seq);
    }

    [Fact]
    public void CroppedRowsAboveAnInteriorHistorySuffixDoNotReenter()
    {
        Observe("a", "b", "c", "d");
        Observe("a", "b", "c", "d");
        consensus.OnCaptureGenerationChanged();
        Observe("revealed", "c", "d", "e");
        Assert.False(consensus.Timeline.LastObservationAmbiguous);
        var result = Assert.Single(Observe("revealed", "c", "d", "e"));
        Assert.Equal("e", result.Message.Body);
        Assert.Equal(new[] { "a", "b", "c", "d", "e" }, consensus.Timeline.Messages.Select(m => m.Body));
    }

    [Fact]
    public void InteriorSingleRowMatchAloneIsAnAmbiguousJump()
    {
        Observe("a");
        Observe("a");
        Observe("b", "a");
        Assert.True(consensus.Timeline.LastObservationAmbiguous);
        var appended = Observe("b", "a");
        Assert.Equal(new[] { "b", "a" }, appended.Select(result => result.Message.Body));
        Assert.Empty(Observe("b", "a"));
    }

    private static ParsedMessage Row(string body) =>
        new("Player", body, ChatChannel.Team, DetectedLanguage.English);

    private CaptureFrame Frame(long capturedAt) =>
        new(1, 1, 4, new byte[4], capturedAt, consensus.CaptureGeneration, consensus.Timeline.TimelineEpoch);

    private CaptureFrame Start()
    {
        now += 100;
        var frame = Frame(now);
        Assert.True(consensus.BeginFrame(frame));
        return frame;
    }

    private IReadOnlyList<CommitResult> Complete(CaptureFrame frame, params string[] bodies) =>
        consensus.CompleteFrame(frame, bodies.Select(Row).ToArray(), settings);

    private IReadOnlyList<CommitResult> Observe(params string[] bodies) => Complete(Start(), bodies);

    private IReadOnlyList<CommitResult> Tick(params ParsedMessage[] rows)
    {
        now += 150;
        return consensus.CompleteFrame(Start(), rows, settings);
    }

    private static ParsedMessage At(string body, int y = 0, int x = 0) =>
        Row(body) with { PlayerRowAnchor = new(x, y, x + 180, y + 20) };

    [Fact]
    public void RestorationUsesTheActiveHistoryOffsetAndCannotSurviveCancellation()
    {
        var partial = Row("wait by the bridge") with { SenderName = null, ClosingBracketResidualAnchor = new(0, 0, 180, 20) };
        var player = At(partial.Body) with { MayTranslateRemotely = true };
        var anchor = At("go around the corner", 25);
        Tick(At("previous screen"));
        Assert.Single(Tick(At("previous screen")));
        Tick(partial, anchor);
        Assert.Equal(2, Tick(partial, anchor).Count);
        Assert.Empty(Tick(player, anchor));
        Assert.True(consensus.HasPendingCandidates);
        Assert.Empty(consensus.CancelFrame(Start()));
        Assert.False(consensus.HasPendingCandidates);
        Assert.Empty(Tick(player, anchor));
        var upgraded = Assert.Single(Tick(player, anchor));
        Assert.Equal(2, upgraded.Message.Seq);
        Assert.True(upgraded.SuppressAutoTargetLangUpdate);
        Assert.Equal([1L, 2L, 3L], consensus.Timeline.Messages.Select(m => m.Seq));
    }

    [Fact]
    public void EvictingAResidualDropsItsUnconfirmedName()
    {
        var partial = Row("wait by the bridge") with { SenderName = null, ClosingBracketResidualAnchor = new(0, 0, 180, 20) };
        var player = At(partial.Body) with { MayTranslateRemotely = true };
        var rest = Enumerable.Range(1, TimelineAligner.Capacity - 1).Select(i => At($"sector {i}", 25 * i)).ToArray();
        var bottom = At("take the stairs", 25 * TimelineAligner.Capacity);
        Assert.Empty(Tick([partial, .. rest]));
        Assert.Equal(TimelineAligner.Capacity, Tick([partial, .. rest]).Count);
        Assert.Empty(Tick([partial, .. rest, bottom]));
        Assert.Equal(bottom.Body, Assert.Single(Tick([player, .. rest, bottom])).Message.Body);
        Assert.False(consensus.HasPendingCandidates);
        Assert.DoesNotContain(consensus.Timeline.Messages, m => m.Seq == 1);
    }

    [Fact]
    public void AmbiguousMatchingResidualsCannotAcquireASender()
    {
        var partial = Row("wait by the bridge") with { SenderName = null, ClosingBracketResidualAnchor = new(0, 0, 180, 20) };
        var player = At(partial.Body) with { MayTranslateRemotely = true };
        Tick(partial, partial);
        Assert.Equal(2, Tick(partial, partial).Count);
        Tick(player);
        Tick(player);
        Assert.All(consensus.Timeline.Messages.Take(2), m =>
        {
            Assert.Equal(MessageStatus.SkippedLocal, m.Status);
            Assert.Null(m.SenderName);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FirstObservationSurvivesAlternation(bool korean)
    {
        var a = korean ? At("ㅈㅅ") : At("group up");
        var b = korean ? At("즈스") : At("group up", x: 20) with { Channel = ChatChannel.Unknown };
        for (int i = 0; i < 8; i++) Tick(i % 2 == 0 ? a : b);
        var message = Assert.Single(consensus.Timeline.Messages);
        Assert.Equal(250, message.FirstObservedAtMs);
        Assert.Equal(a.Body, message.Body);
        Assert.False(message.MayUseAsContext);
    }

    [Fact]
    public void AlternatingPredecessorCannotStarveConfirmedTail()
    {
        long published = 0;
        for (int i = 0; i < 20; i++)
            if (Tick(At("top"), At(i % 2 == 0 ? "one" : "four", 25), At("stable end", 50))
                .Any(c => c.Message.Body == "stable end")) published = now;
        Assert.InRange(published, 500, 1000);
        Assert.Equal(["top", "stable end"], consensus.Timeline.Messages.Select(m => m.Body));
        Assert.Equal(250, consensus.Timeline.Messages.Last().FirstObservedAtMs);
    }

    [Fact]
    public void PersistentSingleSlotEditRemainsAmbiguousUntilScroll()
    {
        Tick(At("heals"));
        Tick(At("heals"));
        Tick(At("deals"));
        Tick(At("heals"));
        Assert.Single(consensus.Timeline.Messages);
        for (int i = 0; i < 4; i++) Tick(At("deals"));
        Assert.Single(consensus.Timeline.Messages);
        Assert.Equal(1, consensus.Timeline.AmbiguousEditCount);
        Tick(At("heals", -25), At("deals"));
        Tick(At("heals", -25), At("deals"));
        Assert.Equal(["heals", "deals"], consensus.Timeline.Messages.Select(m => m.Body));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void RecoveredMiddleRespectsVisualCapacity(int capacity)
    {
        ChatMessage Line(long seq) => new(seq, "K", "hold", ChatChannel.Team, DetectedLanguage.English,
            0, 0, MessageStatus.Translated, "等待") { RecoveredPosition = seq == 3 ? 1.5m : null };
        foreach (var order in new[] { new long[] { 1, 2, 3 }, new long[] { 3, 2, 1 } })
        {
            var buffer = new OverlayLineBuffer(capacity);
            foreach (long seq in order) buffer.Add(Line(seq));
            Assert.Equal(new long[] { 1, 3, 2 }.TakeLast(capacity), buffer.Visible.Select(m => m.Seq));
        }
    }

    [Fact]
    public void FrameTracePreservesEvidenceAcrossScroll()
    {
        string[][] frames = [["push","push"], ["push","push"], ["push","push","need heals"],
            ["push","need heals","group up"], ["need heals","group up"], ["group up","group up"], ["group up","group up"]];
        var trace = new List<string>();
        foreach (var frame in frames)
        {
            Observe(frame);
            trace.Add(string.Join(",", consensus.Timeline.Messages.Select(m =>
                $"{m.Seq}/{m.Body}/{m.FirstObservedAtMs}/{m.Channel}/{m.Status}")));
        }
        string[] expected = ["1/push/100/Team/Pending", "2/push/100/Team/Pending",
            "3/need heals/300/Team/Pending", "4/group up/400/Team/Pending", "5/group up/600/Team/Pending"];
        Assert.Equal(new[] { 0, 2, 2, 3, 4, 4, 5 }.Select(count => string.Join(",", expected.Take(count))), trace);
    }
}
