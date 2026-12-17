using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using OwTranslator.Core.Models;
using OwTranslator.Core.Translation;

namespace OwTranslator.Core.Pipeline;

// Explicit opt-in. Never enqueue live configuration, HTTP objects, exceptions or recycled pixels.
internal sealed class FieldRecording(string directory, TimeProvider clock, Func<CaptureFrame, byte[]> encodePng,
    int maxImageBytes = 64 * 1024 * 1024, int? durationSeconds = 60)
{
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
    private long Now => AiContextLine.NowMs(clock);
    internal Task Completion { get; private set; } = Task.CompletedTask;
    internal bool Active => started && Volatile.Read(ref stoppedAt) < 0;
    internal bool Waiting => !started && Volatile.Read(ref stoppedAt) < 0;
    internal Snapshot Status => new(directory, Waiting || Active, Waiting, !Active && !Completion.IsCompleted,
        started, started ? Math.Max(0, (Volatile.Read(ref stoppedAt) is >= 0 and var end ? end : Now) - startedAt) : 0,
        Volatile.Read(ref images), Volatile.Read(ref bytes), imageLimit, Volatile.Read(ref dropped),
        Volatile.Read(ref skippedImages), Volatile.Read(ref imageErrors), Volatile.Read(ref failureCode));

    // Start and Sample are called under the coordinator lock. No filesystem work on the patrol path.
    internal void Start(CaptureFrame frame, AppConfig config, MultiFrameConsensus.RecordingState? state = null)
    {
        if (!Waiting) return;
        if (durationSeconds is int seconds)
            timer = clock.CreateTimer(_ => Stop(), null, TimeSpan.FromSeconds(seconds), Timeout.InfiniteTimeSpan);
        startedAt = Now;
        queue.Writer.TryWrite((startedAt, "start", new { version = 1, durationSeconds, frame.CaptureGeneration,
            frame.TimelineEpoch, config.TranslationMode, config.AiTimeoutMs, config.AllowAiFallback, config.EnableAiContext, state }, null));
        Completion = Task.Run(DrainAsync);
        started = true;
    }

    internal void Stop()
    {
        if (Interlocked.CompareExchange(ref stoppedAt, Now, -1) != -1) return;
        timer?.Dispose();
        queue.Writer.TryComplete();
        lastImage = null;
    }

    internal void Write(string kind, object data)
    {
        if (Active && !queue.Writer.TryWrite((Now, kind, data, null))) Interlocked.Increment(ref dropped);
    }

    internal void Sample(CaptureFrame frame, bool ocr)
    {
        if (!Active) return;
        if (imageLimit) { if (ocr) Interlocked.Increment(ref capped); return; }
        // Compare independently of the sparse patrol signature, without feeding back into scheduling.
        var prior = lastImage;
        if (!ocr && (prior == null || frame.CapturedAtMs - prior.CapturedAtMs < 250 || PixelDiffDetector.SameBgr(prior, frame))) return;
        if (Volatile.Read(ref pendingImages) >= 4) { skippedImages++; return; }
        // Submitted frames remain immutable. BitBlt immediately reuses unsubmitted buffers.
        var copy = ocr ? frame : new CaptureFrame(frame.Width, frame.Height, frame.Stride, (byte[])frame.BgraData.Clone(),
            frame.CapturedAtMs, frame.CaptureGeneration, frame.TimelineEpoch);
        Interlocked.Increment(ref pendingImages);
        if (queue.Writer.TryWrite((Now, "png", new { frame.CapturedAtMs, frame.CaptureGeneration, ocr }, copy))) lastImage = copy;
        else { Interlocked.Decrement(ref pendingImages); skippedImages++; }
    }

    private async Task DrainAsync()
    {
        try
        {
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
