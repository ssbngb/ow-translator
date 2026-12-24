using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace OwTranslator.Core.Pipeline;

// Streams detailed diagnostics (session.jsonl + PNG frames) to a temporary session folder
// under %LocalAppData%\OWTranslator\Diagnostics\.sessions\<id>\ so multi-match recordings
// are not constrained by RAM or a 30-minute window. Cleaned up on Clear, exit, or next startup.
internal sealed class DiskFeedbackStore(string sessionDirectory, bool screenshots, string version,
    long capacityBytes = DiskFeedbackStore.DefaultCapacityBytes) : IFeedbackStore
{
    internal const long DefaultCapacityBytes = 128L * 1024 * 1024;
    internal const string SessionsFolderName = ".sessions";

    private sealed record DiskPicture(long Ms, string Name, string Path, long Length, bool Pinned);

    private readonly object sync = new();
    private readonly string sessionDir = sessionDirectory;
    private readonly string eventsPath = Path.Combine(sessionDirectory, "session.jsonl");
    private readonly string framesDir = Path.Combine(sessionDirectory, "frames");
    private readonly long capacityBytes = Math.Max(4096, capacityBytes);
    private readonly List<DiskPicture> pictures = [];
    private readonly HashSet<string> usedNames = new(StringComparer.OrdinalIgnoreCase);

    private FileStream? eventStream;
    private volatile bool captureImages = screenshots;
    private int imageGeneration;
    private bool hasStart;
    private long startMs, lastMs, eventBytes, imageBytes;
    private int markers;
    private bool imagesCapped;
    private bool disposed;

    public bool Detailed => true;
    public bool Screenshots => captureImages;
    public int ImageGeneration => Volatile.Read(ref imageGeneration);
    public bool NeedsStart => !Volatile.Read(ref hasStart);
    public string Version { get; } = version;

    public FeedbackStoreStats Stats
    {
        get
        {
            lock (sync)
                return new(startMs, eventBytes, pictures.Count, imageBytes,
                    capacityBytes, EventsTrimmed: false, imagesCapped, markers);
        }
    }

    public void SetScreenshots(bool enabled)
    {
        lock (sync)
        {
            if (disposed) return;
            captureImages = enabled;
            if (captureImages) return;
            Interlocked.Increment(ref imageGeneration);
            DeleteAllImagesLocked();
        }
    }

    public void Append(long ms, string kind, object data)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(new { ms, kind, data }, FieldRecording.Json);
        lock (sync)
        {
            if (disposed) return;
            if (!hasStart)
            {
                if (kind != "start") return;
                EnsureEventStreamLocked();
                hasStart = true;
                startMs = ms;
            }
            else if (kind == "start")
            {
                // Disk session never truncates earlier intervals, so keep only the initial start snapshot.
                return;
            }

            eventStream!.Write(json);
            eventStream.WriteByte(10);
            eventBytes += json.Length + 1;
            lastMs = Math.Max(lastMs, ms);
            if (kind == "marker") markers++;
        }
    }

    public void AddImage(int generation, long ms, string name, byte[] png, bool pinned = false)
    {
        if (!Screenshots) return;
        lock (sync)
        {
            if (disposed || !captureImages || generation != imageGeneration || !hasStart) return;
            if (eventBytes + png.Length > capacityBytes)
            {
                imagesCapped = true;
                return;
            }

            while (eventBytes + imageBytes + png.Length > capacityBytes)
            {
                int victim = pictures.FindIndex(p => !p.Pinned);
                if (victim < 0)
                {
                    if (!pinned || pictures.Count == 0)
                    {
                        imagesCapped = true;
                        return;
                    }
                    victim = 0;
                }
                EvictImageAtLocked(victim);
                imagesCapped = true;
            }

            Directory.CreateDirectory(framesDir);
            string uniqueName = MakeUniqueNameLocked(name);
            string filePath = Path.Combine(framesDir, uniqueName);
            File.WriteAllBytes(filePath, png);
            pictures.Add(new(ms, uniqueName, filePath, png.Length, pinned));
            usedNames.Add(uniqueName);
            imageBytes += png.Length;
        }
    }

    public string Export(string directory, long now, FieldRecording.Snapshot status)
    {
        long bytesToRead;
        long exportStartMs;
        DiskPicture[] images;
        bool imgCapped;
        lock (sync)
        {
            if (disposed || !hasStart || eventStream == null)
                throw new InvalidOperationException("No diagnostic events");
            eventStream.Flush(flushToDisk: false);
            bytesToRead = eventBytes;
            exportStartMs = startMs;
            now = Math.Max(now, lastMs);
            images = pictures.ToArray();
            imgCapped = imagesCapped;
        }

        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"OWTranslator-detailed-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.zip");
        string temp = path + ".tmp";
        try
        {
            using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
            {
                var summary = new FeedbackSummary();
                using (var output = zip.CreateEntry("session.jsonl").Open())
                {
                    StreamEventsIntoZip(output, bytesToRead, exportStartMs, summary);
                    output.Write(JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        ms = now,
                        kind = "end",
                        data = new
                        {
                            status.Dropped,
                            images = images.Length,
                            bytes = images.Sum(i => i.Length),
                            status.SkippedImages,
                            capped = imgCapped ? 1 : 0,
                            eventsTrimmed = 0,
                            imagesCapped = imgCapped ? 1 : 0,
                            status.ImageErrors
                        }
                    }, FieldRecording.Json));
                    output.WriteByte(10);
                }

                int exportedImages = 0;
                foreach (var picture in images)
                {
                    if (!File.Exists(picture.Path)) continue;
                    using var src = new FileStream(picture.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var dst = zip.CreateEntry(picture.Name, CompressionLevel.NoCompression).Open();
                    src.CopyTo(dst);
                    exportedImages++;
                }

                using var writer = new StreamWriter(zip.CreateEntry("summary.txt").Open(), Encoding.UTF8);
                FeedbackLog.WriteSummaryHeader(writer, Version, detailed: true, now - exportStartMs, exportedImages,
                    status.Dropped, eventsTrimmed: false, imagesCapped: imgCapped, status.FailureCode);
                summary.WriteTo(writer);
            }
            File.Move(temp, path);
            return path;
        }
        finally
        {
            if (File.Exists(temp)) TryDeleteFile(temp);
        }
    }

    private void StreamEventsIntoZip(Stream output, long bytesToRead, long exportStartMs, FeedbackSummary summary)
    {
        using var src = new FileStream(eventsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var buffer = new MemoryStream(4096);
        byte[] chunk = new byte[8192];
        long remaining = bytesToRead;
        while (remaining > 0)
        {
            int read = src.Read(chunk, 0, (int)Math.Min(chunk.Length, remaining));
            if (read <= 0) break;
            remaining -= read;
            output.Write(chunk, 0, read);
            int lineStart = 0;
            for (int i = 0; i < read; i++)
            {
                if (chunk[i] != (byte)'\n') continue;
                buffer.Write(chunk, lineStart, i - lineStart);
                ObserveLine(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), exportStartMs, summary);
                buffer.SetLength(0);
                lineStart = i + 1;
            }
            if (lineStart < read) buffer.Write(chunk, lineStart, read - lineStart);
        }
        if (buffer.Length > 0)
            ObserveLine(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), exportStartMs, summary);
    }

    private static void ObserveLine(ReadOnlySpan<byte> line, long exportStartMs, FeedbackSummary summary)
    {
        if (line.IsEmpty) return;
        try
        {
            var reader = new Utf8JsonReader(line);
            using var doc = JsonDocument.ParseValue(ref reader);
            if (!doc.RootElement.TryGetProperty("kind", out var kindEl)) return;
            string? kind = kindEl.GetString();
            if (string.IsNullOrEmpty(kind)) return;
            long ms = doc.RootElement.TryGetProperty("ms", out var msEl) && msEl.TryGetInt64(out long v) ? v : exportStartMs;
            summary.Observe(kind, ms - exportStartMs, line);
        }
        catch (JsonException) { /* Ignore malformed partial line if any. */ }
    }

    private void EnsureEventStreamLocked()
    {
        if (eventStream != null) return;
        Directory.CreateDirectory(sessionDir);
        eventStream = new FileStream(eventsPath, FileMode.Create, FileAccess.Write, FileShare.Read, 16384);
    }

    private string MakeUniqueNameLocked(string rawName)
    {
        string safe = Path.GetFileName(string.IsNullOrWhiteSpace(rawName) ? "frame.png" : rawName);
        if (!usedNames.Contains(safe)) return safe;
        string stem = Path.GetFileNameWithoutExtension(safe);
        string ext = Path.GetExtension(safe);
        for (int n = 2; ; n++)
        {
            string candidate = $"{stem}-{n}{ext}";
            if (!usedNames.Contains(candidate)) return candidate;
        }
    }

    private void EvictImageAtLocked(int index)
    {
        var victim = pictures[index];
        pictures.RemoveAt(index);
        imageBytes = Math.Max(0, imageBytes - victim.Length);
        TryDeleteFile(victim.Path);
    }

    private void DeleteAllImagesLocked()
    {
        foreach (var pic in pictures) TryDeleteFile(pic.Path);
        pictures.Clear();
        imageBytes = 0;
        if (Directory.Exists(framesDir))
        {
            try
            {
                foreach (var file in Directory.GetFiles(framesDir)) TryDeleteFile(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            try { eventStream?.Dispose(); }
            catch (IOException) { }
            eventStream = null;
            pictures.Clear();
            imageBytes = 0;
        }
        TryDeleteDirectory(sessionDir);
    }

    internal static void CleanupOrphanedSessions(string diagnosticsDirectory)
    {
        if (string.IsNullOrWhiteSpace(diagnosticsDirectory)) return;
        string sessionsRoot = Path.Combine(diagnosticsDirectory, SessionsFolderName);
        if (!Directory.Exists(sessionsRoot)) return;
        try
        {
            var info = new DirectoryInfo(sessionsRoot);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0) return;
            foreach (var child in info.GetDirectories())
            {
                if ((child.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                TryDeleteDirectory(child.FullName);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
