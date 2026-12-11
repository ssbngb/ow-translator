using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using Windows.Management.Deployment;

namespace OwTranslator.Ocr.OneOcr;

public sealed record OneOcrRuntime(string DirectoryPath, string Fingerprint, string PackageVersion);

public sealed class OneOcrRuntimeLocator
{
    private static readonly string[] RuntimeFiles = ["oneocr.dll", "oneocr.onemodel", "onnxruntime.dll"];
    private readonly string cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OWTranslator", "oneocr");
    private readonly string manualDirectory = Path.Combine(AppContext.BaseDirectory, "runtimes", "oneocr");

    public string CacheDirectory => cache;

    public OneOcrRuntimeLocator() { }

    internal OneOcrRuntimeLocator(string manualDirectory, string cache)
    {
        this.manualDirectory = manualDirectory;
        this.cache = cache;
    }

    public OneOcrRuntime Locate() => Locate(CancellationToken.None);

    public OneOcrRuntime Locate(CancellationToken ct)
    {
        var (source, version) = FindSource(ct);
        string fingerprint = FingerprintOf(source, ct);
        return SerializeAccess(() =>
        {
            string versions = Directory.CreateDirectory(Path.Combine(cache, "versions")).FullName;
            string destination = Path.Combine(versions, version + "-" + fingerprint[..16]);
            if (!Directory.Exists(destination))
            {
                string staging = Directory.CreateDirectory(Path.Combine(versions, ".staging-" + Guid.NewGuid().ToString("N"))).FullName;
                try
                {
                    foreach (string name in RuntimeFiles)
                    {
                        ct.ThrowIfCancellationRequested();
                        using var input = OpenRead(Path.Combine(source, name));
                        using var output = new FileStream(Path.Combine(staging, name), FileMode.CreateNew,
                            FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous);
                        input.CopyToAsync(output, ct).GetAwaiter().GetResult();
                    }
                    if (FingerprintOf(staging, ct) != fingerprint)
                        throw new IOException("The OCR runtime changed during extraction.");
                    Directory.Move(staging, destination);
                }
                finally
                {
                    if (Directory.Exists(staging)) Directory.Delete(staging, true);
                }
            }
            else if (FingerprintOf(destination, ct) != fingerprint)
            {
                throw new InvalidDataException("The cached OCR runtime no longer matches its fingerprint.");
            }

            ct.ThrowIfCancellationRequested();
            var runtime = new OneOcrRuntime(destination, fingerprint, version);
            WriteAtomic("active-manifest.json", runtime, ct);
            return runtime;
        }, ct);
    }

    public bool IsIncompatible(string fingerprint, CancellationToken ct = default) =>
        SerializeAccess(() => IncompatibleFingerprints(ct).Contains(fingerprint), ct);

    public void MarkIncompatible(string fingerprint, CancellationToken ct = default) => SerializeAccess(() =>
    {
        var fingerprints = IncompatibleFingerprints(ct);
        if (fingerprints.Add(fingerprint))
            WriteAtomic("incompatible.json", fingerprints.Order(StringComparer.Ordinal), ct);
        return true;
    }, ct);

    public bool ClearIncompatible(string fingerprint, CancellationToken ct = default) => SerializeAccess(() =>
    {
        var fingerprints = IncompatibleFingerprints(ct);
        if (!fingerprints.Remove(fingerprint)) return false;
        WriteAtomic("incompatible.json", fingerprints.Order(StringComparer.Ordinal), ct);
        return true;
    }, ct);

