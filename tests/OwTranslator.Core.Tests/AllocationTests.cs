using System.Diagnostics;
using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using OwTranslator.Core.Translation;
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
}
