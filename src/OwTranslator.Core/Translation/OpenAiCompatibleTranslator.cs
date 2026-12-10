using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using OwTranslator.Core.Models;

namespace OwTranslator.Core.Translation;

internal sealed class OpenAiCompatibleTranslator(PolicyGate gate)
    : RemoteTranslator(gate, ProviderId.OpenAiCompatible, TimeSpan.FromMilliseconds(2200))
{
    internal static Uri Endpoint(string baseUrl)
    {
        var baseUri = new Uri(baseUrl, UriKind.Absolute);
        string path = baseUri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)) return baseUri;
        string suffix = path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? "/chat/completions" : "/v1/chat/completions";
        return new UriBuilder(baseUri) { Path = path + suffix }.Uri;
    }

    public override string CacheIdentity(AppConfig config) => Endpoint(config.ApiBaseUrl).AbsoluteUri + "\n" + config.Model;

    public override async Task<string?> TranslateAsync(TranslationRequest request, AppConfig config, TranslationBudget budget)
    {
        var uri = Endpoint(config.ApiBaseUrl);
        var payload = new Dictionary<string, object>
        {
            ["model"] = config.Model,
            ["messages"] = new[]
            {
                new { role = "system", content = $"Translate the player's Overwatch chat into {request.TargetLang}. Return only the translation." },
                new { role = "user", content = request.Text }
            }
        };
        if (config.DisableDeepSeekThinking && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
            uri.Host.Equals("api.deepseek.com", StringComparison.OrdinalIgnoreCase))
            payload["thinking"] = new { type = "disabled" };
        var post = new HttpRequestMessage(HttpMethod.Post, uri) { Content = JsonContent.Create(payload) };
        if (!string.IsNullOrWhiteSpace(config.ApiKey))
            post.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.ApiKey);

        using var json = JsonDocument.Parse(await SendAsync(post, request, budget).ConfigureAwait(false));
        return StringProperty(Property(First(Property(json.RootElement, "choices")), "message"), "content");
    }
}
