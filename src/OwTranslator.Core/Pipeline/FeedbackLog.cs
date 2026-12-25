using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace OwTranslator.Core.Pipeline;

public enum ScreenshotCaptureMode { SmartKeyframe, Periodic500ms }

internal readonly record struct FeedbackStoreStats(
    long Start, long EventBytes, int Images, long ImageBytes,
    long CapacityBytes, bool EventsTrimmed, bool ImagesCapped, int Markers)
{
    internal long TotalBytes => EventBytes + ImageBytes;
    internal bool Trimmed => EventsTrimmed || ImagesCapped;
}

internal interface IFeedbackStore : IDisposable
{
    bool Detailed { get; }
    bool Screenshots { get; }
    int ImageGeneration { get; }
    bool NeedsStart { get; }
    string Version { get; }
    FeedbackStoreStats Stats { get; }
    void SetScreenshots(bool enabled);
    void Append(long ms, string kind, object data);
    void AddImage(int generation, long ms, string name, byte[] png, bool pinned = false);
    string Export(string directory, long now, FieldRecording.Snapshot status);
}

// Only the recording worker appends. Evict entire intervals so the first retained
// frame always has a matching timeline snapshot, even midway through a game.
internal sealed class FeedbackLog(bool detailed, bool screenshots, string version,
    int limit = 32 * 1024 * 1024, int imageLimit = 8 * 1024 * 1024, int windowMs = FeedbackLog.WindowMs) : IFeedbackStore
{
    public bool Detailed { get; } = detailed;
    private volatile bool captureImages = detailed && screenshots;
    public bool Screenshots => captureImages;
    private int imageGeneration;
    public int ImageGeneration => Volatile.Read(ref imageGeneration);

    public void SetScreenshots(bool enabled)
    {
        lock (sync)
        {
            captureImages = Detailed && enabled;
            if (captureImages) return;
            Interlocked.Increment(ref imageGeneration);
            pictures.Clear();
            imageBytes = 0;
        }
    }

    private volatile bool needsStart;
    public bool NeedsStart => needsStart;
    public string Version { get; } = version;
    internal const int WindowMs = 2 * 60 * 60 * 1000;
    private sealed record Line(long Ms, string Kind, byte[] Json);
    private sealed record Picture(long Ms, string Name, byte[] Png, bool Pinned);
    private readonly Queue<Line> lines = [];
    private readonly List<Picture> pictures = [];
    private readonly object sync = new();
    private long bytes, imageBytes;
    private int markers;
    private bool eventsTrimmed, imagesCapped;

    public FeedbackStoreStats Stats
    {
        get
        {
            lock (sync)
                return new(lines.TryPeek(out var first) ? first.Ms : 0, bytes, pictures.Count, imageBytes,
                    (long)limit + (Detailed ? imageLimit : 0), eventsTrimmed, imagesCapped, markers);
        }
    }

    public void Append(long ms, string kind, object data)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(new { ms, kind, data }, FieldRecording.Json);
        lock (sync)
        {
            if (lines.Count == 0 && kind != "start") return;
            lines.Enqueue(new(ms, kind, json));
            bytes += json.Length + 1;
            if (kind == "marker") markers++;
            while (lines.TryPeek(out var head) &&
                (bytes > limit || ms - head.Ms >= windowMs || head.Kind != "start"))
            {
                var removed = lines.Dequeue();
                bytes -= removed.Json.Length + 1;
                if (removed.Kind == "marker" && markers > 0) markers--;
                eventsTrimmed = true;
            }
            if (lines.Count == 0)
            {
                pictures.Clear();
                imageBytes = 0;
            }
            else
            {
                long startMs = lines.Peek().Ms;
                for (int i = pictures.Count - 1; i >= 0; i--)
                {
                    if (pictures[i].Ms < startMs)
                    {
                        imageBytes -= pictures[i].Png.Length;
                        pictures.RemoveAt(i);
                    }
                }
            }
            needsStart = lines.Count == 0;
        }
    }

    public void AddImage(int generation, long ms, string name, byte[] png, bool pinned = false)
    {
        if (!Screenshots) return;
        lock (sync)
        {
            if (!Screenshots || generation != imageGeneration || lines.Count == 0) return;
            if (png.Length > imageLimit) { imagesCapped = true; return; }
            while (pictures.Count >= 120 || imageBytes + png.Length > imageLimit)
            {
                int victim = pictures.FindIndex(p => !p.Pinned);
                if (victim < 0) victim = 0;
                imageBytes -= pictures[victim].Png.Length;
                pictures.RemoveAt(victim);
                imagesCapped = true;
            }
            pictures.Add(new(ms, name, png, pinned));
            imageBytes += png.Length;
        }
    }

    public string Export(string directory, long now, FieldRecording.Snapshot status)
    {
        Line[] snapshot;
        Picture[] images;
        bool evTrimmed, imgCapped;
        lock (sync)
        {
            if (lines.Count == 0) throw new InvalidOperationException("No diagnostic events");
            snapshot = lines.ToArray();
            now = Math.Max(now, snapshot[^1].Ms);
            images = pictures.ToArray();
            evTrimmed = eventsTrimmed;
            imgCapped = imagesCapped;
        }
        Directory.CreateDirectory(directory);
        var mode = Detailed ? "detailed" : "basic";
        string path = Path.Combine(directory, $"OWTranslator-{mode}-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.zip");
        string temp = path + ".tmp";
        try
        {
            using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
            {
                var summary = new FeedbackSummary();
                using (var output = zip.CreateEntry(Detailed ? "session.jsonl" : "events.jsonl").Open())
                {
                    foreach (var line in snapshot)
                    {
                        if (line.Kind == "start" && line != snapshot[0]) continue;
                        output.Write(line.Json);
                        output.WriteByte(10);
                        summary.Observe(line.Kind, line.Ms - snapshot[0].Ms, line.Json);
                    }
                    output.Write(JsonSerializer.SerializeToUtf8Bytes(new { ms = now, kind = "end",
                        data = new { status.Dropped, images = images.Length, bytes = images.Sum(i => (long)i.Png.Length),
                            status.SkippedImages, capped = evTrimmed || imgCapped ? 1 : 0,
                            eventsTrimmed = evTrimmed ? 1 : 0, imagesCapped = imgCapped ? 1 : 0, status.ImageErrors } },
                        FieldRecording.Json));
                    output.WriteByte(10);
                }
                foreach (var picture in images)
                {
                    using var output = zip.CreateEntry(picture.Name, CompressionLevel.NoCompression).Open();
                    output.Write(picture.Png);
                }
                using var writer = new StreamWriter(zip.CreateEntry("summary.txt").Open(), Encoding.UTF8);
                WriteSummaryHeader(writer, Version, Detailed, now - snapshot[0].Ms, images.Length,
                    status.Dropped, evTrimmed, imgCapped, status.FailureCode);
                summary.WriteTo(writer);
            }
            File.Move(temp, path);
            return path;
        }
        finally { File.Delete(temp); }
    }

    internal static void WriteSummaryHeader(TextWriter writer, string version, bool detailed, long durationMs,
        int imageCount, int dropped, bool eventsTrimmed, bool imagesCapped, string? failureCode)
    {
        writer.WriteLine($"OW Translator {version} · {(detailed ? "详细日志（含聊天原文、最终译文及玩家名）" : "基础日志")}");
        writer.WriteLine($"日志时长 {TimeSpan.FromMilliseconds(Math.Max(0, durationMs)):hh\\:mm\\:ss}  截图 {imageCount} 张  丢失事件 {dropped} 条");
        if (eventsTrimmed) writer.WriteLine("已按时间或容量上限移除较早的事件记录。");
        if (imagesCapped) writer.WriteLine("截图已达到容量上限，已滚动覆盖较早的未标记截图。");
        if (failureCode != null) writer.WriteLine($"日志异常 {failureCode}");
    }

    public void Dispose() { }
}

