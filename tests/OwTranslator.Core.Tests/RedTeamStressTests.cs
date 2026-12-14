using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using OwTranslator.App.Runtime;
using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using OwTranslator.Core.Storage;
using OwTranslator.Core.Translation;
using OwTranslator.Ocr.Capture;
using OwTranslator.Ocr.Imaging;
using OwTranslator.Ocr.OneOcr;
using OwTranslator.Ocr.WinOcr;
using Xunit;

namespace OwTranslator.Core.Tests;

/// <summary>
/// Round-3 adversarial fault-injection and concurrency stress tests covering
/// L1/PolicyGate races, GDI surface lifecycle, callout I/O fuzzing,
/// pooled IPC pipe framing, and session health concurrency.
/// </summary>
[Collection("ProcessGdi")]
public sealed class RedTeamStressTests
{
    [Fact]
    public async Task ConcurrentPolicySwitchesEpochResetsAndL1FastPathNeverDeadlockOrLeakStaleEpoch()
    {
        var clock = new ManualTimeProvider();
        using var policy = new PolicyGate(new() { TranslationMode = TranslationMode.Free },
            (_, _) => new StaticOkHandler(), timeProvider: clock);
        var glossary = new GlossaryStore();
        var hybrid = new HybridTranslator(policy, glossary, clock);
        using var coordinator = new PipelineCoordinator(policy, hybrid, clock);
        var engine = new object();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var policyTask = Task.Run(() =>
        {
            TranslationMode[] modes = [TranslationMode.Free, TranslationMode.LocalOnly, TranslationMode.Ai];
            for (int i = 0; i < 150 && !cts.IsCancellationRequested; i++)
            {
                var retire = coordinator.ApplyConfiguration(new AppConfig
                {
                    TranslationMode = modes[i % modes.Length],
                    AllowAiFallback = false,
                    EnableAiContext = false
                });
                retire?.Invoke();
                if (i % 11 == 0) coordinator.ResetEpoch();
            }
        }, cts.Token);

        var ocrTask = Task.Run(() =>
        {
            OcrLine[] rows =
            [
                new("[Ana]: gg", new(0, 0, 140, 20), ChatChannel.Team, 1),
                new("[Mercy]: need healing", new(0, 24, 180, 44), ChatChannel.Team, 1)
            ];
            for (int i = 0; i < 200 && !cts.IsCancellationRequested; i++)
            {
                var permit = coordinator.CheckCapture(new(DemoMode: true), engine);
                if (permit == null) continue;
                var pixels = new byte[16];
                pixels[0] = (byte)(i & 0xFF);
                var frame = new CaptureFrame(2, 2, 8, pixels, coordinator.NowMs, permit.CaptureGeneration, permit.TimelineEpoch);
                if (!coordinator.TryBeginOcr(permit, frame, _ => true)) continue;
                clock.Advance(TimeSpan.FromMilliseconds(10));
                _ = coordinator.CompleteOcr(permit, frame, rows);
            }
        }, cts.Token);

        await Task.WhenAll(policyTask, ocrTask).WaitAsync(TimeSpan.FromSeconds(10));

        // After a final epoch reset, Visible and History must contain zero stale-epoch records.
        coordinator.ResetEpoch();
        long finalEpoch = coordinator.TimelineEpoch;
        Assert.Empty(coordinator.Visible);
        Assert.Empty(coordinator.History);
        Assert.All(coordinator.Messages, m => Assert.Equal(finalEpoch, m.TimelineEpoch));
    }

