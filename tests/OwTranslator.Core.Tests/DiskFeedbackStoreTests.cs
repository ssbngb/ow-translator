using System.IO.Compression;
using OwTranslator.Core.Pipeline;
using OwTranslator.Ocr.Smoke;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class DiskFeedbackStoreTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory().FullName;
    private readonly ManualTimeProvider clock = new();

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }

    private static string Read(ZipArchive zip, string entry)
    {
        using var reader = new StreamReader(zip.GetEntry(entry)!.Open());
        return reader.ReadToEnd();
    }

    [Fact]
    public async Task StreamsEventsAndImagesToDiskWithoutTimeTruncationAndExportsReplayableZip()
    {
        string sessionDir = Path.Combine(root, ".sessions", "s1");
        using var store = new DiskFeedbackStore(sessionDir, screenshots: true, "test", capacityBytes: 8L * 1024 * 1024);
        var state = new MultiFrameConsensus(() => 0, 1, 1).ExportRecordingState();

        for (int minute = 0; minute <= 180; minute += 30)
        {
            long ms = minute * 60_000L;
            store.Append(ms, "start", new
            {
                version = 1, captureGeneration = 1, timelineEpoch = 1,
                appVersion = "test", os = "win", runtime = "10", localTime = clock.GetLocalNow(),
                translationMode = "LocalOnly", aiTimeoutMs = 5000, allowAiFallback = true,
                enableAiContext = true, ocrEngineMode = "Auto", disableDeepSeekThinking = true,
                model = "deepseek-chat", state
            });
            store.Append(ms + 500, "recognized", new { elapsedMs = 25 });
            store.AddImage(store.ImageGeneration, ms + 500, $"{ms + 500}.png", [0x89, 0x50, 0x4E, 0x47, (byte)minute]);
        }

        Assert.False(store.Stats.EventsTrimmed);
        Assert.False(store.Stats.ImagesCapped);
        Assert.Equal(7, store.Stats.Images);

        var status = new FieldRecording.Snapshot(sessionDir, true, false, false, true, 180 * 60_000L, 7, 100, false, 0, 0, 0, null);
        string zipPath = store.Export(root, 180 * 60_000L + 1000, status);
        using (var zip = ZipFile.OpenRead(zipPath))
        {
            Assert.NotNull(zip.GetEntry("session.jsonl"));
            Assert.NotNull(zip.GetEntry("summary.txt"));
            Assert.NotNull(zip.GetEntry("500.png"));
            Assert.NotNull(zip.GetEntry($"{180 * 60_000L + 500}.png"));
        }

        string extractDir = Path.Combine(root, "extract");
        ZipFile.ExtractToDirectory(zipPath, extractDir);
        string session = Path.Combine(extractDir, "session.jsonl");
        string[] lines = await File.ReadAllLinesAsync(session);
        Assert.Single(lines, l => l.Contains("\"kind\":\"start\""));
        var output = new StringWriter();
        Assert.True(RecordingReplay.Run(session, output) == 0, output.ToString());
    }

    [Fact]
    public void RollingCapacityEvictsOldestUnmarkedScreenshotsFirstAndPreservesPinnedMarkerFrames()
    {
        string sessionDir = Path.Combine(root, ".sessions", "s2");
        using var store = new DiskFeedbackStore(sessionDir, screenshots: true, "test", capacityBytes: 4096);
        store.Append(0, "start", new { });
        byte[] pinnedPng = new byte[1200];
        byte[] normal1 = new byte[1500];
        byte[] normal2 = new byte[1500];
        byte[] normal3 = new byte[1500];

        store.AddImage(store.ImageGeneration, 1000, "1000-mark.png", pinnedPng, pinned: true);
        store.AddImage(store.ImageGeneration, 2000, "2000.png", normal1, pinned: false);
        store.AddImage(store.ImageGeneration, 3000, "3000.png", normal2, pinned: false);
        store.AddImage(store.ImageGeneration, 4000, "4000.png", normal3, pinned: false);

        Assert.True(store.Stats.ImagesCapped);
        Assert.False(store.Stats.EventsTrimmed);
        string framesDir = Path.Combine(sessionDir, "frames");
        Assert.True(File.Exists(Path.Combine(framesDir, "1000-mark.png")));
        Assert.False(File.Exists(Path.Combine(framesDir, "2000.png")));
        Assert.True(File.Exists(Path.Combine(framesDir, "4000.png")));

        var status = new FieldRecording.Snapshot(sessionDir, true, false, false, true, 4000, store.Stats.Images, 0, true, 0, 0, 0, null);
        string zipPath = store.Export(root, 4500, status);
        using var zip = ZipFile.OpenRead(zipPath);
        Assert.NotNull(zip.GetEntry("1000-mark.png"));
        Assert.NotNull(zip.GetEntry("4000.png"));
        Assert.Null(zip.GetEntry("2000.png"));
    }

    [Fact]
    public void RevokingScreenshotsDeletesPngFilesImmediatelyAndRejectsStaleGenerationFrames()
    {
        string sessionDir = Path.Combine(root, ".sessions", "s3");
        using var store = new DiskFeedbackStore(sessionDir, screenshots: true, "test", capacityBytes: 1024 * 1024);
        store.Append(0, "start", new { });
        int oldGen = store.ImageGeneration;
        store.AddImage(oldGen, 1000, "1000.png", [1, 2, 3]);
        Assert.Equal(1, store.Stats.Images);
        Assert.True(File.Exists(Path.Combine(sessionDir, "frames", "1000.png")));

        store.SetScreenshots(false);
        Assert.Equal(0, store.Stats.Images);
        Assert.Equal(0, store.Stats.ImageBytes);
        Assert.Empty(Directory.Exists(Path.Combine(sessionDir, "frames"))
            ? Directory.GetFiles(Path.Combine(sessionDir, "frames"))
            : []);

        store.SetScreenshots(true);
        store.AddImage(oldGen, 2000, "2000.png", [4, 5, 6]);
        Assert.Equal(0, store.Stats.Images);
        Assert.False(File.Exists(Path.Combine(sessionDir, "frames", "2000.png")));

        store.AddImage(store.ImageGeneration, 3000, "3000.png", [7, 8, 9]);
        Assert.Equal(1, store.Stats.Images);
        Assert.True(File.Exists(Path.Combine(sessionDir, "frames", "3000.png")));
    }

    [Fact]
    public void DisposeRemovesSessionDirectoryAndCleanupOrphanedSessionsPreservesExportedZips()
    {
        string orphanDir = Path.Combine(root, ".sessions", "crash-leftover");
        Directory.CreateDirectory(orphanDir);
        File.WriteAllText(Path.Combine(orphanDir, "session.jsonl"), "{}");
        string exportedZip = Path.Combine(root, "OWTranslator-detailed-keep.zip");
        File.WriteAllText(exportedZip, "zip");

        DiskFeedbackStore.CleanupOrphanedSessions(root);
        Assert.False(Directory.Exists(orphanDir));
        Assert.True(File.Exists(exportedZip));

        string liveDir = Path.Combine(root, ".sessions", "live-session");
        var store = new DiskFeedbackStore(liveDir, screenshots: true, "test", capacityBytes: 1024 * 1024);
        store.Append(0, "start", new { });
        store.AddImage(store.ImageGeneration, 100, "100.png", [1, 2]);
        Assert.True(Directory.Exists(liveDir));

        store.Dispose();
        Assert.False(Directory.Exists(liveDir));
        Assert.True(File.Exists(exportedZip));
    }
}
