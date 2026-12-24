using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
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

internal static class RapidOcrReplay
{
    internal static int Field(string samples, string output, int passes)
    {
        var files = Directory.GetFiles(samples, "*.png", SearchOption.AllDirectories).Order().ToArray();
        if (files.Length == 0 || passes < 1) throw new ArgumentException("Expected PNG frames and a positive pass count.");
        using var engine = new RapidOcrEngine("dist/rapidocr-korean", "dist/rapidocr-chinese");
        using var log = new StreamWriter(output) { AutoFlush = true };
        using var process = Process.GetCurrentProcess();
        log.WriteLine("pass,index,width,height,count,ms,cpuMs,allocKiB,gen2,workingMiB,privateMiB,digest,path,boxes,reused,korean");
        for (int pass = 0; pass < passes; pass++)
        for (int i = 0; i < files.Length; i++)
        {
            using var stream = File.OpenRead(files[i]);
            var source = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            var bitmap = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            int stride = bitmap.PixelWidth * 4;
            var pixels = new byte[stride * bitmap.PixelHeight];
            bitmap.CopyPixels(pixels, stride, 0);
            var frame = new CaptureFrame(bitmap.PixelWidth, bitmap.PixelHeight, stride, pixels,
                (pass * files.Length + i) * 350L, pass, 0);
            var cpu = process.TotalProcessorTime;
            long allocated = GC.GetTotalAllocatedBytes(true);
            long start = Stopwatch.GetTimestamp();
            var result = engine.RecognizeAsync(frame).GetAwaiter().GetResult();
            double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            long bytes = GC.GetTotalAllocatedBytes(true) - allocated;
            process.Refresh();
            double cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
            string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", result.Select(x => x.Text)))));
            var scan = engine.LastScan;
            log.WriteLine(FormattableString.Invariant($"{pass},{i},{frame.Width},{frame.Height},{result.Count},{elapsed:F2},{cpuMs:F2},{bytes/1024},{GC.CollectionCount(2)},{process.WorkingSet64/1048576},{process.PrivateMemorySize64/1048576},{digest},{scan?.Path},{scan?.Boxes},{scan?.Reused},{scan?.Korean}"));
        }
        Console.WriteLine($"Replayed {passes} x {files.Length} frames; peak {process.PeakWorkingSet64/1048576} MiB.");
        return 0;
    }

    internal static int RunRealistic(string korean, string chinese)
    {
        using var rapid = new RapidOcrEngine(korean, chinese);
        var jamoScenes = CreateMixedKoreanJamoScenes();
        var denseScenes = CreateTranslucentScrollingScenes();

        long coldStart = Stopwatch.GetTimestamp();
        var f0 = jamoScenes[0].Frame;
        var warmupFrame = new CaptureFrame(f0.Width, f0.Height, f0.Stride, f0.BgraData, 0, 999, 0);
        _ = rapid.RecognizeAsync(warmupFrame, 1.5).GetAwaiter().GetResult();
        Console.WriteLine($"Cold first frame {Stopwatch.GetElapsedTime(coldStart).TotalMilliseconds:F1} ms");

        EvaluateRealisticSuite("Realistic-MixedJamo", rapid, jamoScenes);
        EvaluateRealisticSuite("Realistic-Dense12-TranslucentScroll", rapid, denseScenes);
        return 0;
    }

