using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using OwTranslator.Ocr.OneOcr;
using OwTranslator.Ocr.WinOcr;

namespace OwTranslator.Ocr.Smoke;

internal static class FaultSmoke
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

    internal static async Task Verify(string exe, OneOcrWorkerClient client, OneOcrRuntimeLocator locator,
        string fingerprint, CaptureFrame frame)
    {
        var probe = new WindowsMediaOcrEngine([]);
        var language = probe.AvailableLanguages.FirstOrDefault() ?? throw new InvalidOperationException("WinRT needs an installed OCR language.");
        var windows = new WindowsMediaOcrEngine([language]);
        var manager = new OcrRuntimeManager(client, windows);
        if (windows.State != OcrEngineState.Ready || manager.ActiveEngine != client)
            throw new InvalidOperationException("Expected both OCR engines ready in Auto mode.");

        var timer = Stopwatch.StartNew();
        int first = await KillAndDrop(client, manager, frame, 1);
        double fault = timer.Elapsed.TotalMilliseconds;
        await client.StartAsync();
        double ready = timer.Elapsed.TotalMilliseconds;
        int replacement = RequireReplacement(client, first);
        double sent = timer.Elapsed.TotalMilliseconds;
        var lines = await manager.RecognizeAsync(frame, 1.5);
        double returned = timer.Elapsed.TotalMilliseconds;
        Program.PrintLines(lines, frame, print: false);
        if (locator.IsIncompatible(fingerprint)) throw new InvalidDataException("Single kill quarantined a working runtime.");
        Console.WriteLine($"Single real worker kill {first} -> {replacement}, recovery from kill [ms] t_fault={fault:F1} t_ready={ready:F1} t_next_sent={sent:F1} t_next_returned={returned:F1}, next OCR lines={lines.Count}");

        // Inject the exit status of a native access violation into our own real worker.
        // A normal kill of the replacement before a successful frame completes the mixed fault sequence.
        timer.Restart();
        int second = await KillAndDrop(client, manager, frame, 0xC0000005);
        await client.StartAsync();
        int third = RequireReplacement(client, second);
        await KillAndDrop(client, manager, frame, 1);
        if (client.State != OcrEngineState.OcrUnavailable || manager.ActiveEngine != windows ||
            manager.State != OcrEngineState.Ready)
            throw new InvalidOperationException($"Fallback selection failed, worker={client.State}, auto={manager.State}.");
        double fallback = timer.Elapsed.TotalMilliseconds;
        lines = await manager.RecognizeAsync(frame, 1.5);
        double fallbackReturned = timer.Elapsed.TotalMilliseconds;
        Program.PrintLines(lines, frame, print: false);
        await client.WaitForFaultRegistrationAsync();
        if (!locator.IsIncompatible(fingerprint)) throw new InvalidDataException("The isolated incompatible fingerprint was missing.");
        using var freshClient = new OneOcrWorkerClient(exe, locator);
        await freshClient.StartAsync();
        if (freshClient.State != OcrEngineState.OcrUnavailable || freshClient.WorkerProcessId.HasValue)
            throw new InvalidOperationException("New client launched a quarantined runtime.");
        Console.WriteLine($"Mixed consecutive real worker kills {second} (injected native exit 0xC0000005) -> {third} (exit 1), from first kill [ms] t_fallback_ready={fallback:F1} t_fallback_returned={fallbackReturned:F1}, Auto WinRT {language} lines={lines.Count}, isolated quarantine confirmed by fresh client");
        await using var recheck = new OneOcrWorkerClient(exe, locator, recheck: true);
        await recheck.StartAsync();
        if (recheck.State != OcrEngineState.Ready || locator.IsIncompatible(fingerprint))
            throw new InvalidOperationException("Explicit worker recheck did not clear the selected fingerprint.");
        var recovered = await recheck.RecognizeAsync(frame, 1.5);
        Program.PrintLines(recovered, frame, print: false);
        Console.WriteLine($"Explicit recheck reached Ready and recognized {recovered.Count} lines.");
    }

    private static int RequireReplacement(OneOcrWorkerClient client, int previous)
    {
        if (client.State != OcrEngineState.Ready || client.WorkerProcessId is not int current || current == previous)
            throw new InvalidOperationException($"Expected a fresh ready worker after PID {previous}. {client.LastFailure}");
        return current;
    }

    private static async Task<int> KillAndDrop(OneOcrWorkerClient client, OcrRuntimeManager manager, CaptureFrame frame, uint exitCode)
    {
        int pid = client.WorkerProcessId ?? throw new InvalidOperationException("No live worker to terminate.");
        using var worker = Process.GetProcessById(pid);
        if (!TerminateProcess(worker.SafeHandle, exitCode)) throw new Win32Exception(Marshal.GetLastWin32Error());
        await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
        if (unchecked((uint)worker.ExitCode) != exitCode) throw new InvalidOperationException("Wrong injected worker exit code.");
        try { await manager.RecognizeAsync(frame, 1.5); }
        catch (OcrFrameDroppedException) { return pid; }
        throw new InvalidOperationException($"The frame targeting terminated worker {pid} completed unexpectedly.");
    }
}
