using System.IO.Pipes;
using System.Text.Json;

namespace OwTranslator.Ocr.OneOcr;

internal interface IWorkerProcess : IDisposable
{
    int? Id { get; }
    Task<Stream> ConnectAsync(CancellationToken ct);
    Task<int> WaitForExitAsync(CancellationToken ct);
}

internal sealed class WorkerExitedException(int exitCode) : IOException($"OCR worker exited ({exitCode}).")
{
    public int ExitCode { get; } = exitCode;
}

internal sealed class WorkerProcess : IWorkerProcess
{
    private readonly string pipeName = OneOcrWorkerHost.PipePrefix + Guid.NewGuid().ToString("N");
    private readonly JobObjectGuard guard;
    public int? Id { get; }

    internal WorkerProcess(string exe, OneOcrRuntime runtime)
    {
        var descriptor = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(runtime));
        guard = JobObjectGuard.Start(exe, $"--oneocr-worker {pipeName} {descriptor}");
        Id = guard.ProcessId;
    }

    public async Task<Stream> ConnectAsync(CancellationToken ct)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, OneOcrWorkerHost.Options);
        using var race = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            Task<int> exit = guard.WaitForExitAsync(race.Token);
            Task connect = pipe.ConnectAsync(race.Token);
            if (await Task.WhenAny(exit, connect).ConfigureAwait(false) == exit)
            {
                ct.ThrowIfCancellationRequested();
                throw new WorkerExitedException(await exit.ConfigureAwait(false));
            }
            await connect.ConfigureAwait(false);
            return pipe;
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
        finally { race.Cancel(); }
    }

    public Task<int> WaitForExitAsync(CancellationToken ct) => guard.WaitForExitAsync(ct);

    // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE terminates every surviving member.
    public void Dispose() => guard.Dispose();
}
