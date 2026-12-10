using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;

namespace OwTranslator.Ocr;

public interface IOcrEngine
{
    OcrEngineState State { get; }

    Task<IReadOnlyList<OcrLine>> RecognizeAsync(CaptureFrame frame, double scaleOverride = 0,
        CancellationToken cancellationToken = default);
}

/// <summary>A capture produced no observation. Consensus must keep this distinct from a readable empty screen.</summary>
public sealed class OcrFrameDroppedException(string reason = "OCR frame dropped.") : Exception(reason);
