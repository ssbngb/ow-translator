using System.Net;
using System.Text;
using System.Text.Json;
using OwTranslator.Core.Models;

namespace OwTranslator.Core.Translation;

internal sealed class MyMemoryTranslator(PolicyGate gate)
    : RemoteTranslator(gate, ProviderId.MyMemory, TimeSpan.FromMilliseconds(1200))
{
    private const string Endpoint = "https://api.mymemory.translated.net/get";
    public override string CacheIdentity(AppConfig config) => Endpoint;
    private static string? SourceCode(TranslationRequest request) =>
        LanguageCode(request.SourceLang == DetectedLanguage.Mixed ? request.PrimarySourceLang : request.SourceLang);
    public static bool CanSend(TranslationRequest request) =>
        Encoding.UTF8.GetByteCount(request.Text) <= 500 &&
        SourceCode(request) is not null && LanguageCode(request.TargetLang) is not null;

    public override async Task<string?> TranslateAsync(TranslationRequest request, AppConfig config, TranslationBudget budget)
    {
        if (!CanSend(request)) return null;
        string pair = SourceCode(request) + "|" + LanguageCode(request.TargetLang);
        string url = Endpoint + "?langpair=" + Uri.EscapeDataString(pair) + "&q=" + Uri.EscapeDataString(request.Text);
        string body = await SendAsync(new(HttpMethod.Get, url), request, budget).ConfigureAwait(false);
        if (body.Contains("MYMEMORY WARNING", StringComparison.OrdinalIgnoreCase))
            throw new HttpRequestException("Translation quota exhausted.", null, HttpStatusCode.TooManyRequests);
        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        string? translation = StringProperty(Property(root, "responseData"), "translatedText");
        if (Property(root, "quotaFinished").ValueKind == JsonValueKind.True ||
            Property(root, "responseStatus").ToString() == "429")
            throw new HttpRequestException("Translation quota exhausted.", null, HttpStatusCode.TooManyRequests);
        var status = Property(root, "responseStatus");
        if (status.ValueKind != JsonValueKind.Undefined && status.ToString() != "200") return null;
        return translation is null ? null : WebUtility.HtmlDecode(translation);
    }
}
