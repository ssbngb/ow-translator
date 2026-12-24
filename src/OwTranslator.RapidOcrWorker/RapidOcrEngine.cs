using System.IO;
using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using OwTranslator.Ocr.Imaging;

namespace OwTranslator.Ocr;

public enum RapidOcrModelProfile { KoreanPpOcrV5, ChinesePpOcrV5, MultilingualPpOcrV6Small }

public sealed class RapidOcrEngine : IOcrEngine, IScanStatsProvider, IPatrolCadenceProvider, IDisposable
{
    private const string DefaultDetModelName = "ch_PP-OCRv5_mobile_det.onnx";

    private readonly object sync = new();
    private readonly string modelDirectory;
    private readonly RapidOcrModelProfile profile;
    private readonly string? generalDirectory;
    private RapidChatRecognizer? chat;
    private RapidBoxDetector? singleDetector;
    private RapidLineReader? singleReader;
    private OcrEngineState state;
    private string? lastFailure;
    private bool disposed;
    public ExternalOcrScanStats? LastScan { get; private set; }
    public int BurstIntervalMs => 500;
    public int SteadyIntervalMs => 1000;

    public static string DefaultModelDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OWTranslator", "rapidocr-korean");

    public static string MultilingualDefaultModelDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OWTranslator", "rapidocr-v6-multilingual");

    public static string ChineseDefaultModelDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OWTranslator", "rapidocr-chinese");