internal sealed class FeedbackSummary
{
    private int scans, committed, translated, failed, selfEchoes, attempts, retries, maxQueue;
    private long totalMs, maxQueueMs, maxOcrMs, maxRequestMs;
    private long peakWorkingSet;
    private int rapidFrames, identical, blank, boxes, reused, korean;
    private readonly List<string> markers = [];
    private readonly Queue<string> findings = [];
    private readonly Dictionary<(string?, string?, string?), long> previous = [];
    private string? engine, settings, environment, screen;

    internal void Observe(string kind, long offset, ReadOnlySpan<byte> json)
    {
        if (kind is "patrol" or "busy" or "ocr" or "alignment" or "blocked") return;
        var reader = new Utf8JsonReader(json);
        using var doc = JsonDocument.ParseValue(ref reader);
        if (!doc.RootElement.TryGetProperty("data", out var data)) return;
        string? Text(string key) => data.TryGetProperty(key, out var value) ? value.ToString() : null;
        void Note(string message)
        {
            if (findings.Count == 20) findings.Dequeue();
            findings.Enqueue($"+{TimeSpan.FromMilliseconds(Math.Max(0, offset)):hh\\:mm\\:ss\\.fff}  {message}");
        }
        switch (kind)
        {
            case "start" or "settings":
                if (kind == "start") environment = $"起点 {Text("localTime")}  {Text("os")}  .NET {Text("runtime")}";
                settings = $"翻译模式 {Text("translationMode")}  模型 {Text("model")}  关闭 DeepSeek 思考模式 {(Text("disableDeepSeekThinking") == "True" ? "是" : "否")}";
                if (Text("translationMode") == "Ai")
                    settings += $"  超时上限 {Text("aiTimeoutMs")} ms  免费降级 {(Text("allowAiFallback") == "True" ? "开" : "关")}";
                break;
            case "marker":
                string note = Text("note") is { Length: > 0 } n ? $"  备注：{n}" : "";
                string frameInfo = Text("hasFrame") == "True"
                    ? (data.TryGetProperty("frameAgeMs", out var ageEl) && ageEl.TryGetInt64(out long age) && age > 500
                        ? $"  已附带 {age / 1000.0:F1}s 前的游戏画面"
                        : "  已附带当前画面")
                    : "  无可用游戏画面";
                markers.Add($"+{TimeSpan.FromMilliseconds(Math.Max(0, offset)):hh\\:mm\\:ss\\.fff}{frameInfo}{note}");
                break;
            case "performance":
                if (data.TryGetProperty("workingSet", out var bytes)) peakWorkingSet = Math.Max(peakWorkingSet, bytes.GetInt64());
                if (Text("width") is { Length: > 0 }) screen = $"游戏窗口 {Text("width")} × {Text("height")}  DPI {Text("dpi")}";
                break;
            case "begin":
                if (engine != null && engine != Text("engine")) Note("OCR 引擎切换");
                engine = Text("engine");
                scans++;
                break;
            case "commit" or "message":
                if (kind == "message" ? Text("player") != "True" : string.IsNullOrEmpty(Text("senderName"))) break;
                committed++;
                if (Text("status") == "SkippedLocal" && Text("mayTranslateRemotely") == "True")
                {
                    string language = Text("sourceLang") switch
                    {
                        "Chinese" => "中文",
                        "Mixed" => "混合语言",
                        _ => "语言未确定"
                    };
                    Note($"玩家消息 #{Text("seq")} 判为{language}，未检测到需翻译的外语");
                }
                if (Text("senderName") is { Length: > 0 } sender && Text("body") is { } body)
                {
                    var key = (Text("timelineEpoch"), sender, body);
                    if (previous.TryGetValue(key, out long last) && offset - last < 15000)
                        Note("同一玩家短时间重复发言，请核对是否重翻");
                    previous[key] = offset;
                    if (body.Length == 1) Note("单字符消息，请核对是否截断");
                }
                break;
            case "enqueue": maxQueue = Math.Max(maxQueue, data.GetProperty("count").GetInt32()); break;
            case "dispatch": maxQueueMs = Math.Max(maxQueueMs, data.GetProperty("queueMs").GetInt64()); break;
            case "recognized":
                maxOcrMs = Math.Max(maxOcrMs, data.GetProperty("elapsedMs").GetInt64());
                if (data.TryGetProperty("rapid", out var rapid) && rapid.ValueKind == JsonValueKind.Object)
                {
                    rapidFrames++;
                    switch (rapid.GetProperty("path").GetString())
                    {
                        case "identical": identical++; break;
                        case "blank": blank++; break;
                        case "detected":
                            boxes += rapid.GetProperty("boxes").GetInt32();
                            reused += rapid.GetProperty("reused").GetInt32();
                            korean += rapid.GetProperty("korean").GetInt32();
                            break;
                    }
                }
                break;
            case "provider":
                if (data.TryGetProperty("elapsedMs", out var elapsed)) maxRequestMs = Math.Max(maxRequestMs, elapsed.GetInt64());
                if (Text("code") == "http_start") attempts++;
                if (Text("code") == "rejected_retry_without_context") retries++;
                if (Text("code")?.Contains("timeout", StringComparison.OrdinalIgnoreCase) == true) Note("翻译请求超时");
                break;
            case "terminal":
                if (Text("status") == "SuppressedSelfEcho") selfEchoes++;
                if (Text("status") == "Translated") { translated++; totalMs += data.GetProperty("totalMs").GetInt64(); }
                if (Text("status") is "Failed" or "Expired" or "DroppedBackpressure") { failed++; Note($"翻译未完成 {Text("status")}"); }
                break;
            case "ocrError" or "translationError" or "captureError": Note($"{kind}  {Text("code")}"); break;
        }
    }

