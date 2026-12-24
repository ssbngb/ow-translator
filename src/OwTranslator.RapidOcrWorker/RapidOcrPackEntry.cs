using System.IO;
using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using OwTranslator.Ocr;

namespace OwTranslator.RapidOcrWorker;

// Well-known entry point loaded inside OwTranslator.App.exe --rapidocr-worker via AssemblyLoadContext.
public sealed class RapidOcrPackEntry : IExternalOcrSession
{
    private readonly RapidOcrEngine engine;

    public RapidOcrPackEntry(string packDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packDirectory);
        string modelsDir = Path.Combine(packDirectory, "models", "v5");
        if (!Directory.Exists(modelsDir))
            modelsDir = packDirectory;
        engine = new RapidOcrEngine(modelsDir, modelsDir);
        // Eagerly load ONNX sessions at worker startup so missing native/managed dependencies fail at handshake.
        engine.WarmUp();
    }

    public IReadOnlyList<OcrLine> Recognize(CaptureFrame frame, double scaleOverride,
        out ExternalOcrScanStats? stats, CancellationToken cancellationToken = default)
    {
        var lines = engine.RecognizeAsync(frame, scaleOverride, cancellationToken).GetAwaiter().GetResult();
        stats = engine.LastScan;
        return lines;
    }

    public void Dispose() => engine.Dispose();
}
