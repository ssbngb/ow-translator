using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using OwTranslator.Ocr.WinOcr;

namespace OwTranslator.Ocr;

public sealed class OcrRuntimeManager(IOcrEngine? oneOcr, IOcrEngine? windowsOcr,
    OcrEngineMode mode = OcrEngineMode.Auto, IOcrEngine? rapidOcr = null) : IOcrEngine
{
    private readonly object sync = new();
    private readonly HashSet<IOcrEngine> busy = new(ReferenceEqualityComparer.Instance);
    private OcrEngineMode selectedMode = mode;
    private long selectionGeneration;
    private IOcrEngine? rapidOcr = rapidOcr;

    public void ReplaceOneOcr(IOcrEngine replacement)
    {
        lock (sync)
        {
            oneOcr = replacement;
            selectionGeneration++;
        }
    }

    public void ReplaceRapidOcr(IOcrEngine? replacement)
    {
        lock (sync)
        {
            rapidOcr = replacement;
            selectionGeneration++;
        }
    }

    public OcrEngineMode Mode
    {
        get { lock (sync) return selectedMode; }
        set
        {
            lock (sync)
            {
                if (selectedMode == value) return;
                selectedMode = value;
                selectionGeneration++;
            }
        }
    }

    public IOcrEngine? ActiveEngine { get { lock (sync) return SelectEngine(); } }
    public OcrEngineState State => ActiveEngine?.State ?? OcrEngineState.OcrUnavailable;
    public IReadOnlyList<string> AvailableWindowsLanguages =>
        windowsOcr is WindowsMediaOcrEngine windows ? windows.AvailableLanguages : [];

    private IOcrEngine? SelectEngine() => selectedMode switch
    {
        OcrEngineMode.OneOcr => oneOcr,
        OcrEngineMode.WindowsOcr => windowsOcr,
        OcrEngineMode.RapidOcr => rapidOcr,
        _ => oneOcr?.State is OcrEngineState.Ready or OcrEngineState.Recovering ? oneOcr
            : rapidOcr?.State is OcrEngineState.Ready or OcrEngineState.Recovering ? rapidOcr
            : windowsOcr
    };

    public Task<IReadOnlyList<OcrLine>> RecognizeAsync(CaptureFrame frame, double scaleOverride = 0,
        CancellationToken cancellationToken = default) =>
        RecognizeSelectedAsync(null, frame, scaleOverride, cancellationToken);

    internal async Task<IReadOnlyList<OcrLine>> RecognizeSelectedAsync(IOcrEngine? expected, CaptureFrame frame,
        double scaleOverride, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IOcrEngine? engine;
        long generation;
        lock (sync)
        {
            engine = SelectEngine();
            if (expected != null && !ReferenceEquals(expected, engine))
                throw new OcrFrameDroppedException("The selected OCR engine changed after capture.");
            if (engine is null || engine.State != OcrEngineState.Ready || !busy.Add(engine))
                throw new OcrFrameDroppedException("The selected OCR engine is busy or unavailable.");
            generation = selectionGeneration;
        }
        try
        {
            var lines = await engine.RecognizeAsync(frame, scaleOverride, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            lock (sync)
            {
                if (selectionGeneration != generation || !ReferenceEquals(SelectEngine(), engine))
                    throw new OcrFrameDroppedException("OCR selection changed while the frame was in flight.");
                return lines;
            }
        }
        finally { lock (sync) busy.Remove(engine); }
    }
}
