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
        if (segments.ValueKind != JsonValueKind.Array || segments.GetArrayLength() == 0) return null;
        var text = new StringBuilder();
        var source = new StringBuilder();
        foreach (var segment in segments.EnumerateArray())
        {
            var part = First(segment);
            if (part.ValueKind != JsonValueKind.String) return null;
            if (segment.GetArrayLength() < 2 || segment[1].ValueKind != JsonValueKind.String) return null;
            text.Append(part.GetString());
            source.Append(segment[1].GetString());
        }
        string echoedSource = source.ToString();
        if (string.IsNullOrWhiteSpace(echoedSource) ||
            !CoverageCharacters(echoedSource).SequenceEqual(CoverageCharacters(request.Text))) return null;
        return text.ToString();
    }

    private static IEnumerable<char> CoverageCharacters(string value)
    {
        foreach (char c in value.Normalize(NormalizationForm.FormC))
        {
            if (char.IsWhiteSpace(c)) continue;
            yield return c switch
            {
                >= '\uFF01' and <= '\uFF5E' => (char)(c - 0xFEE0),
                '\u3001' => ',',
                '\u3002' => '.',
                '\u2018' or '\u2019' => '\'',
                '\u201C' or '\u201D' => '"',
                '\u2010' or '\u2011' => '-',
                _ => c
            };
        }
    }
}
