using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace OwTranslator.Ocr.RapidOcr;

public static class RapidOcrPackValidator
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly string[] ReservedDeviceNames =
        ["CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
         "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"];

    public static void AssertSafeRelativePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith('/') || path.Contains('\\') || path.Contains(':'))
            throw new InvalidDataException($"Unsafe pack entry path: {path}");
        foreach (char c in path)
            if (c < 0x20 || c is '<' or '>' or '"' or '|' or '?' or '*')
                throw new InvalidDataException($"Invalid character in pack path: {path}");

        foreach (string part in path.Split('/'))
        {
            if (part.Length == 0 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' '))
                throw new InvalidDataException($"Unsafe path segment in pack: {path}");
            string stem = part.Contains('.') ? part[..part.IndexOf('.')] : part;
            foreach (string reserved in ReservedDeviceNames)
                if (string.Equals(stem, reserved, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Reserved Windows device name in pack: {path}");
        }
    }

    public static Dictionary<string, string> ValidateManifest(RapidOcrPackManifest? manifest, bool verifyPinnedModelHashes = true)
    {
        if (manifest == null || manifest.Format != 1 ||
            string.IsNullOrWhiteSpace(manifest.Version) ||
            !string.Equals(manifest.Runtime, RapidOcrPackManifest.ExpectedRuntime, StringComparison.Ordinal) ||
            !string.Equals(manifest.EntryAssembly, RapidOcrPackManifest.ExpectedEntryAssembly, StringComparison.Ordinal) ||
            manifest.Files is null || manifest.Files.Length == 0)
            throw new InvalidDataException("扩展包清单格式无效或版本不兼容。");

        var expected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in manifest.Files)
        {
            if (item == null || string.IsNullOrWhiteSpace(item.Path) || string.IsNullOrWhiteSpace(item.SHA256))
                throw new InvalidDataException("扩展包清单包含空条目。");
            AssertSafeRelativePath(item.Path);
            if (string.Equals(item.Path, RapidOcrPackManifest.FileName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("扩展包清单不应列出自身。");
            if (!IsValidSha256Hex(item.SHA256))
                throw new InvalidDataException($"扩展包清单 SHA-256 格式无效：{item.Path}");
            if (!expected.TryAdd(item.Path, item.SHA256.ToLowerInvariant()))
                throw new InvalidDataException($"扩展包清单存在重复路径：{item.Path}");
        }

        foreach (string required in RapidOcrPackManifest.RequiredRuntimeFiles)
            if (!expected.ContainsKey(required))
                throw new InvalidDataException($"扩展包缺少必要运行时文件：{required}");

        foreach (var (modelPath, pinnedHash) in RapidOcrPackManifest.PinnedModelHashes)
        {
            if (!expected.TryGetValue(modelPath, out string? actualHash))
                throw new InvalidDataException($"扩展包缺少必要模型文件：{modelPath}");
            if (verifyPinnedModelHashes && !string.Equals(actualHash, pinnedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"模型文件校验哈希与官方版本不匹配：{modelPath}");
        }

        return expected;
    }

    public static RapidOcrPackManifest ParseManifest(Stream stream) =>
        JsonSerializer.Deserialize<RapidOcrPackManifest>(stream, JsonOptions)
        ?? throw new InvalidDataException("无法解析扩展包清单。");

    public static RapidOcrPackStatus ValidateInstalledPack(string packDirectory, bool verifyPinnedModelHashes = true)
    {
        if (string.IsNullOrWhiteSpace(packDirectory) || !Directory.Exists(packDirectory))
            return new(RapidOcrPackState.NotInstalled, packDirectory ?? "", null, "未安装 Win10 增强 OCR 扩展包。");

        try
        {
            var rootInfo = new DirectoryInfo(packDirectory);
            if ((rootInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                return new(RapidOcrPackState.Corrupted, packDirectory, null, "扩展包目录不能是符号链接。");

            string manifestPath = Path.Combine(packDirectory, RapidOcrPackManifest.FileName);
            if (!File.Exists(manifestPath))
                return new(RapidOcrPackState.Corrupted, packDirectory, null, "扩展包缺少清单文件，请重新安装。");

            RapidOcrPackManifest manifest;
            using (var ms = File.OpenRead(manifestPath))
                manifest = ParseManifest(ms);
            var expected = ValidateManifest(manifest, verifyPinnedModelHashes);

            string fullRoot = Path.GetFullPath(packDirectory);
            foreach (var (relPath, expectedHash) in expected)
            {
                string fullPath = Path.GetFullPath(Path.Combine(fullRoot, relPath.Replace('/', Path.DirectorySeparatorChar)));
                if (!fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return new(RapidOcrPackState.Corrupted, packDirectory, manifest.Version, $"扩展包路径越界：{relPath}");
                if (!File.Exists(fullPath))
                    return new(RapidOcrPackState.Corrupted, packDirectory, manifest.Version, $"扩展包缺少文件：{relPath}");
                var info = new FileInfo(fullPath);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                    return new(RapidOcrPackState.Corrupted, packDirectory, manifest.Version, $"扩展包包含非法链接：{relPath}");
                string actual = ComputeFileSha256(fullPath);
                if (!string.Equals(actual, expectedHash, StringComparison.OrdinalIgnoreCase))
                    return new(RapidOcrPackState.Corrupted, packDirectory, manifest.Version, $"文件校验失败：{relPath}");
            }

            // Reject unexpected binary files placed outside the manifest.
            foreach (string file in Directory.EnumerateFiles(fullRoot, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(fullRoot, file).Replace('\\', '/');
                if (string.Equals(rel, RapidOcrPackManifest.FileName, StringComparison.OrdinalIgnoreCase)) continue;
                if (!expected.ContainsKey(rel) &&
                    (rel.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || rel.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
                    return new(RapidOcrPackState.Corrupted, packDirectory, manifest.Version, $"扩展包包含未登记的可执行文件：{rel}");
            }

            return new(RapidOcrPackState.Installed, packDirectory, manifest.Version, $"已安装 v{manifest.Version}（校验通过）");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return new(RapidOcrPackState.Corrupted, packDirectory, null, $"扩展包校验失败：{ex.Message}");
        }
    }

    internal static string ComputeFileSha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    internal static bool IsValidSha256Hex(string value)
    {
        if (value.Length != 64) return false;
        foreach (char c in value)
            if (!Uri.IsHexDigit(c)) return false;
        return true;
    }
}