    public RapidOcrEngine(string koreanDirectory, string chineseDirectory) : this(koreanDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(koreanDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(chineseDirectory);
        generalDirectory = chineseDirectory;
    }

    public static RapidOcrEngine CreateForApp()
    {
        string bundled = Path.Combine(AppContext.BaseDirectory, "models", "v5");
        if (HasGeneralModel(bundled) && HasKoreanModel(bundled))
            return new RapidOcrEngine(bundled, bundled);

        return HasGeneralModel(ChineseDefaultModelDirectory)
            ? new RapidOcrEngine(DefaultModelDirectory, ChineseDefaultModelDirectory)
            : new RapidOcrEngine();
    }

    private static bool HasKoreanModel(string directory) =>
        File.Exists(Path.Combine(directory, "korean_PP-OCRv5_rec_mobile.onnx")) &&
        File.Exists(Path.Combine(directory, "ppocrv5_korean_dict.txt"));

    private static bool HasGeneralModel(string directory) =>
        File.Exists(Path.Combine(directory, "ch_PP-OCRv5_rec_mobile.onnx")) &&
        File.Exists(Path.Combine(directory, "ppocrv5_dict.txt"));

    public RapidOcrEngine(string? modelDirectory = null,
        RapidOcrModelProfile profile = RapidOcrModelProfile.KoreanPpOcrV5)
    {
        this.profile = profile;
        this.modelDirectory = modelDirectory ?? (profile switch
        {
            RapidOcrModelProfile.MultilingualPpOcrV6Small => MultilingualDefaultModelDirectory,
            RapidOcrModelProfile.ChinesePpOcrV5 => ChineseDefaultModelDirectory,
            _ => DefaultModelDirectory
        });
    }

    public OcrEngineState State
    {
        get
        {
            lock (sync)
            {
                if (disposed) return OcrEngineState.OcrUnavailable;
                if (chat != null || singleReader != null || lastFailure != null) return state;
                return HasRequiredModels() ? OcrEngineState.Ready : OcrEngineState.OcrUnavailable;
            }
        }
    }

    public string? LastFailure
    {
        get
        {
            lock (sync)
            {
                if (lastFailure != null) return lastFailure;
                if (HasRequiredModels()) return null;
                if (generalDirectory != null) return "实验 RapidOCR 双模型未安装完整，请安装检测、中文和韩文模型。";
                return profile switch
                {
                    RapidOcrModelProfile.MultilingualPpOcrV6Small => "实验 RapidOCR 多语言模型未安装。请运行多语言模型下载脚本。",
                    RapidOcrModelProfile.ChinesePpOcrV5 => "实验 RapidOCR 中文模型未安装。请运行中文模型下载脚本。",
                    _ => "实验 RapidOCR 韩文模型未安装。请运行模型下载脚本。"
                };
            }
        }
    }

    public void WarmUp()
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (chat != null || singleReader != null) return;
            if (generalDirectory != null)
            {
                string detPath = ResolveDetModelPath()
                    ?? throw new FileNotFoundException("RapidOCR detection model is missing.", DefaultDetModelName);
                chat = new RapidChatRecognizer(
                    detPath,
                    Path.Combine(generalDirectory, "ch_PP-OCRv5_rec_mobile.onnx"),
                    Path.Combine(generalDirectory, "ppocrv5_dict.txt"),
                    Path.Combine(modelDirectory, "korean_PP-OCRv5_rec_mobile.onnx"),
                    Path.Combine(modelDirectory, "ppocrv5_korean_dict.txt"));
            }
            else
            {
                InitializeSingleModel();
            }
            state = OcrEngineState.Ready;
            lastFailure = null;
        }
    }

    public Task<IReadOnlyList<OcrLine>> RecognizeAsync(CaptureFrame frame, double scaleOverride = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(frame);
        cancellationToken.ThrowIfCancellationRequested();
        if (!double.IsFinite(scaleOverride) || scaleOverride < 0)
            throw new ArgumentOutOfRangeException(nameof(scaleOverride));

        double scale = scaleOverride == 0 ? 1.5 : scaleOverride;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            LastScan = null;
            if (chat is null && singleReader is null)
            {
                try
                {
                    if (generalDirectory != null)
                    {
                        string detPath = ResolveDetModelPath()
                            ?? throw new FileNotFoundException("RapidOCR detection model is missing.", DefaultDetModelName);
                        chat = new RapidChatRecognizer(
                            detPath,
                            Path.Combine(generalDirectory, "ch_PP-OCRv5_rec_mobile.onnx"),
                            Path.Combine(generalDirectory, "ppocrv5_dict.txt"),
                            Path.Combine(modelDirectory, "korean_PP-OCRv5_rec_mobile.onnx"),
                            Path.Combine(modelDirectory, "ppocrv5_korean_dict.txt"));
                    }
                    else
                    {
                        InitializeSingleModel();
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    state = OcrEngineState.OcrUnavailable;
                    lastFailure = $"实验 RapidOCR 初始化失败（{ex.GetType().Name}: {ex.Message}）。";
                    throw new OcrFrameDroppedException(lastFailure);
                }
            }
            state = OcrEngineState.Ready;
            lastFailure = null;

            if (chat != null)
            {
                var size = OcrImagePreprocessor.GetScaledDimensions(frame.Width, frame.Height, scale);
                if (chat.TryReuse(frame, size.Width, size.Height) is { } reused)
                {
                    LastScan = chat.Stats;
                    cancellationToken.ThrowIfCancellationRequested();
                    return Task.FromResult(reused);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (chat != null)
                {
                    var recognized = chat.Read(frame, cancellationToken);
                    LastScan = chat.Stats;
                    cancellationToken.ThrowIfCancellationRequested();
                    return Task.FromResult(recognized);
                }

                var boxes = singleDetector!.Detect(frame);
                var lines = new List<OcrLine>(boxes.Count);
                foreach (var box in boxes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var decoded = singleReader!.Read(frame, box);
                    if (decoded.Score >= RapidChatRecognizer.DefaultTextScore && decoded.Text.Length > 0)
                        lines.Add(new OcrLine(decoded.Text, box));
                }
                return Task.FromResult<IReadOnlyList<OcrLine>>(lines.ToArray());
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new OcrFrameDroppedException($"实验 RapidOCR 识别本帧失败（{ex.GetType().Name}）。");
            }
        }
    }

    private void InitializeSingleModel()
    {
        if (!HasRequiredModels())
            throw new FileNotFoundException("RapidOCR models are missing.");
        string detPath = profile == RapidOcrModelProfile.MultilingualPpOcrV6Small
            ? Path.Combine(modelDirectory, "PP-OCRv6_det_small.onnx")
            : ResolveDetModelPath() ?? throw new FileNotFoundException("RapidOCR detection model is missing.");
        (string recPath, string keysPath) = profile switch
        {
            RapidOcrModelProfile.MultilingualPpOcrV6Small =>
                (Path.Combine(modelDirectory, "PP-OCRv6_rec_small.onnx"), Path.Combine(modelDirectory, "ppocrv6_dict.txt")),
            RapidOcrModelProfile.ChinesePpOcrV5 =>
                (Path.Combine(modelDirectory, "ch_PP-OCRv5_rec_mobile.onnx"), Path.Combine(modelDirectory, "ppocrv5_dict.txt")),
            _ =>
                (Path.Combine(modelDirectory, "korean_PP-OCRv5_rec_mobile.onnx"), Path.Combine(modelDirectory, "ppocrv5_korean_dict.txt"))
        };
        using var detOptions = RapidChatRecognizer.CreateSessionOptions(threads: 2, fixedInputShape: true);
        using var recOptions = RapidChatRecognizer.CreateSessionOptions(threads: 2, fixedInputShape: false);
        singleDetector = new RapidBoxDetector(detPath, detOptions);
        try { singleReader = new RapidLineReader(recPath, keysPath, recOptions); }
        catch
        {
            singleDetector.Dispose();
            singleDetector = null;
            throw;
        }
    }

    private string? ResolveDetModelPath()
    {
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "models", "v5", DefaultDetModelName),
            generalDirectory != null ? Path.Combine(generalDirectory, DefaultDetModelName) : "",
            Path.Combine(modelDirectory, DefaultDetModelName),
            Path.Combine(ChineseDefaultModelDirectory, DefaultDetModelName),
            Path.Combine(DefaultModelDirectory, DefaultDetModelName)
        ];
        foreach (string path in candidates)
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path)) return path;
        return null;
    }

    private bool HasRequiredModels()
    {
        if (profile == RapidOcrModelProfile.MultilingualPpOcrV6Small)
            return File.Exists(Path.Combine(modelDirectory, "PP-OCRv6_det_small.onnx")) &&
                File.Exists(Path.Combine(modelDirectory, "PP-OCRv6_rec_small.onnx")) &&
                File.Exists(Path.Combine(modelDirectory, "ppocrv6_dict.txt"));
        if (ResolveDetModelPath() is null) return false;
        if (profile == RapidOcrModelProfile.ChinesePpOcrV5)
            return HasGeneralModel(modelDirectory);
        return (generalDirectory == null || HasGeneralModel(generalDirectory)) && HasKoreanModel(modelDirectory);
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            singleReader?.Dispose();
            singleDetector?.Dispose();
            chat?.Dispose();
            singleReader = null;
            singleDetector = null;
            chat = null;
            state = OcrEngineState.OcrUnavailable;
        }
    }
}
