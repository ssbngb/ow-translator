using System.Diagnostics;
using System.IO.Pipes;
using OwTranslator.App.Runtime;
using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using OwTranslator.Core.Storage;
using OwTranslator.Core.Translation;
using OwTranslator.Ocr;
using OwTranslator.Ocr.Capture;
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
        await rig.Client.WaitForFaultRegistrationAsync();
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
        await rig.Client.WaitForFaultRegistrationAsync();
        Assert.Equal(OcrEngineState.OcrUnavailable, rig.Client.State);
        Assert.Equal(2, rig.Starts);
        Assert.Equal(marked, rig.Marked);
    }

    [Fact]
    public async Task RealHungWorkerExitsAfterEachCancellationAndAutoFallsBack()
    {
        string exe = Path.Combine(AppContext.BaseDirectory, "OwTranslator.Ocr.Smoke.exe");
        string signalName = @"Local\OWTranslator.Test." + Guid.NewGuid().ToString("N");
        using var readRequest = new EventWaitHandle(false, EventResetMode.AutoReset, signalName);
        int starts = 0, marked = 0;
        await using var client = new OneOcrWorkerClient(() =>
        {
            starts++;
            return new WorkerProcess(exe, signalName);
        }, () => marked++, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
        using var fallback = new Rig(Behavior.Success);
        await fallback.Client.StartAsync();
        var manager = new OcrRuntimeManager(client, fallback.Client);
        await client.StartAsync();
        for (int i = 0; i < 2; i++)
        {
            Assert.Equal(OcrEngineState.Ready, client.State);
            using var process = System.Diagnostics.Process.GetProcessById(client.WorkerProcessId!.Value);
            using var cancellation = new CancellationTokenSource();
            var reading = client.RecognizeAsync(Pixel, cancellationToken: cancellation.Token);
            Assert.True(await Task.Run(() => readRequest.WaitOne(TimeSpan.FromSeconds(3))));
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
            await client.StartAsync().WaitAsync(TimeSpan.FromSeconds(6));
        }
        Assert.Equal((2, 0), (starts, marked));
        Assert.Same(fallback.Client, manager.ActiveEngine);
        Assert.Single(await manager.RecognizeAsync(Pixel));
        await client.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task AsyncShutdownSettlesAndDisposesAProcessReturnedAfterCancellation()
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
        try
        {
            await stop.AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
        }
        finally { release.Set(); }
        await worker.WaitForExitAsync(default).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(worker.Disposed);
        Assert.Equal(OcrEngineState.OcrUnavailable, client.State);
    }

    [Fact]
    public async Task ClosingHostDuringRecheckSettlesCandidateAndPublishesLateRealJobExit()
    {
        string exe = Path.Combine(AppContext.BaseDirectory, "OwTranslator.Ocr.Smoke.exe");
        string barrier = @"Local\OWTranslator.Recheck." + Guid.NewGuid().ToString("N");
        using var connected = new EventWaitHandle(false, EventResetMode.ManualReset, barrier + ".connected");
        using var allowExit = new EventWaitHandle(false, EventResetMode.ManualReset, barrier + ".exit");
        using var finishDisposing = new ManualResetEventSlim();
        var enteringDispose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource<WorkerProcess>(TaskCreationOptions.RunContinuationsAsynchronously);
        int registrations = 0, unobservedWorkerFaults = 0;
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs args)
        {
            if (!args.Exception.Flatten().InnerExceptions.Any(error =>
                error.StackTrace?.Contains("OwTranslator.Ocr.OneOcr.", StringComparison.Ordinal) == true)) return;
            Interlocked.Increment(ref unobservedWorkerFaults);
            args.SetObserved();
        }
        var folder = Directory.CreateTempSubdirectory("ow-recheck-");
        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            using var host = new AppRuntimeHost(new ConfigStore(Path.Combine(folder.FullName, "config.json")),
                new GlossaryStore(Path.Combine(folder.FullName, "glossary.json")), TimeProvider.System,
                new GameWindowLocator(), null, null, null, () => new(0, 0, 100, 100),
                createWorker: recheck => new OneOcrWorkerClient(() =>
                {
                    Assert.True(recheck);
                    var process = new WorkerProcess(exe, "race:" + barrier);
                    started.SetResult(process);
                    return new DeferredJobClose(process, enteringDispose, finishDisposing);
                }, () => Interlocked.Increment(ref registrations),
                    TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1)));
            var detection = host.RedetectOneOcrAsync();
            var child = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var exit = child.WaitForExitAsync(default);
            try
            {
                Assert.True(await Task.Run(() => connected.WaitOne(TimeSpan.FromSeconds(5))));
                await Task.Run(host.Dispose).WaitAsync(TimeSpan.FromSeconds(3));
                await enteringDispose.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(exit.IsCompleted);
                Assert.False(detection.IsCompleted);
                Assert.False(host.OcrShutdown.IsCompleted);
                allowExit.Set();
                Assert.Equal(37, await exit.WaitAsync(TimeSpan.FromSeconds(5)));
            }
            finally
            {
                allowExit.Set();
                finishDisposing.Set();
            }
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => detection.WaitAsync(TimeSpan.FromSeconds(5)));
            await host.OcrShutdown.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(37, await child.WaitForExitAsync(default));
            Assert.Equal(0, Volatile.Read(ref registrations));
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Assert.Equal(0, Volatile.Read(ref unobservedWorkerFaults));
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task BlockedFingerprintPersistenceDoesNotHoldWorkerSlotOrShutdown()
    {
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        await using var client = new OneOcrWorkerClient(() => new TestWorker(Behavior.StartupCrash), () =>
        {
            writing.SetResult();
            if (!release.Wait(TimeSpan.FromSeconds(6))) throw new TimeoutException();
        }, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
        var start = client.StartAsync();
        try
        {
            await writing.Task.WaitAsync(TimeSpan.FromSeconds(4));
            await start.WaitAsync(TimeSpan.FromSeconds(2));
            await client.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(OcrEngineState.OcrUnavailable, client.State);
            Assert.False(client.WaitForFaultRegistrationAsync().IsCompleted);
        }
        finally { release.Set(); }
        await client.WaitForFaultRegistrationAsync();
    }

    private sealed class DeferredJobClose(WorkerProcess process, TaskCompletionSource enteringDispose,
        ManualResetEventSlim finishDisposing) : IWorkerProcess
    {
        public int? Id => process.Id;
        public Task<Stream> ConnectAsync(CancellationToken ct) => process.ConnectAsync(ct);
        public Task<int> WaitForExitAsync(CancellationToken ct) => process.WaitForExitAsync(ct);
        public void Dispose()
        {
            enteringDispose.TrySetResult();
            try
            {
                if (!finishDisposing.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            }
            finally { process.Dispose(); }
        }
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
        await rig.Client.WaitForFaultRegistrationAsync();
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
    public async Task ClosingJobTerminatesResidentChildAndPublishesExitCodeToAllWaiters()
    {
        string exe = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        using var guard = JobObjectGuard.Start(exe, "-NoProfile -NonInteractive -Command \"Start-Sleep -Seconds 30\"");
        using var observer = Process.GetProcessById(guard.ProcessId);
        var processHandle = observer.SafeHandle;
        Assert.False(observer.HasExited);
        var waiting = guard.WaitForExitAsync(default);
        guard.Dispose();
        await observer.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(GetExitCodeProcess(processHandle, out int expected));
        Assert.Equal(expected, await waiting.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(expected, await guard.WaitForExitAsync(default));
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool GetExitCodeProcess(Microsoft.Win32.SafeHandles.SafeProcessHandle process, out int code);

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
            exit.TrySetResult(0);
        }
    }

    [Fact]
    public async Task UnexpectedSetupFailureSelectsFallback()
    {
        using var rig = new Rig(Behavior.Success);
        await rig.Client.StartAsync();
        using var client = new OneOcrWorkerClient(() => throw new InvalidOperationException("private"),
            () => Assert.Fail(), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
        await client.StartAsync();
        Assert.Same(rig.Client, new OcrRuntimeManager(client, rig.Client).ActiveEngine);
        Assert.Equal(OcrEngineState.OcrUnavailable, client.State);
        Assert.DoesNotContain("private", client.LastFailure);
    }

    [Fact]
    public async Task LateSetupIsReapedBeforeRetry()
    {
        var clock = new ManualTimeProvider();
        var late = new TestWorker(Behavior.Success);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int starts = 0;
        using var client = new OneOcrWorkerClient(() =>
        {
            if (++starts == 1)
            {
                entered.SetResult();
                release.Wait(TimeSpan.FromSeconds(3));
                return late;
            }
            Assert.True(late.Disposed);
            return new TestWorker(Behavior.Success);
        }, () => Assert.Fail(), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1), clock);
        var startup = client.StartAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        clock.Advance(TimeSpan.FromSeconds(5));
        release.Set();
        await startup.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(2, starts);
        Assert.Equal(OcrEngineState.Ready, client.State);
    }

    [Fact]
    public async Task TwoRejectedFramesKeepLiveConnection()
    {
        int starts = 0, calls = 0, marks = 0;
        using var client = new OneOcrWorkerClient(() =>
        {
            starts++;
            return new RejectingWorker(() => ++calls);
        }, () => marks++, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
        for (int i = 0; i < 2; i++)
        {
            await Assert.ThrowsAsync<OcrFrameDroppedException>(() => client.RecognizeAsync(Pixel));
            Assert.Equal(OcrEngineState.Ready, client.State);
        }
        Assert.Equal("ok", Assert.Single(await client.RecognizeAsync(Pixel)).Text);
        Assert.Equal((1, 3, 0), (starts, calls, marks));
    }

    private sealed class RejectingWorker(Func<int> count) : IWorkerProcess
    {
        private readonly CancellationTokenSource stop = new();
        public int? Id => null;
        public Task<int> WaitForExitAsync(CancellationToken ct) => Task.FromResult(0);
        public async Task<Stream> ConnectAsync(CancellationToken ct)
        {
            string name = Guid.NewGuid().ToString("N");
            _ = OneOcrWorkerHost.ListenAsync(name, (_, _, _) =>
                count() <= 2 ? throw new OneOcrNativeStatusException(5) : [new("ok", new(0, 0, 1, 1))], stop.Token);
            var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, OneOcrWorkerHost.Options);
            await pipe.ConnectAsync(ct);
            return pipe;
        }
        public void Dispose() { stop.Cancel(); stop.Dispose(); }
    }
}
