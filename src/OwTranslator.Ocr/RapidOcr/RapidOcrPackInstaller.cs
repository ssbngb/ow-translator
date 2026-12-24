using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;

namespace OwTranslator.Ocr.RapidOcr;

public static class RapidOcrPackInstaller
{
    public const long MaxZipBytes = 120L * 1024 * 1024;
    public const long MaxUncompressedBytes = 150L * 1024 * 1024;

    public static async Task<RapidOcrPackStatus> DownloadAndInstallAsync(
        HttpClient client,
        IReadOnlyList<Uri> candidateUrls,
        string targetDirectory,
        IProgress<PackInstallProgress>? progress = null,
        CancellationToken cancellationToken = default,
        bool verifyPinnedModelHashes = true)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (candidateUrls == null || candidateUrls.Count == 0)
            throw new ArgumentException("至少需要一个扩展包下载地址。", nameof(candidateUrls));

        string parent = Path.GetDirectoryName(Path.GetFullPath(targetDirectory))
            ?? throw new ArgumentException("Invalid target directory.", nameof(targetDirectory));
        Directory.CreateDirectory(parent);
        string tempZip = Path.Combine(parent, $".ocr-pack-dl-{Guid.NewGuid():N}.zip.tmp");
        Exception? lastError = null;
        try
        {
            for (int i = 0; i < candidateUrls.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var uri = candidateUrls[i];
                if (uri.Scheme is not ("https" or "http")) continue;
                try
                {
                    progress?.Report(new($"正在下载扩展包（源 {i + 1}/{candidateUrls.Count}）…", 0));
                    using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                    request.Headers.UserAgent.ParseAdd("OWTranslator-OcrPackInstaller/1.0");
                    using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                        .ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();
                    long? total = response.Content.Headers.ContentLength;
                    if (total > MaxZipBytes)
                        throw new InvalidDataException("扩展包下载体积超出安全上限。");

                    await using (var remote = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
                    await using (var local = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                    {
                        byte[] buffer = new byte[65536];
                        long received = 0;
                        int read;
                        while ((read = await remote.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                        {
                            received += read;
                            if (received > MaxZipBytes)
                                throw new InvalidDataException("扩展包下载体积超出安全上限。");
                            await local.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                            double? frac = total is > 0 ? Math.Clamp(received / (double)total.Value * 0.75, 0, 0.75) : null;
                            progress?.Report(new("正在下载扩展包…", frac, received, total));
                        }
                    }

                    return await InstallFromZipAsync(tempZip, targetDirectory, progress, cancellationToken, verifyPinnedModelHashes)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or TaskCanceledException)
                {
                    lastError = ex;
                    TryDeleteFile(tempZip);
                }
            }
            throw new IOException($"所有下载地址均失败：{lastError?.Message ?? "未知网络错误"}", lastError);
        }
        finally
        {
            TryDeleteFile(tempZip);
        }
    }

    public static Task<RapidOcrPackStatus> InstallFromZipAsync(
        string zipPath,
        string targetDirectory,
        IProgress<PackInstallProgress>? progress = null,
        CancellationToken cancellationToken = default,
        bool verifyPinnedModelHashes = true) =>
        Task.Run(() => InstallFromZipCore(zipPath, targetDirectory, progress, cancellationToken, verifyPinnedModelHashes), cancellationToken);

    private static RapidOcrPackStatus InstallFromZipCore(
        string zipPath,
        string targetDirectory,
        IProgress<PackInstallProgress>? progress,
        CancellationToken ct,
        bool verifyPinnedModelHashes)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
            throw new FileNotFoundException("找不到指定的扩展包 ZIP 文件。", zipPath);
        if (new FileInfo(zipPath).Length > MaxZipBytes)
            throw new InvalidDataException("扩展包 ZIP 体积超出安全上限。");

        string fullTarget = Path.GetFullPath(targetDirectory);
        string parent = Path.GetDirectoryName(fullTarget)
            ?? throw new ArgumentException("Invalid target directory.", nameof(targetDirectory));
        Directory.CreateDirectory(parent);
        string stageDir = Path.Combine(parent, $".ocr-pack-stage-{Guid.NewGuid():N}");
        string backupDir = Path.Combine(parent, $".ocr-pack-prev-{Guid.NewGuid():N}");
        bool backedUp = false;

        try
        {
            progress?.Report(new("正在校验并解压扩展包…", 0.78));
            Directory.CreateDirectory(stageDir);

            using (var archive = ZipFile.OpenRead(zipPath))
            {
                var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in archive.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    string name = entry.FullName;
                    if (name.EndsWith('/') && entry.Length == 0) continue; // Harmless directory entry.
                    RapidOcrPackValidator.AssertSafeRelativePath(name);
                    int unixType = (entry.ExternalAttributes >> 16) & 0xf000;
                    if ((unixType != 0 && unixType != 0x8000) ||
                        (entry.ExternalAttributes & (int)(FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                        throw new InvalidDataException($"扩展包包含非法条目属性：{name}");
                    if (!entries.TryAdd(name, entry))
                        throw new InvalidDataException($"扩展包存在重复条目：{name}");
                }

                if (!entries.TryGetValue(RapidOcrPackManifest.FileName, out var manifestEntry))
                    throw new InvalidDataException("扩展包缺少 pack-manifest.json 清单。");

                RapidOcrPackManifest manifest;
                using (var ms = manifestEntry.Open())
                    manifest = RapidOcrPackValidator.ParseManifest(ms);
                var expected = RapidOcrPackValidator.ValidateManifest(manifest, verifyPinnedModelHashes);

                if (entries.Count != expected.Count + 1)
                    throw new InvalidDataException("扩展包包含未在清单登记的文件或缺少文件。");

                long totalExtracted = 0;
                int index = 0;
                foreach (var (relPath, expectedHash) in expected)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!entries.TryGetValue(relPath, out var entry))
                        throw new InvalidDataException($"扩展包缺少清单声明的文件：{relPath}");

                    string destPath = Path.GetFullPath(Path.Combine(stageDir, relPath.Replace('/', Path.DirectorySeparatorChar)));
                    if (!destPath.StartsWith(stageDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"扩展包路径越界：{relPath}");
                    Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);

                    using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    using (var src = entry.Open())
                    using (var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
                    {
                        byte[] buf = new byte[65536];
                        int read;
                        while ((read = src.Read(buf, 0, buf.Length)) > 0)
                        {
                            totalExtracted += read;
                            if (totalExtracted > MaxUncompressedBytes)
                                throw new InvalidDataException("扩展包解压体积超出安全上限。");
                            sha.AppendData(buf, 0, read);
                            dst.Write(buf, 0, read);
                        }
                    }

                    string actualHash = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
                    if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"文件 SHA-256 校验失败：{relPath}");

                    index++;
                    progress?.Report(new($"正在校验文件 ({index}/{expected.Count})…", 0.78 + 0.18 * index / expected.Count));
                }

                // Write manifest last into staging dir.
                string manifestDest = Path.Combine(stageDir, RapidOcrPackManifest.FileName);
                using (var src = manifestEntry.Open())
                using (var dst = new FileStream(manifestDest, FileMode.Create, FileAccess.Write, FileShare.None))
                    src.CopyTo(dst);
            }

            // Double-check staged directory integrity before swapping.
            var stagedStatus = RapidOcrPackValidator.ValidateInstalledPack(stageDir, verifyPinnedModelHashes);
            if (!stagedStatus.IsInstalled)
                throw new InvalidDataException(stagedStatus.Detail ?? "扩展包校验失败。");

            progress?.Report(new("正在切换安装目录…", 0.98));
            if (Directory.Exists(fullTarget))
            {
                RetryFileOp(() => Directory.Move(fullTarget, backupDir));
                backedUp = true;
            }
            try
            {
                RetryFileOp(() => Directory.Move(stageDir, fullTarget));
            }
            catch
            {
                if (backedUp && !Directory.Exists(fullTarget) && Directory.Exists(backupDir))
                    try { Directory.Move(backupDir, fullTarget); } catch { }
                throw;
            }

            if (backedUp) TryDeleteDirectory(backupDir);
            progress?.Report(new("安装完成", 1.0));
            return new(RapidOcrPackState.Installed, fullTarget, stagedStatus.Version, $"已安装 v{stagedStatus.Version}（校验通过）");
        }
        finally
        {
            TryDeleteDirectory(stageDir);
            if (!Directory.Exists(fullTarget) && backedUp && Directory.Exists(backupDir))
            {
                try { Directory.Move(backupDir, fullTarget); } catch { }
            }
        }
    }

    public static void Uninstall(string targetDirectory)
    {
        if (string.IsNullOrWhiteSpace(targetDirectory) || !Directory.Exists(targetDirectory)) return;
        var info = new DirectoryInfo(targetDirectory);
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Refusing to delete a reparse point.");
        RetryFileOp(() => Directory.Delete(targetDirectory, recursive: true));
    }

    private static void RetryFileOp(Action action)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { action(); return; }
            catch (Exception ex) when (attempt < 5 && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(50 << attempt);
            }
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }
}
