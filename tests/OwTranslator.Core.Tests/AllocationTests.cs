using System.Diagnostics;
using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using OwTranslator.Core.Translation;
using OwTranslator.Ocr.Imaging;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class AllocationTests
{
    internal static long Measure(string name, int samples, Action run)
    {
        for (int i = 0; i < 10; i++) run();
        var times = new double[samples];
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < samples; i++)
        {
            long start = Stopwatch.GetTimestamp();
            run();
            times[i] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
        }
        long bytes = (GC.GetAllocatedBytesForCurrentThread() - before) / samples;
        Array.Sort(times);
        Console.WriteLine($"BENCH {name} n={samples} B/op={bytes} P95us={times[(int)Math.Ceiling(samples * .95) - 1]:F1}");
        return bytes;
    }

    [Fact]
    public void FortyNonmatchingCandidates()
    {
        long time = 0;
        var consensus = new MultiFrameConsensus(() => time);
        var batches = Enumerable.Range(0, 2).Select(n => Enumerable.Range(0, 40).Select(i =>
            new ParsedMessage("K", $"different message {n} number {i}", ChatChannel.Team, DetectedLanguage.English)).ToArray()).ToArray();
        var settings = new FilterSettings();
        int turn = 0;
        var bytes = Measure("consensus40", 100, () =>
        {
            var frame = new CaptureFrame(1, 1, 4, new byte[4], time += 100, 0, 0);
            if (!consensus.BeginFrame(frame) || consensus.CompleteFrame(frame, batches[turn++ % 2], settings).Count != 0)
                throw new InvalidOperationException();
        });
        Assert.True(bytes < 100_000, $"allocated {bytes}");
    }

    [Fact]
    public void TwoSlotRoundTrip()
    {
        var terms = new GlossaryStore().Snapshot;
        var bytes = Measure("protect2", 2000, () =>
        {
            var phrase = terms.Protect("nano and ult", DetectedLanguage.English, DetectedLanguage.Chinese);
            if (!phrase.TryRestore(phrase.Text, out string value) || value != "纳米激素 and 大招")
                throw new InvalidOperationException(value);
        });
        Assert.True(bytes < 4096, $"allocated {bytes}");
    }

    [Fact]
    public void FrameAlphaAndBilinearResizeStayZeroAllocation()
    {
        const int width = 501, height = 251, stride = width * 4 + 12;
        var raw = new byte[stride * height];
        for (int i = 0; i < raw.Length; i++) raw[i] = (byte)(i * 31 + 17);
        var frame = new CaptureFrame(width, height, stride, raw, 0, 0, 0);
        var scaled = OcrImagePreprocessor.Resize(frame, 1.5);
        byte[] reusable = scaled.BgraData;

        long frameBytes = Measure("frameAlpha501x251", 100, () =>
        {
            _ = new CaptureFrame(width, height, stride, raw, 0, 0, 0);
        });
        long resizeBytes = Measure("resize501x251_1.5x", 60, () =>
        {
            var img = OcrImagePreprocessor.ResizeInto(frame, 1.5, reusable);
            reusable = img.BgraData;
        });

        Assert.True(frameBytes < 256, $"frame allocated {frameBytes}");
        Assert.True(resizeBytes < 256, $"resize allocated {resizeBytes}");
    }
}
