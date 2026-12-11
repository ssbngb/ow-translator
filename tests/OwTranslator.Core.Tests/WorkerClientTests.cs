using System.Diagnostics;
using System.IO.Pipes;
using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using OwTranslator.Ocr;
using OwTranslator.Ocr.OneOcr;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class WorkerClientTests
{
    private static readonly CaptureFrame Pixel = new(1, 1, 4, new byte[4], 0, 0, 0);
    public enum Behavior
    {
        Success, StartupTimeout, StartupCrash, StartupDisconnect, StartupCrashAfterConnect,
        FrameTimeout, FrameCrash, FrameDisconnect, TransportExit, PartialRequest, PartialResponse
    }

    [Theory]
    [InlineData(Behavior.StartupCrash, Behavior.Success, true, 1)]
    [InlineData(Behavior.StartupTimeout, Behavior.StartupCrash, true, 2)]
    [InlineData(Behavior.StartupTimeout, Behavior.StartupTimeout, false, 2)]
    [InlineData(Behavior.StartupDisconnect, Behavior.Success, false, 1)]
    [InlineData(Behavior.StartupCrashAfterConnect, Behavior.Success, true, 1)]
    public async Task StartupSettlesWithinRetryBudget(Behavior first, Behavior second, bool marked, int count)
    {
        using var rig = new Rig(first, second);
        await rig.Client.StartAsync();
        Assert.Equal(OcrEngineState.OcrUnavailable, rig.Client.State);
        Assert.Equal(count, rig.Starts);
        Assert.Equal(marked, rig.Marked);
    }

    [Theory]
    [InlineData(Behavior.FrameTimeout, Behavior.FrameTimeout, false)]
    [InlineData(Behavior.FrameCrash, Behavior.FrameTimeout, true)]
    [InlineData(Behavior.FrameTimeout, Behavior.FrameCrash, true)]
    [InlineData(Behavior.FrameCrash, Behavior.FrameCrash, true)]
    [InlineData(Behavior.FrameCrash, Behavior.StartupTimeout, true)]
    [InlineData(Behavior.FrameCrash, Behavior.StartupCrash, true)]
    [InlineData(Behavior.FrameTimeout, Behavior.StartupCrash, true)]
    [InlineData(Behavior.FrameTimeout, Behavior.StartupTimeout, false)]
    [InlineData(Behavior.FrameDisconnect, Behavior.FrameDisconnect, false)]
    [InlineData(Behavior.FrameDisconnect, Behavior.TransportExit, false)]
    [InlineData(Behavior.FrameDisconnect, Behavior.FrameCrash, true)]
    public async Task SecondFaultUsesBothCausesAcrossRestart(Behavior first, Behavior second, bool marked)
    {
        using var rig = new Rig(first, second);
        await Assert.ThrowsAsync<OcrFrameDroppedException>(() => rig.Client.RecognizeAsync(Pixel));
        await rig.Client.StartAsync();
        await Assert.ThrowsAsync<OcrFrameDroppedException>(() => rig.Client.RecognizeAsync(Pixel));
        await rig.Client.StartAsync();
        Assert.Equal(OcrEngineState.OcrUnavailable, rig.Client.State);
        Assert.Equal(2, rig.Starts);
        Assert.Equal(marked, rig.Marked);
    }

    [Fact]
    public async Task AsyncShutdownWaitsForAnInProgressLaunchWithoutBlockingCaller()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var worker = new TestWorker(Behavior.Success);
        await using var client = new OneOcrWorkerClient(() =>
        {
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            return worker;
        }, () => { }, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1));
        var start = client.StartAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stop = client.DisposeAsync();
        try { Assert.False(stop.IsCompleted); }
        finally { release.Set(); }
        await stop;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
        Assert.True(worker.Disposed);
        Assert.Equal(OcrEngineState.OcrUnavailable, client.State);
    }

    [Fact]
    public async Task ActualChildExitingBeforeHandshakeSettlesAndAutoSelectsFallback()
    {
        // whoami rejects the worker command line and exits without creating a pipe.
        string exe = Path.Combine(Environment.SystemDirectory, "whoami.exe");
        var runtime = new OneOcrRuntime(Path.GetTempPath(), "test", "test");
        bool marked = false;
        await using var client = new OneOcrWorkerClient(() => new WorkerProcess(exe, runtime), () => marked = true,
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1));
        using var fallback = new Rig(Behavior.Success);
        await fallback.Client.StartAsync();
        var manager = new OcrRuntimeManager(client, fallback.Client);
        Assert.True(client.NeedsStartup);
        Assert.Equal(OcrEngineState.Recovering, client.State);
        await client.StartAsync();
        Assert.False(client.NeedsStartup);
        Assert.Equal(OcrEngineState.OcrUnavailable, client.State);
        Assert.Contains("worker exit", client.LastFailure);
        Assert.False(marked);
        Assert.Same(fallback.Client, manager.ActiveEngine);
        Assert.Single(await manager.RecognizeAsync(Pixel));
    }

    [Fact]
    public async Task UnsupportedWireScalesCannotDispatchOrQuarantineRuntime()
    {
        using var rig = new Rig(Behavior.Success);
        foreach (double invalid in new[] { double.Epsilon, 0.1, 50_000d, 1e10, double.NaN, -1d })
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => rig.Client.RecognizeAsync(Pixel, invalid));
        Assert.Equal(0, rig.Starts);
        Assert.False(rig.Marked);
        Assert.Single(await rig.Client.RecognizeAsync(Pixel));
    }

    [Fact]
    public async Task FirstStartupTimeoutCanRecoverAndRecognize()
    {
        using var rig = new Rig(Behavior.StartupTimeout, Behavior.Success);
        Assert.Single(await rig.Client.RecognizeAsync(Pixel));
        Assert.Equal(2, rig.Starts);
        Assert.Equal(OcrEngineState.Ready, rig.Client.State);
        Assert.False(rig.Marked);
    }

    [Theory]
    [InlineData(Behavior.FrameCrash, true)]
    [InlineData(Behavior.FrameTimeout, false)]
    public async Task RetryHandshakeAloneDoesNotClearFirstStartupTimeout(Behavior retry, bool marked)
    {
        using var rig = new Rig(Behavior.StartupTimeout, retry);
        await Assert.ThrowsAsync<OcrFrameDroppedException>(() => rig.Client.RecognizeAsync(Pixel));
        Assert.Equal(2, rig.Starts);
        Assert.Equal(OcrEngineState.OcrUnavailable, rig.Client.State);
        Assert.Equal(marked, rig.Marked);
    }

    [Fact]
    public async Task FirstSuccessfulFrameAfterRecoveryClearsPreviousCrash()
    {
        using var rig = new Rig(Behavior.FrameCrash, Behavior.Success, Behavior.FrameTimeout);
        await Assert.ThrowsAsync<OcrFrameDroppedException>(() => rig.Client.RecognizeAsync(Pixel));
        await rig.Client.StartAsync();
        Assert.Single(await rig.Client.RecognizeAsync(Pixel));
        rig.Workers[1].Behavior = Behavior.FrameTimeout;
        await Assert.ThrowsAsync<OcrFrameDroppedException>(() => rig.Client.RecognizeAsync(Pixel));
        await rig.Client.StartAsync();
        Assert.Equal(OcrEngineState.Ready, rig.Client.State);
        await Assert.ThrowsAsync<OcrFrameDroppedException>(() => rig.Client.RecognizeAsync(Pixel));
        Assert.Equal(OcrEngineState.OcrUnavailable, rig.Client.State);
        Assert.False(rig.Marked);
    }

    [Fact]
    public async Task FailedFrameCompletesWhileRestartHandshakeIsStillPending()
    {
        using var rig = new Rig(Behavior.FrameCrash, Behavior.StartupTimeout);
        var dropped = rig.Client.RecognizeAsync(Pixel);
        await Assert.ThrowsAsync<OcrFrameDroppedException>(() => dropped);
        Assert.Equal(OcrEngineState.Recovering, rig.Client.State);
        await rig.Client.StartAsync();
        Assert.Equal(OcrEngineState.OcrUnavailable, rig.Client.State);
    }

    [Theory]
    [InlineData(Behavior.PartialRequest, false)]
    [InlineData(Behavior.PartialResponse, false)]
    [InlineData(Behavior.PartialResponse, true)]
    public async Task CancellationDropsPartialStreamAndWatchdogReplacesHungWorker(Behavior partial, bool hung)
    {
        var clock = new ManualTimeProvider();
        using var rig = new Rig(clock, partial, Behavior.FrameCrash, Behavior.Success);
        await rig.Client.StartAsync();
        var old = rig.Workers[0];
        old.StallReconnect = hung;
        using var cancel = new CancellationTokenSource();
        var large = new CaptureFrame(1024, 512, 4096, new byte[4096 * 512], 0, 0, 0);
        var call = rig.Client.RecognizeAsync(large, cancellationToken: cancel.Token);
        await old.Partial.Task.WaitAsync(TimeSpan.FromSeconds(3));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        if (hung)
        {
            await old.ReconnectAttempt.Task.WaitAsync(TimeSpan.FromSeconds(3));
            clock.Advance(TimeSpan.FromMilliseconds(499));
            Assert.False(old.Disposed);
            Assert.Equal(1, rig.Starts);
            clock.Advance(TimeSpan.FromMilliseconds(1));
        }
        await rig.Client.StartAsync();
        Assert.Equal(hung ? 2 : 1, rig.Starts);
        Assert.Equal(hung, old.Disposed);
        Assert.Equal(OcrEngineState.Ready, rig.Client.State);
        rig.Workers[^1].Behavior = Behavior.FrameCrash;
        await Assert.ThrowsAsync<OcrFrameDroppedException>(() => rig.Client.RecognizeAsync(Pixel));
        await rig.Client.StartAsync();
        Assert.Equal(OcrEngineState.Ready, rig.Client.State);
        Assert.False(rig.Marked);
    }

    [Fact]
    public void ClosingJobTerminatesResidentChild()
    {
        string exe = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var guard = JobObjectGuard.Start(exe, "-NoProfile -NonInteractive -Command \"Start-Sleep -Seconds 30\"");
        using var observer = Process.GetProcessById(guard.ProcessId);
        Assert.False(observer.HasExited);
        guard.Dispose();
        Assert.True(observer.WaitForExit(3000));
    }

    private sealed class Rig : IDisposable
    {
        public readonly List<TestWorker> Workers = [];
        public OneOcrWorkerClient Client { get; }
        public int Starts => Workers.Count;
        public bool Marked { get; private set; }

        public Rig(params Behavior[] script) : this(TimeProvider.System, script) { }

        public Rig(TimeProvider clock, params Behavior[] script)
        {
            Client = new OneOcrWorkerClient(() =>
            {
                var worker = new TestWorker(script[Starts]);
                Workers.Add(worker);
                return worker;
            }, () => Marked = true, TimeSpan.FromMilliseconds(450),
                TimeSpan.FromMilliseconds(350), clock);
        }
        public void Dispose() => Client.Dispose();
    }

    private sealed class TestWorker(Behavior behavior) : IWorkerProcess
    {
        private int connections;
        private readonly CancellationTokenSource stop = new();
        public Behavior Behavior = behavior;
        public bool Disposed, StallReconnect;
        public TaskCompletionSource ReconnectAttempt = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int? Id => null;
        public TaskCompletionSource Partial = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<int> exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<int> WaitForExitAsync(CancellationToken ct) => exit.Task.WaitAsync(ct);

        private async Task ExitAfterPipeClosesAsync(int code)
        {
            await Task.Delay(15);
            exit.TrySetResult(code);
        }

        public async Task<Stream> ConnectAsync(CancellationToken ct)
        {
            if (Behavior == Behavior.StartupCrash)
                throw new WorkerExitedException(OneOcrWorkerHost.NativeFailureExit);
            if (Behavior == Behavior.StartupTimeout || (++connections > 1 && StallReconnect))
            {
                ReconnectAttempt.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
            string name = Guid.NewGuid().ToString("N");
            var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous, 4096, 4096);
            _ = ServeAsync(server, firstConnection: connections == 1, stop.Token);
            var client = new NamedPipeClientStream(".", name, PipeDirection.InOut,
                PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
            await client.ConnectAsync(ct);
            return client;
        }

        private async Task ServeAsync(NamedPipeServerStream server, bool firstConnection, CancellationToken ct)
        {
            using (server)
            try
            {
                await server.WaitForConnectionAsync(ct);
                if (Behavior == Behavior.StartupDisconnect) return;
                if (Behavior == Behavior.StartupCrashAfterConnect)
                {
                    _ = ExitAfterPipeClosesAsync(OneOcrWorkerHost.NativeFailureExit);
                    return;
                }
                await OneOcrPipeProtocol.WriteResponseAsync(server, 0, 0, [], ct);
                while (true)
                {
                    if (firstConnection && Behavior == Behavior.PartialRequest)
                    {
                        await server.ReadExactlyAsync(new byte[36], ct);
                        Partial.TrySetResult();
                        await Task.Delay(Timeout.Infinite, ct);
                    }
                    var req = await OneOcrPipeProtocol.ReadRequestAsync(server, ct);
                    switch (Behavior)
                    {
                        case Behavior.FrameTimeout:
                            await Task.Delay(Timeout.Infinite, ct);
                            break;
                        case Behavior.FrameCrash:
                            _ = ExitAfterPipeClosesAsync(unchecked((int)0xc0000005));
                            return;
                        case Behavior.FrameDisconnect:
                            return;
                        case Behavior.TransportExit:
                            _ = ExitAfterPipeClosesAsync(OneOcrWorkerHost.TransportFailureExit);
                            return;
                        case Behavior.PartialResponse:
                            await server.WriteAsync(new byte[6], ct);
                            Partial.TrySetResult();
                            await Task.Delay(Timeout.Infinite, ct);
                            break;
                        default:
                            await OneOcrPipeProtocol.WriteResponseAsync(server, req.Id, 0, [new("ok", new(0, 0, 1, 1))], ct);
                            break;
                    }
                }
            }
            catch (IOException) { }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }

        public void Dispose()
        {
            Disposed = true;
            stop.Cancel();
            stop.Dispose();
        }
    }
}
