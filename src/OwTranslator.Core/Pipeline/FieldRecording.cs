using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using OwTranslator.Core.Models;
using OwTranslator.Core.Translation;

namespace OwTranslator.Core.Pipeline;

// Never enqueue live configuration, HTTP objects, exceptions or recycled pixels.
internal sealed class FieldRecording(string directory, TimeProvider clock, Func<CaptureFrame, byte[]> encodePng,
    int maxImageBytes = 64 * 1024 * 1024, int? durationSeconds = 60, IFeedbackStore? feedback = null,
    ScreenshotCaptureMode screenshotMode = ScreenshotCaptureMode.SmartKeyframe) : IDisposable
{
    private const int MaxPendingImages = 16;

    internal bool Detailed => feedback?.Detailed ?? true;
    internal bool Legacy => feedback == null;
    internal bool AllowDemoMode => Detailed && !Legacy;
    internal bool Screenshots => feedback?.Screenshots ?? true;
    internal ScreenshotCaptureMode ScreenshotMode
    {
        get => (ScreenshotCaptureMode)Volatile.Read(ref captureMode);
        set => Volatile.Write(ref captureMode, (int)value);
    }

    internal void SetScreenshots(bool enabled)
    {
        feedback?.SetScreenshots(enabled);
        if (!enabled)
        {
            lock (sampleSync)
            {
                lastSampleMs = null;
                lastSavedSignature = null;
                lastSavedGeneration = -1;
            }
        }
    }

    private int captureMode = (int)screenshotMode;
    private long checkpointAt;
    internal bool NeedsCheckpoint => Waiting || feedback != null && Active &&
        (Now - checkpointAt >= 60000 || feedback.NeedsStart);
    internal static FieldRecording? FromSetting(string? setting, string directory, TimeProvider clock,
        Func<CaptureFrame, byte[]> encodePng) => setting switch
    {
        "60" => new(directory, clock, encodePng),
        "120" => new(directory, clock, encodePng, maxImageBytes: 128 * 1024 * 1024, durationSeconds: 120),
        "manual" => new(directory, clock, encodePng, maxImageBytes: 128 * 1024 * 1024, durationSeconds: null),
        _ => null
    };

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };
    internal sealed record Line(string Text, RectD BBox, ChatChannel Channel, double ChannelConfidence,
        RectD? InkBox, bool InconclusiveColorSample, OcrNativeGeometry? NativeGeometry);
    internal sealed record RecordedRow(ParsedMessage Message, RectD PlayerRowAnchor,
        RectD ClosingBracketResidualAnchor, bool HasWrappedBody, bool IsAiContextEligible, bool AllowLocalGlossary = false)
    {
        internal static RecordedRow From(ParsedMessage row) =>
            new(row, row.PlayerRowAnchor, row.ClosingBracketResidualAnchor, row.HasWrappedBody, row.IsAiContextEligible, row.AllowLocalGlossary);
        internal ParsedMessage Restore() => Message with { PlayerRowAnchor = PlayerRowAnchor,
            ClosingBracketResidualAnchor = ClosingBracketResidualAnchor, HasWrappedBody = HasWrappedBody,
            IsAiContextEligible = IsAiContextEligible, AllowLocalGlossary = AllowLocalGlossary };
    }
    internal sealed record Snapshot(string Directory, bool Enabled, bool Waiting, bool Saving, bool Started,
        long ElapsedMs, int Images, long Bytes, bool ImageLimit, int Dropped, int SkippedImages, int ImageErrors,
        string? FailureCode, long CapacityBytes = 0, bool EventsTrimmed = false, bool ImagesCapped = false, int Markers = 0);

    private sealed record ImageWork(int Generation, string Name, bool Pinned);

    private readonly int maxImages = durationSeconds == 60 ? 360 : 720;
    private readonly Channel<(long Ms, string Kind, object Data, CaptureFrame? Image)> queue =
        Channel.CreateBounded<(long, string, object, CaptureFrame?)>(new BoundedChannelOptions(1024) { SingleReader = true });
    private readonly object sampleSync = new();
    private ITimer? timer;
    private volatile bool started;
    private long stoppedAt = -1;
    private int pendingImages, dropped, skippedImages, capped;
    private volatile bool imageLimit;
    private int images, imageErrors;
    private long bytes;
    private string? failureCode;
    private long startedAt;
    private CaptureFrame? lastImage;
    private CaptureFrame? lastRememberedFrame;
    private long? lastSampleMs;
    private string? lastSavedSignature;
    private long lastSavedGeneration = -1;
    private int disposed;
    private long Now => AiContextLine.NowMs(clock);
    internal Task Completion { get; private set; } = Task.CompletedTask;
    internal bool Active => started && Volatile.Read(ref stoppedAt) < 0;
    internal bool Waiting => !started && Volatile.Read(ref stoppedAt) < 0;
    internal Snapshot Status
    {
        get
        {
            var stats = feedback?.Stats;
            return new(directory, Waiting || Active, Waiting, !Active && !Completion.IsCompleted,
                started, started ? Math.Max(0, EndMs - (stats is { EventBytes: > 0 } s ? s.Start : startedAt)) : 0,
                stats?.Images ?? Volatile.Read(ref images),
                stats is { } f ? f.TotalBytes : Volatile.Read(ref bytes),
                stats?.Trimmed ?? imageLimit,
                Volatile.Read(ref dropped), Volatile.Read(ref skippedImages),
                Volatile.Read(ref imageErrors), Volatile.Read(ref failureCode),
                stats?.CapacityBytes ?? maxImageBytes,
                stats?.EventsTrimmed ?? false,
                stats?.ImagesCapped ?? imageLimit,
                stats?.Markers ?? 0);
        }
    }
    private long EndMs => Volatile.Read(ref stoppedAt) is >= 0 and var end ? end : Now;

    // Start and Sample are called under the coordinator lock. No filesystem work on the patrol path.
    internal void Start(CaptureFrame frame, AppConfig config, MultiFrameConsensus.RecordingState? state = null)
        => Checkpoint(frame.CaptureGeneration, frame.TimelineEpoch, config, state);

    internal void Checkpoint(long captureGeneration, long timelineEpoch, AppConfig config,
        MultiFrameConsensus.RecordingState? state = null)
    {
        if (!NeedsCheckpoint) return;
        long ms = Now;
        if (!queue.Writer.TryWrite((ms, "start", new { version = 1, durationSeconds, captureGeneration,
            timelineEpoch, appVersion = feedback?.Version, os = Environment.OSVersion.VersionString,
            runtime = Environment.Version.ToString(), localTime = clock.GetLocalNow(),
            config.TranslationMode, config.AiTimeoutMs, config.AllowAiFallback, config.EnableAiContext,
            config.OcrEngineMode, config.DisableDeepSeekThinking, model = SafeModel(config),
            state = Detailed ? state : null }, null))) return;
        checkpointAt = ms;
        if (started) return;
        if (durationSeconds is int seconds)
            timer = clock.CreateTimer(_ => Stop(), null, TimeSpan.FromSeconds(seconds), Timeout.InfiniteTimeSpan);
        startedAt = ms;
        Completion = Task.Run(DrainAsync);
        started = true;
    }

    private static string SafeModel(AppConfig config) => config.Model is
        AppConfig.DefaultAiModel or "deepseek-chat" or "deepseek-reasoner" or "deepseek-pro" ? config.Model : "custom";

    internal void Settings(AppConfig config) => Write("settings", new { config.TranslationMode,
        config.AiTimeoutMs, config.AllowAiFallback, config.EnableAiContext, config.OcrEngineMode,
        config.DisableDeepSeekThinking, model = SafeModel(config) });

    internal void Stop()
    {
        if (Interlocked.CompareExchange(ref stoppedAt, Now, -1) != -1) return;
        timer?.Dispose();
        queue.Writer.TryComplete();
        lastImage = null;
        Volatile.Write(ref lastRememberedFrame, null);
    }

    internal void Write(string kind, object data)
    {
        if (!Detailed && kind is not ("settings" or "performance" or "begin" or "recognized" or "message"
            or "enqueue" or "dispatch" or "provider" or "returned" or "terminal" or "translationError"
            or "captureError" or "ocrError" or "invalidate" or "reset" or "expired" or "cancel"
            or "overlay" or "pause" or "blocked" or "warmup" or "unavailable" or "marker")) return;
        if (Active && !queue.Writer.TryWrite((Now, kind, data, null))) Interlocked.Increment(ref dropped);
    }

    internal void RememberFrame(CaptureFrame frame)
    {
        if (!Detailed || Legacy || !Active) return;
        Volatile.Write(ref lastRememberedFrame, frame);
    }

    internal void SampleOcrOutcome(CaptureFrame frame, IReadOnlyList<OcrLine>? lines, bool hasNewCommit, bool isError)
    {
        if (feedback == null || !Active || !Screenshots) return;
        bool shouldSave;
        lock (sampleSync)
        {
            if (ScreenshotMode == ScreenshotCaptureMode.Periodic500ms)
            {
                shouldSave = isError || lastSampleMs == null || frame.CapturedAtMs - lastSampleMs >= 500;
            }
            else
            {
                string signature = BuildOcrSignature(lines);
                shouldSave = isError || hasNewCommit || lastSampleMs == null ||
                    lastSavedGeneration != frame.CaptureGeneration ||
                    !string.Equals(lastSavedSignature, signature, StringComparison.Ordinal);
                if (shouldSave)
                {
                    lastSavedSignature = signature;
                    lastSavedGeneration = frame.CaptureGeneration;
                }
            }
            if (shouldSave) lastSampleMs = frame.CapturedAtMs;
        }
        if (shouldSave)
            EnqueueFeedbackImage(frame, $"{frame.CapturedAtMs}.png", pinned: false);
    }

    internal bool MarkMoment(CaptureFrame? liveFrame = null, string? note = null)
    {
        if (!Active || feedback == null) return false;
        var target = liveFrame ?? Volatile.Read(ref lastRememberedFrame);
        long now = Now;
        long? ageMs = target != null ? Math.Max(0, now - target.CapturedAtMs) : null;
        string? trimmedNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        Write("marker", new { note = trimmedNote, frameCapturedAtMs = target?.CapturedAtMs, frameAgeMs = ageMs, hasFrame = target != null });
        if (target != null && Screenshots)
            EnqueueFeedbackImage(target, $"{target.CapturedAtMs}-mark.png", pinned: true);
        return true;
    }

    private static string BuildOcrSignature(IReadOnlyList<OcrLine>? lines)
    {
        if (lines == null || lines.Count == 0) return "";
        if (lines.Count == 1) return lines[0].Text.Trim();
        return string.Join("\n", lines.Select(l => l.Text.Trim()));
    }

    private void EnqueueFeedbackImage(CaptureFrame frame, string name, bool pinned)
    {
        if (feedback == null || !Active || !Screenshots) return;
        int generation = feedback.ImageGeneration;
        if (Volatile.Read(ref pendingImages) >= MaxPendingImages)
        {
            Interlocked.Increment(ref skippedImages);
            return;
        }
        Interlocked.Increment(ref pendingImages);
        if (!queue.Writer.TryWrite((Now, "png", new ImageWork(generation, name, pinned), frame)))
        {
            Interlocked.Decrement(ref pendingImages);
            Interlocked.Increment(ref skippedImages);
        }
    }

    internal void Sample(CaptureFrame frame, bool ocr)
    {
        if (!Active || !Screenshots) return;
        if (feedback != null)
        {
            if (!ocr) return;
            lock (sampleSync)
            {
                if (frame.CapturedAtMs - lastSampleMs < 500) return;
                lastSampleMs = frame.CapturedAtMs;
            }
            EnqueueFeedbackImage(frame, $"{frame.CapturedAtMs}.png", pinned: false);
            return;
        }
        if (imageLimit) { if (ocr) Interlocked.Increment(ref capped); return; }
        // Compare independently of the sparse patrol signature, without feeding back into scheduling.
        var prior = lastImage;
        if (!ocr && (prior == null || frame.CapturedAtMs - prior.CapturedAtMs < 250 || PixelDiffDetector.SameBgr(prior, frame))) return;
        if (Volatile.Read(ref pendingImages) >= 4) { Interlocked.Increment(ref skippedImages); return; }
        // Submitted frames remain immutable. BitBlt immediately reuses unsubmitted buffers.
        var copy = ocr ? frame : new CaptureFrame(frame.Width, frame.Height, frame.Stride, (byte[])frame.BgraData.Clone(),
            frame.CapturedAtMs, frame.CaptureGeneration, frame.TimelineEpoch);
        Interlocked.Increment(ref pendingImages);
        object data = new { frame.CapturedAtMs, frame.CaptureGeneration, ocr };
        if (queue.Writer.TryWrite((Now, "png", data, copy)))
        {
            lastImage = copy;
        }
        else { Interlocked.Decrement(ref pendingImages); Interlocked.Increment(ref skippedImages); }
    }

    internal async Task<string> ExportAsync(string target)
    {
        if (feedback == null || !started) throw new InvalidOperationException();
        if (Active)
        {
            var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                await queue.Writer.WriteAsync((Now, "flush", barrier, null)).ConfigureAwait(false);
                await Task.WhenAny(barrier.Task, Completion).ConfigureAwait(false);
            }
            catch (ChannelClosedException) { await Completion.ConfigureAwait(false); }
        }
        else await Completion.ConfigureAwait(false);
        return await Task.Run(() => feedback.Export(target, EndMs, Status)).ConfigureAwait(false);
    }

    private async Task DrainAsync()
    {
        try
        {
            if (feedback != null)
            {
                await foreach (var item in queue.Reader.ReadAllAsync().ConfigureAwait(false))
                {
                    if (item.Data is TaskCompletionSource barrier) barrier.TrySetResult();
                    else if (item.Image is { } frame && item.Data is ImageWork work)
                    {
                        try
                        {
                            if (Screenshots) feedback.AddImage(work.Generation, item.Ms, work.Name, encodePng(frame), work.Pinned);
                        }
                        catch (Exception) { Interlocked.Increment(ref imageErrors); }
                        finally { Interlocked.Decrement(ref pendingImages); }
                    }
                    else feedback.Append(item.Ms, item.Kind, item.Data);
                }
                return;
            }
            Directory.CreateDirectory(directory);
            using var log = new StreamWriter(Path.Combine(directory, "session.jsonl")) { AutoFlush = true };
            await foreach (var item in queue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                string? file = null;
                if (item.Image is { } frame)
                {
                    try
                    {
                        if (imageLimit) { Interlocked.Increment(ref capped); continue; }
                        var png = encodePng(frame);
                        if (png.Length > maxImageBytes - bytes)
                        {
                            imageLimit = true;
                            Interlocked.Increment(ref capped);
                            continue;
                        }
                        file = $"{images + 1:D3}-{frame.CapturedAtMs}.png";
                        File.WriteAllBytes(Path.Combine(directory, file), png);
                        bytes += png.Length;
                        images++;
                        imageLimit = images >= maxImages || bytes >= maxImageBytes;
                    }
                    catch (Exception) { Interlocked.Increment(ref imageErrors); continue; }
                    finally { Interlocked.Decrement(ref pendingImages); }
                }
                log.WriteLine(JsonSerializer.Serialize(new { item.Ms, item.Kind, item.Data, file }, Json));
            }
            log.WriteLine(JsonSerializer.Serialize(new { ms = stoppedAt, kind = "end",
                data = new { dropped, images, bytes, skippedImages, capped, imageErrors } }, Json));
        }
        catch (Exception error)
        {
            Volatile.Write(ref failureCode, error.GetType().Name);
            Stop();
            while (queue.Reader.TryRead(out _)) { }
            System.Diagnostics.Trace.TraceWarning("Field recording stopped ({0}).", error.GetType().Name);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        Stop();
        try { Completion.Wait(TimeSpan.FromSeconds(2)); }
        catch { /* Best-effort drain before removing temp session folder. */ }
        feedback?.Dispose();
    }
}
