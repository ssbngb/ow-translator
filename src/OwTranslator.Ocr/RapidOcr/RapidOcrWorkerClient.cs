using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using OwTranslator.Ocr.OneOcr;

namespace OwTranslator.Ocr.RapidOcr;

public sealed class RapidOcrWorkerClient : IOcrEngine, IPatrolCadenceProvider, IScanStatsProvider, IDisposable, IAsyncDisposable
{
    private const int ForcedReplacementLimit = 2;
    private const int RejectionLimit = 8;
    private static readonly TimeSpan ReconnectTimeout = TimeSpan.FromMilliseconds(500);

    private readonly Func<CancellationToken, IWorkerProcess?> launch;
    private readonly TimeSpan startupTimeout, frameTimeout;
    private readonly TimeProvider clock;
    private readonly SemaphoreSlim slot = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly object disposeSync = new();

    private volatile IWorkerProcess? worker;
    private Stream? pipe;
    private volatile OcrEngineState state;
    private volatile bool needsStartup;
    private volatile string? lastFailure;
    private ExternalOcrScanStats? lastScan;
    private uint requestId;
    private bool previousFault;
    private int forcedReplacements, rejectedFrames;
    private int disposed;
    private Task? disposal;

    public RapidOcrWorkerClient(string appExe, string? packDirectory = null, bool verifyPinnedModelHashes = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appExe);
        string dir = packDirectory ?? RapidOcrPackManifest.DefaultPackDirectory;
        var initial = RapidOcrPackValidator.ValidateInstalledPack(dir, verifyPinnedModelHashes);
        if (initial.IsInstalled)
        {
            state = OcrEngineState.Recovering;
            needsStartup = true;
        }
        else
        {
            state = OcrEngineState.OcrUnavailable;
            needsStartup = false;
            lastFailure = initial.Detail;
        }

