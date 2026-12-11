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
        if (path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            if (IsDeepSeek(baseUri) && path.Equals("/v1/chat/completions", StringComparison.OrdinalIgnoreCase))
                return new UriBuilder(baseUri) { Path = "/v1/chat/completions" }.Uri;
            return baseUri;
        }
        if (IsDeepSeek(baseUri) && path.Equals("/v1", StringComparison.OrdinalIgnoreCase)) path = "/v1";
        string suffix = path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? "/chat/completions" : "/v1/chat/completions";
        return new UriBuilder(baseUri) { Path = path + suffix }.Uri;
    }

    internal static bool IsDefaultEndpoint(string baseUrl) => Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) &&
        IsDeepSeek(uri) && Endpoint(baseUrl) == Endpoint(AppConfig.DefaultApiBaseUrl);

    private static bool IsDeepSeek(Uri uri) => uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
        uri.Host.Equals("api.deepseek.com", StringComparison.OrdinalIgnoreCase);

    internal static bool DisablesThinking(AppConfig config)
    {
        var uri = Endpoint(config.ApiBaseUrl);
        return config.DisableDeepSeekThinking && IsDeepSeek(uri);
    }

    public override string CacheIdentity(AppConfig config) =>
        Endpoint(config.ApiBaseUrl).AbsoluteUri + "\n" + config.Model + "\n" + DisablesThinking(config);

    public override async Task<string?> TranslateAsync(TranslationRequest request, AppConfig config, TranslationBudget budget)
    {
        if (config.HasUnreadableApiBaseUrl) return null;
        var uri = Endpoint(config.ApiBaseUrl);
        var payload = new Dictionary<string, object>
        {
            ["model"] = config.Model,
            ["stream"] = false,
            ["messages"] = new[]
            {
                new { role = "system", content = $"Translate the player's Overwatch chat into {request.TargetLang}. Return only the translation." },
                new { role = "user", content = request.Text }
            }
        };
        if (DisablesThinking(config))
            payload["thinking"] = new { type = "disabled" };
        var post = new HttpRequestMessage(HttpMethod.Post, uri) { Content = JsonContent.Create(payload) };
        if (!string.IsNullOrWhiteSpace(config.ApiKey))
            post.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.ApiKey);

        using var json = JsonDocument.Parse(await SendAsync(post, request, budget).ConfigureAwait(false));
        var choice = First(Property(json.RootElement, "choices"));
        var finish = Property(choice, "finish_reason");
        // Some compatible non-streaming gateways omit the reason or return null.
        // A streaming delta has no message.content and is rejected below.
        if (finish.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) &&
            (finish.ValueKind != JsonValueKind.String || finish.GetString() != "stop")) return null;
        return StringProperty(Property(choice, "message"), "content");
    }
}
