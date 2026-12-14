using OwTranslator.Core.Models;
using OwTranslator.Ocr.Imaging;

namespace OwTranslator.Ocr.WinOcr;

public sealed record WindowsOcrLine(string Text, IReadOnlyList<RectD> WordBounds, IReadOnlyList<string>? WordTexts = null);

public interface IWinRtOcrBackend
{
    int MaxImageDimension { get; }
    IReadOnlyList<string> AvailableLanguages { get; }
    void RefreshAvailableLanguages() { }
    string? ResolveLanguage(string configuredTag) =>
        AvailableLanguages.FirstOrDefault(tag => tag.Equals(configuredTag, StringComparison.OrdinalIgnoreCase));

    // The task must complete only when the underlying operation has actually terminated.
    Task<IReadOnlyList<WindowsOcrLine>> RecognizeAsync(string language, ScaledOcrImage image,
        CancellationToken cancellationToken);
}
