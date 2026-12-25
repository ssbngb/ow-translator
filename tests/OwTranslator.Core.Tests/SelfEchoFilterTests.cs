using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class SelfEchoFilterTests
{
    [Theory]
    [InlineData("今", "고양이는 반드시 죽여야 해", MessageStatus.SuppressedSelfEcho)]
    [InlineData("今", "고양이는 반드시 죽여야 돼", MessageStatus.Pending)]
    [InlineData("다른이", "고양이는 반드시 죽여야 해", MessageStatus.Pending)]
    public void CollapsedKoreanNameRequiresLongExactCopiedSentence(string sender, string observed, MessageStatus expected)
    {
        var replay = new Replay { Settings = MySettings with { DisplayName = "봄속에#123" } };
        replay.Copy("고양이는 반드시 죽여야 해", 1000);
        Assert.Equal(expected, replay.Append(sender, observed, 1050).Message.Status);
    }

    private const string Reply = "I need healing";
    private static readonly FilterSettings MySettings = new() { EnableSelfEchoFilter = true, DisplayName = "Kim#1234" };

    // Use the public commit path. Retaining every visible row exercises replay and multiplicity as well.
    private sealed class Replay
    {
        private readonly List<ParsedMessage> visible = [];
        private long now;
        public MultiFrameConsensus Consensus { get; }
        public FilterSettings Settings { get; set; } = MySettings;

        public Replay() => Consensus = new MultiFrameConsensus(() => now);

        public void Copy(string body, long copiedAtMs) =>
            Consensus.SelfEchoFilter.RecordCopiedReply(body, copiedAtMs);

        public void Add(string? name, string body) =>
            visible.Add(new ParsedMessage(name, body, ChatChannel.Team, DetectedLanguage.English));

        public CaptureFrame Begin(long capturedAtMs)
        {
            now = capturedAtMs;
            var frame = new CaptureFrame(1, 1, 4, [0, 0, 0, 255], capturedAtMs, 0, 0);
            Assert.True(Consensus.BeginFrame(frame));
            return frame;
        }

        public IReadOnlyList<CommitResult> Finish(CaptureFrame frame, long returnedAtMs)
        {
            now = returnedAtMs;
            return Consensus.CompleteFrame(frame, visible, Settings);
        }

        public IReadOnlyList<CommitResult> Observe(long atMs) => Finish(Begin(atMs), atMs);

        public CommitResult Append(string? sender, string body, long atMs)
        {
            Add(sender, body);
            Assert.Empty(Observe(atMs));
            return Assert.Single(Observe(atMs + 1));
        }
    }

    [Fact]
    public void CopyDuringOcrCannotConsumeMessageFromEarlierCapture()
    {
        var replay = new Replay();
        replay.Add("Kim", Reply);
        var oldFrame = replay.Begin(1000);
        replay.Copy(Reply, 1050);
        Assert.Empty(replay.Finish(oldFrame, 1100));
        var old = Assert.Single(replay.Observe(1200)).Message;
        Assert.Equal(1000, old.FirstObservedAtMs);
        Assert.Equal(MessageStatus.Pending, old.Status);
        Assert.Equal(MessageStatus.SuppressedSelfEcho, replay.Append("Kim", Reply, 1250).Message.Status);
    }

    [Fact]
    public void CommittedRowsNeverReconsumeCopiesAndSuppressedStatusStaysInTimeline()
    {
        var replay = new Replay();
        var old = replay.Append("Kim", Reply, 900);
        replay.Copy(Reply, 1000);
        Assert.Empty(replay.Observe(1100));
        Assert.Empty(replay.Observe(1200));
        var suppressed = replay.Append("Kim", Reply, 1300);
        Assert.Empty(replay.Observe(1400));
        var following = replay.Append("Kim", Reply, 1500);
        Assert.Equal(new[] { old.Message.Seq, suppressed.Message.Seq, following.Message.Seq },
            replay.Consensus.Timeline.Messages.Select(m => m.Seq));
        Assert.Equal(new[] { MessageStatus.Pending, MessageStatus.SuppressedSelfEcho, MessageStatus.Pending },
            replay.Consensus.Timeline.Messages.Select(m => m.Status));
    }

    [Fact]
    public void TwoIdenticalCopiesConsumeOldestEligibleEntryFirst()
    {
        var replay = new Replay();
        replay.Copy(Reply, 1000);
        replay.Copy(Reply, 2000);
        Assert.Equal(MessageStatus.SuppressedSelfEcho, replay.Append("Kim", Reply, 2100).Message.Status);
        // Only the second copy is still eligible.
        Assert.Equal(MessageStatus.SuppressedSelfEcho, replay.Append("Kim", Reply, 11500).Message.Status);
        Assert.Equal(MessageStatus.Pending, replay.Append("Kim", Reply, 11900).Message.Status);
    }

    [Fact]
    public void FailedClipboardAttemptOnlyBecomesEligibleAfterSuccessfulRetry()
    {
        var replay = new Replay();
        Assert.Equal(MessageStatus.Pending, replay.Append("Kim", Reply, 1000).Message.Status);
        replay.Copy(Reply, 1200);
        Assert.Equal(MessageStatus.SuppressedSelfEcho, replay.Append("Kim", Reply, 1300).Message.Status);
    }

    [Theory]
    [InlineData(1000, MessageStatus.SuppressedSelfEcho)]
    [InlineData(11000, MessageStatus.SuppressedSelfEcho)]
    [InlineData(11001, MessageStatus.Pending)]
    public void FirstObservationControlsInclusiveWindow(long firstObserved, MessageStatus expected)
    {
        var replay = new Replay();
        replay.Copy(Reply, 1000);
        Assert.Equal(expected, replay.Append("Kim", Reply, firstObserved).Message.Status);
    }

    [Theory]
    [InlineData("Kim", "heal Ana!", "heal Ana?", MessageStatus.Pending)]
    [InlineData("Kim", "heal Ana", "heal  Anna", MessageStatus.Pending)]
    [InlineData("  [kIM]  ", " Ｈｅａｌ　Ａｎａ！ ", "HEAL\t\r\nAna!", MessageStatus.SuppressedSelfEcho)]
    [InlineData("Kimm", Reply, Reply, MessageStatus.Pending)]
    [InlineData("Ki", Reply, Reply, MessageStatus.Pending)]
    [InlineData("Kіm", Reply, Reply, MessageStatus.Pending)] // Cyrillic small і
    [InlineData("Ｋim", Reply, Reply, MessageStatus.Pending)]
    [InlineData("Streamer", Reply, Reply, MessageStatus.Pending)]
    [InlineData(null, Reply, Reply, MessageStatus.Pending)]
    [InlineData(" ", Reply, Reply, MessageStatus.Pending)]
    [InlineData("Kim", "힐좀", "힐좀", MessageStatus.SuppressedSelfEcho)]
    [InlineData("Kim", "gg", "GG", MessageStatus.Pending)]
    [InlineData("Kim", "c9", "c9", MessageStatus.Pending)]
    [InlineData("Kim", "🎮🎮", "🎮🎮", MessageStatus.Pending)]
    public void RequiresExactNameAndNormalizedSubstantiveBody(
        string? sender, string copied, string observed, MessageStatus expected)
    {
        var replay = new Replay();
        replay.Copy(copied, 1000);
        Assert.Equal(expected, replay.Append(sender, observed, 1050).Message.Status);
    }

    [Theory]
    [InlineData("Kim#1234", "Kim")] // A teammate with another tag has the same visible name.
    [InlineData("Streamer", "Streamer")] // Anonymous streamer name collides with the configured name.
    public void IdenticalVisibleNameAndBodyAreKnownCollisions(string configured, string visible)
    {
        var replay = new Replay { Settings = MySettings with { DisplayName = configured } };
        replay.Copy(Reply, 1000);
        Assert.Equal(MessageStatus.SuppressedSelfEcho, replay.Append(visible, Reply, 1100).Message.Status);
    }

    [Fact]
    public void DisabledSuppressionPreservesReplyAndCopy()
    {
        var replay = new Replay { Settings = MySettings with { EnableSelfEchoFilter = false } };
        replay.Copy(Reply, 1000);
        Assert.Equal(MessageStatus.Pending, replay.Append("Kim", Reply, 1050).Message.Status);
        replay.Settings = MySettings;
        Assert.Equal(MessageStatus.SuppressedSelfEcho, replay.Append("Kim", Reply, 1100).Message.Status);
    }

    [Fact]
    public void PotentialBindingDoesNotConsumeAndPreservesVisibleSender()
    {
        var replay = new Replay { Settings = MySettings with { DisplayName = " " } };
        replay.Copy(Reply, 1000);
        var suggested = replay.Append("kIm", Reply, 1010);
        Assert.Equal(MessageStatus.Pending, suggested.Message.Status);
        Assert.True(suggested.SuppressAutoTargetLangUpdate);
        Assert.Equal("kIm", suggested.SuggestedDisplayName);
        Assert.Empty(replay.Observe(1020));
        replay.Settings = MySettings;
        Assert.Equal(MessageStatus.SuppressedSelfEcho, replay.Append("Kim", Reply, 1100).Message.Status);
    }

    [Theory]
    [InlineData(null, Reply, Reply, 1200)]
    [InlineData(" ", Reply, Reply, 1200)]
    [InlineData("Kim", Reply, Reply, 11001)]
    [InlineData("Kim", Reply, "heal someone else", 1200)]
    [InlineData("Kim", "gg", "gg", 1200)]
    public void IneligibleRowsCannotOfferBinding(string? sender, string copied, string observed, long firstSeen)
    {
        var replay = new Replay { Settings = MySettings with { DisplayName = null } };
        replay.Copy(copied, 1000);
        var kept = replay.Append(sender, observed, firstSeen);
        Assert.Equal(MessageStatus.Pending, kept.Message.Status);
        Assert.False(kept.SuppressAutoTargetLangUpdate);
        Assert.Null(kept.SuggestedDisplayName);
    }

    [Fact]
    public void CopyQueueKeepsLastFiveEligibleEntries()
    {
        var replay = new Replay();
        for (int i = 0; i < 6; i++)
            replay.Copy($"reply number {i}", 1000 + i);
        replay.Copy("gg", 1006);
        Assert.Equal(MessageStatus.Pending, replay.Append("Kim", "reply number 0", 1100).Message.Status);
        for (int i = 1; i < 6; i++)
            Assert.Equal(MessageStatus.SuppressedSelfEcho, replay.Append("Kim", $"reply number {i}", 1100 + 10 * i).Message.Status);
    }

    [Theory]
    [InlineData("봄속에", "ㅈㅅ", "ㅈㅅ", MessageStatus.SuppressedSelfEcho)]
    [InlineData("봄속에", "ㅈㅅ", "ㅈ스", MessageStatus.SuppressedSelfEcho)]
    [InlineData("봄속에", "ㅈㅅ", "즈스", MessageStatus.SuppressedSelfEcho)]
    [InlineData("봄속에", "ㄱㄱ", "그그", MessageStatus.SuppressedSelfEcho)]
    [InlineData("봄속에", "ㅈㅅ", "스", MessageStatus.Pending)]
    [InlineData("봄속에", "ㅈㅅ", "ㄱㄱ", MessageStatus.Pending)]
    [InlineData("봄속에", "ㅈㅅ", "죄송", MessageStatus.Pending)]
    [InlineData("Other", "ㅈㅅ", "즈스", MessageStatus.Pending)]
    public void HangulJamoReplySuppressesNeutralVowelOcrJitterOnlyForBoundName(
        string sender, string copied, string observed, MessageStatus expected)
    {
        var replay = new Replay { Settings = MySettings with { DisplayName = "봄속에#1234" } };
        replay.Copy(copied, 1000);
        Assert.Equal(expected, replay.Append(sender, observed, 1050).Message.Status);
    }

    [Fact]
    public void EchoDoesNotSurviveEpoch()
    {
        var consensus = new MultiFrameConsensus(() => 500);
        consensus.SelfEchoFilter.RecordCopiedReply(Reply, 0);
        consensus.Reset(1);
        foreach (long at in new long[] { 250, 500 })
        {
            var frame = new CaptureFrame(1, 1, 4, new byte[4], at, consensus.CaptureGeneration, 1);
            Assert.True(consensus.BeginFrame(frame));
            var result = consensus.CompleteFrame(frame,
                [new ParsedMessage("Kim", Reply, ChatChannel.Team, DetectedLanguage.English)], MySettings);
            if (at == 500) Assert.Equal(MessageStatus.Pending, Assert.Single(result).Message.Status);
        }
    }

    [Theory]
    [InlineData("Kim#1234", "Kim", "좋은 팀이야", "종은 팀이야", MessageStatus.SuppressedSelfEcho)]
    [InlineData("Kim#1234", "Kim", "좋은 팀이야", "종은팀이야", MessageStatus.SuppressedSelfEcho)]
    [InlineData("Kim#1234", "Kim", "좋은 팀이야", "좋은팀이야", MessageStatus.SuppressedSelfEcho)]
    [InlineData("Kim#1234", "Kim", "너두", "넏우", MessageStatus.SuppressedSelfEcho)]
    [InlineData("Kim#1234", "Kim", "Good team!", "Good team !", MessageStatus.SuppressedSelfEcho)]
    [InlineData("推车公主＃1234", "推车 公主", "좋은 팀이야", "종은팀이야", MessageStatus.SuppressedSelfEcho)]
    [InlineData("봄속에#1234", "봄 속에", "좋은 팀이야", "종은 팀이야", MessageStatus.SuppressedSelfEcho)]
    [InlineData("Kim#1234", "Kim", "힐좀", "할좀", MessageStatus.Pending)]
    [InlineData("Kim#1234", "Kim", "좋은 팀이야!", "좋은 팀이야?", MessageStatus.Pending)]
    [InlineData("Kim#1234", "Kim", "좋은 1팀이야", "좋은 2팀이야", MessageStatus.Pending)]
    [InlineData("Kim#1234", "Other", "좋은 팀이야", "종은 팀이야", MessageStatus.Pending)]
    public void SelfEchoSuppressesHangulOcrJitterFullwidthTagAndCjkNameSpacing(
        string displayName, string sender, string copied, string observed, MessageStatus expected)
    {
        var replay = new Replay { Settings = MySettings with { DisplayName = displayName } };
        replay.Copy(copied, 1000);
        Assert.Equal(expected, replay.Append(sender, observed, 1050).Message.Status);
    }

    [Fact]
    public void SelfEchoUsesFirstEvidenceSpellingWhenConfirmationFrameJitters()
    {
        var replay = new Replay { Settings = MySettings with { DisplayName = "推车公主#1234" } };
        replay.Copy("좋은 팀이야", 1000);
        var frame1 = replay.Begin(1050);
        Assert.Empty(replay.Consensus.CompleteFrame(frame1,
            [new ParsedMessage("推车公主", "좋은 팀이야", ChatChannel.Team, DetectedLanguage.Korean)], replay.Settings));
        var frame2 = replay.Begin(1100);
        var commit = Assert.Single(replay.Consensus.CompleteFrame(frame2,
            [new ParsedMessage("推车公主", "종은 팀이야", ChatChannel.Team, DetectedLanguage.Korean)], replay.Settings));
        Assert.Equal(MessageStatus.SuppressedSelfEcho, commit.Message.Status);
    }

    [Fact]
    public void UnboundUserStillGetsBindingSuggestionOnHangulOcrJitter()
    {
        var replay = new Replay { Settings = MySettings with { DisplayName = null } };
        replay.Copy("좋은 팀이야", 1000);
        var suggested = replay.Append("推车公主", "종은팀이야", 1050);
        Assert.Equal(MessageStatus.Pending, suggested.Message.Status);
        Assert.True(suggested.SuppressAutoTargetLangUpdate);
        Assert.Equal("推车公主", suggested.SuggestedDisplayName);
    }
}
