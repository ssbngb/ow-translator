using System.Diagnostics;
using System.IO.Pipes;
using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using OwTranslator.Ocr;
using OwTranslator.Ocr.OneOcr;
using OwTranslator.Ocr.RapidOcr;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class RapidOcrWorkerTests
{
    [Fact]
    public async Task PipeProtocolRoundTripPreservesTimestampsGenerationsLinesAndScanStats()
    {
        using var stream = new MemoryStream();
        var frame = new CaptureFrame(4, 2, 16, Enumerable.Range(0, 32).Select(i => (byte)i).ToArray(),
            capturedAtMs: 123456789L, captureGeneration: 42L, timelineEpoch: 7L);

        await RapidOcrPipeProtocol.WriteRequestAsync(stream, id: 9, frame, scale: 1.5f, CancellationToken.None);
        stream.Position = 0;
        var req = await RapidOcrPipeProtocol.ReadRequestAsync(stream, CancellationToken.None);
        Assert.Equal(9u, req.Id);
        Assert.Equal(1.5f, req.Scale);
        Assert.Equal(4, req.Frame.Width);
        Assert.Equal(2, req.Frame.Height);
        Assert.Equal(123456789L, req.Frame.CapturedAtMs);
        Assert.Equal(42L, req.Frame.CaptureGeneration);
        Assert.Equal(7L, req.Frame.TimelineEpoch);
        Assert.Equal(frame.BgraData, req.Frame.BgraData);

        stream.SetLength(0);
        var stats = new ExternalOcrScanStats("detected", Boxes: 12, Reused: 10, Korean: 1);
        OcrLine[] lines = [new("[Kim]: ㄲㅂ", new(10, 20, 120, 40))];
        await RapidOcrPipeProtocol.WriteResponseAsync(stream, id: 9, status: 0, lines, stats, CancellationToken.None);
        stream.Position = 0;
        var resp = await RapidOcrPipeProtocol.ReadResponseAsync(stream, id: 9, CancellationToken.None);
        Assert.NotNull(resp);
        Assert.Single(resp!.Lines);
        Assert.Equal("[Kim]: ㄲㅂ", resp.Lines[0].Text);
        Assert.Equal(stats, resp.Stats);
    }

    private sealed class FakePipeWorker(Func<Stream, CancellationToken, Task> serverLoop) : IWorkerProcess
    {
        private readonly string pipeName = "OWTranslator-rapidocr-test-" + Guid.NewGuid().ToString("N");
        private readonly CancellationTokenSource cts = new();
        private readonly TaskCompletionSource<int> exitTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task? serverTask;
        public int? Id => 9999;

        public async Task<Stream> ConnectAsync(CancellationToken ct)
        {
            serverTask = Task.Run(async () =>
            {
                try
                {
                    using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                        PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync(cts.Token).ConfigureAwait(false);
                    await serverLoop(server, cts.Token).ConfigureAwait(false);
                }
                catch { }
                finally { exitTcs.TrySetResult(RapidOcrWorkerHost.NativeFailureExit); }
            });
            var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
            await client.ConnectAsync(ct).ConfigureAwait(false);
            return client;
        }

        public Task<int> WaitForExitAsync(CancellationToken ct) => exitTcs.Task.WaitAsync(ct);

        public void Dispose()
        {
            cts.Cancel();
            exitTcs.TrySetResult(0);
            cts.Dispose();
        }
    }

    [Fact]
    public async Task WorkerClientExposesThrottledCadenceAndRecoversOnceAfterCrash()
    {
        int launches = 0;
        await using var client = new RapidOcrWorkerClient(
            launch: () =>
            {
                int attempt = ++launches;
                return new FakePipeWorker(async (server, ct) =>
                {
                    await RapidOcrPipeProtocol.WriteResponseAsync(server, 0, 0, [], null, ct);
                    while (!ct.IsCancellationRequested)
                    {
                        var req = await RapidOcrPipeProtocol.ReadRequestAsync(server, ct);
                        if (attempt == 1 && req.Frame.CapturedAtMs == 2000)
                        {
                            // Simulate crash on second frame of first worker.
                            return;
                        }
                        var stats = new ExternalOcrScanStats("detected", 1, 0, 0);
                        await RapidOcrPipeProtocol.WriteResponseAsync(server, req.Id, 0,
                            [new($"[Kim]: ok-{attempt}", new(0, 0, 60, 20))], stats, ct);
                    }
                });
            },
            startupTimeout: TimeSpan.FromSeconds(5),
            frameTimeout: TimeSpan.FromSeconds(2));

        Assert.Equal(500, client.BurstIntervalMs);
        Assert.Equal(1000, client.SteadyIntervalMs);

        await client.StartAsync();
        Assert.Equal(OcrEngineState.Ready, client.State);

        var f1 = new CaptureFrame(2, 2, 8, new byte[16], 1000, 1, 1);
        var r1 = await client.RecognizeAsync(f1, 1.5);
        Assert.Equal("[Kim]: ok-1", Assert.Single(r1).Text);
        Assert.Equal("detected", client.LastScan?.Path);

        // Second frame triggers simulated crash -> throws OcrFrameDroppedException and recovers in background.
        var f2 = new CaptureFrame(2, 2, 8, new byte[16], 2000, 1, 1);
        await Assert.ThrowsAsync<OcrFrameDroppedException>(() => client.RecognizeAsync(f2, 1.5));

        // Wait briefly for single auto-recovery to bring replacement worker online.
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (client.State != OcrEngineState.Ready && DateTime.UtcNow < deadline)
            await Task.Delay(25);
        Assert.Equal(OcrEngineState.Ready, client.State);
        Assert.Equal(2, launches);

        var f3 = new CaptureFrame(2, 2, 8, new byte[16], 3000, 1, 1);
        var r3 = await client.RecognizeAsync(f3, 1.5);
        Assert.Equal("[Kim]: ok-2", Assert.Single(r3).Text);
    }

    [Fact]
    public async Task RapidWorkerSelfTestArgumentExitsZero()
    {
        string appExe = Path.Combine(AppContext.BaseDirectory, "OwTranslator.App.exe");
        Assert.True(File.Exists(appExe), $"Missing {appExe}");
        var start = new ProcessStartInfo(appExe, "--rapidocr-worker --self-test")
        {
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var proc = Process.Start(start)!;
        await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, proc.ExitCode);
    }

    private sealed class StubEngine(OcrEngineState state) : IOcrEngine
    {
        public OcrEngineState State { get; set; } = state;
        public Task<IReadOnlyList<OcrLine>> RecognizeAsync(CaptureFrame frame, double scaleOverride = 0,
            CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<OcrLine>>([]);
    }

    [Fact]
    public void AutoModePrefersOneOcrThenRapidOcrPackThenWindowsOcrAndSupportsHotSwap()
    {
        var oneOcr = new StubEngine(OcrEngineState.Ready);
        var winOcr = new StubEngine(OcrEngineState.Ready);
        var rapid = new StubEngine(OcrEngineState.OcrUnavailable);
        var manager = new OcrRuntimeManager(oneOcr, winOcr, OcrEngineMode.Auto, rapid);

        // Win11: OneOCR wins.
        Assert.Same(oneOcr, manager.ActiveEngine);

        // Win10 without pack: falls back to Windows OCR.
        oneOcr.State = OcrEngineState.OcrUnavailable;
        Assert.Same(winOcr, manager.ActiveEngine);

        // Win10 after pack install (hot-swap): automatically upgrades to RapidOCR.
        var installedRapid = new StubEngine(OcrEngineState.Recovering);
        manager.ReplaceRapidOcr(installedRapid);
        Assert.Same(installedRapid, manager.ActiveEngine);

        // If RapidOCR becomes unavailable or uninstalled, falls back to Windows OCR cleanly.
        installedRapid.State = OcrEngineState.OcrUnavailable;
        Assert.Same(winOcr, manager.ActiveEngine);
        manager.ReplaceRapidOcr(null);
        Assert.Same(winOcr, manager.ActiveEngine);
    }
}
