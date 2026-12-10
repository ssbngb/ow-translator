using OwTranslator.Core.Models;
using OwTranslator.Core.Parsing;
using OwTranslator.Core.Pipeline;
using Xunit;

namespace OwTranslator.Core.Tests;

public class ChatReplayTests
{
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
}
