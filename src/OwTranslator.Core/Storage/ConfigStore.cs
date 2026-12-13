using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OwTranslator.Core.Models;
using OwTranslator.Core.Translation;

namespace OwTranslator.Core.Storage;

public sealed class ConfigStore(string? path = null)
{
    public const int MaxConfigBytes = 1024 * 1024;
    private const string HotkeysMigrated = "HotkeysMigrated";
    internal string FilePath => filePath;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static ReadOnlySpan<byte> DpapiHeader =>
        [1, 0, 0, 0, 0xd0, 0x8c, 0x9d, 0xdf, 0x01, 0x15, 0xd1, 0x11, 0x8c, 0x7a, 0, 0xc0, 0x4f, 0xc2, 0x97, 0xeb];
    private readonly string filePath = Path.GetFullPath(path ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OWTranslator", "config.json"));

    private string? fileRecoveryNotice;
    private string? credentialRecoveryNotice;
    public string? RecoveryNotice => JoinNotices(fileRecoveryNotice, credentialRecoveryNotice);

    public AppConfig Load() => WithPathLock(LoadLocked);

    private AppConfig LoadLocked()
    {
        fileRecoveryNotice = null;
        credentialRecoveryNotice = null;
        ProtectLegacyBackups();
        RecoverMigration();
        byte[] original;
        try { original = ReadBounded(filePath); }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
        catch (InvalidDataException)
        {
            AddFileRecoveryNotice("配置文件超过 1 MiB，未读取原文件。当前使用默认设置。");
            return new();
        }

        try
        {
            JsonObject root = ReadObject(original);
            bool sanitize = SanitizeProxy(root);
            bool migrated = false;
            var config = ReadConfig(root, validate: false);
            if (config.Hotkeys is { } configuredHotkeys && root.ContainsKey(nameof(AppConfig.Hotkeys)) &&
                !root.ContainsKey(HotkeysMigrated))
            {
                config = config with { Hotkeys = MigratePreviousDefaultHotkeys(configuredHotkeys) };
                migrated = true;
            }
            if (config.HasAcceptedPrivacyNotice && !root.ContainsKey(nameof(AppConfig.EnableAiContext)))
            {
                config = config with { EnableAiContext = false };
                AddFileRecoveryNotice("旧版配置继续使用单句翻译。可在「翻译与网络」中手动开启短上下文。");
                migrated = true;
            }
            if (config.CaptureAnchor is { } anchor && !ValidAnchor(anchor))
            {
                config = config with { CaptureAnchor = null };
                AddFileRecoveryNotice("旧选区已失效，请重新框选。");
                migrated = true;
            }
            var checkedAnchors = NormalizeAnchors(config);
            if (checkedAnchors.CaptureAnchors != config.CaptureAnchors)
            {
                config = checkedAnchors;
                migrated = true;
            }
            if (config.CaptureAnchor is { } legacy && !config.CaptureAnchors.ContainsKey(legacy.Key))
            {
                config = config.WithCaptureAnchor(legacy);
                migrated = true;
            }
            Validate(config);
            var knownFields = JsonSerializer.SerializeToNode(config)!.AsObject();
            // Compare the dictionary as a field. Pruning resolution keys is an ordinary preference migration.
            bool needsProtectedBackup = sanitize || HasUnknownFields(root, knownFields, allowProtected: true);
            if (migrated || needsProtectedBackup)
            {
                var updated = SerializeProtected(config, knownFields);
                foreach (string field in new[] { "ProtectedApiKey", "ProtectedApiBaseUrl" })
                    if (root[field] is { } existing) updated[field] = existing.DeepClone();
                if (needsProtectedBackup)
                {
                    if (!AtomicJsonFile.Migrate(filePath, original, updated, MaxConfigBytes)) return LoadLocked();
                }
                else AtomicJsonFile.Write(filePath, updated, MaxConfigBytes);
            }
            UpdateCredentialRecoveryNotice(config);
            return config;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or FormatException)
        {
            string backup = AtomicJsonFile.Quarantine(filePath, original);
            AddFileRecoveryNotice($"配置文件损坏，已为当前 Windows 用户加密备份为 {backup}，并恢复默认设置。");
            return new();
        }
        finally { CryptographicOperations.ZeroMemory(original); }
    }

    private HotkeySettings MigratePreviousDefaultHotkeys(HotkeySettings configured)
    {
        var previousDefaults = new HotkeySettings("F6", "F7", "F8", "F9");
        var currentDefaults = new HotkeySettings();
        static string[] Keys(HotkeySettings keys) => [keys.Reply, keys.Calibrate, keys.Pause, keys.ToggleOverlay];
        var bindings = Keys(configured);
        var oldKeys = Keys(previousDefaults);
        var newKeys = Keys(currentDefaults);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < bindings.Length; i++)
        {
            string key = bindings[i]?.Trim() ?? throw new JsonException("Missing hotkey.");
            if (key.Equals(oldKeys[i], StringComparison.OrdinalIgnoreCase)) bindings[i] = newKeys[i];
            else if (!key.Equals(newKeys[i], StringComparison.OrdinalIgnoreCase)) used.Add(key);
        }

        // Earlier releases could persist a collision. Reserve custom keys first,
        // then move affected defaults back in order (F5 -> F6 -> F7 -> F8).
        bool conflict = false;
        for (int i = 0; i < bindings.Length; i++)
        {
            if (!bindings[i].Trim().Equals(newKeys[i], StringComparison.OrdinalIgnoreCase) || used.Add(newKeys[i]))
                continue;
            conflict = true;
            bindings[i] = !used.Contains(oldKeys[i]) ? oldKeys[i] : oldKeys.First(key => !used.Contains(key));
            used.Add(bindings[i]);
        }
        if (conflict)
            AddFileRecoveryNotice("升级时检测到快捷键冲突，已保留自定义键位并调整冲突的默认键。请在「悬浮窗与过滤」中查看。");
        return new(bindings[0], bindings[1], bindings[2], bindings[3]);
    }