    [Fact]
    public async Task Win32CaptureDesktopConcurrentCaptureInvalidateAndDisposeLeaksZeroGdiHandles()
    {
        nint process = GetCurrentProcess();
        uint before = GetGuiResources(process, 0 /* GR_GDIOBJECTS */);

        var desktop = new Win32CaptureDesktop();
        var barrier = new ManualResetEventSlim(false);
        var workers = Enumerable.Range(0, 4).Select(id => Task.Run(() =>
        {
            barrier.Wait();
            byte[]? buf = null;
            for (int i = 0; i < 40; i++)
            {
                try
                {
                    var rect = (i + id) % 2 == 0 ? new PhysicalRect(0, 0, 16, 16) : new PhysicalRect(0, 0, 24, 12);
                    buf = desktop.CopyPixels(rect, buf, displayGeneration: i / 10);
                    if (i % 7 == 0) desktop.InvalidateSurface();
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
        })).ToArray();

        barrier.Set();
        await Task.Delay(15);
        desktop.Dispose();
        desktop.Dispose(); // Idempotent dispose
        await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Throws<ObjectDisposedException>(() => desktop.CopyPixels(new PhysicalRect(0, 0, 16, 16)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            using var fresh = new Win32CaptureDesktop();
            fresh.CopyPixels(new PhysicalRect(0, 0, 0, 16));
        });

        uint after = GetGuiResources(process, 0 /* GR_GDIOBJECTS */);
        Assert.True(after <= before + 4, $"GDI handles leaked under concurrency stress: {before} -> {after}.");
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("123")]
    [InlineData("\"scalar\"")]
    [InlineData("[\"集火辅助\"] {\"trailing\":true}")]
    [InlineData("{\"Version\":1,\"QuickCallouts\":[\"集火辅助\"],\"Version\":1}")]
    [InlineData("{\"Version\":1,\"QuickCallouts\":[\"line\u2028break\"]}")]
    [InlineData("{\"Version\":1,\"QuickCallouts\":[\"line\u2029break\"]}")]
    [InlineData("{\"Version\":1,\"QuickCallouts\":[null]}")]
    [InlineData("{\"Version\":1,\"QuickCallouts\":[\"\"]}")]
    public void QuickCalloutStoreRejectsAdversarialAndMalformedJsonPayloads(string payload)
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string file = Path.Combine(dir, "bad.json");
            File.WriteAllText(file, payload, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            Assert.ThrowsAny<Exception>(() => QuickCalloutStore.Import(file));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void QuickCalloutStoreHandlesEmptyArrayRejectsInvalidUtf8AndCapsSize()
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string emptyArr = Path.Combine(dir, "empty-array.json");
            File.WriteAllText(emptyArr, "[]");
            Assert.Empty(QuickCalloutStore.Import(emptyArr));

            string badUtf8 = Path.Combine(dir, "bad-utf8.json");
            File.WriteAllBytes(badUtf8, [0xEF, 0xBB, 0xBF, 0x5B, 0x22, 0xFF, 0xFE, 0x22, 0x5D]);
            Assert.Throws<JsonException>(() => QuickCalloutStore.Import(badUtf8));

            string huge = Path.Combine(dir, "huge.json");
            File.WriteAllBytes(huge, new byte[QuickCalloutStore.MaxImportBytes + 1]);
            Assert.Throws<InvalidDataException>(() => QuickCalloutStore.Import(huge));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task OneOcrPipeProtocolHandlesCorruptedTruncatedAndOversizedFramesSafely()
    {
        // 1. Truncated response header -> EndOfStreamException
        using (var truncatedHeader = new MemoryStream([1, 2, 3]))
            await Assert.ThrowsAsync<EndOfStreamException>(() => OneOcrPipeProtocol.ReadMatchingAsync(truncatedHeader, 1, default));

        // 2. Truncated response body -> EndOfStreamException
        byte[] bodyShort = new byte[14];
        BinaryPrimitives.WriteUInt32LittleEndian(bodyShort, 1);
        BinaryPrimitives.WriteInt32LittleEndian(bodyShort.AsSpan(4), 0);
        BinaryPrimitives.WriteInt32LittleEndian(bodyShort.AsSpan(8), 20);
        using (var truncatedBody = new MemoryStream(bodyShort))
            await Assert.ThrowsAsync<EndOfStreamException>(() => OneOcrPipeProtocol.ReadMatchingAsync(truncatedBody, 1, default));

        // 3. Negative or oversized response length -> InvalidDataException
        foreach (int badLen in new[] { -1, OneOcrPipeProtocol.MaxResponseBytes + 1 })
        {
            byte[] badHeader = new byte[12];
            BinaryPrimitives.WriteUInt32LittleEndian(badHeader, 1);
            BinaryPrimitives.WriteInt32LittleEndian(badHeader.AsSpan(4), 0);
            BinaryPrimitives.WriteInt32LittleEndian(badHeader.AsSpan(8), badLen);
            using var badStream = new MemoryStream(badHeader);
            await Assert.ThrowsAsync<InvalidDataException>(() => OneOcrPipeProtocol.ReadMatchingAsync(badStream, 1, default));
        }

        // 4. Stale ID frame is cleanly skipped before reading the matching ID frame.
        using (var multi = new MemoryStream())
        {
            await OneOcrPipeProtocol.WriteResponseAsync(multi, 7, 0, [new("stale", new(0, 0, 10, 10))], default);
            await OneOcrPipeProtocol.WriteResponseAsync(multi, 8, 0, [new("fresh", new(0, 0, 10, 10))], default);
            multi.Position = 0;
            var lines = await OneOcrPipeProtocol.ReadMatchingAsync(multi, 8, default);
            Assert.Equal("fresh", Assert.Single(lines).Text);
        }

        // 5. Response exceeding MaxResponseBytes gracefully falls back to status=1 "[]" (dropped frame, null return).
        using (var hugeOut = new MemoryStream())
        {
            var hugeText = new string('X', 4096);
            var hugeLines = Enumerable.Range(0, 600).Select(i => new OcrLine(hugeText, new(0, i, 100, i + 10))).ToArray();
            await OneOcrPipeProtocol.WriteResponseAsync(hugeOut, 42, 0, hugeLines, default);
            hugeOut.Position = 0;
            var dropped = await OneOcrPipeProtocol.ReadFrameAsync(hugeOut, 42, default);
            Assert.Null(dropped);
        }
    }

    [Fact]
    public async Task SessionHealthTrackerRemainsConsistentUnderConcurrentUpdates()
    {
        var tracker = new SessionHealthTracker();
        var tasks = Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            for (int i = 0; i < 100; i++)
            {
                tracker.RecordOcrFrame(20 + (worker * 10) + (i % 50));
                tracker.RecordLocalFastHit();
                tracker.RecordRemoteTranslated();
                if (i % 25 == 0) tracker.RecordQueueDropOrExpire();
                _ = tracker.Snapshot(workingSetMiB: 120, gdiHandles: 40, userHandles: 45);
            }
        })).ToArray();

        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));

        var final = tracker.Snapshot(workingSetMiB: 120, gdiHandles: 40, userHandles: 45);
        Assert.Equal(800, final.OcrFramesCompleted);
        Assert.Equal(800, final.LocalFastHits);
        Assert.Equal(800, final.RemoteTranslated);
        Assert.Equal(32, final.QueueExpiredOrDropped);
        Assert.InRange(final.OcrP95Ms, 20, 140);
    }

    [Fact]
    public void OcrImagePreprocessorExtremeGeometriesAndRoundingBoundaryMatchReference()
    {
        // Exhaustively verify IEEE-754 BitDecrement(n + 0.5) across [0, 254]: only n = 0 jumps when adding 0.5.
        for (int n = 0; n <= 254; n++)
        {
            double below = double.BitDecrement(n + 0.5);
            int expected = (int)Math.Round(below, MidpointRounding.AwayFromZero);
            int actual = below == 0.49999999999999994 ? 0 : (int)(below + 0.5);
            Assert.Equal(expected, actual);
        }

        (int Width, int Height, int ExtraStride, double Scale)[] cases =
        [
            (1, 1, 0, 1.5),
            (1, 1, 8, 2.0),
            (1, 120, 4, 1.5),
            (120, 1, 12, 2.0),
            (1100, 3, 16, 1.5), // Exercises > 1024 heap AxisSample fallback
            (19, 13, 8, 0.5),
            (7, 5, 0, 3.0)
        ];

        var rng = new Random(90633);
        foreach (var (w, h, extra, scale) in cases)
        {
            int stride = w * 4 + extra;
            byte[] src = new byte[stride * h];
            rng.NextBytes(src);
            var frame = new CaptureFrame(w, h, stride, src, 0, 1, 1);

            var avx = OcrImagePreprocessor.Resize(frame, scale);
            byte[] scalar = new byte[avx.BgraData.Length];
            OcrImagePreprocessor.ResizeScalar(frame.BgraData, frame.Width, frame.Height, frame.Stride,
                scalar, avx.Width, avx.Height, avx.Stride);

            Assert.Equal(scalar, avx.BgraData);
            for (int i = 3; i < avx.BgraData.Length; i += 4)
                Assert.Equal(255, avx.BgraData[i]);
        }
    }

    [Fact]
    public void WindowsOcrLineFusionEnclosureBoundariesDoNotOverPruneLegitimateRows()
    {
        // 1. Degenerate zero-size box never crashes or gets pruned against unrelated lines.
        var degenerate = new WindowsOcrLineFusion();
        degenerate.AddLanguage("en-US", 0, [new("a", new(10, 10, 10, 10))]);
        degenerate.AddLanguage("ja-JP", 1, [new("[Mercy]: heal please", new(0, 0, 200, 24))]);
        Assert.Equal(2, degenerate.Result().Count);

        // 2. Two non-overlapping columns on the same Y band survive cross-language fusion.
        var twoCol = new WindowsOcrLineFusion();
        twoCol.AddLanguage("en-US", 0, [new("[Ana]: nano ready", new(0, 10, 180, 34))]);
        twoCol.AddLanguage("ja-JP", 1, [new("[Genji]: ありがとう", new(220, 10, 420, 34))]);
        Assert.Equal(2, twoCol.Result().Count);

        // 3. Same-language nested fragment is NOT pruned by cross-language enclosure rule.
        var sameLang = new WindowsOcrLineFusion();
        sameLang.AddLanguage("ja-JP", 0, [
            new("[Tracer]: ありがとうみんな", new(0, 10, 240, 34)),
            new("ありがとう", new(60, 12, 120, 30))
        ]);
        Assert.Equal(2, sameLang.Result().Count);

        // 4. Separate cluster with only partial X overlap (< 85%) against a winning cross-language line is preserved.
        var partial = new WindowsOcrLineFusion();
        partial.AddLanguage("en-US", 0, [
            new("[Tr", new(0, 10, 60, 34)),
            new("extra tail", new(140, 12, 260, 32))
        ]);
        partial.AddLanguage("ja-JP", 1, [new("[Tracer]: ありがとうみんな", new(0, 10, 200, 34))]);
        Assert.Equal(2, partial.Result().Count);

        // 5. Separate cluster fully enclosed (>= 85%) by a stronger cross-language line IS pruned.
        var enclosed = new WindowsOcrLineFusion();
        enclosed.AddLanguage("en-US", 0, [
            new("[Tr", new(0, 10, 60, 34)),
            new("mid", new(80, 12, 130, 32))
        ]);
        enclosed.AddLanguage("ja-JP", 1, [new("[Tracer]: ありがとうみんな", new(0, 10, 200, 34))]);
        Assert.Equal("[Tracer]: ありがとうみんな", Assert.Single(enclosed.Result()).Text);
    }

    [Fact]
    public async Task AppRuntimeHostNotifySystemResumedSurvivesConcurrencyAndPostDispose()
    {
        string dir = Directory.CreateTempSubdirectory("ow-resume-").FullName;
        try
        {
            var host = new AppRuntimeHost(
                new ConfigStore(Path.Combine(dir, "cfg.json")),
                new GlossaryStore(Path.Combine(dir, "glossary.json")),
                TimeProvider.System,
                new StubGameLocator(),
                null, null, null,
                () => new PhysicalRect(0, 0, 1920, 1080));

            var workers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            {
                for (int i = 0; i < 50; i++) host.NotifySystemResumed();
            })).ToArray();

            await Task.Delay(5);
            host.Dispose();
            await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(5));

            // Post-dispose calls remain a safe no-op.
            host.NotifySystemResumed();
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    private sealed class StubGameLocator : IGameWindowLocator
    {
        public GameWindowInfo? Find() => null;
        public ForegroundState GetForegroundState(nint gameHwnd, nint replyHwnd) => ForegroundState.ExternalForeground;
    }

    private sealed class StaticOkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }

    [DllImport("kernel32.dll")] private static extern nint GetCurrentProcess();
    [DllImport("user32.dll")] private static extern uint GetGuiResources(nint hProcess, uint uiFlags);
}
