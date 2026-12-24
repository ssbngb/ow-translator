using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using OwTranslator.Core.Models;
using OwTranslator.Core.Storage;
using OwTranslator.Core.Translation;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class ConfigStoreTests
{
    [Fact]
    public void StartupUpdateCheckDefaultsOnForExistingConfigAndOptOutPersists()
    {
        using var folder = new TempConfigDirectory();
        string path = Path.Combine(folder.Path, "config.json");
        File.WriteAllText(path, "{}");
        var store = new ConfigStore(path);
        Assert.True(store.Load().CheckUpdatesOnStartup);
        store.Save(store.Load() with { CheckUpdatesOnStartup = false });
        Assert.False(new ConfigStore(path).Load().CheckUpdatesOnStartup);
    }

    [Fact]
    public void PreviousDefaultHotkeysMigrateOnLoadAndArePersisted()
    {
        using var folder = new TempConfigDirectory();
        string path = Path.Combine(folder.Path, "config.json");
        File.WriteAllText(path, """
            {"Hotkeys":{"Reply":"F6","Calibrate":"F7","Pause":"F8","ToggleOverlay":"F9"}}
            """);
        var store = new ConfigStore(path);

        var config = store.Load();

        Assert.Equal(new HotkeySettings("F5", "F6", "F7", "F8"), config.Hotkeys);
        var savedHotkeys = JsonNode.Parse(File.ReadAllText(path))!["Hotkeys"]!;
        Assert.Equal("F5", savedHotkeys["Reply"]!.GetValue<string>());
        Assert.Equal("F6", savedHotkeys["Calibrate"]!.GetValue<string>());
        Assert.Equal("F7", savedHotkeys["Pause"]!.GetValue<string>());
        Assert.Equal("F8", savedHotkeys["ToggleOverlay"]!.GetValue<string>());
    }

    [Fact]
    public void HotkeyMigrationPreservesBindingsThatDifferFromPreviousDefaults()
    {
        using var folder = new TempConfigDirectory();
        string path = Path.Combine(folder.Path, "config.json");
        File.WriteAllText(path, """
            {"Hotkeys":{"Reply":"Ctrl+R","Calibrate":"F7","Pause":"Alt+P","ToggleOverlay":"F9"}}
            """);

        var config = new ConfigStore(path).Load();

        Assert.Equal(new HotkeySettings("Ctrl+R", "F6", "Alt+P", "F8"), config.Hotkeys);
    }

    [Fact]
    public void HotkeyMigrationPreservesOldBindingsWhenNewDefaultsWouldCollideWithCustomization()
    {
        using var folder = new TempConfigDirectory();
        string path = Path.Combine(folder.Path, "config.json");
        var saved = new HotkeySettings("F6", "F7", "F8", "F5");
        File.WriteAllText(path, """
            {"Hotkeys":{"Reply":"F6","Calibrate":"F7","Pause":"F8","ToggleOverlay":"F5"}}
            """);

        var store = new ConfigStore(path);
        var config = store.Load();

        Assert.Equal(saved, config.Hotkeys);
        Assert.Contains("快捷键", store.RecoveryNotice);
        Assert.Contains("冲突", store.RecoveryNotice);
        Assert.Equal(saved, store.Load().Hotkeys);
        Assert.Null(store.RecoveryNotice);
    }

    [Fact]
    public void HotkeyMigrationKeepsTheOriginalPauseBindingWhenOverlayUsesF7()
    {
        using var folder = new TempConfigDirectory();
        string path = Path.Combine(folder.Path, "config.json");
        File.WriteAllText(path, """
            {"Hotkeys":{"Reply":"Ctrl+R","Calibrate":"Ctrl+C","Pause":"F8","ToggleOverlay":"F7"}}
            """);
        var store = new ConfigStore(path);
        Assert.Equal(new HotkeySettings("Ctrl+R", "Ctrl+C", "F8", "F7"), store.Load().Hotkeys);
    }

    [Fact]
    public void HotkeyMigrationRepairsPreviouslyPersistedCollision()
    {
        using var folder = new TempConfigDirectory();
        string path = Path.Combine(folder.Path, "config.json");
        File.WriteAllText(path, """
            {"Hotkeys":{"Reply":"F5","Calibrate":"F6","Pause":"F7","ToggleOverlay":"F5"}}
            """);
        var store = new ConfigStore(path);
        var expected = new HotkeySettings("F6", "F7", "F8", "F5");

        Assert.Equal(expected, store.Load().Hotkeys);
        Assert.Contains("冲突", store.RecoveryNotice);
        Assert.Equal(expected, new ConfigStore(path).Load().Hotkeys);
    }

    [Fact]
    public void HotkeyMigrationRespectsNewlySavedBindingsEvenWhenTheyMatchOldDefaults()
    {
        using var folder = new TempConfigDirectory();
        string path = Path.Combine(folder.Path, "config.json");
        var saved = new HotkeySettings("F6", "F7", "F8", "F9");
        new ConfigStore(path).Save(new AppConfig { Hotkeys = saved });

        Assert.Equal(saved, new ConfigStore(path).Load().Hotkeys);
    }

    [Fact]
    public void V013ConfigKeepsSavedModelAndMigratesAnchorAndSafeDefaults()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(folder.FullName, "config.json");
            File.WriteAllText(path, """
                {"Model":"gateway-custom-v013","CaptureAnchor":{"X":10,"Y":20,"Width":160,"Height":80,"ClientWidth":1920,"ClientHeight":1080}}
                """);
            var store = new ConfigStore(path);
            var config = store.Load();
            Assert.Equal("gateway-custom-v013", config.Model);
            Assert.Equal(5000, config.AiTimeoutMs);
            Assert.True(config.EnableAiContext);
            Assert.False(config.ReplyConfirmBeforeCopy);
            Assert.False(config.ShowOriginalInOverlay);
            Assert.False(config.LaunchAtStartup);
            Assert.False(config.StartMinimizedToTray);
            Assert.False(config.AutoMonitorOnGameLaunch);
            Assert.Equal(6, config.QuickCallouts.Length);
            Assert.Equal(config.CaptureAnchor, config.CaptureAnchors["1920x1080"]);
            Assert.Contains("CaptureAnchors", File.ReadAllText(path));

            var second = new CaptureAnchor(30, 40, 180, 90, 2560, 1440);
            store.Save(config.WithCaptureAnchor(second) with
            {
                AiTimeoutMs = 8000, ShowOriginalInOverlay = true, OverlayPosition = OverlayPosition.Right,
                QuickCallouts = ["等大招一起进", "集合"]
            });
            var persisted = store.Load();
            Assert.Equal(config.CaptureAnchor, persisted.FindCaptureAnchor(1920, 1080));
            Assert.Equal(second, persisted.FindCaptureAnchor(2560, 1440));
            Assert.Null(persisted.FindCaptureAnchor(1280, 720));
            Assert.Equal(OverlayPosition.Right, persisted.OverlayPosition);
            Assert.True(persisted.ShowOriginalInOverlay);
            Assert.Equal(["等大招一起进", "集合"], persisted.QuickCallouts.ToArray());
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(-1, 160)]
    [InlineData(0, 0)]
    public void InvalidLegacyAnchorIsRemovedAcrossTwoLoadsWithoutLosingDpapiOrHotkeys(int x, int width)
    {
        using var folder = new TempConfigDirectory();
        string path = Path.Combine(folder.Path, "config.json");
        var store = new ConfigStore(path);
        var hotkeys = new HotkeySettings("Ctrl+F6", "Ctrl+F7", "Ctrl+F8", "Ctrl+F9");
        store.Save(new AppConfig { Hotkeys = hotkeys }.WithApiKey("synthetic-dpapi-fixture"));
        var root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        string protectedKey = root["ProtectedApiKey"]!.GetValue<string>();
        root["CaptureAnchor"] = System.Text.Json.JsonSerializer.SerializeToNode(new CaptureAnchor(x, 12, width, 50, 1920, 1080));
        File.WriteAllText(path, root.ToJsonString());
        for (int load = 0; load < 2; load++)
        {
            var loaded = store.Load();
            Assert.Null(loaded.CaptureAnchor);
            Assert.Empty(loaded.CaptureAnchors);
            Assert.Equal(hotkeys, loaded.Hotkeys);
            Assert.Equal("synthetic-dpapi-fixture", loaded.ApiKey);
            if (load == 0) Assert.Contains("旧选区已失效，请重新框选", store.RecoveryNotice);
            Assert.Equal(protectedKey, JsonNode.Parse(File.ReadAllText(path))!["ProtectedApiKey"]!.GetValue<string>());
            Assert.Empty(Directory.GetFiles(folder.Path, "*.dpapi-backup-*"));
        }
    }

    [Fact]
    public void AcceptedLegacyConfigKeepsSingleMessageDefaultButFreshInstallCanOptInViaNotice()
    {
        using var folder = new TempConfigDirectory();
        string path = Path.Combine(folder.Path, "config.json");
        var store = new ConfigStore(path);
        Assert.True(store.Load().EnableAiContext);
        File.WriteAllText(path, """{"HasAcceptedPrivacyNotice":true,"TranslationMode":1,"Model":"legacy-fixture"}""");
        var upgraded = store.Load();
        Assert.True(upgraded.HasAcceptedPrivacyNotice);
        Assert.False(upgraded.EnableAiContext);
        Assert.Contains("手动开启短上下文", store.RecoveryNotice);
        Assert.False(store.Load().EnableAiContext);
        store.Save(upgraded with { EnableAiContext = true });
        Assert.True(store.Load().EnableAiContext);
    }

    [Fact]
    public void ConfigByteLimitAndResolutionCapApplyOnLoadAndAtomicSave()
    {
        using var folder = new TempConfigDirectory();
        string path = Path.Combine(folder.Path, "config.json");
        var store = new ConfigStore(path);
        File.WriteAllBytes(path, new byte[ConfigStore.MaxConfigBytes + 1]);
        Assert.Equal(ConfigStore.MaxConfigBytes + 1L, new FileInfo(path).Length);
        Assert.Equal(AppConfig.DefaultAiModel, store.Load().Model);
        Assert.Contains("超过 1 MiB", store.RecoveryNotice);
        Assert.Equal(ConfigStore.MaxConfigBytes + 1L, new FileInfo(path).Length);

        var anchors = Enumerable.Range(2000, 20).Select(w => new CaptureAnchor(10, 12, 160, 50, w, 1080)).ToArray();
        var config = new AppConfig
        {
            CaptureAnchor = anchors[^1],
            CaptureAnchors = System.Collections.Immutable.ImmutableDictionary.CreateRange(anchors.Select(a => KeyValuePair.Create(a.Key, a)))
        };
        var expected = anchors.Take(15).Append(anchors[^1]).Select(a => a.Key).Order();
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(config));
        Assert.Equal(expected, store.Load().CaptureAnchors.Keys.Order());
        Assert.Equal(expected, store.Load().CaptureAnchors.Keys.Order());
        store.Save(config);
        Assert.Equal(expected, store.Load().CaptureAnchors.Keys.Order());

        byte[] before = File.ReadAllBytes(path);
        Assert.Throws<InvalidDataException>(() => store.Save(config with { Model = new string('m', ConfigStore.MaxConfigBytes) }));
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(1499)]
    [InlineData(8001)]
    public void InvalidAiTimeoutDoesNotReplacePersistedSettings(int invalid)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var store = new ConfigStore(Path.Combine(folder.FullName, "config.json"));
            store.Save(new AppConfig { AiTimeoutMs = 1500 });
            Assert.Throws<ArgumentOutOfRangeException>(() => store.Save(new AppConfig { AiTimeoutMs = invalid }));
            Assert.Equal(1500, store.Load().AiTimeoutMs);
        }
        finally { folder.Delete(recursive: true); }
    }
    [Fact]
    public void LegacyGatewayIsMigratedAndOnlyWhitelistedFieldsSurvive()
    {
        using var folder = new TempConfigDirectory();
        string path = Path.Combine(folder.Path, "config.json");
        const string endpoint = "https://gateway.example/compatible-mode/private-fixture/v1";
        File.WriteAllText(path, $$$"""{"ApiBaseUrl":"{{{endpoint}}}","ApiKey":"old-clear-key","Unknown":"discard-me","Proxy":{"Mode":0,"Extra":"discard-nested"},"MaxVisibleLines":5}""");
        string legacyBackup = path + ".corrupt-old";
        File.WriteAllText(legacyBackup, "fixture that should be encrypted");
        var store = new ConfigStore(path);
        Assert.Equal(endpoint, store.Load().ApiBaseUrl);
        string saved = File.ReadAllText(path);
        Assert.Contains("ProtectedApiBaseUrl", saved);
        Assert.DoesNotContain("private-fixture", saved);
        Assert.DoesNotContain("old-clear-key", saved);
        Assert.DoesNotContain("discard-me", saved);
        Assert.DoesNotContain("discard-nested", saved);
        Assert.False(File.Exists(legacyBackup));
        Assert.Equal(2, Directory.GetFiles(folder.Path, "config.json.dpapi-backup-*").Length);
        Assert.Equal(endpoint, new ConfigStore(path).Load().ApiBaseUrl);
    }

    private sealed class TempConfigDirectory : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
        public string Path => directory.FullName;
        public void Dispose() => directory.Delete(recursive: true);
    }

    [Theory]
    [InlineData(ProxyMode.Direct)]
    [InlineData(ProxyMode.System)]
    [InlineData(ProxyMode.Http)]
    [InlineData(ProxyMode.Socks5)]
    public void CredentialBearingProxyCannotBeSavedAndLegacyFileIsSanitized(ProxyMode mode)
    {
        string folder = Directory.CreateTempSubdirectory().FullName;
        string path = Path.Combine(folder, "config.json");
        string scheme = mode == ProxyMode.Socks5 ? "socks5" : "http";
        string uri = $"{scheme}://name:private-password@localhost:8080/";
        try
        {
            var store = new ConfigStore(path);
            Assert.Throws<ArgumentException>(() => store.Save(new() { Proxy = new(mode, new Uri(uri)) }));
            Assert.False(File.Exists(path));
            File.WriteAllText(path, $$"""{"Proxy":{"Mode":{{(int)mode}},"Address":"{{uri}}"},"MaxVisibleLines":4}""");
            var config = store.Load();
            Assert.NotNull(store.RecoveryNotice);
            Assert.Equal(4, config.MaxVisibleLines);
            Assert.Equal(mode, config.Proxy.Mode);
            Assert.Equal($"{scheme}://localhost:8080/", config.Proxy.Address!.AbsoluteUri);
            Assert.DoesNotContain("private-password", File.ReadAllText(path));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Theory]
    [InlineData("{")]
    [InlineData("""{"Proxy":{"Address":"http://sample:private-password@localhost/"},"broken":""")]
    [InlineData("null")]
    [InlineData("""{"Hotkeys":null}""")]
    [InlineData("""{"Filters":null}""")]
    [InlineData("""{"TranslationMode":999}""")]
    public void UnreadableSettingsPreserveOriginalAndUseDefaults(string bad)
    {
        string folder = Directory.CreateTempSubdirectory().FullName;
        string path = Path.Combine(folder, "config.json");
        try
        {
            File.WriteAllText(path, bad);
            var store = new ConfigStore(path);
            Assert.Equal(TranslationMode.Free, store.Load().TranslationMode);
            Assert.NotNull(store.RecoveryNotice);
            Assert.False(File.Exists(path));
            byte[] backup = File.ReadAllBytes(Assert.Single(Directory.GetFiles(folder, "config.json.dpapi-backup-*")));
            var clear = System.Security.Cryptography.ProtectedData.Unprotect(backup, null,
                System.Security.Cryptography.DataProtectionScope.CurrentUser);
            Assert.Equal(bad, System.Text.Encoding.UTF8.GetString(clear));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public void UnreadableDpapiFieldsSurviveOrdinarySaveAndCanBeExplicitlyCleared()
    {
        using var folder = new TempConfigDirectory();
        string path = Path.Combine(folder.Path, "config.json");
        string encryptedKey = MakeUnreadableDpapi("synthetic-key");
        string encryptedBase = MakeUnreadableDpapi("https://gateway.example/v1");
        File.WriteAllText(path, $$"""{"MaxVisibleLines":4,"Model":"custom-model","ProtectedApiKey":"{{encryptedKey}}","ProtectedApiBaseUrl":"{{encryptedBase}}"}""");
        var store = new ConfigStore(path);
        var config = store.Load();
        Assert.Equal((4, "custom-model", ""), (config.MaxVisibleLines, config.Model, config.ApiKey));
        Assert.True(config.HasUnreadableApiKey);
        Assert.True(config.HasUnreadableApiBaseUrl);
        Assert.Contains("API Key", store.RecoveryNotice);
        Assert.Contains("API 端点", store.RecoveryNotice);

        store.Save(config with
        {
            MaxVisibleLines = 5,
            Filters = config.Filters with { EnableTeam = false }
        });
        var persisted = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.Equal(encryptedKey, persisted["ProtectedApiKey"]!.GetValue<string>());
        Assert.Equal(encryptedBase, persisted["ProtectedApiBaseUrl"]!.GetValue<string>());
        config = store.Load();
        Assert.False(config.Filters.EnableTeam);
        store.Save(config.WithApiKey("").WithApiBaseUrl(AppConfig.DefaultApiBaseUrl));
        Assert.Null(store.RecoveryNotice);
        Assert.DoesNotContain("ProtectedApi", File.ReadAllText(path));
        store.Save(config.WithApiKey("replacement").WithApiBaseUrl("https://replacement.example/v1"));
        var replaced = store.Load();
        Assert.Equal("replacement", replaced.ApiKey);
        Assert.Equal("https://replacement.example/v1", replaced.ApiBaseUrl);
        Assert.Null(store.RecoveryNotice);
    }

    [Theory]
    [InlineData("ProtectedApiKey", "%%%")]
    [InlineData("ProtectedApiKey", "bm90IGEgd2luZG93cyBjcmVkZW50aWFs")]
    [InlineData("ProtectedApiBaseUrl", "https://gateway.example/private-fixture/v1")]
    [InlineData("ProtectedApiBaseUrl", "AQAAANCMnd8BFdERjHoAwE/Cl+s=")]
    public void InvalidCredentialIsIsolatedWithTheOriginalInDpapi(string field, string value)
    {
        using var folder = new TempConfigDirectory();
        string path = Path.Combine(folder.Path, "config.json");
        string original = new JsonObject { [field] = value, ["TranslationMode"] = (int)TranslationMode.Ai }.ToJsonString();
        File.WriteAllText(path, original);
        var store = new ConfigStore(path);
        var config = store.Load();
        Assert.Equal(TranslationMode.Free, config.TranslationMode);
        Assert.False(config.HasUnreadableApiKey);
        Assert.False(config.HasUnreadableApiBaseUrl);
        Assert.False(File.Exists(path));
        string encrypted = Assert.Single(Directory.GetFiles(folder.Path, "config.json.dpapi-backup-*"));
        byte[] blob = File.ReadAllBytes(encrypted);
        Assert.False(blob.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(original)));
        Assert.Equal(original, Encoding.UTF8.GetString(ProtectedData.Unprotect(blob, null, DataProtectionScope.CurrentUser)));
        store.Save(config with { MaxVisibleLines = 4 });
        Assert.DoesNotContain(field, File.ReadAllText(path));
    }

    [Fact]
    public async Task UnreadableEndpointBlocksDefaultAiDispatchAndProbeUntilExplicitUpdate()
    {
        using var folder = new TempConfigDirectory();
        string path = Path.Combine(folder.Path, "config.json");
        var store = new ConfigStore(path);
        store.Save(new AppConfig { TranslationMode = TranslationMode.Ai, AllowAiFallback = false }.WithApiKey("synthetic-old-key"));
        var persisted = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        persisted["ProtectedApiBaseUrl"] = MakeUnreadableDpapi("https://former-gateway.example/compatible-mode/v1");
        File.WriteAllText(path, persisted.ToJsonString());
        var config = store.Load();
        Assert.True(config.HasUnreadableApiBaseUrl);
        Assert.Equal("synthetic-old-key", config.ApiKey);
        int clients = 0;
        var handler = new ProbeHandler();
        using var gate = new PolicyGate(config, (_, _) => { clients++; return handler; });
        var translator = new HybridTranslator(gate, new GlossaryStore());
        long generation = gate.Snapshot.Generation;
        var request = new TranslationRequest("private synthetic chat", DetectedLanguage.English,
            DetectedLanguage.Chinese, TranslationDirection.Incoming, generation);
        Assert.Null(await translator.TranslateAsync(request, TimeSpan.FromSeconds(3), default));
        Assert.False(await translator.TestConnectivityAsync());
        using var bypass = new HttpRequestMessage(HttpMethod.Post, AppConfig.DefaultApiBaseUrl + "/v1/chat/completions");
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            gate.SendAsync(ProviderId.OpenAiCompatible, bypass, generation, null, default));
        Assert.Equal(0, clients);

        gate.UpdatePolicy(config.WithApiBaseUrl(AppConfig.DefaultApiBaseUrl).WithApiKey(""));
        Assert.True(gate.Snapshot.Generation > generation);
        Assert.True(await translator.TestConnectivityAsync());
        Assert.Equal(1, clients);
        Assert.Equal("api.deepseek.com", handler.Host);
        Assert.False(handler.HadAuthorization);
    }

    private sealed class ProbeHandler : HttpMessageHandler
    {
        public string? Host { get; private set; }
        public bool HadAuthorization { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Host = request.RequestUri?.Host;
            HadAuthorization = request.Headers.Authorization != null;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"finish_reason":"stop","message":{"content":"你好"}}]}""")
            });
        }
    }

    private static string MakeUnreadableDpapi(string value) => Convert.ToBase64String(
        ProtectedData.Protect(Encoding.UTF8.GetBytes(value), "test context"u8.ToArray(), DataProtectionScope.CurrentUser));

    [Fact]
    public void BusyLegacyRecoveryDoesNotBlockOtherBackupsOrCurrentSettings()
    {
        using var folder = new TempConfigDirectory();
        string path = Path.Combine(folder.Path, "config.json");
        string busy = path + ".corrupt-busy";
        string available = path + ".corrupt-available";
        File.WriteAllText(busy, "synthetic busy backup");
        File.WriteAllText(available, "synthetic available backup");
        var store = new ConfigStore(path);
        store.Save(new AppConfig { MaxVisibleLines = 4 });
        using (File.Open(busy, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(4, store.Load().MaxVisibleLines);
            Assert.Contains("暂无法安全迁移", store.RecoveryNotice);
            Assert.True(File.Exists(busy));
            Assert.False(File.Exists(available));
            Assert.Single(Directory.GetFiles(folder.Path, "config.json.dpapi-backup-*"));
        }
        Assert.Equal(4, store.Load().MaxVisibleLines);
        Assert.False(File.Exists(busy));
        Assert.Equal(2, Directory.GetFiles(folder.Path, "config.json.dpapi-backup-*").Length);
    }

    [Fact]
    public void LegacyDeleteFailureReusesEncryptedBackupUntilRetrySucceeds()
    {
        using var folder = new TempConfigDirectory();
        string path = Path.Combine(folder.Path, "config.json");
        string retained = path + ".corrupt-readonly";
        File.WriteAllText(retained, "synthetic recovery fixture");
        File.SetAttributes(retained, FileAttributes.ReadOnly);
        var store = new ConfigStore(path);
        try
        {
            store.Load();
            Assert.Contains("暂无法安全迁移", store.RecoveryNotice);
            string backup = Assert.Single(Directory.GetFiles(folder.Path, "config.json.dpapi-backup-*"));
            store.Load();
            Assert.Equal(backup, Assert.Single(Directory.GetFiles(folder.Path, "config.json.dpapi-backup-*")));
        }
        finally { File.SetAttributes(retained, FileAttributes.Normal); }
        store.Load();
        Assert.False(File.Exists(retained));
        Assert.Single(Directory.GetFiles(folder.Path, "config.json.dpapi-backup-*"));
    }

    [Fact]
    public void MigratingSnapshotCannotRemoveAConcurrentReplacement()
    {
        using var folder = new TempConfigDirectory();
        string path = Path.Combine(folder.Path, "config.json");
        File.WriteAllText(path, """{"UnknownLegacy":true}""");
        byte[] parsedSnapshot = File.ReadAllBytes(path);
        const string concurrent = """{"MaxVisibleLines":4}""";
        string incoming = Path.Combine(folder.Path, "incoming.json");
        File.WriteAllText(incoming, concurrent);
        File.Move(incoming, path, overwrite: true);
        Assert.Throws<IOException>(() => AtomicJsonFile.Migrate(path, parsedSnapshot, new AppConfig()));
        Assert.Equal(concurrent, File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(folder.Path, "config.json.dpapi-backup-*"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InterruptedMigrationRestoresDpapiConfigUnlessANewPrimaryExists(bool concurrent)
    {
        using var folder = new TempConfigDirectory();
        string path = Path.Combine(folder.Path, "config.json");
        string staged = AtomicJsonFile.MigrationPath(path);
        var intended = new AppConfig { Model = "retained-model", MaxVisibleLines = 9,
            TranslationMode = TranslationMode.LocalOnly, Filters = new() { EnableTeam = false } }
            .WithApiKey("synthetic-migration-key").WithApiBaseUrl("https://gateway.example/compatible-mode/v1");
        new ConfigStore(staged).Save(intended);
        Assert.DoesNotContain(intended.ApiKey, File.ReadAllText(staged));
        Assert.DoesNotContain(intended.ApiBaseUrl, File.ReadAllText(staged));
        byte[] original = Encoding.UTF8.GetBytes("""{"Model":"retained-model","UnknownLegacy":true}""");
        File.WriteAllBytes(path, original);
        string backup = AtomicJsonFile.Quarantine(path, original);
        Assert.False(File.Exists(path));

        if (concurrent) new ConfigStore(path).Save(new AppConfig { Model = "new-primary", MaxVisibleLines = 3 });
        var store = new ConfigStore(path);
        var loaded = store.Load();
        Assert.False(File.Exists(staged));
        Assert.True(File.Exists(path));
        Assert.Equal(original, ProtectedData.Unprotect(File.ReadAllBytes(Path.Combine(folder.Path, backup)), null,
            DataProtectionScope.CurrentUser));
        if (concurrent)
        {
            Assert.Equal(("new-primary", 3, ""), (loaded.Model, loaded.MaxVisibleLines, loaded.ApiKey));
            Assert.Null(store.RecoveryNotice);
        }
        else
        {
            Assert.Equal((intended.Model, intended.MaxVisibleLines, intended.ApiKey, intended.ApiBaseUrl,
                intended.TranslationMode, intended.Filters), (loaded.Model, loaded.MaxVisibleLines, loaded.ApiKey,
                loaded.ApiBaseUrl, loaded.TranslationMode, loaded.Filters));
            Assert.Contains("已恢复上次中断的配置迁移", store.RecoveryNotice);
            Assert.Equal(intended.ApiKey, store.Load().ApiKey);
        }
    }

    [Fact]
    public void InvalidMigrationStageIsEncryptedRatherThanPublished()
    {
        using var folder = new TempConfigDirectory();
        string path = Path.Combine(folder.Path, "config.json");
        string staged = AtomicJsonFile.MigrationPath(path);
        byte[] invalid = """{"Model":"legacy","ApiBaseUrl":"https://example.test/private-fixture/v1"}"""u8.ToArray();
        File.WriteAllBytes(staged, invalid);

        var store = new ConfigStore(path);
        Assert.Equal(new AppConfig().Model, store.Load().Model);
        Assert.Contains("未完成的配置迁移文件无效", store.RecoveryNotice);
        Assert.False(File.Exists(staged));
        Assert.False(File.Exists(path));
        byte[] backup = File.ReadAllBytes(Assert.Single(Directory.GetFiles(folder.Path, "config.json.dpapi-backup-*")));
        Assert.Equal(invalid, ProtectedData.Unprotect(backup, null, DataProtectionScope.CurrentUser));
    }

    [Fact]
    public void DisabledMalformedLegacyAddressCannotRetainCredentials()
    {
        string folder = Directory.CreateTempSubdirectory().FullName;
        string path = Path.Combine(folder, "config.json");
        try
        {
            const string malformed = "user:private-password@proxy";
            var store = new ConfigStore(path);
            Assert.Throws<ArgumentException>(() => store.Save(new() { Proxy = new(ProxyMode.Direct, new Uri(malformed)) }));
            File.WriteAllText(path, $$"""{"Proxy":{"Mode":0,"Address":"{{malformed}}"},"MaxVisibleLines":4}""");
            var loaded = store.Load();
            Assert.Null(loaded.Proxy.Address);
            Assert.Equal(4, loaded.MaxVisibleLines);
            Assert.DoesNotContain("private-password", File.ReadAllText(path));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public void NewAndOlderFilesReceiveDefaultsAndSavedCredentialsRoundTripWithDpapi()
    {
        string folder = Directory.CreateTempSubdirectory().FullName;
        string path = Path.Combine(folder, "config.json");
        try
        {
            var store = new ConfigStore(path);
            Assert.Equal("deepseek-flash", store.Load().Model);
            File.WriteAllText(path, """{"MaxVisibleLines":3}""");
            var legacy = store.Load();
            Assert.False(legacy.HasAcceptedPrivacyNotice);
            Assert.Null(legacy.DemoCaptureRect);
            Assert.True(legacy.OverlayCompactWidth);
            Assert.Equal(420, legacy.OverlayMaxWidthDip);
            var config = legacy with { ApiKey = "TEST-PRIVATE-KEY", DemoMode = true,
                OverlayCompactWidth = false, OverlayMaxWidthDip = 280,
                HasAcceptedPrivacyNotice = true, DemoCaptureRect = new(-1910, 100, 300, 80),
                CaptureAnchor = new(10, 12, 200, 50, 1920, 1080), Proxy = new(ProxyMode.Http, new("http://localhost:9000")) };
            store.Save(config);
            string disk = File.ReadAllText(path);
            Assert.DoesNotContain(config.ApiKey, disk);
            Assert.DoesNotContain(config.ApiKey, config.ToString());
            var loaded = new ConfigStore(path).Load();
            Assert.Equal(config.ApiKey, loaded.ApiKey);
            Assert.Equal(3, loaded.MaxVisibleLines);
            Assert.False(loaded.OverlayCompactWidth);
            Assert.Equal(280, loaded.OverlayMaxWidthDip);
            Assert.Equal(config.CaptureAnchor, loaded.CaptureAnchor);
            Assert.Equal(config.DemoCaptureRect, loaded.DemoCaptureRect);
            Assert.True(loaded.HasAcceptedPrivacyNotice);
            Assert.Equal(config.Proxy, loaded.Proxy);
            Assert.True(loaded.DemoMode);
            store.Save(loaded with { ApiKey = "" });
            Assert.Empty(store.Load().ApiKey);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