    private HashSet<string> IncompatibleFingerprints(CancellationToken ct)
    {
        string file = Path.Combine(cache, "incompatible.json");
        return File.Exists(file)
            ? JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllBytesAsync(file, ct).GetAwaiter().GetResult())
                ?? throw new InvalidDataException("Invalid OCR incompatibility registry.")
            : new(StringComparer.Ordinal);
    }

    private void WriteAtomic<T>(string name, T value, CancellationToken ct)
    {
        Directory.CreateDirectory(cache);
        string temp = Path.Combine(cache, name + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllBytesAsync(temp, JsonSerializer.SerializeToUtf8Bytes(value), ct).GetAwaiter().GetResult();
            ct.ThrowIfCancellationRequested();
            File.Move(temp, Path.Combine(cache, name), overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    private static T SerializeAccess<T>(Func<T> operation, CancellationToken ct)
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var mutex = new Mutex(false, @"Local\OWTranslator.OcrRuntime." + identity.User!.Value);
        try
        {
            int index = WaitHandle.WaitAny([mutex, ct.WaitHandle], TimeSpan.FromSeconds(4));
            if (index == 1) ct.ThrowIfCancellationRequested();
            if (index == WaitHandle.WaitTimeout)
                throw new TimeoutException("OCR runtime cache is busy.");
        }
        catch (AbandonedMutexException) { /* Ownership transfers to this thread. */ }
        try { ct.ThrowIfCancellationRequested(); return operation(); }
        finally { mutex.ReleaseMutex(); }
    }

    private (string Source, string Version) FindSource(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Complete(manualDirectory)) return (manualDirectory, "manual");
        const string family = "Microsoft.ScreenSketch_8wekyb3d8bbwe";
        try
        {
            var packages = new PackageManager().FindPackagesForUser(string.Empty, family);
            foreach (var package in packages.OrderByDescending(p => new Version(p.Id.Version.Major,
                         p.Id.Version.Minor, p.Id.Version.Build, p.Id.Version.Revision)))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var v = package.Id.Version;
                    if (FindRuntimeDirectory(package.InstalledLocation.Path, ct) is { } installed)
                        return (installed, $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}");
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or DirectoryNotFoundException
                    or System.Runtime.InteropServices.COMException) { /* Try the next registered version. */ }
            }
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Runtime.InteropServices.COMException or IOException
            or InvalidOperationException or PlatformNotSupportedException or TypeLoadException)
        {
            // Some unpackaged hosts cannot enumerate the package catalog.
        }
        string apps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");
        return FindWindowsAppsRuntime(apps, ct) ??
            throw new FileNotFoundException("No complete OneOCR runtime was found in Snipping Tool or runtimes/oneocr.");
    }

    internal static (string Source, string Version)? FindWindowsAppsRuntime(string apps, CancellationToken ct = default)
    {
        string[] directories;
        try
        {
            directories = Directory.EnumerateDirectories(apps, "Microsoft.ScreenSketch_*_x64__8wekyb3d8bbwe",
                new EnumerationOptions { IgnoreInaccessible = true })
                .Select(path => { ct.ThrowIfCancellationRequested(); return path; }).ToArray();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or DirectoryNotFoundException) { return null; }
        var candidates = directories
            .Select(path => (Path: path, Version: Version.TryParse(Path.GetFileName(path).Split('_')[1], out var v) ? v : null))
            .Where(x => x.Version != null).OrderByDescending(x => x.Version);
        foreach (var candidate in candidates)
            if (FindRuntimeDirectory(candidate.Path, ct) is { } dir)
                return (dir, candidate.Version!.ToString());
        return null;
    }

    private static bool Complete(string dir) => RuntimeFiles.All(name => File.Exists(Path.Combine(dir, name)));

    private static string? FindRuntimeDirectory(string package, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string preferred = Path.Combine(package, "SnippingTool");
        if (Complete(preferred)) return preferred;
        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint
            };
            return Directory.EnumerateFiles(package, RuntimeFiles[0], options)
                .Select(path => { ct.ThrowIfCancellationRequested(); return path; })
                .Order(StringComparer.OrdinalIgnoreCase).Select(Path.GetDirectoryName)
                .FirstOrDefault(dir => dir != null && Complete(dir));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or DirectoryNotFoundException) { return null; }
    }

    private static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static string FingerprintOf(string dir, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[8];
        byte[] buffer = new byte[128 * 1024];
        foreach (string name in RuntimeFiles)
        {
            ct.ThrowIfCancellationRequested();
            using var stream = OpenRead(Path.Combine(dir, name));
            BinaryPrimitives.WriteInt64LittleEndian(length, stream.Length);
            hash.AppendData(length);
            int count;
            while ((count = stream.ReadAsync(buffer, ct).AsTask().GetAwaiter().GetResult()) > 0)
                hash.AppendData(buffer, 0, count);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