    internal void WriteTo(TextWriter writer)
    {
        if (markers.Count > 0)
        {
            writer.WriteLine($"手动标记时刻（共 {markers.Count} 处）");
            foreach (var marker in markers) writer.WriteLine("  " + marker);
        }
        writer.WriteLine(environment);
        if (screen != null) writer.WriteLine(screen);
        writer.WriteLine(settings);
        writer.WriteLine($"OCR 引擎 {engine ?? "暂无"}  扫描 {scans} 次  玩家消息提交 {committed} 条");
        if (peakWorkingSet > 0) writer.WriteLine($"进程工作集采样峰值 {peakWorkingSet / 1048576.0:F1} MiB");
        if (rapidFrames > 0)
            writer.WriteLine($"RapidOCR 完成 {rapidFrames} 帧  整帧复用 {identical} 帧  空白跳过 {blank} 帧  文字框复用 {reused}/{boxes}  韩文复核 {korean} 次");
        writer.WriteLine($"翻译成功 {translated} 条  失败或过期 {failed} 条  平均端到端耗时 {(translated > 0 ? totalMs / translated : 0)} ms");
        if (selfEchoes > 0) writer.WriteLine($"已屏蔽自己的回话 {selfEchoes} 条（未请求翻译）");
        writer.WriteLine($"AI 请求 {attempts} 次  无上下文重试 {retries} 次  最大排队 {maxQueue} 条");
        writer.WriteLine($"最长耗时  OCR {maxOcrMs} ms  排队 {maxQueueMs} ms  服务调用 {maxRequestMs} ms");
        writer.WriteLine("最近待核对事件（相对日志起点，最多 20 条）");
        writer.WriteLine(findings.Count == 0 ? "无" : string.Join(Environment.NewLine, findings));
    }
}
