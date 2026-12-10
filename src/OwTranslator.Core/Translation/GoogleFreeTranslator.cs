using System.Text;
using System.Text.Json;
using OwTranslator.Core.Models;

namespace OwTranslator.Core.Translation;

internal sealed class GoogleFreeTranslator(PolicyGate gate)
    : RemoteTranslator(gate, ProviderId.GoogleFree, TimeSpan.FromMilliseconds(1200))
{
    private const string Endpoint = "https://translate.googleapis.com/translate_a/single";
    public override string CacheIdentity(AppConfig config) => Endpoint;

    public override async Task<string?> TranslateAsync(TranslationRequest request, AppConfig config, TranslationBudget budget)
    {
        string? target = LanguageCode(request.TargetLang);
        if (target is null) return null;
        string url = Endpoint + "?client=gtx&dt=t&sl=" + (LanguageCode(request.SourceLang) ?? "auto")
            + "&tl=" + target + "&q=" + Uri.EscapeDataString(request.Text);
        using var json = JsonDocument.Parse(await SendAsync(new(HttpMethod.Get, url), request, budget).ConfigureAwait(false));
        var segments = First(json.RootElement);
        if (segments.ValueKind != JsonValueKind.Array) return null;
        var text = new StringBuilder();
        foreach (var segment in segments.EnumerateArray())
        {
            var part = First(segment);
            if (part.ValueKind != JsonValueKind.String) return null;
            text.Append(part.GetString());
        }
        return text.ToString();
    }
}
