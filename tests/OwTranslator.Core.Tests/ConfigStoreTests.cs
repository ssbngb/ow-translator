using OwTranslator.Core.Models;
using OwTranslator.Core.Storage;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class ConfigStoreTests
{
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