        launch = ct =>
        {
            var check = RapidOcrPackValidator.ValidateInstalledPack(dir, verifyPinnedModelHashes);
            ct.ThrowIfCancellationRequested();
            if (!check.IsInstalled)
            {
                lastFailure = check.Detail;
                return null;
            }
            return new RapidWorkerProcess(appExe, dir);
        };
        startupTimeout = TimeSpan.FromSeconds(12);
        frameTimeout = TimeSpan.FromSeconds(3.5);
        clock = TimeProvider.System;
    }

    internal RapidOcrWorkerClient(Func<IWorkerProcess?> launch, TimeSpan startupTimeout, TimeSpan frameTimeout,
        TimeProvider? clock = null)
    {
        this.launch = _ => launch();
        this.startupTimeout = startupTimeout;
        this.frameTimeout = frameTimeout;
        this.clock = clock ?? TimeProvider.System;
        state = OcrEngineState.Recovering;
        needsStartup = true;
    }

    public OcrEngineState State => state;
    public bool NeedsStartup => needsStartup && disposed == 0;
    public int? WorkerProcessId => worker?.Id;
    public string? LastFailure => lastFailure;
    public ExternalOcrScanStats? LastScan => lastScan;
    public int BurstIntervalMs => 500;
    public int SteadyIntervalMs => 1000;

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

    public async Task<IReadOnlyList<OcrLine>> RecognizeAsync(CaptureFrame frame, double scaleOverride = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(frame);
        float scale = RapidOcrPipeProtocol.GetWireScale(frame.Width, frame.Height, scaleOverride);
        if (!await slot.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            throw new OcrFrameDroppedException("RapidOCR worker already has an operation in flight.");
        bool releaseSlot = true;
        try
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
            await EnsureStartedAsync(linked.Token).ConfigureAwait(false);
            if (pipe is null) throw new OcrFrameDroppedException(lastFailure ?? "增强 OCR 扩展包不可用。");
            Stream connection = pipe;
            if (++requestId == 0) requestId++;
            using var timer = new CancellationTokenSource(frameTimeout, clock);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(linked.Token, timer.Token);
            RapidOcrPipeProtocol.ResponsePayload? response;
            try
            {
                using var abort = deadline.Token.Register(connection.Dispose);
                await RapidOcrPipeProtocol.WriteRequestAsync(connection, requestId, frame, scale, deadline.Token)
                    .ConfigureAwait(false);
                response = await RapidOcrPipeProtocol.ReadResponseAsync(connection, requestId, deadline.Token)
                    .ConfigureAwait(false);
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
                lastFailure = timeout ? "增强 OCR 识别超时。" : DescribeFailure("增强 OCR 识别", ex, exit);
                string reason = lastFailure;
                if (RecordFault())
                {
                    releaseSlot = false;
                    _ = Task.Run(() => RecoverInSlotAsync(reconnect: false));
                }
                else StopWorker();
                throw new OcrFrameDroppedException(reason);
            }

            if (response is null)
            {
                lastFailure = "增强 OCR 拒绝本帧。";
                if (++rejectedFrames >= RejectionLimit)
                {
                    lastFailure = "增强 OCR 连续拒绝多帧，已自动降级。";
                    state = OcrEngineState.OcrUnavailable;
                    StopWorker();
                }
                throw new OcrFrameDroppedException(lastFailure);
            }

            rejectedFrames = 0;
            lastFailure = null;
            previousFault = false;
            forcedReplacements = 0;
            lastScan = response.Stats;
            return response.Lines;
        }
        finally { if (releaseSlot) slot.Release(); }
    }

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
            lastFailure = $"增强 OCR 恢复失败（{ex.GetType().Name}）。";
            StopWorker();
            state = OcrEngineState.OcrUnavailable;
        }
        finally { slot.Release(); }
    }

    private async Task EnsureStartedAsync(CancellationToken ct)
    {
        if (state == OcrEngineState.OcrUnavailable) return;
        while (pipe is null && state != OcrEngineState.OcrUnavailable)
        {
            needsStartup = false;
            state = OcrEngineState.Recovering;
            using var timer = new CancellationTokenSource(startupTimeout, clock);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
            try
            {
                worker = await Task.Run(() => launch(deadline.Token), deadline.Token)
                    .WaitAsync(deadline.Token).ConfigureAwait(false);
                if (worker is null)
                {
                    state = OcrEngineState.OcrUnavailable;
                    return;
                }
                pipe = await ConnectReadyAsync(deadline.Token).ConfigureAwait(false);
                lifetime.Token.ThrowIfCancellationRequested();
                state = OcrEngineState.Ready;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                StopWorker();
                needsStartup = true;
                throw;
            }
            catch (Exception ex) when (IsConnectionFailure(ex) || ex is UnauthorizedAccessException or Win32Exception)
            {
                bool timeout = deadline.IsCancellationRequested;
                int? exit = timeout ? null : await ObserveExitAsync(ex, deadline.Token).ConfigureAwait(false);
                StopWorker();
                lastFailure = timeout ? "增强 OCR 进程启动超时。" : DescribeFailure("增强 OCR 启动", ex, exit);
                if (!RecordFault(terminal: !timeout)) return;
            }
        }
    }

    private async Task<Stream> ConnectReadyAsync(CancellationToken ct)
    {
        var connection = await worker!.ConnectAsync(ct).ConfigureAwait(false);
        try
        {
            using var abort = ct.Register(connection.Dispose);
            _ = await RapidOcrPipeProtocol.ReadResponseAsync(connection, 0, ct).ConfigureAwait(false)
                ?? throw new InvalidDataException("RapidOCR worker handshake failed.");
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
                lastFailure = "增强 OCR 多次取消后无法重连，已自动降级。";
                state = OcrEngineState.OcrUnavailable;
                return;
            }
            await EnsureStartedAsync(lifetime.Token).ConfigureAwait(false);
        }
    }

    private bool RecordFault(bool terminal = false)
    {
        if (previousFault || terminal)
        {
            state = OcrEngineState.OcrUnavailable;
            return false;
        }
        previousFault = true;
        state = OcrEngineState.Recovering;
        return true;
    }

    private async Task<int?> ObserveExitAsync(Exception error, CancellationToken ct)
    {
        if (error is WorkerExitedException exited) return exited.ExitCode;
        if (error is not IOException || worker is null) return null;
        using var drain = CancellationTokenSource.CreateLinkedTokenSource(ct);
        drain.CancelAfter(TimeSpan.FromMilliseconds(100));
        try { return await worker.WaitForExitAsync(drain.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (drain.IsCancellationRequested) { return null; }
        catch (Win32Exception) { return null; }
    }

    private static string DescribeFailure(string op, Exception error, int? exit) =>
        exit is { } code ? $"{op}失败（子进程退出 0x{unchecked((uint)code):X8}）。"
            : $"{op}失败（{error.GetType().Name}）。";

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
        IWorkerProcess? oldWorker;
        try
        {
            DropPipe();
            oldWorker = worker;
            worker = null;
            oldWorker?.Dispose();
            state = OcrEngineState.OcrUnavailable;
            lifetime.Dispose();
        }
        finally { slot.Release(); }

        if (oldWorker != null)
        {
            using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await oldWorker.WaitForExitAsync(waitCts.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is OperationCanceledException or Win32Exception or ObjectDisposedException) { }
        }
    }

    private sealed class RapidWorkerProcess : IWorkerProcess
    {
        private readonly string pipeName = RapidOcrWorkerHost.PipePrefix + Guid.NewGuid().ToString("N");
        private readonly JobObjectGuard guard;
        public int? Id { get; }

        internal RapidWorkerProcess(string exe, string packDirectory)
        {
            string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(packDirectory));
            guard = JobObjectGuard.Start(exe, $"--rapidocr-worker {pipeName} {encoded}");
            Id = guard.ProcessId;
        }

        public async Task<Stream> ConnectAsync(CancellationToken ct)
        {
            var clientPipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, RapidOcrWorkerHost.Options);
            using var race = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task<int> exit = guard.WaitForExitAsync(race.Token);
            Task connect = clientPipe.ConnectAsync(race.Token);
            try
            {
                if (await Task.WhenAny(exit, connect).ConfigureAwait(false) == exit)
                {
                    ct.ThrowIfCancellationRequested();
                    throw new WorkerExitedException(await exit.ConfigureAwait(false));
                }
                await connect.ConfigureAwait(false);
                return clientPipe;
            }
            catch
            {
                clientPipe.Dispose();
                throw;
            }
            finally
            {
                race.Cancel();
                try { await Task.WhenAll(exit, connect).ConfigureAwait(false); }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
            }
        }

        public Task<int> WaitForExitAsync(CancellationToken ct) => guard.WaitForExitAsync(ct);
        public void Dispose() => guard.Dispose();
    }
}
