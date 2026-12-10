using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using OwTranslator.Core.Models;
using OwTranslator.Ocr.OneOcr;

namespace OwTranslator.Ocr.Smoke;

internal static class PipeBenchmark
{
    private const PipeOptions Options = PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous;
    private static readonly OcrLine[] Response = [
        new("[Mercy]: I need healing", new(12, 11, 263, 44)),
        new("[Ana]: 힐 좀 주세요", new(12, 68, 250, 100)),
        new("[Genji]: 回復をお願いします", new(12, 124, 333, 156)),
        new("[Mei]: 请保护队友", new(12, 180, 218, 212))
    ];
    private const int Warmups = 5;
    private const int Frames = 10;

    internal static async Task<int> RunPeer(string name)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, Options);
        await pipe.WaitForConnectionAsync(deadline.Token);
        await OneOcrPipeProtocol.WriteResponseAsync(pipe, 0, 0, [], deadline.Token);
        for (uint id = 1; id <= Warmups + Frames; id++)
        {
            var request = await OneOcrPipeProtocol.ReadRequestAsync(pipe, deadline.Token);
            if (request.Id != id || request.Scale != 1.5f || request.Frame is not { Width: 501, Height: 251, Stride: 2016 })
                throw new InvalidDataException("Unexpected benchmark frame.");
            await OneOcrPipeProtocol.WriteResponseAsync(pipe, id, 0, Response, deadline.Token);
        }
        return 0;
    }

    internal static async Task Measure(CaptureFrame[] frames)
    {
        if (frames.Length != Frames) throw new ArgumentException("Expected ten frames.");
        string name = "OWTranslator-smoke-" + Guid.NewGuid().ToString("N");
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("--pipe-peer");
        start.ArgumentList.Add(name);
        using var peer = Process.Start(start)!;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, Options);
            await pipe.ConnectAsync(deadline.Token);
            await OneOcrPipeProtocol.ReadMatchingAsync(pipe, 0, deadline.Token);
            var latency = new double[Frames];
            for (int i = 0; i < Warmups + Frames; i++)
            {
                var frame = frames[i < Warmups ? 0 : i - Warmups];
                uint id = (uint)i + 1;
                long started = Stopwatch.GetTimestamp();
                await OneOcrPipeProtocol.WriteRequestAsync(pipe, id, frame, 1.5f, deadline.Token);
                var lines = await OneOcrPipeProtocol.ReadMatchingAsync(pipe, id, deadline.Token);
                double elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                if (!lines.SequenceEqual(Response)) throw new InvalidDataException("Protocol reply differs from fixture.");
                if (i >= Warmups) latency[i - Warmups] = elapsed;
            }
            await peer.WaitForExitAsync(deadline.Token);
            if (peer.ExitCode != 0) throw new IOException($"Protocol peer exited with code {peer.ExitCode}.");
            int requestBytes = 32 + frames[0].BgraData.Length;
            int replyBytes = 12 + JsonSerializer.SerializeToUtf8Bytes(Response).Length;
            Program.Report($"Cross-process IPC only, production wire codec, full request={requestBytes} B, four-line reply={replyBytes} B, no inference", latency, "ms");
        }
        finally
        {
            if (!peer.HasExited) peer.Kill();
        }
    }
}
