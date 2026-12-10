using System.Net;
using System.Text;
using System.Text.Json;
using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using OwTranslator.Core.Translation;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class TranslationReplayTests
{
    private sealed class InspectAiRequest : HttpMessageHandler
    {
        public int Calls;
        public string? Body;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("api.deepseek.com", request.RequestUri!.Host);
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Body = doc.RootElement.GetProperty("messages")[1].GetProperty("content").GetString();
            Interlocked.Increment(ref Calls);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                """{"choices":[{"message":{"content":"在桥边见。"}}]}""", Encoding.UTF8, "application/json") };
        }
    }

    [Fact]
    public async Task ParsedChatTraversesTheRealCoordinatorAndOnlyBodyReachesMockHttp()
    {
        var clock = new ManualTimeProvider();
        var inspected = new InspectAiRequest();
        var config = new AppConfig { TranslationMode = TranslationMode.Ai };
        using var gate = new PolicyGate(config, (_, _) => inspected, timeProvider: clock);
        var translator = new HybridTranslator(gate, new GlossaryStore(), clock);
        using var pipeline = new PipelineCoordinator(gate, translator, clock);
        object engine = new();
        IReadOnlyList<PipelineCommit> Observe()
        {
            var permit = Assert.IsType<CapturePermit>(pipeline.CheckCapture(new(), engine));
            var frame = new CaptureFrame(1, 1, 4, new byte[4], pipeline.NowMs, permit.CaptureGeneration, permit.TimelineEpoch);
            Assert.True(pipeline.TryBeginOcr(permit, frame));
            return pipeline.CompleteOcr(permit, frame, [
                new("[PrivateName]: meet Jin by the bridge", new(0, 0, 100, 10), ChatChannel.Team),
                new("[Ally]: tank diff", new(0, 20, 100, 30), ChatChannel.Team)]);
        }
        Assert.Empty(Observe());
        clock.Advance(TimeSpan.FromMilliseconds(250));
        var confirmed = Observe();
        var finished = await Task.WhenAll(confirmed.Select(x => x.Completion)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.All(finished, row => Assert.Equal(MessageStatus.Translated, row.Status));
        Assert.Equal("meet Jin by the bridge", inspected.Body);
        Assert.Equal(1, inspected.Calls);
        Assert.Equal(new[] { "PrivateName", "Ally" }, pipeline.Visible.Select(m => m.SenderName));
        Assert.Equal(new[] { "在桥边见。", "坦克差距" }, pipeline.Visible.Select(m => m.TranslatedText));
        Assert.Equal(pipeline.Visible, pipeline.Messages);
    }
}
