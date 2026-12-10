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

    public OneOcrRuntimeLocator() { }

    internal OneOcrRuntimeLocator(string manualDirectory, string cache)
    {
        this.manualDirectory = manualDirectory;
        this.cache = cache;
    }

    public OneOcrRuntime Locate()
    {
        var (source, version) = FindSource();
        string fingerprint = FingerprintOf(source);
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
                        File.Copy(Path.Combine(source, name), Path.Combine(staging, name));
                    if (FingerprintOf(staging) != fingerprint)
                        throw new IOException("The OCR runtime changed during extraction.");
                    Directory.Move(staging, destination);
                }
                finally
                {
                    if (Directory.Exists(staging)) Directory.Delete(staging, true);
                }
            }
            else if (FingerprintOf(destination) != fingerprint)
            {
                throw new InvalidDataException("The cached OCR runtime no longer matches its fingerprint.");
            }

            var runtime = new OneOcrRuntime(destination, fingerprint, version);
            WriteAtomic("active-manifest.json", runtime);
            return runtime;
        });
    }

    public bool IsIncompatible(string fingerprint) =>
        SerializeAccess(() => IncompatibleFingerprints().Contains(fingerprint));

    public void MarkIncompatible(string fingerprint) => SerializeAccess(() =>
    {
        var fingerprints = IncompatibleFingerprints();
        if (fingerprints.Add(fingerprint))
            WriteAtomic("incompatible.json", fingerprints.Order(StringComparer.Ordinal));
        return true;
    });

    public bool ClearIncompatible(string fingerprint) => SerializeAccess(() =>
    {
        var fingerprints = IncompatibleFingerprints();
        if (!fingerprints.Remove(fingerprint)) return false;
        WriteAtomic("incompatible.json", fingerprints.Order(StringComparer.Ordinal));
        return true;
    });

    private HashSet<string> IncompatibleFingerprints()
    {
        string file = Path.Combine(cache, "incompatible.json");
        return File.Exists(file)
            ? JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllBytes(file))
                ?? throw new InvalidDataException("Invalid OCR incompatibility registry.")
            : new(StringComparer.Ordinal);
    }

    private void WriteAtomic<T>(string name, T value)
    {
        Directory.CreateDirectory(cache);
        string temp = Path.Combine(cache, name + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(value));
            File.Move(temp, Path.Combine(cache, name), overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    private static T SerializeAccess<T>(Func<T> operation)
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var mutex = new Mutex(false, @"Local\OWTranslator.OcrRuntime." + identity.User!.Value);
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(4)))
                throw new TimeoutException("OCR runtime cache is busy.");
        }
        catch (AbandonedMutexException) { /* Ownership transfers to this thread. */ }
        try { return operation(); }
        finally { mutex.ReleaseMutex(); }
    }

    private (string Source, string Version) FindSource()
    {
        if (Complete(manualDirectory)) return (manualDirectory, "manual");
        const string family = "Microsoft.ScreenSketch_8wekyb3d8bbwe";
        try
        {
            var packages = new PackageManager().FindPackagesForUser(string.Empty, family);
            foreach (var package in packages.OrderByDescending(p => new Version(p.Id.Version.Major,
                         p.Id.Version.Minor, p.Id.Version.Build, p.Id.Version.Revision)))
            {
                var v = package.Id.Version;
                if (FindRuntimeDirectory(package.InstalledLocation.Path) is { } installed)
                    return (installed, $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}");
            }
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Runtime.InteropServices.COMException or IOException
            or InvalidOperationException or PlatformNotSupportedException or TypeLoadException)
        {
            // Some unpackaged hosts cannot enumerate the package catalog.
        }
        string apps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");
        var candidates = Directory.GetDirectories(apps, "Microsoft.ScreenSketch_*_x64__8wekyb3d8bbwe")
            .Select(path => (Path: path, Version: Version.TryParse(Path.GetFileName(path).Split('_')[1], out var v) ? v : null))
            .Where(x => x.Version != null).OrderByDescending(x => x.Version);
        foreach (var candidate in candidates)
            if (FindRuntimeDirectory(candidate.Path) is { } dir)
                return (dir, candidate.Version!.ToString());
        throw new FileNotFoundException("No complete OneOCR runtime was found in Snipping Tool or runtimes/oneocr.");
    }

    private static bool Complete(string dir) => RuntimeFiles.All(name => File.Exists(Path.Combine(dir, name)));

    private static string? FindRuntimeDirectory(string package)
    {
        string preferred = Path.Combine(package, "SnippingTool");
        if (Complete(preferred)) return preferred;
        return Directory.EnumerateFiles(package, RuntimeFiles[0], SearchOption.AllDirectories)
            .Order(StringComparer.OrdinalIgnoreCase).Select(Path.GetDirectoryName)
            .FirstOrDefault(dir => dir != null && Complete(dir));
    }

    private static string FingerprintOf(string dir)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[8];
        byte[] buffer = new byte[128 * 1024];
        foreach (string name in RuntimeFiles)
        {
            using var stream = File.OpenRead(Path.Combine(dir, name));
            BinaryPrimitives.WriteInt64LittleEndian(length, stream.Length);
            hash.AppendData(length);
            int count;
            while ((count = stream.Read(buffer)) > 0) hash.AppendData(buffer, 0, count);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
