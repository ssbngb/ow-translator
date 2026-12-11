using System.Text.Json;
using OwTranslator.Ocr.OneOcr;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class RuntimeLocatorTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "OWTranslator-oneocr-" + Guid.NewGuid().ToString("N"));
    private readonly string source, cache;
    private readonly OneOcrRuntimeLocator locator;

    public RuntimeLocatorTests()
    {
        source = Directory.CreateDirectory(Path.Combine(root, "input")).FullName;
        cache = Path.Combine(root, "cache");
        foreach (var name in new[] { "oneocr.dll", "oneocr.onemodel", "onnxruntime.dll" })
            File.WriteAllText(Path.Combine(source, name), name);
        locator = new OneOcrRuntimeLocator(source, cache);
    }

    [Theory]
    [InlineData("oneocr.dll")]
    [InlineData("oneocr.onemodel")]
    [InlineData("onnxruntime.dll")]
    public void AnyChangedComponentCreatesIndependentVersionAndQuarantine(string name)
    {
        var first = locator.Locate();
        locator.MarkIncompatible(first.Fingerprint);
        File.WriteAllText(Path.Combine(source, name), "replacement");
        var next = locator.Locate();
        Assert.Equal("manual", next.PackageVersion);
        Assert.NotEqual(first.Fingerprint, next.Fingerprint);
        Assert.Equal(name, File.ReadAllText(Path.Combine(first.DirectoryPath, name)));
        Assert.Equal("replacement", File.ReadAllText(Path.Combine(next.DirectoryPath, name)));
        Assert.Equal(next, JsonSerializer.Deserialize<OneOcrRuntime>(
            File.ReadAllText(Path.Combine(cache, "active-manifest.json"))));
        var reopened = new OneOcrRuntimeLocator(source, cache);
        Assert.True(reopened.IsIncompatible(first.Fingerprint));
        Assert.False(reopened.IsIncompatible(next.Fingerprint));
        Assert.Equal(next, reopened.Locate());
        reopened.MarkIncompatible(next.Fingerprint);
        reopened.ClearIncompatible(next.Fingerprint);
        Assert.False(locator.IsIncompatible(next.Fingerprint));
        Assert.True(locator.IsIncompatible(first.Fingerprint));
    }

    [Fact]
    public void MissingWindowsAppsOrIncompleteNewestPackageDoesNotBlockFallback()
    {
        string apps = Path.Combine(root, "WindowsApps");
        Assert.Null(OneOcrRuntimeLocator.FindWindowsAppsRuntime(apps));
        Directory.CreateDirectory(Path.Combine(apps, "Microsoft.ScreenSketch_2.0.0.0_x64__8wekyb3d8bbwe"));
        string older = Directory.CreateDirectory(Path.Combine(apps,
            "Microsoft.ScreenSketch_1.0.0.0_x64__8wekyb3d8bbwe", "Tools", "Ocr")).FullName;
        foreach (var file in Directory.GetFiles(source)) File.Copy(file, Path.Combine(older, Path.GetFileName(file)));
        Assert.Equal((older, "1.0.0.0"), OneOcrRuntimeLocator.FindWindowsAppsRuntime(apps)!.Value);
    }

    [Fact]
    public async Task ConcurrentLocatorsPublishOneCompleteDirectory()
    {
        var published = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Task.Run(locator.Locate)));
        Assert.All(published, runtime => Assert.Equal(published[0], runtime));
        Assert.Single(Directory.GetDirectories(Path.Combine(cache, "versions")));
        Assert.Equal(3, Directory.GetFiles(published[0].DirectoryPath).Length);
        Assert.Empty(Directory.GetFiles(cache, "*.tmp", SearchOption.AllDirectories));
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
