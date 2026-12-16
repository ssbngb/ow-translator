using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using OwTranslator.Core.Translation;

namespace OwTranslator.Ocr.Smoke;

// Simulated capture time. Measures managed pipeline work, excluding BitBlt, native OCR and WPF.
internal static class PatrolReplay
{
    private sealed class Clock : TimeProvider
    {
        internal int Ms;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Ms;
    }

    private enum Scene { Static, Dynamic, Chat }

    internal static int Run()
    {
        Console.WriteLine($"Simulated patrol, 50 ms ticks, local dictionary, Core MVID={typeof(PipelineCoordinator).Assembly.ManifestModule.ModuleVersionId}");
        Replay(500, 20, Scene.Chat, warmup: true);
        bool passed = true;
        foreach (int width in new[] { 500, 800, 1000 }) passed &= Replay(width, 30, Scene.Dynamic);
        foreach (var scene in Enum.GetValues<Scene>()) passed &= Replay(500, 600, scene);
        return passed ? 0 : 1;
    }

    private static bool Replay(int width, int seconds, Scene scene, bool warmup = false)
    {
        int height = width / 2, scans = 0, unexpected = 0;
        var clock = new Clock();
        var conditions = new PatrolConditions();
        using var gate = new PolicyGate(new AppConfig { TranslationMode = TranslationMode.LocalOnly }, timeProvider: clock);
        using var pipeline = new PipelineCoordinator(gate, new HybridTranslator(gate, new GlossaryStore(), clock), clock);
        var engine = new object();
        // Each message stays on screen for two seconds. A single false positive precedes the first message.
        var samples = Enumerable.Range(0, scene == Scene.Chat ? seconds / 10 : 0).Select(i =>
            (Start: i * 10000 + 5000, Sender: $"Pilot{i:D2}", Body: i % 2 == 0 ? "group up" : "overtime",
                Expected: i % 2 == 0 ? "集合" : "加时")).ToArray();
        var rows = samples.Select(s => new OcrLine($"[{s.Sender}]: {s.Body}", new(0, 0, 150, 20), ChatChannel.Team, 1)).ToArray();
        var delivered = new HashSet<string>();
        var delays = new List<int>();
        byte[]? pixels = null;
        bool InChat(int ms) => scene == Scene.Chat && ms % 10000 is >= 5000 and < 7000;
        bool Band(CaptureFrame frame) => frame.CapturedAtMs == 900 || InChat(clock.Ms);
        GC.Collect();
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (; clock.Ms < seconds * 1000; clock.Ms += 50)
        {
            var permit = pipeline.CheckCapture(conditions, engine)!;
            pixels ??= new byte[width * height * 4];
            if (scene != Scene.Static) pixels[0] = (byte)(clock.Ms / 50);
            var frame = new CaptureFrame(width, height, width * 4, pixels, clock.Ms, permit.CaptureGeneration, permit.TimelineEpoch);
            if (!pipeline.TryBeginOcr(permit, frame, Band))
            {
                unexpected += pipeline.CheckConsensusDeadline().Count;
                continue;
            }
            scans++;
            pixels = null; // Reuse only unsubmitted buffers, as the desktop capturer does.
            int index = clock.Ms / 10000;
            foreach (var commit in pipeline.CompleteOcr(permit, frame, InChat(clock.Ms) ? [rows[index]] : []))
            {
                var message = commit.Completion.GetAwaiter().GetResult();
                if (index >= samples.Length || message.SenderName != samples[index].Sender || message.Body != samples[index].Body ||
                    message.TranslatedText != samples[index].Expected || !pipeline.Visible.Contains(message) || !delivered.Add(message.SenderName))
                    unexpected++;
                else delays.Add(clock.Ms - samples[index].Start);
            }
        }
        double rate = (GC.GetAllocatedBytesForCurrentThread() - before) / 1e6 / seconds;
        if (warmup) return true;
        delays.Sort();
        int Rank(double p) => delays[(int)Math.Ceiling(delays.Count * p) - 1];
        string latency = delays.Count == 0 ? "" : $" P50/P95/P99={Rank(.5)}/{Rank(.95)}/{Rank(.99)}ms";
        Console.WriteLine($"{scene} {width}x{height} {seconds}s scans={scans} managed={rate:F3}MB/s " +
            $"GC={GC.CollectionCount(0) - g0}/{GC.CollectionCount(1) - g1}/{GC.CollectionCount(2) - g2} " +
            $"delivered={delays.Count}/{samples.Length} unexpected={unexpected}{latency}");
        return delays.Count == samples.Length && unexpected == 0;
    }
}
