using System.ComponentModel;
using System.Text.Json;
using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;

namespace OwTranslator.Ocr.OneOcr;

public sealed class OneOcrWorkerClient : IOcrEngine, IDisposable, IAsyncDisposable
{
    private readonly Func<CancellationToken, IWorkerProcess?> launch;
    private readonly Action<CancellationToken> markIncompatible;
    private readonly TimeSpan startupTimeout, frameTimeout;
    private readonly TimeProvider clock = TimeProvider.System;
    private static readonly TimeSpan ReconnectTimeout = TimeSpan.FromMilliseconds(500);
    private const int ForcedReplacementLimit = 2;
    private readonly SemaphoreSlim slot = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private volatile IWorkerProcess? worker;
    private Stream? pipe;
    private volatile OcrEngineState state = OcrEngineState.Recovering;
    private volatile bool needsStartup = true;
    private volatile string? lastFailure;
    private volatile Task faultRegistration = Task.CompletedTask;
    private uint requestId;
    private bool previousFault, crashInSequence;
    private int forcedReplacements, rejectedFrames;
    private const int RejectionLimit = 8;
    private Task abandonedLaunch = Task.CompletedTask;
    private int disposed;
    private readonly object disposeSync = new();
    private Task? disposal;

    public OneOcrWorkerClient(string appExe, OneOcrRuntimeLocator? locator = null, bool recheck = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appExe);
        locator ??= new();
        OneOcrRuntime? runtime = null;
        launch = ct =>
        {
            if (runtime == null)
            {
                var located = locator.Locate(ct);
                if (recheck) locator.ClearIncompatible(located.Fingerprint, ct);
                ct.ThrowIfCancellationRequested();
                runtime = located;
            }
            bool incompatible = locator.IsIncompatible(runtime.Fingerprint, ct);
            ct.ThrowIfCancellationRequested();
            return incompatible ? null : new WorkerProcess(appExe, runtime);
        };
        markIncompatible = ct => locator.MarkIncompatible(runtime!.Fingerprint, ct);
        startupTimeout = TimeSpan.FromSeconds(5);
        frameTimeout = TimeSpan.FromSeconds(1.5);
    }

    internal OneOcrWorkerClient(Func<IWorkerProcess?> launch, Action markIncompatible,
        TimeSpan startupTimeout, TimeSpan frameTimeout, TimeProvider? clock = null)
    {
        this.launch = _ => launch();
        this.markIncompatible = _ => markIncompatible();
        this.startupTimeout = startupTimeout;
        this.frameTimeout = frameTimeout;
        this.clock = clock ?? TimeProvider.System;
    }

    public OcrEngineState State => state;
    public bool NeedsStartup => needsStartup && disposed == 0;
    public int? WorkerProcessId => worker?.Id;
    public string? LastFailure => lastFailure;
    public Task WaitForFaultRegistrationAsync(CancellationToken ct = default) =>
        faultRegistration.WaitAsync(TimeSpan.FromSeconds(5), ct);

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await slot.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
            await EnsureStartedAsync(linked.Token).ConfigureAwait(false);
        }
        finally { slot.Release(); }
    }

    public Task<IReadOnlyList<OcrLine>> RecognizeAsync(CaptureFrame frame, double scaleOverride = 0,
        CancellationToken cancellationToken = default) => RecognizeFrameAsync(frame, scaleOverride, false, cancellationToken);

    public Task<IReadOnlyList<OcrLine>> RecognizeWithGeometryAsync(CaptureFrame frame, double scaleOverride,
        CancellationToken cancellationToken = default) => RecognizeFrameAsync(frame, scaleOverride, true, cancellationToken);

    private async Task<IReadOnlyList<OcrLine>> RecognizeFrameAsync(CaptureFrame frame, double scaleOverride,
        bool includeGeometry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(frame);
        float scale = OneOcrPipeProtocol.GetWireScale(frame.Width, frame.Height, scaleOverride);
        if (!await slot.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            throw new OcrFrameDroppedException("The worker already has an operation in flight.");
        bool releaseSlot = true;
        try
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
            await EnsureStartedAsync(linked.Token).ConfigureAwait(false);
            if (pipe is null) throw new OcrFrameDroppedException(lastFailure ?? "The worker is unavailable.");
            Stream connection = pipe;
            if (++requestId == 0) requestId++; // Zero belongs to the handshake.
            using var timer = new CancellationTokenSource(frameTimeout, clock);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(linked.Token, timer.Token);
            IReadOnlyList<OcrLine>? lines;
            try
            {
                using var abort = deadline.Token.Register(connection.Dispose);
                await OneOcrPipeProtocol.WriteRequestAsync(connection, requestId, frame, scale, deadline.Token, includeGeometry)
                    .ConfigureAwait(false);
                lines = await OneOcrPipeProtocol.ReadFrameAsync(connection, requestId, deadline.Token).ConfigureAwait(false);
                deadline.Token.ThrowIfCancellationRequested();
            }
            catch (Exception ex) when (IsConnectionFailure(ex))
            {
                DropPipe();
                bool timeout = deadline.IsCancellationRequested;
                int? exit = timeout ? null : await ObserveExitAsync(ex, deadline.Token).ConfigureAwait(false);
                if (linked.IsCancellationRequested)
                {
                    if (!lifetime.IsCancellationRequested)
                    {
                        state = OcrEngineState.Recovering;
                        releaseSlot = false;
                        _ = Task.Run(() => RecoverInSlotAsync(reconnect: true));
                    }
                    linked.Token.ThrowIfCancellationRequested();
                }
                lastFailure = timeout ? "OCR frame timed out." : DescribeFailure("OCR frame", ex, exit);
                string reason = lastFailure;
                if (RecordFault(IsNativeFailure(exit)))
                {
                    releaseSlot = false;
                    _ = Task.Run(() => RecoverInSlotAsync(reconnect: false));
                }
                else StopWorker();
                throw new OcrFrameDroppedException(reason);
            }
            if (lines is null)
            {
                lastFailure = "OCR frame rejected.";
                if (++rejectedFrames >= RejectionLimit)
                {
                    lastFailure = "Repeated OCR frame rejections.";
                    state = OcrEngineState.OcrUnavailable;
                    StopWorker();
                }
                else if (rejectedFrames > 2)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(100 * rejectedFrames), clock, linked.Token)
                        .ConfigureAwait(false);
                }
                throw new OcrFrameDroppedException(lastFailure);
            }
            rejectedFrames = 0;
            lastFailure = null;
            previousFault = crashInSequence = false;
            forcedReplacements = 0;
            return lines;
        }
        finally { if (releaseSlot) slot.Release(); }
    }

    // The dropped frame completes at its deadline. Recovery owns the same exclusive slot
    // until the replacement handshake settles, including during shutdown and explicit warm-up.
    private async Task RecoverInSlotAsync(bool reconnect)
    {
        try
        {
            if (reconnect) await ReconnectAfterCancellationAsync().ConfigureAwait(false);
            else
            {
                StopWorker();
                await EnsureStartedAsync(lifetime.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            lastFailure = $"Worker recovery failed ({ex.GetType().Name}).";
            StopWorker();
            state = OcrEngineState.OcrUnavailable;
        }
        finally { slot.Release(); }
    }

    private async Task EnsureStartedAsync(CancellationToken ct)
    {
        try { await StartAttemptsAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            StopWorker();
            needsStartup = true;
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            state = OcrEngineState.OcrUnavailable;
            lastFailure = "Worker setup failed.";
            StopWorker();
        }
    }

    private async Task StartAttemptsAsync(CancellationToken ct)
    {
        await abandonedLaunch.WaitAsync(startupTimeout, clock, ct).ConfigureAwait(false);
        while (pipe is null && state != OcrEngineState.OcrUnavailable)
        {
            needsStartup = false;
            state = OcrEngineState.Recovering;
            using var timer = new CancellationTokenSource(startupTimeout, clock);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
            CancellationToken startupToken = deadline.Token;
            var pendingLaunch = Task.Run(() => launch(startupToken), startupToken);
            try
            {
                worker = await pendingLaunch.WaitAsync(deadline.Token).ConfigureAwait(false);
                deadline.Token.ThrowIfCancellationRequested();
                if (worker is null)
                {
                    lastFailure = "The selected runtime fingerprint is marked incompatible.";
                    state = OcrEngineState.OcrUnavailable;
                    return;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                ObserveAbortedLaunch(pendingLaunch);
                StopWorker();
                needsStartup = true;
                throw;
            }
            catch (OperationCanceledException) when (timer.IsCancellationRequested)
            {
                ObserveAbortedLaunch(pendingLaunch);
                StopWorker();
                lastFailure = "OCR worker setup timed out.";
                if (!RecordFault(crash: false)) return;
                // Never race a late locator, copy or process creation against the retry.
                await abandonedLaunch.WaitAsync(startupTimeout, clock, ct).ConfigureAwait(false);
                continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception
                or JsonException or InvalidDataException or TimeoutException or System.Security.Cryptography.CryptographicException)
            {
                lastFailure = $"Worker setup failed ({ex.GetType().Name}).";
                StopWorker();
                state = OcrEngineState.OcrUnavailable;
                return;
            }

            try
            {
                pipe = await ConnectReadyAsync(deadline.Token).ConfigureAwait(false);
                lifetime.Token.ThrowIfCancellationRequested();
                state = OcrEngineState.Ready;
            }
            catch (Exception ex) when (IsConnectionFailure(ex) || ex is UnauthorizedAccessException)
            {
                bool timeout = deadline.IsCancellationRequested;
                int? exit = timeout ? null : await ObserveExitAsync(ex, deadline.Token).ConfigureAwait(false);
                StopWorker();
                if (ct.IsCancellationRequested)
                {
                    needsStartup = true;
                    ct.ThrowIfCancellationRequested();
                }
                lastFailure = timeout ? "OCR worker startup timed out." : DescribeFailure("OCR handshake", ex, exit);
                // Only the very first startup timeout receives a fresh five-second attempt.
                if (!RecordFault(IsNativeFailure(exit), terminal: !timeout)) return;
            }
        }
    }

    private void ObserveAbortedLaunch(Task<IWorkerProcess?> pending)
    {
        if (worker is null) abandonedLaunch = DisposeAbortedLaunchAsync(pending);
    }

    private static async Task DisposeAbortedLaunchAsync(Task<IWorkerProcess?> pending)
    {
        try { (await pending.ConfigureAwait(false))?.Dispose(); }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceInformation("Aborted OCR launch settled ({0}).", ex.GetType().Name);
        }
    }

    private async Task<int?> ObserveExitAsync(Exception error, CancellationToken ct)
    {
        if (error is WorkerExitedException exited) return exited.ExitCode;
        if (error is not IOException || worker is null) return null;
        // Pipe handles can close slightly before Windows signals the process handle.
        // Read the exit code before our own job kill could overwrite the evidence.
        using var drain = CancellationTokenSource.CreateLinkedTokenSource(ct);
        drain.CancelAfter(TimeSpan.FromMilliseconds(100));
        try { return await worker.WaitForExitAsync(drain.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (drain.IsCancellationRequested) { return null; }
        catch (Win32Exception) { return null; }
    }

    private static string DescribeFailure(string operation, Exception error, int? exit) =>
        exit is { } code ? $"{operation} failed (worker exit 0x{unchecked((uint)code):X8})."
            : $"{operation} failed ({error.GetType().Name}).";

    private static bool IsNativeFailure(int? exit)
    {
        if (exit is not { } code) return false;
        return unchecked((uint)code) is OneOcrWorkerHost.NativeFailureExit
            or 0x80000001 or 0x80000002 or 0xC0000005 or 0xC0000006 // Memory faults
            or 0xC000001D or >= 0xC000008C and <= 0xC0000096       // CPU exceptions
            or 0xC00000FD or 0xC0000374 or 0xC0000409 or 0xC0000602; // Stack, heap, and fail-fast
    }

    private async Task<Stream> ConnectReadyAsync(CancellationToken ct)
    {
        var connection = await worker!.ConnectAsync(ct).ConfigureAwait(false);
        try
        {
            using var abort = ct.Register(connection.Dispose);
            await OneOcrPipeProtocol.ReadMatchingAsync(connection, 0, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    private async Task ReconnectAfterCancellationAsync()
    {
        state = OcrEngineState.Recovering;
        using var timer = new CancellationTokenSource(ReconnectTimeout, clock);
        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, timer.Token);
        try
        {
            pipe = await ConnectReadyAsync(watchdog.Token).ConfigureAwait(false);
            lifetime.Token.ThrowIfCancellationRequested();
            state = OcrEngineState.Ready;
        }
        catch (Exception ex) when (IsConnectionFailure(ex) || ex is UnauthorizedAccessException)
        {
            bool hadWorker = worker != null;
            StopWorker();
            if (lifetime.IsCancellationRequested) return;
            if (hadWorker && ++forcedReplacements >= ForcedReplacementLimit)
            {
                lastFailure = "OCR worker repeatedly required forced recovery after cancellation.";
                state = OcrEngineState.OcrUnavailable;
                return;
            }
            await EnsureStartedAsync(lifetime.Token).ConfigureAwait(false);
        }
    }

    // A ready handshake alone cannot clear a crash. Only a matching successful frame does.
    private bool RecordFault(bool crash, bool terminal = false)
    {
        crashInSequence |= crash;
        if (previousFault || terminal)
        {
            if (crashInSequence)
                faultRegistration = Task.Run(PersistFingerprint);
            state = OcrEngineState.OcrUnavailable;
            return false;
        }
        previousFault = true;
        state = OcrEngineState.Recovering;
        return true;
    }

    private void PersistFingerprint()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { markIncompatible(budget.Token); }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceInformation("OCR fingerprint persistence failed ({0}).", ex.GetType().Name);
        }
    }

    private static bool IsConnectionFailure(Exception ex) =>
        ex is OperationCanceledException or ObjectDisposedException or IOException or InvalidDataException or JsonException or Win32Exception;

    private void DropPipe()
    {
        pipe?.Dispose();
        pipe = null;
    }

    private void StopWorker()
    {
        DropPipe();
        var old = worker;
        worker = null;
        old?.Dispose();
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public ValueTask DisposeAsync()
    {
        lock (disposeSync) return new(disposal ??= StopAsync());
    }

    private async Task StopAsync()
    {
        Interlocked.Exchange(ref disposed, 1);
        await lifetime.CancelAsync().ConfigureAwait(false);
        await slot.WaitAsync().ConfigureAwait(false);
        try
        {
            StopWorker();
            state = OcrEngineState.OcrUnavailable;
            lifetime.Dispose();
        }
        finally { slot.Release(); }
    }
}
