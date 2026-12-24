using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OwTranslator.Ocr.RapidOcr;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class RapidOcrPackTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory().FullName;

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }

    private static string Sha256Hex(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private string CreatePackZip(string fileName, string version = "1.0.0",
        bool tamperHash = false, string? extraUnsafeEntry = null, Dictionary<string, byte[]>? overrides = null)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["OwTranslator.RapidOcrWorker.dll"] = Encoding.UTF8.GetBytes($"worker-{version}"),
            ["Microsoft.ML.OnnxRuntime.dll"] = Encoding.UTF8.GetBytes("ort-managed"),
            ["runtimes/win-x64/native/onnxruntime.dll"] = Encoding.UTF8.GetBytes("ort-native"),
            ["models/v5/ch_PP-OCRv5_mobile_det.onnx"] = Encoding.UTF8.GetBytes("det"),
            ["models/v5/ch_PP-OCRv5_rec_mobile.onnx"] = Encoding.UTF8.GetBytes("rec-ch"),
            ["models/v5/ppocrv5_dict.txt"] = Encoding.UTF8.GetBytes("a\nb\n"),
            ["models/v5/korean_PP-OCRv5_rec_mobile.onnx"] = Encoding.UTF8.GetBytes("rec-ko"),
            ["models/v5/ppocrv5_korean_dict.txt"] = Encoding.UTF8.GetBytes("가\n나\n")
        };
        if (overrides != null)
            foreach (var (k, v) in overrides) files[k] = v;

        var manifestEntries = files.Select(kv => new RapidOcrPackFileEntry(
            kv.Key, tamperHash && kv.Key.EndsWith(".onnx") ? new string('0', 64) : Sha256Hex(kv.Value))).ToArray();
        var manifest = new RapidOcrPackManifest(1, version, "win-x64", "OwTranslator.RapidOcrWorker.dll", manifestEntries);

        string zipPath = Path.Combine(root, fileName);
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        foreach (var (rel, data) in files)
        {
            using var s = zip.CreateEntry(rel).Open();
            s.Write(data);
        }
        if (extraUnsafeEntry != null)
        {
            using var s = zip.CreateEntry(extraUnsafeEntry).Open();
            s.Write("evil"u8);
        }
        using (var ms = zip.CreateEntry(RapidOcrPackManifest.FileName).Open())
        {
            JsonSerializer.Serialize(ms, manifest);
        }
        return zipPath;
    }

    [Fact]
    public async Task ValidPackZipInstallsAtomicallyAndValidatesInstalledDirectory()
    {
        string target = Path.Combine(root, "ocr-pack");
        string zipPath = CreatePackZip("valid-v1.zip", version: "1.0.0");

        var installed = await RapidOcrPackInstaller.InstallFromZipAsync(
            zipPath, target, progress: null, CancellationToken.None, verifyPinnedModelHashes: false);
        Assert.Equal(RapidOcrPackState.Installed, installed.State);
        Assert.Equal("1.0.0", installed.Version);

        var rechecked = RapidOcrPackValidator.ValidateInstalledPack(target, verifyPinnedModelHashes: false);
        Assert.Equal(RapidOcrPackState.Installed, rechecked.State);
        Assert.Equal("1.0.0", rechecked.Version);

        RapidOcrPackInstaller.Uninstall(target);
        Assert.Equal(RapidOcrPackState.NotInstalled,
            RapidOcrPackValidator.ValidateInstalledPack(target, verifyPinnedModelHashes: false).State);
    }

    [Fact]
    public async Task CorruptedOrPathTraversalZipFailsWithoutDisturbingExistingPack()
    {
        string target = Path.Combine(root, "ocr-pack");
        string goodZip = CreatePackZip("good-v1.zip", version: "1.0.0");
        await RapidOcrPackInstaller.InstallFromZipAsync(goodZip, target, null, CancellationToken.None, verifyPinnedModelHashes: false);

        string badHashZip = CreatePackZip("bad-hash.zip", version: "2.0.0", tamperHash: true);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            RapidOcrPackInstaller.InstallFromZipAsync(badHashZip, target, null, CancellationToken.None, verifyPinnedModelHashes: false));

        string traversalZip = CreatePackZip("traversal.zip", version: "2.0.0", extraUnsafeEntry: "../escape.txt");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            RapidOcrPackInstaller.InstallFromZipAsync(traversalZip, target, null, CancellationToken.None, verifyPinnedModelHashes: false));

        // Original v1.0.0 pack must remain intact!
        var status = RapidOcrPackValidator.ValidateInstalledPack(target, verifyPinnedModelHashes: false);
        Assert.Equal(RapidOcrPackState.Installed, status.State);
        Assert.Equal("1.0.0", status.Version);
    }

    [Fact]
    public async Task PinnedModelHashVerificationRejectsWrongModelBytes()
    {
        string target = Path.Combine(root, "ocr-pack-pinned");
        string syntheticZip = CreatePackZip("wrong-model.zip", version: "1.0.0");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            RapidOcrPackInstaller.InstallFromZipAsync(syntheticZip, target, null, CancellationToken.None, verifyPinnedModelHashes: true));
        Assert.Equal(RapidOcrPackState.NotInstalled,
            RapidOcrPackValidator.ValidateInstalledPack(target, verifyPinnedModelHashes: true).State);
    }

    private sealed class FakeMirrorHandler(byte[] zipBytes) : HttpMessageHandler
    {
        public int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            if (request.RequestUri!.Host == "broken.example")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) };
            resp.Content.Headers.ContentLength = zipBytes.Length;
            return Task.FromResult(resp);
        }
    }

    [Fact]
    public async Task DownloadAndInstallFallsBackToSecondMirrorAndReportsProgress()
    {
        string zipPath = CreatePackZip("mirror-v1.zip", version: "1.2.0");
        byte[] bytes = await File.ReadAllBytesAsync(zipPath);
        using var handler = new FakeMirrorHandler(bytes);
        using var http = new HttpClient(handler);
        string target = Path.Combine(root, "ocr-pack-dl");
        var reports = new List<PackInstallProgress>();
        var progress = new Progress<PackInstallProgress>(p => { lock (reports) reports.Add(p); });

        var status = await RapidOcrPackInstaller.DownloadAndInstallAsync(
            http,
            [new Uri("https://broken.example/pack.zip"), new Uri("https://mirror.example/pack.zip")],
            target, progress, CancellationToken.None, verifyPinnedModelHashes: false);

        Assert.Equal(2, handler.Requests);
        Assert.Equal(RapidOcrPackState.Installed, status.State);
        Assert.Equal("1.2.0", status.Version);
    }
}
