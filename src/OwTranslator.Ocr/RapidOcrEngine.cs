using System.IO;
using System.Runtime.InteropServices;
using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using OwTranslator.Ocr.Imaging;
using RapidOcrNet;
using SkiaSharp;

namespace OwTranslator.Ocr;

public enum RapidOcrModelProfile { KoreanPpOcrV5, ChinesePpOcrV5, MultilingualPpOcrV6Small }

public sealed class RapidOcrEngine : IOcrEngine, IDisposable
{
    private readonly object sync = new();
    private readonly string modelDirectory;
    private readonly RapidOcrModelProfile profile;
    private RapidOcr? engine;
    private readonly string? generalDirectory;
    private RapidChatRecognizer? chat;
    private OcrEngineState state;
    private string? lastFailure;
    private bool disposed;
    private byte[]? scaledPixels;
    internal RapidScanStats? LastScan { get; private set; }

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
                if (engine != null || chat != null || lastFailure != null) return state;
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
                if (generalDirectory != null) return "实验 RapidOCR 双模型未安装完整，请安装中文和韩文模型。";
                return profile switch
                {
                    RapidOcrModelProfile.MultilingualPpOcrV6Small => "实验 RapidOCR 多语言模型未安装。请运行多语言模型下载脚本。",
                    RapidOcrModelProfile.ChinesePpOcrV5 => "实验 RapidOCR 中文模型未安装。请运行中文模型下载脚本。",
                    _ => "实验 RapidOCR 韩文模型未安装。请运行模型下载脚本。"
                };
            }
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
        OcrResult result;
        double scaleX, scaleY;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            LastScan = null;
            if (engine is null && chat is null)
            {
                try
                {
                    if (generalDirectory == null) engine = CreateEngine();
                    else chat = new RapidChatRecognizer(
                        Path.Combine(AppContext.BaseDirectory, "models", "v5", RapidOcr.DefaultDetModelPath),
                        Path.Combine(generalDirectory, "ch_PP-OCRv5_rec_mobile.onnx"),
                        Path.Combine(generalDirectory, "ppocrv5_dict.txt"),
                        Path.Combine(modelDirectory, "korean_PP-OCRv5_rec_mobile.onnx"),
                        Path.Combine(modelDirectory, "ppocrv5_korean_dict.txt"));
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
            var image = OcrImagePreprocessor.ResizeInto(frame, scale, scaledPixels);
            scaledPixels = image.BgraData;
            using var bitmap = new SKBitmap(new SKImageInfo(image.Width, image.Height,
                SKColorType.Bgra8888, SKAlphaType.Opaque));
            IntPtr destination = bitmap.GetPixels();
            int rowBytes = image.Width * 4;
            for (int y = 0; y < image.Height; y++)
                Marshal.Copy(image.BgraData, y * image.Stride, IntPtr.Add(destination, y * bitmap.RowBytes), rowBytes);

            cancellationToken.ThrowIfCancellationRequested();
            scaleX = image.Width / (double)frame.Width;
            scaleY = image.Height / (double)frame.Height;
            RapidOcrOptions options = profile == RapidOcrModelProfile.MultilingualPpOcrV6Small
                ? RapidOcrOptions.PPOCRv6 with { DoAngle = false }
                : RapidOcrOptions.Default with { DoAngle = false };
            try
            {
                if (chat != null)
                {
                    var recognized = chat.Read(bitmap, frame, cancellationToken);
                    LastScan = chat.Stats;
                    cancellationToken.ThrowIfCancellationRequested();
                    return Task.FromResult(recognized);
                }
                result = engine!.Detect(bitmap, options);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new OcrFrameDroppedException($"实验 RapidOCR 识别本帧失败（{ex.GetType().Name}）。");
            }
        }
        cancellationToken.ThrowIfCancellationRequested();

        IReadOnlyList<OcrLine> lines = result.TextBlocks.Select(block =>
        {
            var points = block.BoxPoints;
            double left = points.Min(point => point.X) / scaleX;
            double top = points.Min(point => point.Y) / scaleY;
            double right = points.Max(point => point.X) / scaleX;
            double bottom = points.Max(point => point.Y) / scaleY;
            return new OcrLine(block.Text, new RectD(left, top, right, bottom));
        }).ToArray();
        return Task.FromResult(lines);
    }

    private RapidOcr CreateEngine()
    {
        if (!HasRequiredModels())
            throw new FileNotFoundException("RapidOCR models are missing.");
        string bundledModels = Path.Combine(AppContext.BaseDirectory, "models", "v5");
        var result = new RapidOcr();
        try
        {
            if (profile == RapidOcrModelProfile.MultilingualPpOcrV6Small)
            {
                var modelSet = RapidOcrModelSet.PPOCRv6Small with
                {
                    DetModelPath = Path.Combine(modelDirectory, "PP-OCRv6_det_small.onnx"),
                    ClsModelPath = Path.Combine(bundledModels, "ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx"),
                    RecModelPath = Path.Combine(modelDirectory, "PP-OCRv6_rec_small.onnx"),
                    KeysPath = Path.Combine(modelDirectory, "ppocrv6_dict.txt")
                };
                result.InitModels(modelSet);
                return result;
            }
            if (profile == RapidOcrModelProfile.ChinesePpOcrV5)
            {
                result.InitModels(
                    detPath: Path.Combine(bundledModels, "ch_PP-OCRv5_mobile_det.onnx"),
                    clsPath: Path.Combine(bundledModels, "ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx"),
                    recPath: Path.Combine(modelDirectory, "ch_PP-OCRv5_rec_mobile.onnx"),
                    keysPath: Path.Combine(modelDirectory, "ppocrv5_dict.txt"));
                return result;
            }
            result.InitModels(
                detPath: Path.Combine(bundledModels, "ch_PP-OCRv5_mobile_det.onnx"),
                clsPath: Path.Combine(bundledModels, "ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx"),
                recPath: Path.Combine(modelDirectory, "korean_PP-OCRv5_rec_mobile.onnx"),
                keysPath: Path.Combine(modelDirectory, "ppocrv5_korean_dict.txt"));
            return result;
        }
        catch
        {
            try { result.Dispose(); }
            catch { /* Preserve the model initialization failure if partial initialization cannot dispose. */ }
            throw;
        }
    }

    private bool HasRequiredModels()
    {
        string bundledModels = Path.Combine(AppContext.BaseDirectory, "models", "v5");
        if (profile == RapidOcrModelProfile.MultilingualPpOcrV6Small)
            return File.Exists(Path.Combine(modelDirectory, "PP-OCRv6_det_small.onnx")) &&
                File.Exists(Path.Combine(modelDirectory, "PP-OCRv6_rec_small.onnx")) &&
                File.Exists(Path.Combine(modelDirectory, "ppocrv6_dict.txt"));
        if (profile == RapidOcrModelProfile.ChinesePpOcrV5)
            return File.Exists(Path.Combine(bundledModels, "ch_PP-OCRv5_mobile_det.onnx")) &&
                File.Exists(Path.Combine(bundledModels, "ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx")) &&
                File.Exists(Path.Combine(modelDirectory, "ch_PP-OCRv5_rec_mobile.onnx")) &&
                File.Exists(Path.Combine(modelDirectory, "ppocrv5_dict.txt"));
        return File.Exists(Path.Combine(bundledModels, RapidOcr.DefaultDetModelPath)) &&
            (generalDirectory == null ? File.Exists(Path.Combine(bundledModels, RapidOcr.DefaultClsModelPath)) :
                HasGeneralModel(generalDirectory)) &&
            HasKoreanModel(modelDirectory);
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            engine?.Dispose();
            chat?.Dispose();
            chat = null;
            engine = null;
            scaledPixels = null;
            state = OcrEngineState.OcrUnavailable;
        }
    }
}
