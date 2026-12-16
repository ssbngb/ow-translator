using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using OwTranslator.Core.Translation;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class JapaneseCalloutPipelineTests
{
    [Fact]
    public async Task TwoFramesTranslateOnlyDistinctivePlayerCalloutsLocally()
    {
        var clock = new ManualTimeProvider();
        var config = new AppConfig
        {
            TranslationMode = TranslationMode.LocalOnly,
            Filters = new() { DisplayName = "Local", EnableWhisper = false }
        };
        using var gate = new PolicyGate(config, (_, _) => throw new InvalidOperationException("Unexpected network access"),
            timeProvider: clock);
        var translator = new HybridTranslator(gate, new GlossaryStore(), clock);
        using var pipeline = new PipelineCoordinator(gate, translator, clock);
        pipeline.RecordCopiedReply("回復阻害", pipeline.NowMs);
        OcrLine[] rows =
        [
            new("[Player]: 集団戦", new(0, 0, 180, 20), ChatChannel.Team, 1),
            new("[Player]: 延長戦", new(0, 25, 180, 45), ChatChannel.Team, 1),
            new("[Player]: 回復阻害", new(0, 50, 180, 70), ChatChannel.Team, 1),
            new("[Player]: 集合", new(0, 75, 180, 95), ChatChannel.Team, 1),
            new("[Player]: 我方的回復阻害时间到了", new(0, 100, 180, 120), ChatChannel.Team, 1),
            new("[Local]: 回復阻害", new(0, 125, 180, 145), ChatChannel.Team, 1),
            new("[Other]: 延長戦", new(0, 150, 180, 170), ChatChannel.Whisper, 1),
            new("[System]: 集団戦", new(0, 175, 180, 195), ChatChannel.SystemAlert, 1)
        ];
        var engine = new object();
        IReadOnlyList<PipelineCommit> Observe()
        {
            var permit = Assert.IsType<CapturePermit>(pipeline.CheckCapture(new(), engine));
            var frame = new CaptureFrame(1, 1, 4, new byte[4], pipeline.NowMs, permit.CaptureGeneration, permit.TimelineEpoch);
            Assert.True(pipeline.TryBeginOcr(permit, frame));
            return pipeline.CompleteOcr(permit, frame, rows);
        }

        Assert.Empty(Observe());
        clock.Advance(TimeSpan.FromMilliseconds(250));
        var commits = Observe();
        var messages = await Task.WhenAll(commits.Select(c => c.Completion)).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(["团战", "加时", "禁疗"], pipeline.Visible.Select(m => m.TranslatedText));
        Assert.All(pipeline.Visible, m => Assert.Equal(DetectedLanguage.Japanese, m.PrimaryLanguage));
        Assert.Equal([MessageStatus.Translated, MessageStatus.Translated, MessageStatus.Translated,
            MessageStatus.SkippedLocal, MessageStatus.SkippedLocal, MessageStatus.SuppressedSelfEcho],
            messages.Select(m => m.Status));
        Assert.All(messages[3..5], m => Assert.Equal(DetectedLanguage.Chinese, m.PrimaryLanguage));
    }
}
