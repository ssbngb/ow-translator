using OwTranslator.Core.Models;
using OwTranslator.Core.Storage;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class ConfigStoreTests
{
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
            Assert.Equal(bad, File.ReadAllText(Assert.Single(Directory.GetFiles(folder, "config.json.corrupt-*"))));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Theory]
    [InlineData("%%%")]
    [InlineData("bm90IGEgd2luZG93cyBjcmVkZW50aWFs")]
    public void LostDpapiKeyRetainsSettingsAndAllowsReplacement(string encrypted)
    {
        string folder = Directory.CreateTempSubdirectory().FullName;
        string path = Path.Combine(folder, "config.json");
        try
        {
            File.WriteAllText(path, $$"""{"MaxVisibleLines":4,"Model":"custom-model","ProtectedApiKey":"{{encrypted}}"}""");
            var store = new ConfigStore(path);
            var config = store.Load();
            Assert.Equal((4, "custom-model", ""), (config.MaxVisibleLines, config.Model, config.ApiKey));
            Assert.Contains("API Key", store.RecoveryNotice);
            Assert.Contains(encrypted, File.ReadAllText(path));
            store.Save(config with { ApiKey = "replacement" });
            Assert.Equal("replacement", store.Load().ApiKey);
            Assert.Null(store.RecoveryNotice);
        }
        finally { Directory.Delete(folder, recursive: true); }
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
