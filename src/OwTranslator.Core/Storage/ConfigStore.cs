using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OwTranslator.Core.Models;
using OwTranslator.Core.Translation;

namespace OwTranslator.Core.Storage;

public sealed class ConfigStore(string? path = null)
{
    private readonly string filePath = Path.GetFullPath(path ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OWTranslator", "config.json"));

    public string? RecoveryNotice { get; private set; }

    public AppConfig Load()
    {
        RecoveryNotice = null;
        JsonObject root;
        AppConfig config;
        try
        {
            using (var file = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                root = JsonNode.Parse(file) as JsonObject ?? throw new JsonException("Expected a configuration object.");

            // Versions before proxy validation could also retain a hidden address in direct/system mode.
            // Remove legacy userinfo before validating other settings or making a recovery copy.
            if (root["Proxy"] is JsonObject proxy && proxy["Address"] is JsonValue address &&
                address.TryGetValue<string>(out var raw) && raw.Contains('@'))
            {
                // A malformed hidden address such as "user:password@host" has no URI
                // authority. Discard it instead of copying ambiguous credentials to disk.
                proxy["Address"] = Uri.TryCreate(raw, UriKind.Absolute, out var uri) && uri.Host.Length > 0 &&
                    uri.Scheme is "http" or "socks5" && uri.AbsolutePath == "/" && !raw.Contains('\\') &&
                    uri.Query.Length == 0 && uri.Fragment.Length == 0
                    ? new UriBuilder(uri) { UserName = "", Password = "" }.Uri.AbsoluteUri : null;
                AtomicJsonFile.Write(filePath, root);
                RecoveryNotice = "已从旧代理地址中移除用户名和密码。";
            }

            config = root.Deserialize<AppConfig>() ?? throw new JsonException("Invalid configuration.");
            Validate(config);
        }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or FormatException)
        {
            string backup = AtomicJsonFile.Quarantine(filePath);
            RecoveryNotice = $"配置文件损坏，已备份为 {backup}，并恢复默认设置。";
            return new();
        }

        try
        {
            if (root["ProtectedApiKey"]?.GetValue<string>() is not { Length: > 0 } encrypted) return config;
            byte[] clear = ProtectedData.Unprotect(Convert.FromBase64String(encrypted), null, DataProtectionScope.CurrentUser);
            try { return config with { ApiKey = Encoding.UTF8.GetString(clear) }; }
            finally { CryptographicOperations.ZeroMemory(clear); }
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or InvalidOperationException)
        {
            RecoveryNotice = $"{RecoveryNotice} 无法解密 API Key，请在翻译设置中重新输入。其他配置已保留。".TrimStart();
            return config;
        }
    }

    private static void Validate(AppConfig config)
    {
        PolicyGate.ValidateConfiguration(config);
        if (!Enum.IsDefined(config.TranslationMode) || !Enum.IsDefined(config.OcrEngineMode) ||
            !Enum.IsDefined(config.OverlayPosition) || !Enum.IsDefined(config.Theme) ||
            config.Filters is null || config.Hotkeys is null || string.IsNullOrWhiteSpace(config.Model) ||
            config.Hotkeys.Reply is null || config.Hotkeys.Calibrate is null ||
            config.Hotkeys.Pause is null || config.Hotkeys.ToggleOverlay is null ||
            config.OcrLanguagePriority.IsDefault || config.OcrLanguagePriority.Any(string.IsNullOrWhiteSpace) ||
            config.MaxVisibleLines < 1 || !double.IsFinite(config.OverlayGapDip) ||
            !double.IsFinite(config.FontSizeDip) || !double.IsFinite(config.OverlayOpacity) ||
            !double.IsFinite(config.OverlayMaxWidthDip) || !double.IsFinite(config.Filters.HighChannelConfidence))
            throw new ArgumentException("Invalid configuration values.");
    }

    public void Save(AppConfig config)
    {
        Validate(config);
        var root = JsonSerializer.SerializeToNode(config)!.AsObject();
        if (!string.IsNullOrEmpty(config.ApiKey))
        {
            byte[] clear = Encoding.UTF8.GetBytes(config.ApiKey);
            try
            {
                root["ProtectedApiKey"] = Convert.ToBase64String(
                    ProtectedData.Protect(clear, null, DataProtectionScope.CurrentUser));
            }
            finally { CryptographicOperations.ZeroMemory(clear); }
        }
        AtomicJsonFile.Write(filePath, root);
    }
}

