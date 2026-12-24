using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using OwTranslator.Core.Models;
using OwTranslator.Core.Translation;

namespace OwTranslator.Core.Pipeline;

// Never enqueue live configuration, HTTP objects, exceptions or recycled pixels.
internal sealed class FieldRecording(string directory, TimeProvider clock, Func<CaptureFrame, byte[]> encodePng,
    int maxImageBytes = 64 * 1024 * 1024, int? durationSeconds = 60, FeedbackLog? feedback = null)
{
    internal bool Detailed => feedback?.Detailed ?? true;
    internal bool Legacy => feedback == null;
    internal bool Screenshots => feedback?.Screenshots ?? true;
    internal void SetScreenshots(bool enabled) => feedback?.SetScreenshots(enabled);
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
        RectD ClosingBracketResidualAnchor, bool HasWrappedBody, bool IsAiContextEligible)
    {
        internal static RecordedRow From(ParsedMessage row) =>
            new(row, row.PlayerRowAnchor, row.ClosingBracketResidualAnchor, row.HasWrappedBody, row.IsAiContextEligible);
        internal ParsedMessage Restore() => Message with { PlayerRowAnchor = PlayerRowAnchor,
            ClosingBracketResidualAnchor = ClosingBracketResidualAnchor, HasWrappedBody = HasWrappedBody,
            IsAiContextEligible = IsAiContextEligible };
    }
    internal sealed record Snapshot(string Directory, bool Enabled, bool Waiting, bool Saving, bool Started,
        long ElapsedMs, int Images, int Bytes, bool ImageLimit, int Dropped, int SkippedImages, int ImageErrors, string? FailureCode);
    private readonly int maxImages = durationSeconds == 60 ? 360 : 720;
    private readonly Channel<(long Ms, string Kind, object Data, CaptureFrame? Image)> queue =
        Channel.CreateBounded<(long, string, object, CaptureFrame?)>(new BoundedChannelOptions(1024) { SingleReader = true });
    private ITimer? timer;
    private volatile bool started;
    private long stoppedAt = -1;
    private int pendingImages, dropped, skippedImages, capped;
    private volatile bool imageLimit;
    private int images, bytes, imageErrors;
    private string? failureCode;
    private long startedAt;
    private CaptureFrame? lastImage;
    private long? lastSampleMs;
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
                stats?.Images ?? Volatile.Read(ref images), stats is { } f ? (int)Math.Min(int.MaxValue, f.TotalBytes) : Volatile.Read(ref bytes),
                stats?.Trimmed ?? imageLimit, Volatile.Read(ref dropped), Volatile.Read(ref skippedImages),
                Volatile.Read(ref imageErrors), Volatile.Read(ref failureCode));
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
    }

    internal void Write(string kind, object data)
    {
        if (!Detailed && kind is not ("settings" or "performance" or "begin" or "recognized" or "message"
            or "enqueue" or "dispatch" or "provider" or "returned" or "terminal" or "translationError"
            or "captureError" or "ocrError" or "invalidate" or "reset" or "expired" or "cancel"
            or "overlay" or "pause" or "blocked" or "warmup" or "unavailable")) return;
        if (Active && !queue.Writer.TryWrite((Now, kind, data, null))) Interlocked.Increment(ref dropped);
    }

    internal void Sample(CaptureFrame frame, bool ocr)
    {
        int generation = feedback?.ImageGeneration ?? 0;
        if (!Active || !Screenshots) return;
        if (feedback != null && (!ocr || frame.CapturedAtMs - lastSampleMs < 500)) return;
        if (imageLimit) { if (ocr) Interlocked.Increment(ref capped); return; }
        // Compare independently of the sparse patrol signature, without feeding back into scheduling.
        var prior = lastImage;
        if (!ocr && (prior == null || frame.CapturedAtMs - prior.CapturedAtMs < 250 || PixelDiffDetector.SameBgr(prior, frame))) return;
        if (Volatile.Read(ref pendingImages) >= 4) { skippedImages++; return; }
        // Submitted frames remain immutable. BitBlt immediately reuses unsubmitted buffers.
        var copy = ocr ? frame : new CaptureFrame(frame.Width, frame.Height, frame.Stride, (byte[])frame.BgraData.Clone(),
            frame.CapturedAtMs, frame.CaptureGeneration, frame.TimelineEpoch);
        Interlocked.Increment(ref pendingImages);
        object data = feedback != null ? generation : new { frame.CapturedAtMs, frame.CaptureGeneration, ocr };
        if (queue.Writer.TryWrite((Now, "png", data, copy)))
        {
            if (feedback != null) lastSampleMs = frame.CapturedAtMs;
            else lastImage = copy;
        }
        else { Interlocked.Decrement(ref pendingImages); skippedImages++; }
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
                    else if (item.Image is { } frame)
                    {
                        try
                        {
                            if (Screenshots) feedback.AddImage((int)item.Data, item.Ms, $"{frame.CapturedAtMs}.png", encodePng(frame));
                        }
                        catch (Exception) { imageErrors++; }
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
                    catch (Exception) { imageErrors++; continue; }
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
}