    private void RecoverMigration()
    {
        string path = AtomicJsonFile.MigrationPath(filePath);
        if (!File.Exists(path)) return;
        if (File.Exists(filePath))
        {
            try { File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AddFileRecoveryNotice("已保留当前配置，旧迁移文件暂无法删除。");
            }
            return;
        }

        byte[] staged;
        try { staged = ReadBounded(path); }
        catch (InvalidDataException)
        {
            AddFileRecoveryNotice("未完成的配置迁移文件超过 1 MiB，未发布。");
            return;
        }
        try
        {
            var root = ReadObject(staged);
            var config = ReadConfig(root);
            if (HasUnknownFields(root, JsonSerializer.SerializeToNode(config)!.AsObject(), allowProtected: true))
                throw new JsonException("Unexpected fields in the staged configuration.");
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or FormatException)
        {
            AtomicJsonFile.Quarantine(path, staged, filePath);
            AddFileRecoveryNotice("未完成的配置迁移文件无效，已为当前 Windows 用户加密备份。");
            return;
        }
        finally { CryptographicOperations.ZeroMemory(staged); }

        if (AtomicJsonFile.PublishMigration(filePath)) AddFileRecoveryNotice("已恢复上次中断的配置迁移。");
    }

    private static byte[] ReadBounded(string path)
    {
        using var input = File.OpenRead(path);
        if (input.Length > MaxConfigBytes) throw new InvalidDataException("Configuration exceeds the size limit.");
        byte[] bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        return bytes;
    }

    private static JsonObject ReadObject(byte[] data) => JsonNode.Parse(data) as JsonObject ??
        throw new JsonException("Expected a configuration object.");

