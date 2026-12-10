using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OwTranslator.Core.Models;

namespace OwTranslator.Core.Storage;

public sealed class ConfigStore(string? path = null)
{
    private readonly string filePath = Path.GetFullPath(path ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OWTranslator", "config.json"));

    public AppConfig Load()
    {
        JsonObject root;
        try
        {
            using var file = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            root = JsonNode.Parse(file)?.AsObject() ?? throw new JsonException("Expected a configuration object.");
        }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }

        var config = root.Deserialize<AppConfig>() ?? throw new JsonException("Invalid configuration.");
        if (root["ProtectedApiKey"]?.GetValue<string>() is not { Length: > 0 } encrypted) return config;
        byte[] clear = ProtectedData.Unprotect(Convert.FromBase64String(encrypted), null, DataProtectionScope.CurrentUser);
        try { return config with { ApiKey = Encoding.UTF8.GetString(clear) }; }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    public void Save(AppConfig config)
    {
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

