using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using OwTranslator.Ocr.Imaging;
using OwTranslator.Ocr.OneOcr;
using OwTranslator.Ocr.WinOcr;

namespace OwTranslator.Ocr.Smoke;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args is ["--rapidocr-worker-smoke", var workerAppExe, var packZipPath])
        {
            try { return RunRapidWorkerSmokeAsync(Path.GetFullPath(workerAppExe), Path.GetFullPath(packZipPath)).GetAwaiter().GetResult(); }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }
        if (args.Length >= 3 && args[0] == "--rapidocr-inspect")
        {
            try { return RunRapidInspect(Path.GetFullPath(args[1]), args[2..]); }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }
        if (args is ["--rapidocr-field", var samples, var output, var passes])
        {
            try { return RapidOcrReplay.Field(samples, output, int.Parse(passes)); }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }
        if (args is ["--rapidocr-realistic-replay", var realisticKo, var realisticZh])
        {
            try { return RapidOcrReplay.RunRealistic(Path.GetFullPath(realisticKo), Path.GetFullPath(realisticZh)); }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }
        if (args is ["--rapidocr-dual-replay", var korean, var chinese])
        {
            try { return RapidOcrReplay.RunDual(Path.GetFullPath(korean), Path.GetFullPath(chinese)); }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }
        if (args is ["--rapidocr-ko-replay", var appExe, var modelDirectory])
        {
            try { return RapidOcrReplay.Run(Path.GetFullPath(appExe), Path.GetFullPath(modelDirectory), RapidOcrModelProfile.KoreanPpOcrV5); }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }
        if (args is ["--rapidocr-multilingual-replay", var multilingualAppExe, var multilingualModelDirectory])
        {
            try { return RapidOcrReplay.Run(Path.GetFullPath(multilingualAppExe), Path.GetFullPath(multilingualModelDirectory), RapidOcrModelProfile.MultilingualPpOcrV6Small); }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }
        if (args is ["--rapidocr-ch-replay", var chineseAppExe, var chineseModelDirectory])
        {
            try { return RapidOcrReplay.Run(Path.GetFullPath(chineseAppExe), Path.GetFullPath(chineseModelDirectory), RapidOcrModelProfile.ChinesePpOcrV5); }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }
        if (args is ["--score-ocr", var report])
        {
            try { return LabeledReplay.ScoreReport(report); }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }
        if (args is ["--export-tesseract-replay" or "--export-ocr", var fixtureDirectory])
        {
            try { LabeledReplay.ExportMultilingualScenes(Path.GetFullPath(fixtureDirectory)); return 0; }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }
        if (args is ["--replay-recording", var recording]) return RecordingReplay.Run(recording, Console.Out);
        if (args is ["--oneocr-worker", var pipe, var observed])
        {
            if (observed.StartsWith("race:", StringComparison.Ordinal))
                return ExitOnSignal(pipe, observed[5..]).GetAwaiter().GetResult();
            return HangAfterOneRequest(pipe, observed).GetAwaiter().GetResult();
        }
        if (args is ["--labeled-replay" or "--patrol-replay", var published] && File.Exists(published))
        {
            try { return RunPublishedReplay(Path.GetFullPath(published), args[0]); }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }
        if (args is ["--patrol-replay-peer", _]) return PatrolReplay.Run();
        if (args is ["--labeled-replay-peer", var exe])
        {
            try { return LabeledReplay.Run(exe); }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }
        return RunSmoke(args);
    }

    private static int RunRapidInspect(string modelDir, string[] pngPaths)
    {
        using var engine = new RapidOcrEngine(modelDir, modelDir);
        long ts = 1000;
        foreach (string rawPath in pngPaths)
        {
            string path = Path.GetFullPath(rawPath);
            using var stream = File.OpenRead(path);
            var source = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            var bitmap = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            int stride = bitmap.PixelWidth * 4;
            var pixels = new byte[stride * bitmap.PixelHeight];
            bitmap.CopyPixels(pixels, stride, 0);
            var frame = new CaptureFrame(bitmap.PixelWidth, bitmap.PixelHeight, stride, pixels, ts, 1, 0);
            ts += 500;
            var sw = Stopwatch.StartNew();
            var lines = engine.RecognizeAsync(frame).GetAwaiter().GetResult();
            sw.Stop();
            var scan = engine.LastScan;
            Console.WriteLine($"=== {Path.GetFileName(path)} ({frame.Width}x{frame.Height}) {sw.ElapsedMilliseconds}ms boxes={scan?.Boxes} reused={scan?.Reused} ko={scan?.Korean} ===");
            var colored = lines.Select(l => ChannelColorSampler.Apply(frame, l)).ToArray();
            foreach (var l in colored)
                Console.WriteLine($"  [{l.BBox.Left,5:F1},{l.BBox.Top,5:F1},{l.BBox.Right,5:F1},{l.BBox.Bottom,5:F1}] ch={l.Channel,-7} text='{l.Text}'");
            var merged = OwTranslator.Core.Parsing.LineMerger.Merge(colored);
            Console.WriteLine("  -- Parsed --");
            foreach (var m in merged)
            {
                var p = OwTranslator.Core.Parsing.OwChatParser.Parse(m, new FilterSettings());
                if (p == null)
                    Console.WriteLine($"    FILTERED kind={m.Prefix.Kind,-10} text='{m.Line.Text}'");
                else
                    Console.WriteLine($"    KEPT     kind={m.Prefix.Kind,-10} ch={p.Channel,-7} status={p.Status,-12} sender='{p.SenderName}' body='{p.Body}'");
            }
        }
        return 0;
    }

    private static async Task<int> RunRapidWorkerSmokeAsync(string appExe, string packZip)
    {
        string tempRoot = Directory.CreateTempSubdirectory("ow-rapid-smoke-").FullName;
        string packDir = Path.Combine(tempRoot, "ocr-pack");
        try
        {
            var installed = await OwTranslator.Ocr.RapidOcr.RapidOcrPackInstaller.InstallFromZipAsync(packZip, packDir);
            Console.WriteLine($"Installed pack v{installed.Version}: {installed.Detail}");
            await using var client = new OwTranslator.Ocr.RapidOcr.RapidOcrWorkerClient(appExe, packDir);
            var sw = Stopwatch.StartNew();
            await client.StartAsync();
            Console.WriteLine($"Worker PID={client.WorkerProcessId} ready in {sw.ElapsedMilliseconds} ms (state={client.State})");
            if (client.State != OcrEngineState.Ready) return 2;

            var scenes = RapidOcrReplay.CreateMixedKoreanJamoScenes();
            var f0 = scenes[0].Frame;
            sw.Restart();
            var lines0 = await client.RecognizeAsync(f0, 1.5);
            Console.WriteLine($"Frame 0 ({sw.ElapsedMilliseconds} ms) lines={lines0.Count} scan={client.LastScan}");
            foreach (var l in lines0) Console.WriteLine("  " + l.Text);
            if (lines0.Count < 4) return 3;

            var f1 = new CaptureFrame(f0.Width, f0.Height, f0.Stride, f0.BgraData, f0.CapturedAtMs + 500, f0.CaptureGeneration, f0.TimelineEpoch);
            sw.Restart();
            var lines1 = await client.RecognizeAsync(f1, 1.5);
            Console.WriteLine($"Frame 1 identical ({sw.ElapsedMilliseconds} ms) lines={lines1.Count} scan={client.LastScan}");
            if (client.LastScan?.Path != "identical") return 4;

            await client.DisposeAsync();
            OwTranslator.Ocr.RapidOcr.RapidOcrPackInstaller.Uninstall(packDir);
            if (Directory.Exists(packDir)) return 5;
            Console.WriteLine("Isolated --rapidocr-worker smoke + cache + clean uninstall PASSED!");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Smoke inner error: " + ex);
            return 1;
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, true); }
                catch (Exception ex) { Console.Error.WriteLine("Temp cleanup note: " + ex.Message); }
            }
        }
    }

    private static async Task<int> ExitOnSignal(string name, string barrier)
    {
        using var connected = EventWaitHandle.OpenExisting(barrier + ".connected");
        using var exit = EventWaitHandle.OpenExisting(barrier + ".exit");
        using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.WaitForConnectionAsync();
        connected.Set();
        return exit.WaitOne(TimeSpan.FromSeconds(15)) ? 37 : 38;
    }

    private static async Task<int> HangAfterOneRequest(string name, string observed)
    {
        using var handled = EventWaitHandle.OpenExisting(observed);
        using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.WaitForConnectionAsync();
        await OneOcrPipeProtocol.WriteResponseAsync(pipe, 0, 0, [], default);
        await OneOcrPipeProtocol.ReadRequestAsync(pipe, default);
        handled.Set();
        await Task.Delay(Timeout.Infinite);
        return 0;
    }

    // A regular project build and a RID-specific publish can contain different assemblies.
    // Stage only the independent smoke entrypoint and its dependencies, preferring the release under test.
    private static int RunPublishedReplay(string exe, string mode)
    {
        string stage = Directory.CreateTempSubdirectory("ow-labeled-harness-").FullName;
        try
        {
            string harness = typeof(Program).Assembly.Location;
            string name = Path.GetFileNameWithoutExtension(harness);
            string published = Path.GetDirectoryName(exe)!;
            foreach (string source in Directory.GetFiles(Path.GetDirectoryName(harness)!, "*.dll"))
            {
                string file = Path.GetFileName(source);
                string release = Path.Combine(published, file);
                File.Copy(File.Exists(release) ? release : source, Path.Combine(stage, file));
            }
            foreach (string suffix in new[] { ".deps.json", ".runtimeconfig.json" })
                File.Copy(Path.Combine(Path.GetDirectoryName(harness)!, name + suffix), Path.Combine(stage, name + suffix));
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            start.ArgumentList.Add(Path.Combine(stage, Path.GetFileName(harness)));
            start.ArgumentList.Add(mode + "-peer");
            start.ArgumentList.Add(exe);
            using var child = Process.Start(start)!;
            Task stdout = child.StandardOutput.BaseStream.CopyToAsync(Console.OpenStandardOutput());
            Task stderr = child.StandardError.BaseStream.CopyToAsync(Console.OpenStandardError());
            child.WaitForExit();
            Task.WaitAll(stdout, stderr);
            return child.ExitCode;
        }
        finally { Directory.Delete(stage, recursive: true); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunSmoke(string[] args)
    {
        if (args is ["--free-chain"]) return FreeChainSmoke.RunAsync().GetAwaiter().GetResult();
        if (args is ["--pipe-peer", var name]) return PipeBenchmark.RunPeer(name).GetAwaiter().GetResult();
        if (args is ["--job-owner", var exe, var cache])
            return RunJobOwner(exe, cache).GetAwaiter().GetResult();
        if (args.Length != 1 || !File.Exists(args[0]))
        {
            Console.Error.WriteLine("Pass the path of the built OwTranslator.App.exe.");
            return 2;
        }
        var frames = Enumerable.Range(0, 10).Select(RenderChat).ToArray();
        Console.WriteLine($"10 synthetic EN/KO/JA/ZH frames, 501x251 BGRA, stride=2016, padding=12, scale=1.5");
        return Run(Path.GetFullPath(args[0]), frames).GetAwaiter().GetResult();
    }

    private static CaptureFrame RenderChat(int index)
    {
        const int width = 501, height = 251, stride = 2016;
        var visual = new DrawingVisual();
        using (var graphics = visual.RenderOpen())
        {
            graphics.DrawRectangle(Brushes.Black, null, new Rect(0, 0, width, height));
            (string Font, string Text)[] rows = [
                ("Segoe UI", "[Mercy]: I need healing"),
                ("Malgun Gothic", "[Ana]: 힐 좀 주세요"),
                ("Yu Gothic", "[Genji]: 回復をお願いします"),
                ("Microsoft YaHei UI", "[Mei]: 请保护队友")
            ];
            for (int i = 0; i < rows.Length; i++)
            {
                var text = new FormattedText(rows[i].Text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    new Typeface(rows[i].Font), 26, Brushes.White, 1);
                graphics.DrawText(text, new Point(12 + index, 10 + i * 56));
            }
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        byte[] data = new byte[stride * height];
        Array.Fill(data, (byte)0xa5);
        bitmap.CopyPixels(data, stride, 0);
        return new(width, height, stride, data, index, 0, 0);
    }

    private static async Task<int> Run(string exe, CaptureFrame[] frames)
    {
        CaptureFrame frame = frames[0];
        bool passed = true;
        for (int i = 0; i < 100; i++) TextPresenceHeuristic.HasBrightTextBand(frame);
        const int iterations = 2000;
        var heuristic = Stopwatch.StartNew();
        int hits = 0;
        for (int i = 0; i < iterations; i++)
            if (TextPresenceHeuristic.HasBrightTextBand(frame)) hits++;
        Console.WriteLine($"Bright text heuristic {heuristic.Elapsed.TotalMilliseconds / iterations:F4} ms/frame, {hits}/{iterations} hits");
        string cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OWTranslator", "oneocr", "smoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cache);
        try
        {
            await PipeBenchmark.Measure(frames);
            var locator = CreateLocator(exe, cache);
            using var client = new OneOcrWorkerClient(exe, locator);
            var timer = Stopwatch.StartNew();
            await client.StartAsync();
            Console.WriteLine($"OneOCR startup {timer.Elapsed.TotalMilliseconds:F1} ms; state={client.State}");
            if (client.State != OcrEngineState.Ready) throw new InvalidOperationException(client.LastFailure);
            var manifest = JsonSerializer.Deserialize<OneOcrRuntime>(File.ReadAllBytes(Path.Combine(cache, "active-manifest.json")))
                ?? throw new InvalidDataException("Empty runtime manifest.");
            Console.WriteLine($"Isolated runtime version={manifest.PackageVersion}, fingerprint={manifest.Fingerprint}, directory={manifest.DirectoryPath}");
            await MeasureRecognition(client, frames);
            await VerifyJobLifetime(exe, cache);
            await FaultSmoke.Verify(exe, client, locator, manifest.Fingerprint, frame);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("OneOCR smoke failed: " + ex);
            passed = false;
        }
        finally
        {
            try { await DeleteWorkerCacheAsync(cache); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Could not release the smoke runtime cache ({ex.GetType().Name}).");
                passed = false;
            }
        }

        try
        {
            var probe = new WindowsMediaOcrEngine([]);
            Console.WriteLine("WinRT installed: " + string.Join(", ", probe.AvailableLanguages));
            if (probe.AvailableLanguages.Count == 0) throw new InvalidOperationException("No installed OCR languages.");
            foreach (var language in probe.AvailableLanguages)
            {
                var windows = new WindowsMediaOcrEngine([language]);
                var timer = Stopwatch.StartNew();
                var lines = await windows.RecognizeAsync(frame, 1.5);
                Console.WriteLine($"WinRT {language} {timer.Elapsed.TotalMilliseconds:F1} ms; state={windows.State}");
                PrintLines(lines, frame);
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("WinRT smoke failed: " + ex);
            passed = false;
        }
        return passed ? 0 : 1;
    }

    // Use the locator's test constructor so every job and injected failure shares only this run's cache.
    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    private static extern OneOcrRuntimeLocator NewLocator(string manualDirectory, string cache);

    internal static OneOcrRuntimeLocator CreateLocator(string exe, string cache) =>
        NewLocator(Path.Combine(Path.GetDirectoryName(exe)!, "runtimes", "oneocr"), cache);

    internal static async Task DeleteWorkerCacheAsync(string directory)
    {
        // A Job close and Windows unloading the native image are separate events.
        for (int attempt = 0; ; attempt++)
        {
            try { Directory.Delete(directory, recursive: true); return; }
            catch (Exception ex) when (attempt < 6 && ex is IOException or UnauthorizedAccessException)
            { await Task.Delay(100 << attempt); }
        }
    }

    private static async Task MeasureRecognition(OneOcrWorkerClient client, CaptureFrame[] frames)
    {
        using var harness = Process.GetCurrentProcess();
        using var worker = Process.GetProcessById(client.WorkerProcessId!.Value);
        PrintLines(await client.RecognizeAsync(frames[0], 1.5), frames[0]);
        var latency = new double[frames.Length];
        var harnessMemory = new double[frames.Length];
        var workerMemory = new double[frames.Length];
        var transcripts = new Dictionary<string, int>();
        for (int i = 0; i < frames.Length; i++)
        {
            long start = Stopwatch.GetTimestamp();
            var lines = await client.RecognizeAsync(frames[i], 1.5);
            latency[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            PrintLines(lines, frames[i], print: false);
            string transcript = string.Join(" | ", lines.Select(line => line.Text));
            transcripts[transcript] = transcripts.GetValueOrDefault(transcript) + 1;
            harnessMemory[i] = ProcessMetrics.PrivateWorkingSetMiB(harness);
            workerMemory[i] = ProcessMetrics.PrivateWorkingSetMiB(worker);
        }
        Report("OneOCR end-to-end including pipe, preprocessing and inference", latency, "ms");
        Report($"Smoke harness PID {harness.Id} private working set after each frame", harnessMemory, "MiB");
        Report($"Published worker PID {worker.Id} private working set after each frame", workerMemory, "MiB");
        foreach (var (transcript, count) in transcripts)
            Console.WriteLine($"Timed frames ({count}/{frames.Length}): {transcript}");
    }

    internal static void Report(string label, double[] values, string unit)
    {
        var sorted = values.Order().ToArray();
        double Quantile(double p) => sorted[(int)Math.Ceiling(p * sorted.Length) - 1];
        Console.WriteLine($"{label} [{unit}] n={values.Length} mean={values.Average():F3} P50={Quantile(.5):F3} P95={Quantile(.95):F3} (nearest rank) samples=[{string.Join(", ", values.Select(v => v.ToString("F3", CultureInfo.InvariantCulture)))}]");
    }

    internal static void PrintLines(IReadOnlyList<OcrLine> lines, CaptureFrame frame, bool print = true)
    {
        if (lines.Count == 0) throw new InvalidDataException("OCR returned no lines for the chat image.");
        foreach (var line in lines)
        {
            var b = line.BBox;
            if (b.IsEmpty || b.Left < 0 || b.Top < 0 || b.Right > frame.Width || b.Bottom > frame.Height)
                throw new InvalidDataException("Line outside the source image.");
            if (print) Console.WriteLine($"  {line.Text}  [{b.Left:F1},{b.Top:F1},{b.Right:F1},{b.Bottom:F1})");
        }
    }

    private static async Task<int> RunJobOwner(string exe, string cache)
    {
        using var client = new OneOcrWorkerClient(exe, CreateLocator(exe, cache));
        await client.StartAsync();
        if (client.State != OcrEngineState.Ready) return 1;
        Console.WriteLine(client.WorkerProcessId);
        Console.Out.Flush();
        await Task.Delay(Timeout.Infinite);
        return 0;
    }

    private static async Task VerifyJobLifetime(string exe, string cache)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true
        };
        start.ArgumentList.Add("--job-owner");
        start.ArgumentList.Add(exe);
        start.ArgumentList.Add(cache);
        using var owner = Process.Start(start)!;
        try
        {
            var id = await owner.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
            if (!int.TryParse(id, out int pid)) throw new IOException("The child did not publish a ready worker PID.");
            using var worker = Process.GetProcessById(pid);
            if (worker.HasExited) throw new IOException("The worker exited before its owner.");
            owner.Kill(entireProcessTree: false);
            await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
            Console.WriteLine($"Job Object: worker {pid} exited after owner {owner.Id} was killed.");
        }
        finally
        {
            if (!owner.HasExited) owner.Kill(entireProcessTree: true);
        }
    }
}