    private static void EvaluateRealisticSuite(string name, RapidOcrEngine engine, IReadOnlyList<LabeledReplay.Scene> scenes)
    {
        using var process = Process.GetCurrentProcess();
        var cpuStart = process.TotalProcessorTime;
        var samples = new double[scenes.Count];
        int totalBoxes = 0, totalReused = 0, totalKorean = 0;
        int totalLabels = 0, exactBody = 0, exactFull = 0;
        var misses = new List<string>();
        var filters = new FilterSettings();

        for (int i = 0; i < scenes.Count; i++)
        {
            var scene = scenes[i];
            long start = Stopwatch.GetTimestamp();
            var lines = engine.RecognizeAsync(scene.Frame, 1.5).GetAwaiter().GetResult();
            samples[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (engine.LastScan is { } scan)
            {
                totalBoxes += scan.Boxes;
                totalReused += scan.Reused;
                totalKorean += scan.Korean;
            }
            var colored = lines.Select(line => ChannelColorSampler.Apply(scene.Frame, line)).ToArray();
            var parsed = LineMerger.Merge(colored).Select(m => OwChatParser.Parse(m, filters, ChatParseMode.Game))
                .OfType<ParsedMessage>().ToArray();
            foreach (var label in scene.Labels)
            {
                totalLabels++;
                var best = parsed.FirstOrDefault(p =>
                    !p.PlayerRowAnchor.IsEmpty && p.PlayerRowAnchor.ComputeYIoU(label.Ink) >= 0.35);
                bool bodyOk = best != null && string.Equals(best.Body.Trim(), label.Body, StringComparison.Ordinal);
                bool fullOk = bodyOk && best != null &&
                    string.Equals(best.SenderName?.Trim(), label.Sender, StringComparison.Ordinal) &&
                    best.Channel == label.Channel;
                if (bodyOk) exactBody++;
                if (fullOk) exactFull++;
                if (!bodyOk && misses.Count < 25)
                {
                    var raw = lines.FirstOrDefault(l => l.BBox.ComputeYIoU(label.Ink) >= 0.35);
                    misses.Add($"  f{i:D2} expected [{label.Sender}]: {label.Body} | parsed={best?.SenderName ?? "<none>"}:{best?.Body ?? "<none>"} | raw={raw?.Text ?? "<missed>"}");
                }
            }
        }
        process.Refresh();
        double cpuPerFrame = (process.TotalProcessorTime - cpuStart).TotalMilliseconds / scenes.Count;
        double reusePct = totalBoxes > 0 ? 100.0 * totalReused / totalBoxes : 0;
        double koreanPct = totalBoxes > 0 ? 100.0 * totalKorean / totalBoxes : 0;
        Program.Report($"{name} latency", samples, "ms");
        Console.WriteLine($"{name}: CPU={cpuPerFrame:F1} ms/frame, peakWS={process.PeakWorkingSet64 / 1048576.0:F1} MiB, boxes={totalBoxes}, reused={totalReused} ({reusePct:F1}%), koreanRecheck={totalKorean} ({koreanPct:F1}%)");
        Console.WriteLine($"{name}: body={exactBody}/{totalLabels} ({100.0 * exactBody / Math.Max(1, totalLabels):F1}%), full={exactFull}/{totalLabels} ({100.0 * exactFull / Math.Max(1, totalLabels):F1}%)");
        foreach (string miss in misses) Console.WriteLine(miss);
    }

    internal static LabeledReplay.Scene[] CreateMixedKoreanJamoScenes()
    {
        (string Sender, string Body, ChatChannel Channel)[] rows =
        [
            ("小队长", "ㄲㅂ", ChatChannel.Team), ("源氏玩家", "ㄹㅇ", ChatChannel.All),
            ("てんい", "ㅇㅈ", ChatChannel.Team), ("Fox", "ㅈㅂ", ChatChannel.Group),
            ("小队长", "ㄴㅇㅅ", ChatChannel.Team), ("源氏玩家", "ㅅㄱ", ChatChannel.All),
            ("てんい", "ㅇㄷ", ChatChannel.Team), ("Fox", "ㅋㅋ", ChatChannel.Whisper),
            ("小队长", "ㅎㅎ", ChatChannel.All), ("源氏玩家", "궁 80퍼", ChatChannel.Team),
            ("てんい", "힐좀", ChatChannel.Team), ("Fox", "탱차이", ChatChannel.All),
            ("小队长", "3명", ChatChannel.Team), ("源氏玩家", "10", ChatChannel.All),
            ("てんい", "2층", ChatChannel.Team), ("Fox", "집결", ChatChannel.Group)
        ];
        var scenes = new LabeledReplay.Scene[4];
        for (int f = 0; f < 4; f++)
            scenes[f] = RenderTranslucentChat(rows[(f * 4)..(f * 4 + 4)], width: 600, pitch: 42, fontSize: 18,
                frameIndex: f, capturedAtMs: f * 350L, generation: 10);
        return scenes;
    }

    private static LabeledReplay.Scene[] CreateTranslucentScrollingScenes()
    {
        (string Sender, string Body, ChatChannel Channel)[] pool =
        [
            ("小队长", "힐 좀 주세요", ChatChannel.Team), ("Genji", "Push the payload", ChatChannel.Team),
            ("源氏玩家", "ㄲㅂ", ChatChannel.All), ("てんい", "タンク差", ChatChannel.All),
            ("Fox", "왼쪽에 겐지", ChatChannel.Team), ("Mercy", "Wait for Ana", ChatChannel.Team),
            ("小队长", "请保护队友", ChatChannel.Team), ("Kite", "궁 80퍼", ChatChannel.Team),
            ("源氏玩家", "ㄹㅇ", ChatChannel.All), ("てんい", "回復お願い", ChatChannel.Team),
            ("Luna", "Hold the corner", ChatChannel.Team), ("Nova", "탱커 diff", ChatChannel.All),
            ("小队长", "ㅇㅈ", ChatChannel.All), ("Fox", "Group up on point", ChatChannel.Team),
            ("源氏玩家", "ㄴㅇㅅ", ChatChannel.Team), ("てんい", "高台を取ろう", ChatChannel.Team),
            ("Kite", "지원가 먼저", ChatChannel.Team), ("Mercy", "One more fight", ChatChannel.Team),
            ("小队长", "ㅇㄷ", ChatChannel.Team), ("Nova", "마지막 한타", ChatChannel.Team),
            ("Fox", "ㅅㄱ", ChatChannel.All), ("Luna", "Watch the bridge", ChatChannel.Team)
        ];
        const int visible = 12, frames = 20;
        var scenes = new LabeledReplay.Scene[frames];
        for (int f = 0; f < frames; f++)
        {
            int offset = f / 2; // Even frames: same 12 lines over moving 3D background; odd frames: scroll +1 new line.
            scenes[f] = RenderTranslucentChat(pool[offset..(offset + visible)], width: 600, pitch: 36, fontSize: 17,
                frameIndex: f, capturedAtMs: f * 350L, generation: 20);
        }
        return scenes;
    }

    private static LabeledReplay.Scene RenderTranslucentChat(
        (string Sender, string Body, ChatChannel Channel)[] rows,
        int width, int pitch, double fontSize, int frameIndex, long capturedAtMs, long generation)
    {
        int height = rows.Length * pitch;
        int stride = width * 4;
        var visual = new DrawingVisual();
        var labels = new LabeledReplay.Label[rows.Length];
        using (var dc = visual.RenderOpen())
        {
            // Moving 3D-like translucent backdrop: shifting sky/wall/shadow patches every frame.
            double shift = (frameIndex * 37) % width;
            var bg = new LinearGradientBrush(
                Color.FromRgb((byte)(35 + (frameIndex * 11) % 60), (byte)(55 + (frameIndex * 13) % 70), (byte)(75 + (frameIndex * 17) % 85)),
                Color.FromRgb((byte)(120 + (frameIndex * 19) % 80), (byte)(110 + (frameIndex * 7) % 75), (byte)(95 + (frameIndex * 23) % 90)),
                new Point(0, 0), new Point(1, 1));
            dc.DrawRectangle(bg, null, new Rect(0, 0, width, height));
            for (int patch = 0; patch < 6; patch++)
            {
                double px = ((shift + patch * 113) % (width + 120)) - 60;
                double py = ((frameIndex * 19 + patch * 71) % Math.Max(40, height));
                byte lum = (byte)(patch % 2 == 0 ? 180 : 30);
                dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(145, lum, (byte)(lum - 10), (byte)(lum - 20))),
                    null, new Rect(px, py, 140, 72));
            }
            // Translucent dark chat box tint (similar to OW2).
            dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(110, 10, 14, 20)), null, new Rect(0, 0, width, height));

            var outlineBrush = new SolidColorBrush(Color.FromArgb(225, 0, 0, 0));
            for (int r = 0; r < rows.Length; r++)
            {
                var (sender, body, channel) = rows[r];
                Color color = channel switch
                {
                    ChatChannel.Team => Color.FromRgb(84, 197, 255),
                    ChatChannel.All => Color.FromRgb(255, 166, 60),
                    ChatChannel.Group => Color.FromRgb(104, 222, 133),
                    _ => Color.FromRgb(245, 131, 202)
                };
                string fullText = $"[{sender}]: {body}";
                var locale = CultureInfo.GetCultureInfo("ko-KR");
                var face = new Typeface(new FontFamily("Malgun Gothic, Microsoft YaHei UI, Yu Gothic, Segoe UI"),
                    FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
                var outline = new FormattedText(fullText, locale, FlowDirection.LeftToRight, face, fontSize, outlineBrush, 1);
                var fg = new FormattedText(fullText, locale, FlowDirection.LeftToRight, face, fontSize, new SolidColorBrush(color), 1);
                double x = 12, y = r * pitch + 5;
                dc.DrawText(outline, new Point(x + 1, y + 1));
                dc.DrawText(outline, new Point(x - 1, y));
                dc.DrawText(outline, new Point(x, y - 1));
                dc.DrawText(fg, new Point(x, y));
                labels[r] = new("MIX", sender, body, channel, new RectD(x, y, x + fg.Width, y + fg.Height));
            }
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var pixels = new byte[stride * height];
        bitmap.CopyPixels(pixels, stride, 0);
        for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
        return new(new CaptureFrame(width, height, stride, pixels, capturedAtMs, generation, 0), labels);
    }

    internal static int RunDual(string korean, string chinese)
    {
        var scenes = LabeledReplay.CreateMultilingualScenes();
        using var rapid = new RapidOcrEngine(korean, chinese);
        long start = Stopwatch.GetTimestamp();
        _ = rapid.RecognizeAsync(scenes[^1].Frame).GetAwaiter().GetResult();
        Console.WriteLine($"Cold first frame {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} ms");
        using var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        MeasureLatency("RapidOCR dual", rapid, scenes);
        process.Refresh();
        Console.WriteLine($"Process CPU {(process.TotalProcessorTime - cpu).TotalMilliseconds / (scenes.Length + 1):F1} ms/frame including warm-up; peak working set {process.PeakWorkingSet64 / 1048576.0:F1} MiB");
        int original = LabeledReplay.EvaluateScalesAsync("RapidOCR-dual", rapid, scenes, Console.Out,
            double.PositiveInfinity, 1, 0, 0, diagnosticOnly: true).GetAwaiter().GetResult();
        int validation = LabeledReplay.EvaluateScalesAsync("RapidOCR-validation", rapid,
            LabeledReplay.CreateValidationScenes(), Console.Out, double.PositiveInfinity, 1, 0, 0,
            diagnosticOnly: true).GetAwaiter().GetResult();
        int numbers = LabeledReplay.EvaluateScalesAsync("RapidOCR-numbers", rapid,
            LabeledReplay.CreateNumberScenes(), Console.Out, double.PositiveInfinity, 1, 0, 0,
            diagnosticOnly: true).GetAwaiter().GetResult();
        var rolling = RollingFrames(scenes);
        MeasureLatency("Scrolling", rapid, rolling);
        MeasureLatency("Static", rapid, Enumerable.Repeat(rolling[^1], scenes.Length).ToArray());
        return original | validation | numbers;
    }

    // Scroll three old messages up and append one new message from the next scene.
    private static LabeledReplay.Scene[] RollingFrames(LabeledReplay.Scene[] scenes)
    {
        var result = new List<LabeledReplay.Scene> { scenes[0] };
        foreach (var scene in scenes.Skip(1))
        {
            var frame = scene.Frame;
            int pitch = frame.Height / scene.Labels.Length * frame.Stride;
            byte[] pixels = new byte[frame.BgraData.Length];
            result[^1].Frame.BgraData.AsSpan(pitch).CopyTo(pixels);
            frame.BgraData.AsSpan(^pitch).CopyTo(pixels.AsSpan(^pitch));
            result.Add(new(new CaptureFrame(frame.Width, frame.Height, frame.Stride, pixels,
                frame.CapturedAtMs, frame.CaptureGeneration, frame.TimelineEpoch), []));
        }
        return result.ToArray();
    }

    internal static int Run(string appExe, string modelDirectory, RapidOcrModelProfile profile)
    {
        if (!File.Exists(appExe)) throw new FileNotFoundException("Pass the built app executable for the OneOCR worker.", appExe);
        string[] requiredFiles = profile switch
        {
            RapidOcrModelProfile.MultilingualPpOcrV6Small => ["PP-OCRv6_det_small.onnx", "PP-OCRv6_rec_small.onnx", "ppocrv6_dict.txt"],
            RapidOcrModelProfile.ChinesePpOcrV5 => ["ch_PP-OCRv5_rec_mobile.onnx", "ppocrv5_dict.txt"],
            _ => ["korean_PP-OCRv5_rec_mobile.onnx", "ppocrv5_korean_dict.txt"]
        };
        foreach (string file in requiredFiles)
            if (!File.Exists(Path.Combine(modelDirectory, file)))
                throw new FileNotFoundException($"{profile} model file is missing. Run the corresponding model download script first.", Path.Combine(modelDirectory, file));

        bool multilingual = profile == RapidOcrModelProfile.MultilingualPpOcrV6Small;
        string rapidName = profile switch
        {
            RapidOcrModelProfile.MultilingualPpOcrV6Small => "RapidOCR-v6-multilingual",
            RapidOcrModelProfile.ChinesePpOcrV5 => "RapidOCR-v5-zh",
            _ => "RapidOCR-v5-ko"
        };
        string mixedName = profile == RapidOcrModelProfile.MultilingualPpOcrV6Small
            ? "OneOCR-v6-mixed" : profile == RapidOcrModelProfile.ChinesePpOcrV5 ? "OneOCR-v5-zh-mixed" : "OneOCR-ko";
        var scenes = profile == RapidOcrModelProfile.KoreanPpOcrV5
            ? LabeledReplay.CreateKoreanScenes() : LabeledReplay.CreateMultilingualScenes();
        Console.WriteLine(profile == RapidOcrModelProfile.KoreanPpOcrV5
            ? $"Korean-only labeled replay: {scenes.Length} messages, same rendered frames for each engine."
            : $"Mixed-language labeled replay: {scenes.Length} frames, {scenes.Sum(scene => scene.Labels.Length)} messages across EN/KO/JA/ZH.");
        string cache = Directory.CreateTempSubdirectory("ow-rapidocr-replay-").FullName;
        try
        {
            using var rapid = new RapidOcrEngine(modelDirectory, profile);
            long firstStart = Stopwatch.GetTimestamp();
            var firstLines = rapid.RecognizeAsync(scenes[0].Frame, 1.5).GetAwaiter().GetResult();
            Console.WriteLine($"RapidOCR cold first frame including model load {Stopwatch.GetElapsedTime(firstStart).TotalMilliseconds:F1} ms; lines={firstLines.Count}");
            MeasureLatency("RapidOCR", rapid, scenes);
            LabeledReplay.EvaluateScalesAsync(rapidName, rapid, scenes, Console.Out,
                double.PositiveInfinity, 1, 0, 0, diagnosticOnly: true).GetAwaiter().GetResult();

            try
            {
                var windows = new WindowsMediaOcrEngine(profile == RapidOcrModelProfile.KoreanPpOcrV5
                    ? ["ko-KR"] : ["en-US", "ko-KR", "ja-JP", "zh-CN"]);
                if (windows.State == OcrEngineState.Ready)
                {
                    Console.WriteLine($"Windows OCR selected languages=[{string.Join(", ", windows.Languages)}]");
                    MeasureLatency("Windows OCR", windows, scenes);
                    LabeledReplay.EvaluateScalesAsync(profile == RapidOcrModelProfile.KoreanPpOcrV5 ? "WinOCR-KO" : "WinOCR-mixed", windows, scenes, Console.Out,
                        double.PositiveInfinity, 1, 0, 0, diagnosticOnly: true).GetAwaiter().GetResult();
                }
                else Console.WriteLine("Windows OCR comparison skipped because no requested language is installed.");
            }
            catch (Exception ex) { Console.WriteLine($"Windows OCR comparison unavailable: {ex.GetType().Name}: {ex.Message}"); }

            using var one = new OneOcrWorkerClient(appExe, Program.CreateLocator(appExe, cache));
            one.StartAsync().GetAwaiter().GetResult();
            if (one.State == OcrEngineState.Ready)
            {
                MeasureLatency("OneOCR", one, scenes);
                LabeledReplay.EvaluateScalesAsync(mixedName, one, scenes, Console.Out,
                    double.PositiveInfinity, 1, 0, 0, diagnosticOnly: true).GetAwaiter().GetResult();
            }
            else Console.WriteLine($"OneOCR comparison unavailable: {one.LastFailure}");
        }
        finally
        {
            Program.DeleteWorkerCacheAsync(cache).GetAwaiter().GetResult();
        }
        Console.WriteLine("Experimental replay complete. These synthetic fixtures do not replace an in-game screenshot comparison.");
        return 0;
    }

    private static void MeasureLatency(string name, IOcrEngine engine, IReadOnlyList<LabeledReplay.Scene> scenes)
    {
        const double scale = 1.5;
        _ = engine.RecognizeAsync(scenes[^1].Frame, scale).GetAwaiter().GetResult();
        using var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        var samples = new double[scenes.Count];
        for (int i = 0; i < scenes.Count; i++)
        {
            long start = Stopwatch.GetTimestamp();
            _ = engine.RecognizeAsync(scenes[i].Frame, scale).GetAwaiter().GetResult();
            samples[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        Program.Report($"{name} warmed end-to-end recognition", samples, "ms");
        Console.WriteLine($"{name} CPU {(process.TotalProcessorTime - cpu).TotalMilliseconds / scenes.Count:F1} ms/frame");
    }
}
