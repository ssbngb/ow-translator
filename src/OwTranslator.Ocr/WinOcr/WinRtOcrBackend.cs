using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using OwTranslator.Core.Models;
using OwTranslator.Ocr.Imaging;

namespace OwTranslator.Ocr.WinOcr;

internal sealed class WinRtOcrBackend : IWinRtOcrBackend
{
    private readonly Dictionary<string, OcrEngine> engines = new(StringComparer.OrdinalIgnoreCase);
    public int MaxImageDimension { get; private set; }
    public IReadOnlyList<string> AvailableLanguages { get; private set; } = [];

    public void RefreshAvailableLanguages()
    {
        try
        {
            MaxImageDimension = checked((int)OcrEngine.MaxImageDimension);
            AvailableLanguages = OcrEngine.AvailableRecognizerLanguages.Select(lang => lang.LanguageTag).ToArray();
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or TypeLoadException
            or PlatformNotSupportedException or FileNotFoundException)
        {
            MaxImageDimension = 0;
            AvailableLanguages = [];
        }
    }

    public string? ResolveLanguage(string configuredTag)
    {
        if (AvailableLanguages.Count == 0) return null;
        try
        {
            var engine = OcrEngine.TryCreateFromLanguage(new Language(configuredTag));
            if (engine is null) return null;
            var tag = engine.RecognizerLanguage.LanguageTag;
            engines[tag] = engine;
            return tag;
        }
        catch (Exception ex) when (ex is ArgumentException or COMException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<WindowsOcrLine>> RecognizeAsync(string language, ScaledOcrImage image,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(image.BgraData.AsBuffer(), BitmapPixelFormat.Bgra8,
            image.Width, image.Height, BitmapAlphaMode.Ignore);
        var operation = engines[language].RecognizeAsync(bitmap);
        var completion = operation.AsTask();
        using var requestCancel = cancellationToken.Register(operation.Cancel);
        var result = await completion.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return result.Lines.Select(line => new WindowsOcrLine(line.Text, line.Words.Select(word =>
        {
            var rect = word.BoundingRect;
            return new RectD(rect.X, rect.Y, rect.X + rect.Width, rect.Y + rect.Height);
        }).ToArray(), line.Words.Select(word => word.Text).ToArray())).ToArray();
    }
}
