using System.ComponentModel;
using System.Diagnostics;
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
        Id = guard.Process.Id;
    }

    public async Task<Stream> ConnectAsync(CancellationToken ct)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, OneOcrWorkerHost.Options);
        using var race = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            Task exit = guard.Process.WaitForExitAsync(race.Token);
            Task connect = pipe.ConnectAsync(race.Token);
            if (await Task.WhenAny(exit, connect).ConfigureAwait(false) == exit)
            {
                ct.ThrowIfCancellationRequested();
                throw new WorkerExitedException(guard.Process.ExitCode);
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

    public async Task<int> WaitForExitAsync(CancellationToken ct)
    {
        await guard.Process.WaitForExitAsync(ct).ConfigureAwait(false);
        return guard.Process.ExitCode;
    }

    public void Dispose()
    {
        try
        {
            if (!guard.Process.HasExited) guard.Process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException)
        { /* Closing the job also terminates every surviving member. */ }
        finally { guard.Dispose(); }
    }
}
