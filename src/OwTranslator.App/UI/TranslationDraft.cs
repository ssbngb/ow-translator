using System.Globalization;
using System.Windows;
using OwTranslator.Core.Models;
using OwTranslator.Core.Translation;

namespace OwTranslator.App.UI;

internal sealed record TranslationDraft(TranslationMode Mode, string ProxyTag, string Address, bool Google,
    string Timeout, string Key, bool ClearKey, string Endpoint, string Model, bool Context, bool DisableThinking, bool Fallback)
{
    internal AppConfig? Build(AppConfig config, bool confirmEndpoint, Func<MessageBoxResult> confirmKey, out string? error)
    {
        error = null;
        var mode = Mode;
        if (mode == TranslationMode.LocalOnly) return config with { TranslationMode = mode };

        var proxyMode = ProxyTag switch
        {
            "System" => ProxyMode.System,
            "Http" => ProxyMode.Http,
            "Socks5" => ProxyMode.Socks5,
            _ => ProxyMode.Direct
        };

        Uri? proxyUri = null;
        if (proxyMode is ProxyMode.Http or ProxyMode.Socks5 &&
            !Uri.TryCreate(Address.Trim(), UriKind.Absolute, out proxyUri))
        {
            error = "代理地址格式无效，请填写完整 URL（如 http://127.0.0.1:7890）";
            return null;
        }

        if (mode == TranslationMode.Free)
            return config with { TranslationMode = mode, EnableGoogleFallback = Google,
                Proxy = new ProxyConfig(proxyMode, proxyUri) };
        if (!int.TryParse(Timeout, NumberStyles.None, CultureInfo.InvariantCulture, out int timeout) ||
            timeout is < AppConfig.MinAiTimeoutMs or > AppConfig.MaxAiTimeoutMs)
        {
            error = "AI 超时须为 1500–8000 毫秒。";
            return null;
        }
        string key = Key.Trim();
        bool changesKey = ClearKey || key.Length != 0;
        if (changesKey)
            config = config.WithApiKey(key);

        string endpoint = Endpoint.Trim();
        if (!config.HasUnreadableApiBaseUrl)
            config = config.WithApiBaseUrl(endpoint);
        else if (confirmEndpoint && endpoint.Length != 0)
        {
            if (!changesKey && (!string.IsNullOrWhiteSpace(config.ApiKey) || config.HasUnreadableApiKey) &&
                OpenAiCompatibleTranslator.IsDefaultEndpoint(endpoint))
            {
                var answer = confirmKey();
                if (answer == MessageBoxResult.Cancel)
                {
                    error = "已取消端点更改。";
                    return null;
                }
                if (answer == MessageBoxResult.No) config = config.WithApiKey("");
            }
            config = config.WithApiBaseUrl(endpoint);
        }

        return config with
        {
            TranslationMode = mode,
            Model = Model.Trim(),
            AiTimeoutMs = timeout,
            EnableAiContext = Context,
            DisableDeepSeekThinking = DisableThinking,
            AllowAiFallback = Fallback,
            EnableGoogleFallback = Google,
            Proxy = new ProxyConfig(proxyMode, proxyUri)
        };
    }

    public override string ToString() => nameof(TranslationDraft);
}
