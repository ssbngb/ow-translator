using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace OwTranslator.Core.Pipeline;

// Only the recording worker appends. Evict entire intervals so the first retained
// frame always has a matching timeline snapshot, even midway through a game.
internal sealed class FeedbackLog(bool detailed, bool screenshots, string version,
    int limit = 32 * 1024 * 1024, int imageLimit = 8 * 1024 * 1024)
{
    internal bool Detailed { get; } = detailed;
    private volatile bool captureImages = detailed && screenshots;
    internal bool Screenshots => captureImages;
    private int imageGeneration;
    internal int ImageGeneration => Volatile.Read(ref imageGeneration);
    internal void SetScreenshots(bool enabled)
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
    internal bool NeedsStart => needsStart;
    internal string Version { get; } = version;
    internal const int WindowMs = 30 * 60 * 1000;
    private sealed record Line(long Ms, string Kind, byte[] Json);
    private sealed record Picture(long Ms, string Name, byte[] Png);
    private readonly Queue<Line> lines = [];
    private readonly Queue<Picture> pictures = [];
    private readonly object sync = new();
    private int bytes, imageBytes;
    private bool trimmed;
    internal (long Start, int Bytes, int Images, int ImageBytes, bool Trimmed) Stats
    {
        get { lock (sync) return (lines.TryPeek(out var first) ? first.Ms : 0, bytes, pictures.Count, imageBytes, trimmed); }
    }

    internal void Append(long ms, string kind, object data)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(new { ms, kind, data }, FieldRecording.Json);
        lock (sync)
        {
            if (lines.Count == 0 && kind != "start") return;
            lines.Enqueue(new(ms, kind, json));
            bytes += json.Length + 1;
            while (lines.TryPeek(out var head) &&
                (bytes > limit || ms - head.Ms >= WindowMs || head.Kind != "start"))
            {
                bytes -= lines.Dequeue().Json.Length + 1;
                trimmed = true;
            }
            while (pictures.TryPeek(out var picture) &&
                (lines.Count == 0 || picture.Ms < lines.Peek().Ms))
                imageBytes -= pictures.Dequeue().Png.Length;
            needsStart = lines.Count == 0;
        }
    }

    internal void AddImage(int generation, long ms, string name, byte[] png)
    {
        if (!Screenshots) return;
        lock (sync)
        {
            if (!Screenshots || generation != imageGeneration || lines.Count == 0) return;
            if (png.Length > imageLimit) { trimmed = true; return; }
            while (pictures.Count >= 120 || imageBytes + png.Length > imageLimit)
            {
                imageBytes -= pictures.Dequeue().Png.Length;
                trimmed = true;
            }
            pictures.Enqueue(new(ms, name, png));
            imageBytes += png.Length;
        }
    }

    internal string Export(string directory, long now, FieldRecording.Snapshot status)
    {
        Line[] snapshot;
        Picture[] images;
        bool limited;
        lock (sync)
        {
            if (lines.Count == 0) throw new InvalidOperationException("No diagnostic events");
            snapshot = lines.ToArray();
            now = Math.Max(now, snapshot[^1].Ms);
            images = pictures.ToArray();
            limited = trimmed;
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
                        data = new { status.Dropped, images = images.Length, bytes = images.Sum(i => i.Png.Length),
                            status.SkippedImages, capped = limited ? 1 : 0, status.ImageErrors } }, FieldRecording.Json));
                    output.WriteByte(10);
                }
                foreach (var picture in images)
                {
                    using var output = zip.CreateEntry(picture.Name, CompressionLevel.NoCompression).Open();
                    output.Write(picture.Png);
                }
                using var writer = new StreamWriter(zip.CreateEntry("summary.txt").Open(), Encoding.UTF8);
                writer.WriteLine($"OW Translator {Version} · {(Detailed ? "详细日志（含聊天原文及玩家名）" : "基础日志")}");
                writer.WriteLine($"日志时长 {TimeSpan.FromMilliseconds(now - snapshot[0].Ms):hh\\:mm\\:ss}  截图 {images.Length} 张  丢失事件 {status.Dropped} 条");
                if (limited) writer.WriteLine("已按时间或容量上限移除较早的记录。");
                if (status.FailureCode != null) writer.WriteLine($"日志异常 {status.FailureCode}");
                summary.WriteTo(writer);
            }
            File.Move(temp, path);
            return path;
        }
        finally { File.Delete(temp); }
    }

    private sealed class FeedbackSummary
    {
        private int scans, committed, translated, failed, selfEchoes, attempts, retries, maxQueue;
        private long totalMs, maxQueueMs, maxOcrMs, maxRequestMs;
        private long peakWorkingSet;
        private readonly Queue<string> findings = [];
        private readonly Dictionary<(string?, string?, string?), long> previous = [];
        private string? engine, settings, environment, screen;
        internal void Observe(string kind, long offset, byte[] json)
        {
            if (kind is "patrol" or "busy" or "ocr" or "alignment" or "blocked") return;
            using var doc = JsonDocument.Parse(json);
            var data = doc.RootElement.GetProperty("data");
            string? Text(string key) => data.TryGetProperty(key, out var value) ? value.ToString() : null;
            void Note(string message)
            {
                if (findings.Count == 20) findings.Dequeue();
                findings.Enqueue($"+{TimeSpan.FromMilliseconds(offset):hh\\:mm\\:ss\\.fff}  {message}");
            }
            switch (kind)
            {
                case "start" or "settings":
                    if (kind == "start") environment = $"起点 {Text("localTime")}  {Text("os")}  .NET {Text("runtime")}";
                    settings = $"翻译模式 {Text("translationMode")}  模型 {Text("model")}  关闭 DeepSeek 思考模式 {(Text("disableDeepSeekThinking") == "True" ? "是" : "否")}";
                    if (Text("translationMode") == "Ai")
                        settings += $"  超时上限 {Text("aiTimeoutMs")} ms  免费降级 {(Text("allowAiFallback") == "True" ? "开" : "关")}";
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
                case "recognized": maxOcrMs = Math.Max(maxOcrMs, data.GetProperty("elapsedMs").GetInt64()); break;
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
            writer.WriteLine(environment);
            if (screen != null) writer.WriteLine(screen);
            writer.WriteLine(settings);
            writer.WriteLine($"OCR 引擎 {engine ?? "暂无"}  扫描 {scans} 次  玩家消息提交 {committed} 条");
            if (peakWorkingSet > 0) writer.WriteLine($"进程工作集采样峰值 {peakWorkingSet / 1048576.0:F1} MiB");
            writer.WriteLine($"翻译成功 {translated} 条  失败或过期 {failed} 条  平均端到端耗时 {(translated > 0 ? totalMs / translated : 0)} ms");
            if (selfEchoes > 0) writer.WriteLine($"已屏蔽自己的回话 {selfEchoes} 条（未请求翻译）");
            writer.WriteLine($"AI 请求 {attempts} 次  无上下文重试 {retries} 次  最大排队 {maxQueue} 条");
            writer.WriteLine($"最长耗时  OCR {maxOcrMs} ms  排队 {maxQueueMs} ms  服务调用 {maxRequestMs} ms");
            writer.WriteLine("最近待核对事件（相对日志起点，最多 20 条）");
            writer.WriteLine(findings.Count == 0 ? "无" : string.Join(Environment.NewLine, findings));
        }
    }
}