    private static AppConfig ReadConfig(JsonObject root, bool validate = true)
    {
        var config = root.Deserialize<AppConfig>() ?? throw new JsonException("Invalid configuration.");
        var encryptedKey = ReadProtected(root, "ProtectedApiKey");
        var encryptedBase = ReadProtected(root, "ProtectedApiBaseUrl");
        config = config with
        {
            ApiKey = encryptedKey.Value ?? "",
            UnreadableApiKey = encryptedKey.Unreadable,
            ApiBaseUrl = encryptedBase.Value ?? (encryptedBase.Unreadable == null
                ? root["ApiBaseUrl"]?.GetValue<string>() ?? AppConfig.DefaultApiBaseUrl
                : AppConfig.DefaultApiBaseUrl),
            UnreadableApiBaseUrl = encryptedBase.Unreadable
        };
        if (validate) Validate(config);
        return config;
    }

    private void ProtectLegacyBackups()
    {
        string directory = Path.GetDirectoryName(filePath)!;
        if (!Directory.Exists(directory)) return;
        int protectedCount = 0;
        int pendingCount = 0;
        try
        {
            foreach (string path in Directory.EnumerateFiles(directory, Path.GetFileName(filePath) + ".corrupt-*"))
            {
                try
                {
                    byte[] original = ReadBounded(path);
                    try { AtomicJsonFile.Quarantine(path, original, filePath); }
                    finally { CryptographicOperations.ZeroMemory(original); }
                    protectedCount++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or InvalidDataException)
                {
                    pendingCount++;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AddFileRecoveryNotice("无法检查全部旧版配置备份。");
        }
        if (protectedCount > 0) AddFileRecoveryNotice($"{protectedCount} 份旧版配置备份已为当前 Windows 用户加密。");
        if (pendingCount > 0) AddFileRecoveryNotice($"{pendingCount} 份旧版配置备份暂无法安全迁移，下次启动会重试。");
    }

    private static string? JoinNotices(string? first, string? second) =>
        first is null ? second : second is null ? first : first + Environment.NewLine + second;

    private void AddFileRecoveryNotice(string notice) => fileRecoveryNotice = JoinNotices(fileRecoveryNotice, notice);

    private void UpdateCredentialRecoveryNotice(AppConfig config) => credentialRecoveryNotice = JoinNotices(
        config.HasUnreadableApiKey ? "无法解密 API Key，原加密数据已保留。" : null,
        config.HasUnreadableApiBaseUrl
            ? "无法解密 API 端点，原加密数据已保留。请在「翻译与网络」中填写并保存端点后恢复 AI 通道。"
            : null);

    private static bool HasUnknownFields(JsonObject actual, JsonObject known, bool allowProtected = false)
    {
        foreach (var (name, value) in actual)
        {
            if (allowProtected && name is "ProtectedApiKey" or "ProtectedApiBaseUrl" or HotkeysMigrated) continue;
            if (allowProtected && name == nameof(AppConfig.CaptureAnchors) && value is JsonObject anchors)
            {
                var shape = JsonSerializer.SerializeToNode(new CaptureAnchor(0, 0, 1, 1, 1, 1))!.AsObject();
                if (anchors.Any(entry => entry.Value is JsonObject anchor && HasUnknownFields(anchor, shape))) return true;
                continue;
            }
            if (!known.TryGetPropertyValue(name, out var model)) return true;
            if (value is JsonObject child && model is JsonObject modelChild && HasUnknownFields(child, modelChild))
                return true;
        }
        return false;
    }

    private bool SanitizeProxy(JsonObject root)
    {
        if (root["Proxy"] is not JsonObject proxy || proxy["Address"] is not JsonValue address ||
            !address.TryGetValue<string>(out var raw) || !raw.Contains('@')) return false;
        proxy["Address"] = Uri.TryCreate(raw, UriKind.Absolute, out var uri) && uri.Host.Length > 0 &&
            uri.Scheme is "http" or "socks5" && uri.AbsolutePath == "/" && !raw.Contains('\\') &&
            uri.Query.Length == 0 && uri.Fragment.Length == 0
            ? new UriBuilder(uri) { UserName = "", Password = "" }.Uri.AbsoluteUri : null;
        AddFileRecoveryNotice("已从旧代理地址中移除用户名和密码。");
        return true;
    }

    private static (string? Value, string? Unreadable) ReadProtected(JsonObject root, string field)
    {
        if (!root.TryGetPropertyValue(field, out var raw)) return default;
        if (raw is not JsonValue value || !value.TryGetValue<string>(out var encrypted) || string.IsNullOrEmpty(encrypted))
            throw new JsonException("Invalid protected credential.");
        byte[] blob = Convert.FromBase64String(encrypted);
        try
        {
            if (!encrypted.Equals(Convert.ToBase64String(blob), StringComparison.Ordinal) || !HasDpapiEnvelope(blob))
                throw new JsonException("Invalid protected credential.");
            byte[] clear;
            try { clear = ProtectedData.Unprotect(blob, null, DataProtectionScope.CurrentUser); }
            catch (CryptographicException) { return (null, encrypted); }
            try { return (StrictUtf8.GetString(clear), null); }
            finally { CryptographicOperations.ZeroMemory(clear); }
        }
        finally { CryptographicOperations.ZeroMemory(blob); }
    }

    private static bool HasDpapiEnvelope(ReadOnlySpan<byte> blob)
    {
        // Current-user CryptProtectData v1, as emitted by ProtectedData. Validate the
        // complete field layout, including the empty description, before retaining a
        // blob that Windows cannot authenticate in this account.
        if (blob.Length < 84 || !blob.StartsWith(DpapiHeader) ||
            BinaryPrimitives.ReadUInt32LittleEndian(blob[20..]) != 1 ||
            new Guid(blob.Slice(24, 16)) == Guid.Empty) return false;
        blob = blob[44..]; // version, provider GUID, master-key version and GUID, flags
        return TryTakeField(ref blob, out var description) &&
            (description.IsEmpty || description.SequenceEqual<byte>([0, 0])) &&
            TrySkipAlgorithm(ref blob) &&
            TryTakeField(ref blob, out var salt) && !salt.IsEmpty &&
            TryTakeField(ref blob, out _) && // legacy HMAC key
            TrySkipAlgorithm(ref blob) &&
            TryTakeField(ref blob, out _) && // HMAC key
            TryTakeField(ref blob, out var encrypted) && !encrypted.IsEmpty &&
            TryTakeField(ref blob, out var signature) && !signature.IsEmpty &&
            blob.IsEmpty;
    }

    private static bool TrySkipAlgorithm(ref ReadOnlySpan<byte> remaining)
    {
        if (remaining.Length < 8 || BinaryPrimitives.ReadUInt32LittleEndian(remaining) == 0 ||
            BinaryPrimitives.ReadUInt32LittleEndian(remaining[4..]) == 0) return false;
        remaining = remaining[8..];
        return true;
    }

    private static bool TryTakeField(ref ReadOnlySpan<byte> remaining, out ReadOnlySpan<byte> field)
    {
        field = default;
        if (remaining.Length < 4) return false;
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(remaining);
        remaining = remaining[4..];
        if (length > remaining.Length) return false;
        field = remaining[..(int)length];
        remaining = remaining[(int)length..];
        return true;
    }

    private static void Validate(AppConfig config)
    {
        PolicyGate.ValidateConfiguration(config);
        if (!Enum.IsDefined(config.TranslationMode) || !Enum.IsDefined(config.OcrEngineMode) ||
            !Enum.IsDefined(config.OverlayPosition) || !Enum.IsDefined(config.Theme) ||
            config.Filters is null || config.Hotkeys is null || string.IsNullOrWhiteSpace(config.Model) ||
            config.Hotkeys.Reply is null || config.Hotkeys.Calibrate is null ||
            config.Hotkeys.Pause is null || config.Hotkeys.ToggleOverlay is null ||
            (config.CaptureAnchor is { } anchor && !ValidAnchor(anchor)) ||
            config.CaptureAnchors is null || config.CaptureAnchors.Count > AppConfig.MaxCaptureAnchors ||
            config.CaptureAnchors.Any(entry => entry.Value == null ||
                entry.Key != entry.Value.Key || !ValidAnchor(entry.Value)) ||
            config.QuickCallouts.IsDefault || config.QuickCallouts.Length > AppConfig.MaxQuickCallouts ||
            config.QuickCallouts.Any(text => string.IsNullOrWhiteSpace(text) ||
                text.Length > AppConfig.MaxCalloutLength || text.Any(char.IsControl)) ||
            config.QuickCallouts.Distinct(StringComparer.Ordinal).Count() != config.QuickCallouts.Length ||
            config.OcrLanguagePriority.IsDefault || config.OcrLanguagePriority.Any(string.IsNullOrWhiteSpace) ||
            config.MaxVisibleLines < 1 || !double.IsFinite(config.OverlayGapDip) ||
            !double.IsFinite(config.FontSizeDip) || !double.IsFinite(config.OverlayOpacity) ||
            !double.IsFinite(config.OverlayMaxWidthDip) || !double.IsFinite(config.Filters.HighChannelConfidence))
            throw new ArgumentException("Invalid configuration values.");
    }

    private static bool ValidAnchor(CaptureAnchor anchor) =>
        anchor.X >= 0 && anchor.Y >= 0 && anchor.Width > 0 && anchor.Height > 0 &&
        (long)anchor.X + anchor.Width <= anchor.ClientWidth &&
        (long)anchor.Y + anchor.Height <= anchor.ClientHeight;

    internal static AppConfig NormalizeAnchors(AppConfig config)
    {
        if (config.CaptureAnchors is not { Count: > AppConfig.MaxCaptureAnchors } anchors) return config;
        if (anchors.Any(entry => entry.Value == null || entry.Key != entry.Value.Key || !ValidAnchor(entry.Value)))
            throw new ArgumentException("Invalid capture anchors.");
        return config with { CaptureAnchors = AppConfig.LimitCaptureAnchors(anchors, config.CaptureAnchor?.Key) };
    }

    public void Save(AppConfig config) => WithPathLock(() => { SaveLocked(config); return true; });

    private void SaveLocked(AppConfig config)
    {
        config = NormalizeAnchors(config);
        Validate(config);
        AtomicJsonFile.Write(filePath, SerializeProtected(config, JsonSerializer.SerializeToNode(config)!.AsObject()), MaxConfigBytes);
        UpdateCredentialRecoveryNotice(config);
    }

    private static JsonObject SerializeProtected(AppConfig config, JsonObject root)
    {
        root[HotkeysMigrated] = true;
        WriteProtected(root, "ProtectedApiKey", config.ApiKey, config.UnreadableApiKey);
        WriteProtected(root, "ProtectedApiBaseUrl",
            config.ApiBaseUrl == AppConfig.DefaultApiBaseUrl ? "" : config.ApiBaseUrl, config.UnreadableApiBaseUrl);
        return root;
    }

    private static void WriteProtected(JsonObject root, string field, string value, string? unreadable)
    {
        if (value.Length == 0)
        {
            if (unreadable != null) root[field] = unreadable;
            return;
        }
        byte[] clear = Encoding.UTF8.GetBytes(value);
        try { root[field] = Convert.ToBase64String(ProtectedData.Protect(clear, null, DataProtectionScope.CurrentUser)); }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    private T WithPathLock<T>(Func<T> action)
    {
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(filePath.ToUpperInvariant())));
        using var mutex = new Mutex(false, @"Local\OWTranslator.Config." + key);
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(5))) throw new IOException("The configuration is busy.");
        }
        catch (AbandonedMutexException) { }
        try { return action(); }
        finally { mutex.ReleaseMutex(); }
    }
}
