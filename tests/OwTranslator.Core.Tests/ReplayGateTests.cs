using System.Globalization;
using System.IO;
using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using OwTranslator.Ocr;
using OwTranslator.Ocr.Smoke;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class ReplayGateTests
{
    [Fact]
    public void AnyExtraLineFailsEvenWhenEveryLabelMatches()
    {
        Assert.True(LabeledReplay.Passes(1.5, 0, 0, 56, 56, 56, 1.5, .02, .98, .95));
        Assert.False(LabeledReplay.Passes(1.5, 0, 1, 56, 56, 56, 1.5, .02, .98, .95));
    }

    [Fact]
    public void ReplayUsesThreeScalesAndReportsAllFourSignedEdges()
    {
        Assert.Equal([1d, 1.5d, 2d], LabeledReplay.Scales);
        var residual = LabeledReplay.Residual(new RectD(2, 5, 10, 16), new RectD(3, 7, 9, 13));
        Assert.Equal(new LabeledReplay.Edges(-1, -2, 1, 3), residual);
        Assert.Equal("L=-1.000 T=-2.000 R=+1.000 B=+3.000", residual.ToString());
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task ProductionReplayScoresAllScalesAndRejectsAnUnmatchedLine(bool includeExtra, int expectedExit)
    {
        const int width = 100, height = 50, stride = width * 4 + 12;
        byte[] pixels = new byte[stride * height];
        for (int y = 12; y < 20; y++)
        for (int x = 11; x < 40; x++)
        {
            int offset = y * stride + x * 4;
            pixels[offset] = 255;
            pixels[offset + 1] = 197;
            pixels[offset + 2] = 84;
        }
        var frame = new CaptureFrame(width, height, stride, pixels, 7, 0, 0);
        LabeledReplay.Scene scene = new(frame,
            [new("EN", "RedWolf", "group up", ChatChannel.Team, new(11, 12, 40, 20))]);
        var matching = new OcrLine("[RedWolf]: group up", new(10, 11.5, 40.5, 21));
        var extra = new OcrLine("[Nova]: push", new(60, 30, 90, 42));
        var engine = new FixtureOcrEngine(includeExtra ? [matching, extra] : [matching]);
        using var output = new StringWriter(CultureInfo.InvariantCulture);

        // The row budget permits the extra line to isolate the independent extras gate.
        Assert.Equal(expectedExit, await LabeledReplay.EvaluateScalesAsync(
            "Fixture", engine, [scene], output, 1.5, 1, .98, .95));
        Assert.Equal([1d, 1.5d, 2d], engine.Calls.Select(call => call.Scale));
        Assert.All(engine.Calls, call => Assert.Same(frame, call.Frame));

        const string edges = "L=-1.000 T=-0.500 R=+0.500 B=+1.000";
        string report = output.ToString();
        var lines = report.Split(Environment.NewLine);
        foreach (string scale in new[] { "1", "1.5", "2" })
        {
            string summary = Assert.Single(lines, line => line.StartsWith($"Fixture {scale}x: ", StringComparison.Ordinal));
            Assert.Contains("bbox P95=1.000px (n=1, max=1.5px)", summary);
            Assert.Contains("channel=1/1", summary);
            Assert.Contains("exact parse=1/1", summary);
            Assert.EndsWith(includeExtra ? ": FAIL" : ": PASS", summary);
            Assert.Contains($"  Fixture {scale}x frame=7 EN {edges}", lines);
            Assert.Contains($"  Fixture {scale}x signed edge P05/P50/P95 (actual minus ink, pixels)", lines);
        }
        Assert.Equal(3, lines.Count(line => line == $"    ALL n=1 P05 [{edges}] P50 [{edges}] P95 [{edges}]"));
        Assert.Equal(3, lines.Count(line => line.Contains($"extra OCR lines={(includeExtra ? 1 : 0)},")));
    }

    private sealed class FixtureOcrEngine(IReadOnlyList<OcrLine> lines) : IOcrEngine
    {
        public OcrEngineState State => OcrEngineState.Ready;
        public List<(CaptureFrame Frame, double Scale)> Calls { get; } = [];

        public Task<IReadOnlyList<OcrLine>> RecognizeAsync(CaptureFrame frame, double scaleOverride = 0,
            CancellationToken cancellationToken = default)
        {
            Calls.Add((frame, scaleOverride));
            return Task.FromResult(lines);
        }
    }
}
