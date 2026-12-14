using System.Runtime.InteropServices;
using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using OwTranslator.Ocr.Imaging;

namespace OwTranslator.Ocr.WinOcr;

public sealed class WindowsMediaOcrEngine : IOcrEngine
{
    private static readonly TimeSpan FrameTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan CancelGrace = TimeSpan.FromMilliseconds(500);
    private readonly IWinRtOcrBackend backend;
    private readonly TimeProvider clock;
    private readonly object sync = new();
    private bool busy;
    private byte[]? scaledPixels;
    private string[] languagePriority;
    private bool pendingUpdate;
    private OcrEngineState state;

    public WindowsMediaOcrEngine(IEnumerable<string> languagePriority) : this(languagePriority, new WinRtOcrBackend()) { }

    public WindowsMediaOcrEngine(IEnumerable<string> languagePriority, IWinRtOcrBackend backend, TimeProvider? clock = null)
    {
        this.backend = backend;
        this.clock = clock ?? TimeProvider.System;
        this.languagePriority = languagePriority.ToArray();
        RefreshAvailableLanguages();
    }

    public void SetLanguagePriority(IEnumerable<string> languagePriority)
    {
        var requested = languagePriority.ToArray();
        lock (sync)
        {
            this.languagePriority = requested;
            if (busy) pendingUpdate = true;
            else ApplyLanguagePriority(requested);
        }
    }

    public void RefreshAvailableLanguages()
    {
        lock (sync)
        {
            // A native recognizer used by a frame stays alive until all its passes finish.
            backend.RefreshAvailableLanguages();
            if (busy) pendingUpdate = true;
            else ApplyLanguagePriority(languagePriority);
        }
    }

    private void ApplyLanguagePriority(IEnumerable<string> languagePriority)
    {
        Languages = languagePriority.Where(tag => !string.IsNullOrWhiteSpace(tag))
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(backend.ResolveLanguage).OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(3).ToArray();
        state = Languages.Count > 0 && backend.MaxImageDimension > 0 ? OcrEngineState.Ready : OcrEngineState.OcrUnavailable;
    }

    public IReadOnlyList<string> Languages { get; private set; } = [];
    public int MaxImageDimension { get { lock (sync) return backend.MaxImageDimension; } }
    public IReadOnlyList<string> AvailableLanguages { get { lock (sync) return backend.AvailableLanguages; } }
    public OcrEngineState State { get { lock (sync) return state; } }

    public async Task<IReadOnlyList<OcrLine>> RecognizeAsync(CaptureFrame frame, double scaleOverride = 0,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!double.IsFinite(scaleOverride) || scaleOverride < 0)
            throw new ArgumentOutOfRangeException(nameof(scaleOverride));
        int maxDimension;
        lock (sync)
        {
            if (busy || state != OcrEngineState.Ready) throw new OcrFrameDroppedException("Windows OCR is busy or unavailable.");
            busy = true;
            maxDimension = backend.MaxImageDimension;
        }
        var nativeCancel = new CancellationTokenSource();
        Task? draining = null;
        try
        {
            using var deadline = new CancellationTokenSource(FrameTimeout, clock);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, cancellationToken);
            var work = Task.Run(() => ReadFrameAsync(frame, scaleOverride, maxDimension, nativeCancel.Token));
            try
            {
                var lines = await work.WaitAsync(stop.Token).ConfigureAwait(false);
                if (!stop.IsCancellationRequested) return lines;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }

            // Some native implementations ignore cancellation. Wait on real completion, including
            // any callback still in Cancel(), and retain ownership of the bitmap until it returns.
            using var grace = new CancellationTokenSource(CancelGrace, clock);
            draining = DrainAndDisposeAsync(work, nativeCancel);
            try { await draining.WaitAsync(grace.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (grace.IsCancellationRequested)
            {
                if (!draining.IsCompleted)
                    lock (sync)
                    {
                        state = OcrEngineState.OcrEngineStalled;
                        scaledPixels = null;
                    }
            }
            cancellationToken.ThrowIfCancellationRequested();
            throw new OcrFrameDroppedException("Windows OCR exceeded the frame deadline.");
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException)
        {
            lock (sync) state = OcrEngineState.OcrUnavailable;
            cancellationToken.ThrowIfCancellationRequested();
            throw new OcrFrameDroppedException("The Windows OCR service became unavailable.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException or OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new OcrFrameDroppedException("Windows OCR did not finish recognizing the frame.");
        }
        finally
        {
            if (draining == null) nativeCancel.Dispose();
            lock (sync)
            {
                if (state != OcrEngineState.OcrEngineStalled)
                {
                    busy = false;
                    if (pendingUpdate)
                    {
                        ApplyLanguagePriority(languagePriority);
                        pendingUpdate = false;
                    }
                }
            }
        }
    }

    private static async Task DrainAndDisposeAsync(Task work, CancellationTokenSource nativeCancel)
    {
        try { await Task.WhenAll(work, nativeCancel.CancelAsync()).ConfigureAwait(false); }
        catch (Exception) { /* Results and errors from abandoned frames have no consumer. */ }
        finally { nativeCancel.Dispose(); }
    }

    private async Task<IReadOnlyList<OcrLine>> ReadFrameAsync(CaptureFrame frame, double scaleOverride, int maxDimension,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        double limit = maxDimension / (double)Math.Max(frame.Width, frame.Height);
        double scale = Math.Min(scaleOverride == 0 ? 1.5 : scaleOverride, limit);
        // WinRtOcrBackend synchronously copies pixels into a SoftwareBitmap before WinRT async starts,
        // so the scaled buffer is never retained by an abandoned native call.
        var image = backend is WinRtOcrBackend
            ? OcrImagePreprocessor.ResizeInto(frame, scale, Interlocked.Exchange(ref scaledPixels, null))
            : OcrImagePreprocessor.Resize(frame, scale);
        var fusion = new WindowsOcrLineFusion();
        for (int index = 0; index < Languages.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var raw = await backend.RecognizeAsync(Languages[index], image, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            fusion.AddLanguage(Languages[index], index, NormalizeLines(raw, Languages[index], frame, image));
        }
        if (backend is WinRtOcrBackend) Volatile.Write(ref scaledPixels, image.BgraData);
        return fusion.Result();
    }

    private static IEnumerable<OcrLine> NormalizeLines(IReadOnlyList<WindowsOcrLine> lines, string language,
        CaptureFrame frame, ScaledOcrImage image)
    {
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line.Text)) continue;
            RectD union = default;
            foreach (var word in line.WordBounds)
            {
                if (word.IsEmpty || !double.IsFinite(word.Left) || !double.IsFinite(word.Top) ||
                    !double.IsFinite(word.Right) || !double.IsFinite(word.Bottom)) continue;
                var box = BBoxNormalizer.ToOriginal(word, frame.Width, frame.Height, image.Width, image.Height);
                if (box.IsEmpty) continue;
                union = union.IsEmpty ? box : new RectD(Math.Min(union.Left, box.Left), Math.Min(union.Top, box.Top),
                    Math.Max(union.Right, box.Right), Math.Max(union.Bottom, box.Bottom));
            }
            if (!union.IsEmpty)
            {
                string text = WindowsOcrTextNormalizer.Normalize(line, language);
                if (!string.IsNullOrWhiteSpace(text)) yield return new OcrLine(text, union);
            }
        }
    }
}
