using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text;
using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;

namespace OwTranslator.Ocr.RapidOcr;

public static class RapidOcrWorkerHost
{
    internal const int NativeFailureExit = 70;
    internal const int TransportFailureExit = 71;
    internal const int InitializationFailureExit = 72;
    internal const string PipePrefix = "OWTranslator-rapidocr-";
    internal const PipeOptions Options = PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous;

    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 3 || args[0] != "--rapidocr-worker" ||
            !args[1].StartsWith(PipePrefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(args[1].AsSpan(PipePrefix.Length), "N", out _))
            return 64;

        string packDir;
        try
        {
            packDir = Encoding.UTF8.GetString(Convert.FromBase64String(args[2]));
            if (string.IsNullOrWhiteSpace(packDir) || !Path.IsPathFullyQualified(packDir))
                return 64;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException) { return 64; }

        SetErrorMode(0x0001 | 0x0002 | 0x8000);

        var status = RapidOcrPackValidator.ValidateInstalledPack(packDir, verifyPinnedModelHashes: true);
        if (!status.IsInstalled) return InitializationFailureExit;

        PackAssemblyLoadContext? alc = null;
        IExternalOcrSession? session = null;
        try
        {
            string entryDll = Path.Combine(packDir, RapidOcrPackManifest.ExpectedEntryAssembly);
            alc = new PackAssemblyLoadContext(packDir, entryDll);
            var asm = alc.LoadFromAssemblyPath(entryDll);
            var entryType = asm.GetType("OwTranslator.RapidOcrWorker.RapidOcrPackEntry", throwOnError: true)!;
            session = (IExternalOcrSession)Activator.CreateInstance(entryType, packDir)!;
        }
        catch (Exception ex)
        {
            session?.Dispose();
            return IsNativeBindingFailure(ex) ? NativeFailureExit : InitializationFailureExit;
        }

        using (session)
        {
            try { return await ListenAsync(args[1], session, CancellationToken.None).ConfigureAwait(false); }
            catch (IOException) { return TransportFailureExit; }
            catch (UnauthorizedAccessException) { return TransportFailureExit; }
        }
    }

    internal static async Task<int> ListenAsync(string pipeName, IExternalOcrSession session, CancellationToken ct)
    {
        byte[]? reusable = null;
        while (!ct.IsCancellationRequested)
        {
            using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, Options);
            await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
            try
            {
                await RapidOcrPipeProtocol.WriteResponseAsync(pipe, 0, 0, [], null, ct).ConfigureAwait(false);
                while (!ct.IsCancellationRequested)
                {
                    var req = await RapidOcrPipeProtocol.ReadRequestAsync(pipe, ct, reusable).ConfigureAwait(false);
                    reusable = req.Frame.BgraData;
                    IReadOnlyList<OcrLine> lines;
                    ExternalOcrScanStats? stats;
                    try
                    {
                        lines = session.Recognize(req.Frame, req.Scale, out stats, ct);
                    }
                    catch (Exception ex) when (IsNativeBindingFailure(ex)) { return NativeFailureExit; }
                    catch (Exception)
                    {
                        await RapidOcrPipeProtocol.WriteResponseAsync(pipe, req.Id, 1, [], null, ct).ConfigureAwait(false);
                        continue;
                    }
                    await RapidOcrPipeProtocol.WriteResponseAsync(pipe, req.Id, 0, lines, stats, ct).ConfigureAwait(false);
                }
            }
            catch (IOException) { /* EOF or broken pipe resets connection. */ }
            catch (InvalidDataException) { /* Malformed header drops connection. */ }
        }
        return 0;
    }

    private static bool IsNativeBindingFailure(Exception ex) =>
        ex is EntryPointNotFoundException or DllNotFoundException or BadImageFormatException or
            MarshalDirectiveException or AccessViolationException or SEHException ||
        (ex.InnerException != null && IsNativeBindingFailure(ex.InnerException));

    private sealed class PackAssemblyLoadContext(string packDir, string pluginPath) : AssemblyLoadContext(isCollectible: false)
    {
        private readonly AssemblyDependencyResolver resolver = new(pluginPath);

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            // Keep shared contract assemblies unified with the host Default ALC.
            string? name = assemblyName.Name;
            if (name is "OwTranslator.Core" or "OwTranslator.Ocr")
                return null;

            string? path = resolver.ResolveAssemblyToPath(assemblyName);
            if (path != null && File.Exists(path))
                return LoadFromAssemblyPath(path);

            if (!string.IsNullOrEmpty(name))
            {
                string direct = Path.Combine(packDir, name + ".dll");
                if (File.Exists(direct))
                    return LoadFromAssemblyPath(direct);
            }
            return null;
        }

        protected override nint LoadUnmanagedDll(string unmanagedDllName)
        {
            string? resolved = resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            if (resolved != null && File.Exists(resolved))
                return LoadUnmanagedDllFromPath(resolved);

            string fileName = unmanagedDllName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                ? unmanagedDllName : unmanagedDllName + ".dll";
            string nativeCandidate = Path.Combine(packDir, "runtimes", "win-x64", "native", fileName);
            if (File.Exists(nativeCandidate))
                return LoadUnmanagedDllFromPath(nativeCandidate);

            string rootCandidate = Path.Combine(packDir, fileName);
            if (File.Exists(rootCandidate))
                return LoadUnmanagedDllFromPath(rootCandidate);

            return nint.Zero;
        }
    }

    [DllImport("kernel32")]
    private static extern uint SetErrorMode(uint mode);
}
