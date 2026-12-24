using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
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
