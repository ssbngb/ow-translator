using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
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

[assembly: InternalsVisibleTo("OwTranslator.Core.Tests")]

namespace OwTranslator.Ocr.Smoke;

internal static class LabeledReplay
{
    private sealed record Script(string Name, string Locale, string Font, string[] Bodies);
    internal sealed record Label(string Script, string Sender, string Body, ChatChannel Channel, RectD Ink);
    internal sealed record Scene(CaptureFrame Frame, Label[] Labels);
    private sealed record Score(Label Label, int Hits, bool Merged, double? BoxError, bool Channel, bool Parsed, bool Body,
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
    internal static IReadOnlyList<double> Scales { get; } = Array.AsReadOnly(new[] { 1d, 1.5d, 2d });

    internal static int Run(string exe)
    {
        foreach (var assembly in new[] { typeof(OwChatParser).Assembly, typeof(IOcrEngine).Assembly })
        {
            var published = Path.Combine(Path.GetDirectoryName(exe)!, Path.GetFileName(assembly.Location));
            if (!File.ReadAllBytes(assembly.Location).AsSpan().SequenceEqual(File.ReadAllBytes(published)))
                throw new InvalidOperationException($"Loaded assembly differs from published file: {assembly.Location}");
            Console.WriteLine($"Loaded {assembly.GetName().Name} MVID={assembly.ManifestModule.ModuleVersionId} from {assembly.Location}");
        }
        var scenes = Enumerable.Range(0, Scripts[0].Bodies.Length).Select(index => Render(index)).ToArray();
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

    private static Scene Render(int index, Script? onlyScript = null, bool validation = false, string[]? controls = null)
    {
        const int width = 600, pitch = 45, stridePadding = 12;
        int rowCount = onlyScript is null ? Scripts.Length : 1;
        int height = Scripts.Length * pitch, stride = width * 4 + stridePadding;
        var labels = new Label[rowCount];
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Background), null, new Rect(0, 0, width, height));
            for (int row = 0; row < labels.Length; row++)
            {
                int category = onlyScript is null ? (row + index) % Scripts.Length : Array.IndexOf(Scripts, onlyScript);
                var script = onlyScript ?? Scripts[category];
                var sender = validation ? ValidationSenders[(row + 3 * index) % ValidationSenders.Length]
                    : Senders[(3 * index + row) % Senders.Length];
                var palette = Palette[(category + index) % Palette.Length];
                var body = controls?[category] ?? (validation ? ValidationBodies[index][category] : script.Bodies[index]);
                labels[row] = new(script.Name, sender, body, palette.Channel, default);
                var text = new FormattedText($"[{sender}]: {body}", CultureInfo.GetCultureInfo(script.Locale),
                    FlowDirection.LeftToRight, new Typeface(script.Font), validation ? 16 + row * 2 : 19 + 2 * ((row + index) % 4),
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

    internal static Scene[] CreateKoreanScenes()
    {
        var korean = Scripts.Single(script => script.Name == "KO");
        return Enumerable.Range(0, korean.Bodies.Length).Select(index => Render(index, onlyScript: korean)).ToArray();
    }

    internal static Scene[] CreateMultilingualScenes() =>
        Enumerable.Range(0, Scripts[0].Bodies.Length).Select(index => Render(index)).ToArray();

    private static readonly string[] ValidationSenders = ["Iris", "Pixel", "Rain", "Sky", "Rex", "Orbit", "Leo"];
    private static readonly string[][] ValidationBodies =
    [
        ["Need a shield", "천천히 가자", "右にスナイパー", "有人绕后"],
        ["Back up now", "힐러 지켜줘", "前に出すぎ", "先别交大"],
        ["2 on cart", "궁 90퍼", "あと少し", "还有两个人"],
        ["Nice save!", "나이스!", "ありがとう", "打得漂亮"],
        ["Focus D.Va", "왼쪽 위에 있어", "ヒールお願い", "左边有狙"],
        ["Go right", "같이 들어가요", "一旦戻ろう", "等队友回来"],
        ["They used both", "상대 궁 빠짐", "敵が来た", "对面没盾了"],
        ["Wait 5 seconds", "잠깐만 기다려", "次で決めよう", "我们走右边"]
    ];

    internal static Scene[] CreateValidationScenes() =>
        Enumerable.Range(0, ValidationBodies.Length).Select(index => Render(index, validation: true)).ToArray();

    internal static Scene[] CreateNumberScenes() =>
    [
        Render(0, validation: true, controls: ["90", "궁 80퍼", "あと5秒", "还差3人"]),
        Render(1, validation: true, controls: ["10", "3명 남았어", "残り20秒", "123"]),
        Render(2, validation: true, controls: ["2", "90", "100", "还有30秒"]),
        Render(3, validation: true, controls: ["30 seconds", "2층 조심", "3人", "0"])
    ];

    internal static void ExportMultilingualScenes(string directory)
    {
        Directory.CreateDirectory(directory);
        Scene[] scenes = CreateMultilingualScenes();
        for (int index = 0; index < scenes.Length; index++)
        {
            Scene scene = scenes[index];
            string stem = Path.Combine(directory, $"frame-{index:D2}");
            BitmapSource bitmap = BitmapSource.Create(scene.Frame.Width, scene.Frame.Height, 96, 96,
                PixelFormats.Pbgra32, null, scene.Frame.BgraData, scene.Frame.Stride);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = File.Create(stem + ".png")) encoder.Save(stream);
            File.WriteAllLines(stem + ".txt", scene.Labels.Select(label => $"[{label.Sender}]: {label.Body}"));
        }
    }

    private sealed record Detection(string Text, double Left, double Top, double Right, double Bottom);
    private sealed record Report(string Name, double Scale, double[] Milliseconds, Detection[][] Frames);

    internal static int ScoreReport(string path)
    {
        var report = System.Text.Json.JsonSerializer.Deserialize<Report>(File.ReadAllBytes(path))
            ?? throw new InvalidDataException("Empty OCR report");
        var scenes = CreateMultilingualScenes();
        if (report.Frames.Length != scenes.Length || report.Milliseconds.Length != scenes.Length ||
            !double.IsFinite(report.Scale) || report.Scale <= 0)
            throw new InvalidDataException("Invalid scale or frame count");
        Program.Report(report.Name, report.Milliseconds, "ms");
        var lines = report.Frames.Select(frame => frame.Select(d => new OcrLine(d.Text,
            new RectD(d.Left / report.Scale, d.Top / report.Scale, d.Right / report.Scale,
                d.Bottom / report.Scale))).ToArray()).ToArray();
        EvaluateAsync(report.Name, null, scenes, Console.Out, report.Scale,
            double.PositiveInfinity, 1, 0, 0, true, lines).GetAwaiter().GetResult();
        return 0;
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
            if (worker.State != OcrEngineState.Ready) throw new InvalidOperationException(worker.LastFailure);
            onePassed = await EvaluateScalesAsync("OneOCR", worker, scenes, Console.Out, 1.5, .02, .98, .95) == 0;
        }
        catch (Exception ex) { Console.Error.WriteLine($"OneOCR measurement failed: {ex}"); }
        finally
        {
            try
            {
                using (observedWorker)
                    if (observedWorker != null) await observedWorker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                await Program.DeleteWorkerCacheAsync(cache);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Could not release replay cache {cache}: {ex.Message}");
                onePassed = false;
            }
        }

        var windows = new WindowsMediaOcrEngine(new AppConfig().OcrLanguagePriority);
        Console.WriteLine($"WinRT installed=[{string.Join(", ", windows.AvailableLanguages)}], selected=[{string.Join(", ", windows.Languages)}]");
        int winResult = await EvaluateScalesAsync("WinOCR", windows, scenes, Console.Out, 2, .05, .96, .90);
        return onePassed ? winResult : 1;
    }

    internal static async Task<int> EvaluateScalesAsync(string name, IOcrEngine engine, IReadOnlyList<Scene> scenes,
        TextWriter output, double boxLimit, double rowLimit, double channelLimit, double parseLimit,
        bool diagnosticOnly = false)
    {
        bool gatePassed = false;
        foreach (double scale in Scales)
        {
            bool passed = await EvaluateAsync(name, engine, scenes, output, scale, boxLimit, rowLimit,
                channelLimit, parseLimit, diagnosticOnly);
            if (scale == 1.5) gatePassed = passed;
        }
        return gatePassed ? 0 : 1;
    }

    private static bool Matches(RectD detected, RectD ink)
    {
        var overlap = detected.IntersectWith(ink);
        return overlap.Width > 0 && overlap.Height >= ink.Height / 2;
    }

    internal readonly record struct Edges(double Left, double Top, double Right, double Bottom)
    {
        internal double MaxAbsolute => new[] { Left, Top, Right, Bottom }.Max(Math.Abs);
        public override string ToString() => FormattableString.Invariant(
            $"L={Left:+0.000;-0.000;0.000} T={Top:+0.000;-0.000;0.000} R={Right:+0.000;-0.000;0.000} B={Bottom:+0.000;-0.000;0.000}");
    }

    internal static Edges Residual(RectD actual, RectD ink) =>
        new(actual.Left - ink.Left, actual.Top - ink.Top, actual.Right - ink.Right, actual.Bottom - ink.Bottom);

    internal static bool Passes(double p95, int rowErrors, int extras, int total, int correctChannel, int correctParse,
        double boxLimit, double rowLimit, double channelLimit, double parseLimit) =>
        p95 <= boxLimit && extras == 0 && rowErrors + extras <= rowLimit * total && correctChannel >= channelLimit * total &&
        correctParse >= parseLimit * total;

    private static async Task<bool> EvaluateAsync(string name, IOcrEngine? engine, IReadOnlyList<Scene> scenes,
        TextWriter output, double scale, double boxLimit, double rowLimit, double channelLimit, double parseLimit,
        bool diagnosticOnly, OcrLine[][]? replay = null)
    {
        var inkErrors = new List<double>();
        var residuals = new List<(string Script, Edges Edges)>();
        var scores = new List<Score>();
        int extras = 0, dropped = 0;
        for (int index = 0; index < scenes.Count; index++)
        {
            var scene = scenes[index];
            IReadOnlyList<OcrLine> raw = [];
            try
            {
                raw = replay is not null ? replay[index]
                    : engine is OneOcrWorkerClient worker ? await worker.RecognizeWithGeometryAsync(scene.Frame, scale)
                    : await engine!.RecognizeAsync(scene.Frame, scale);
            }
            catch (OcrFrameDroppedException ex) { dropped++; output.WriteLine($"{name} dropped frame: {ex.Message}"); }
            var lines = raw.Select(line => ChannelColorSampler.Apply(scene.Frame, line)).ToArray();
            var parsed = LineMerger.Merge(lines).Select(row => (row.Line.BBox, Message: OwChatParser.Parse(row, Filters)))
                .Where(row => row.Message != null).ToArray();
            extras += lines.Count(line => !scene.Labels.Any(label => Matches(line.BBox, label.Ink)));
            foreach (var line in lines)
            {
                if (engine is not OneOcrWorkerClient) continue;
                var native = line.NativeGeometry ?? throw new InvalidDataException("Worker did not return the native quadrilateral.");
                output.WriteLine(FormattableString.Invariant(
                    $"  {name} {scale}x frame={scene.Frame.CapturedAtMs} native {native.ImageWidth}x{native.ImageHeight} [({native.X1:F3},{native.Y1:F3}),({native.X2:F3},{native.Y2:F3}),({native.X3:F3},{native.Y3:F3}),({native.X4:F3},{native.Y4:F3})] original [{line.BBox.Left:F3},{line.BBox.Top:F3},{line.BBox.Right:F3},{line.BBox.Bottom:F3}]"));
            }
            foreach (var label in scene.Labels)
            {
                var hits = lines.Where(line => Matches(line.BBox, label.Ink)).ToArray();
                bool merged = hits.Any(line => scene.Labels.Count(other => Matches(line.BBox, other.Ink)) > 1);
                bool unique = hits.Length == 1 && !merged;
                var messages = parsed.Where(row => Matches(row.BBox, label.Ink)).ToArray();
                bool body = messages.Length == 1 && scene.Labels.Count(other => Matches(messages[0].BBox, other.Ink)) == 1
                    && messages[0].Message?.Body == label.Body;
                bool exact = body && messages[0].Message is { } msg && msg.Channel == label.Channel &&
                    msg.SenderName == label.Sender;
                Edges? residual = unique ? Residual(hits[0].BBox, label.Ink) : null;
                if (unique && hits[0].InkBox is { } measured)
                    inkErrors.Add(Residual(measured, label.Ink).MaxAbsolute);
                if (residual is { } edge)
                {
                    residuals.Add((label.Script, edge));
                    output.WriteLine(FormattableString.Invariant(
                        $"  {name} {scale}x frame={scene.Frame.CapturedAtMs} {label.Script} {edge}"));
                }
                scores.Add(new(label, hits.Length, merged, residual?.MaxAbsolute,
                    unique && hits[0].Channel == label.Channel, exact, body, string.Join(" | ", hits.Select(line => line.Text))));
            }
        }
        var boxes = scores.Select(row => row.BoxError).OfType<double>().Order().ToArray();
        double p95 = boxes.Length == 0 ? double.PositiveInfinity : boxes[(int)Math.Ceiling(.95 * boxes.Length) - 1];
        int total = scores.Count, rowErrors = total - boxes.Length;
        int correctChannel = scores.Count(row => row.Channel), correctParse = scores.Count(row => row.Parsed);
        bool passed = Passes(p95, rowErrors, extras, total, correctChannel, correctParse, boxLimit, rowLimit, channelLimit, parseLimit);
        output.WriteLine(diagnosticOnly
            ? FormattableString.Invariant($"{name} {scale}x: bbox P95={p95:F3}px (n={boxes.Length}), row errors={rowErrors + extras}/{total}, channel={correctChannel}/{total}, exact parse={correctParse}/{total} (diagnostic)")
            : FormattableString.Invariant($"{name} {scale}x: bbox P95={p95:F3}px (n={boxes.Length}, max={boxLimit}px), row errors={rowErrors + extras}/{total} (max {rowLimit:P0}), channel={correctChannel}/{total} (min {channelLimit:P0}), exact parse={correctParse}/{total} (min {parseLimit:P0}): {(passed ? "PASS" : "FAIL")}"));
        inkErrors.Sort();
        if (inkErrors.Count != 0)
            output.WriteLine(FormattableString.Invariant($"  InkBox shadow coverage={inkErrors.Count}/{total}, P95={inkErrors[(int)Math.Ceiling(.95 * inkErrors.Count) - 1]:F3}px (raw gate unchanged)"));
        if (residuals.Count > 0)
        {
            output.WriteLine(FormattableString.Invariant($"  {name} {scale}x signed edge P05/P50/P95 (actual minus ink, pixels)"));
            PrintResiduals(output, "ALL", residuals.Select(row => row.Edges).ToArray());
            foreach (var group in residuals.GroupBy(row => row.Script))
                PrintResiduals(output, group.Key, group.Select(row => row.Edges).ToArray());
        }
        output.WriteLine($"  Missing={scores.Count(row => row.Hits == 0)}, split={scores.Count(row => row.Hits > 1)}, merged={scores.Count(row => row.Merged)}, extra OCR lines={extras}, dropped frames={dropped}/{scenes.Count}");
        if (diagnosticOnly)
            output.WriteLine($"  Parsed bodies={scores.Count(row => row.Body)}/{total}: " +
                string.Join(", ", scores.GroupBy(row => row.Label.Script).Select(g => $"{g.Key}={g.Count(r => r.Body)}/{g.Count()}")));
        foreach (var group in scores.GroupBy(row => row.Label.Script))
            output.WriteLine($"  {group.Key}: channel={group.Count(row => row.Channel)}/{group.Count()}, exact={group.Count(row => row.Parsed)}/{group.Count()}");
        foreach (var row in scores.Where(row => !row.Parsed || !row.Channel || row.BoxError > boxLimit))
        {
            var reason = row.Hits == 0 ? "missing" : row.Merged ? "merged" : row.Hits > 1 ? "split" :
                !row.Channel ? "channel" : !row.Parsed ? "text" : "geometry";
            output.WriteLine(FormattableString.Invariant(
                $"  {name} {scale}x {row.Label.Script} {reason} parsed={row.Parsed} box={row.BoxError:F3} expected [{row.Label.Sender}]: {row.Label.Body}; OCR={row.Actual}"));
        }
        return passed;
    }

    private static void PrintResiduals(TextWriter output, string script, Edges[] rows)
    {
        static double Rank(double[] sorted, double p) => sorted[(int)Math.Ceiling(p * sorted.Length) - 1];
        var l = rows.Select(r => r.Left).Order().ToArray();
        var t = rows.Select(r => r.Top).Order().ToArray();
        var r = rows.Select(r => r.Right).Order().ToArray();
        var b = rows.Select(r => r.Bottom).Order().ToArray();
        Edges At(double p) => new(Rank(l, p), Rank(t, p), Rank(r, p), Rank(b, p));
        output.WriteLine($"    {script} n={rows.Length} P05 [{At(.05)}] P50 [{At(.50)}] P95 [{At(.95)}]");
    }
}
