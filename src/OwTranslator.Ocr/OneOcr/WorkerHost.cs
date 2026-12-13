using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using OwTranslator.Core.Models;

namespace OwTranslator.Ocr.OneOcr;

public static class OneOcrWorkerHost
{
    internal const int NativeFailureExit = 70;
    internal const int TransportFailureExit = 71;
    private const int InitializationFailureExit = 72;
    internal const string PipePrefix = "OWTranslator-ocr-";
    internal const PipeOptions Options = PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous;

    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 3 || args[0] != "--oneocr-worker" ||
            !args[1].StartsWith(PipePrefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(args[1].AsSpan(PipePrefix.Length), "N", out _))
            return 64;
        OneOcrRuntime? runtime;
        try
        {
            runtime = JsonSerializer.Deserialize<OneOcrRuntime>(Convert.FromBase64String(args[2]));
            if (runtime is null || !Path.IsPathFullyQualified(runtime.DirectoryPath)) return 64;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException) { return 64; }
        // A native crash must promptly terminate this headless worker, including on machines
        // configured to display WER dialogs.
        SetErrorMode(0x0001 | 0x0002 | 0x8000);
        OneOcrNativeEngine engine;
        try { engine = new(runtime); }
        catch (Exception ex) { return InitializationExitCode(ex); }
        using (engine)
        {
            try { return await ListenAsync(args[1], engine.Recognize, CancellationToken.None).ConfigureAwait(false); }
            catch (IOException) { return TransportFailureExit; }
            catch (UnauthorizedAccessException) { return TransportFailureExit; }
        }
    }

    internal static async Task<int> ListenAsync(string name,
        Func<CaptureFrame, double, bool, IReadOnlyList<OcrLine>> recognize, CancellationToken ct)
    {
        byte[]? reusable = null;
        while (true)
        {
            using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, Options);
            await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
            try
            {
                await OneOcrPipeProtocol.WriteResponseAsync(pipe, 0, 0, [], ct).ConfigureAwait(false);
                while (true)
                {
                    var req = await OneOcrPipeProtocol.ReadRequestAsync(pipe, ct, reusable).ConfigureAwait(false);
                    reusable = req.Frame.BgraData;
                    IReadOnlyList<OcrLine> lines;
                    try { lines = recognize(req.Frame, req.Scale, req.IncludeGeometry); }
                    catch (Exception ex) when (IsNativeBindingFailure(ex)) { return NativeFailureExit; }
                    catch (Exception)
                    {
                        // Managed preprocessing and native status rejections can be frame-specific.
                        await OneOcrPipeProtocol.WriteResponseAsync(pipe, req.Id, 1, [], ct).ConfigureAwait(false);
                        continue;
                    }
                    await OneOcrPipeProtocol.WriteResponseAsync(pipe, req.Id, 0, lines, ct).ConfigureAwait(false);
                }
            }
            catch (IOException) { /* EOF or broken pipe discards this entire connection. */ }
            catch (InvalidDataException) { /* Reject a malformed header before allocating pixels. */ }
        }
    }

    private static bool IsNativeBindingFailure(Exception ex) =>
        ex is EntryPointNotFoundException or DllNotFoundException or BadImageFormatException or
            MarshalDirectiveException or AccessViolationException or SEHException;

    internal static int InitializationExitCode(Exception ex) =>
        IsNativeBindingFailure(ex) || ex is OneOcrNativeStatusException ? NativeFailureExit : InitializationFailureExit;

    [DllImport("kernel32")]
    private static extern uint SetErrorMode(uint mode);
}
