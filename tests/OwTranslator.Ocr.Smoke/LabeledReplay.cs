using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OwTranslator.Core.Models;
using OwTranslator.Core.Parsing;
using OwTranslator.Core.Pipeline;
using OwTranslator.Ocr.Imaging;
using OwTranslator.Ocr.OneOcr;
using OwTranslator.Ocr.WinOcr;

namespace OwTranslator.Ocr.Smoke;

internal static class LabeledReplay
{
    private sealed record Script(string Name, string Locale, string Font, string[] Bodies);
    private sealed record Label(string Script, string Sender, string Body, ChatChannel Channel, RectD Ink);
    private sealed record Scene(CaptureFrame Frame, Label[] Labels);
    private sealed record Score(Label Label, int Hits, bool Merged, double? BoxError, bool Channel, bool Parsed,
        string Actual);

    private static readonly Script[] Scripts =
    [
        new("EN", "en-US", "Segoe UI",
            ["I need healing", "Push the payload", "Wait for Ana", "Take high ground", "Save beat for blade",
             "Tracer left flank", "My ult is at 82%", "Hold the corner", "Watch the bridge", "One more fight",
             "Switch after spawn", "Who has nano?", "Mercy is behind us", "Group up on point"]),
        new("KO", "ko-KR", "Malgun Gothic",
            ["힐 좀 주세요", "왼쪽에 겐지", "화물 밀어요", "탱커 diff", "우리 궁 있어요", "높은 곳 조심",
             "지원가 먼저", "Ana 뒤에 있어", "같이 가요", "거점으로 모여", "수비 준비", "고지대 봐줘",
             "라인 방패 없어", "마지막 한타"]),
        new("JA", "ja-JP", "Yu Gothic",
            ["タンク差", "回復", "左から行こう", "高台を取ろう", "ペイロードを押して", "ゲンジが後ろ",
             "残り十秒", "一緒に攻めよう", "敵の足音", "味方を待って", "集合", "次は右側", "Anaを守って", "橋の下にいる"]),
        new("ZH", "zh-CN", "Microsoft YaHei UI",
            ["请保护队友", "先占高台", "回復一下", "等我复活", "源氏绕后了", "小心左边",
             "推车别追", "Ana 在右侧", "我们有大招", "中路集合", "还剩十秒", "注意脚步声", "撤回拐角", "最后一波团战"])
    ];

    private static readonly string[] Senders = ["Mercy", "Genji", "Nova", "Luna", "Ana", "Kite", "Mei", "Echo"];
    private static readonly (ChatChannel Channel, Color Color)[] Palette =
    [
        (ChatChannel.Team, Color.FromRgb(84, 197, 255)), (ChatChannel.All, Color.FromRgb(255, 166, 60)),
        (ChatChannel.Group, Color.FromRgb(104, 222, 133)), (ChatChannel.Whisper, Color.FromRgb(245, 131, 202))
    ];
    private static readonly Color Background = Color.FromRgb(20, 24, 30);
    private static readonly FilterSettings Filters = new();

    internal static int Run(string exe)
    {
        foreach (var assembly in new[] { typeof(OwChatParser).Assembly, typeof(IOcrEngine).Assembly })
        {
            var published = Path.Combine(Path.GetDirectoryName(exe)!, Path.GetFileName(assembly.Location));
            if (!File.ReadAllBytes(assembly.Location).AsSpan().SequenceEqual(File.ReadAllBytes(published)))
                throw new InvalidOperationException($"Loaded assembly differs from published file: {assembly.Location}");
            Console.WriteLine($"Loaded {assembly.GetName().Name} MVID={assembly.ManifestModule.ModuleVersionId} from {assembly.Location}");
        }
        var scenes = Enumerable.Range(0, Scripts[0].Bodies.Length).Select(Render).ToArray();
        var labels = scenes.SelectMany(scene => scene.Labels).ToArray();
        if (labels.Select(label => label.Body).Distinct(StringComparer.Ordinal).Count() != labels.Length || labels.Length < 50)
            throw new InvalidDataException("The replay requires at least 50 distinct message bodies.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var scene in scenes) hash.AppendData(scene.Frame.BgraData);
        Console.WriteLine($"Synthetic WPF replay: {scenes.Length} frames / {labels.Length} labeled messages, BGRA SHA256={Convert.ToHexString(hash.GetHashAndReset())}");
        Console.WriteLine("Reference boxes: visible ink >= 8 levels above the solid background, exclusive right/bottom. " +
            "Geometry matches overlap horizontally and cover >= 50% of reference ink height. " +
            "BBox error is max absolute edge error in original pixels, P95 nearest rank over unambiguous 1:1 lines. " +
            "Miss/split/merged, correct channel, and exact parsed (sender/body/channel, ordinal) use all labels.");
        return MeasureAsync(exe, scenes).GetAwaiter().GetResult();
    }

    private static Scene Render(int index)
    {
        const int width = 600, pitch = 45, height = 4 * pitch, stride = width * 4 + 12;
        var labels = new Label[Scripts.Length];
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Background), null, new Rect(0, 0, width, height));
            for (int row = 0; row < labels.Length; row++)
            {
                int category = (row + index) % Scripts.Length;
                var script = Scripts[category];
                var sender = Senders[(3 * index + row) % Senders.Length];
                var palette = Palette[(category + index) % Palette.Length];
                var body = script.Bodies[index];
                labels[row] = new(script.Name, sender, body, palette.Channel, default);
                var text = new FormattedText($"[{sender}]: {body}", CultureInfo.GetCultureInfo(script.Locale),
                    FlowDirection.LeftToRight, new Typeface(script.Font), 19 + 2 * ((row + index) % 4),
                    new SolidColorBrush(palette.Color), 1);
                int left = 10 + ((index * 7 + row * 3) % 17);
                if (left + text.Width >= width || text.Height + 4 >= pitch)
                    throw new InvalidDataException("Rendered fixture would clip its label.");
                dc.DrawText(text, new Point(left, row * pitch + 4));
            }
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var pixels = new byte[stride * height];
        bitmap.CopyPixels(pixels, stride, 0);
        var frame = new CaptureFrame(width, height, stride, pixels, index, 0, 0);
        for (int row = 0; row < labels.Length; row++)
            labels[row] = labels[row] with { Ink = InkBounds(frame, row * pitch, (row + 1) * pitch) };
        return new(frame, labels);
    }

    private static RectD InkBounds(CaptureFrame frame, int start, int end)
    {
        int left = frame.Width, top = end, right = 0, bottom = start;
        for (int y = start; y < end; y++)
        for (int x = 0; x < frame.Width; x++)
        {
            int offset = y * frame.Stride + x * 4;
            var data = frame.BgraData;
            if (data[offset] - Background.B < 8 && data[offset + 1] - Background.G < 8 &&
                data[offset + 2] - Background.R < 8) continue;
            left = Math.Min(left, x);
            top = Math.Min(top, y);
            right = Math.Max(right, x + 1);
            bottom = Math.Max(bottom, y + 1);
        }
        if (left >= right || top >= bottom) throw new InvalidDataException("Rendered label has no ink.");
        return new(left, top, right, bottom);
    }

    private static async Task<int> MeasureAsync(string exe, Scene[] scenes)
    {
        string cache = Directory.CreateTempSubdirectory("ow-labeled-replay-").FullName;
        bool onePassed = false;
        Process? observedWorker = null;
        try
        {
            await using var worker = new OneOcrWorkerClient(exe, Program.CreateLocator(exe, cache));
            await worker.StartAsync();
            if (worker.WorkerProcessId is int pid) observedWorker = Process.GetProcessById(pid);
            Console.WriteLine($"OneOCR state={worker.State}; {worker.LastFailure}");
            onePassed = await EvaluateAsync("OneOCR", worker, scenes, 1.5, .02, .98, .95);
        }
        catch (Exception ex) { Console.Error.WriteLine($"OneOCR measurement failed: {ex}"); }
        finally
        {
            try
            {
                using (observedWorker)
                    if (observedWorker != null) await observedWorker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                await DeleteCacheAsync(cache);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Could not release replay cache {cache}: {ex.Message}");
                onePassed = false;
            }
        }

        var windows = new WindowsMediaOcrEngine(new AppConfig().OcrLanguagePriority);
        Console.WriteLine($"WinRT installed=[{string.Join(", ", windows.AvailableLanguages)}], selected=[{string.Join(", ", windows.Languages)}]");
        bool winPassed = await EvaluateAsync("WinOCR", windows, scenes, 2, .05, .96, .90);
        return onePassed && winPassed ? 0 : 1;
    }

    private static async Task DeleteCacheAsync(string directory)
    {
        // Windows can briefly retain image sections after signaling the worker's process handle.
        for (int attempt = 0; ; attempt++)
        {
            try { Directory.Delete(directory, recursive: true); return; }
            catch (Exception ex) when (attempt < 6 && ex is (UnauthorizedAccessException or IOException))
            { await Task.Delay(100 << attempt); }
        }
    }

    private static bool Matches(RectD detected, RectD ink)
    {
        var overlap = detected.IntersectWith(ink);
        return overlap.Width > 0 && overlap.Height >= ink.Height / 2;
    }

    private static double EdgeError(RectD actual, RectD ink) => new[] { Math.Abs(actual.Left - ink.Left),
        Math.Abs(actual.Top - ink.Top), Math.Abs(actual.Right - ink.Right), Math.Abs(actual.Bottom - ink.Bottom) }.Max();

    private static async Task<bool> EvaluateAsync(string name, IOcrEngine engine, Scene[] scenes, double boxLimit,
        double rowLimit, double channelLimit, double parseLimit)
    {
        var scores = new List<Score>();
        int extras = 0, dropped = 0;
        foreach (var scene in scenes)
        {
            IReadOnlyList<OcrLine> raw = [];
            try { raw = await engine.RecognizeAsync(scene.Frame, 1.5); }
            catch (OcrFrameDroppedException ex) { dropped++; Console.WriteLine($"{name} dropped frame: {ex.Message}"); }
            var lines = raw.Select(line => ChannelColorSampler.Apply(scene.Frame, line)).ToArray();
            var parsed = LineMerger.Merge(lines).Select(row => (row.Line.BBox, Message: OwChatParser.Parse(row, Filters)))
                .Where(row => row.Message != null).ToArray();
            extras += lines.Count(line => !scene.Labels.Any(label => Matches(line.BBox, label.Ink)));
            foreach (var label in scene.Labels)
            {
                var hits = lines.Where(line => Matches(line.BBox, label.Ink)).ToArray();
                bool merged = hits.Any(line => scene.Labels.Count(other => Matches(line.BBox, other.Ink)) > 1);
                bool unique = hits.Length == 1 && !merged;
                var messages = parsed.Where(row => Matches(row.BBox, label.Ink)).ToArray();
                bool exact = messages.Length == 1 && scene.Labels.Count(other => Matches(messages[0].BBox, other.Ink)) == 1
                    && messages[0].Message is { } msg && msg.Channel == label.Channel &&
                    msg.SenderName == label.Sender && msg.Body == label.Body;
                scores.Add(new(label, hits.Length, merged, unique ? EdgeError(hits[0].BBox, label.Ink) : null,
                    unique && hits[0].Channel == label.Channel, exact, string.Join(" | ", hits.Select(line => line.Text))));
            }
        }
        var boxes = scores.Select(row => row.BoxError).OfType<double>().Order().ToArray();
        double p95 = boxes.Length == 0 ? double.PositiveInfinity : boxes[(int)Math.Ceiling(.95 * boxes.Length) - 1];
        int total = scores.Count, rowErrors = total - boxes.Length;
        int correctChannel = scores.Count(row => row.Channel), correctParse = scores.Count(row => row.Parsed);
        bool passed = p95 <= boxLimit && rowErrors <= rowLimit * total && correctChannel >= channelLimit * total &&
            correctParse >= parseLimit * total;
        Console.WriteLine(FormattableString.Invariant(
            $"{name}: bbox P95={p95:F3}px (n={boxes.Length}, max={boxLimit}px), row errors={rowErrors}/{total} (max {rowLimit:P0}), channel={correctChannel}/{total} (min {channelLimit:P0}), exact parse={correctParse}/{total} (min {parseLimit:P0}): {(passed ? "PASS" : "FAIL")}"));
        Console.WriteLine($"  Missing={scores.Count(row => row.Hits == 0)}, split={scores.Count(row => row.Hits > 1)}, merged={scores.Count(row => row.Merged)}, extra OCR lines={extras}, dropped frames={dropped}/{scenes.Length}");
        foreach (var group in scores.GroupBy(row => row.Label.Script))
            Console.WriteLine($"  {group.Key}: channel={group.Count(row => row.Channel)}/{group.Count()}, exact={group.Count(row => row.Parsed)}/{group.Count()}");
        foreach (var row in scores.Where(row => !row.Parsed).Take(4))
            Console.WriteLine($"  expected [{row.Label.Sender}]: {row.Label.Body}; OCR={row.Actual}");
        return passed;
    }
}
