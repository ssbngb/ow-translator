using System.Runtime.CompilerServices;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using RapidOcrNet;
using SkiaSharp;

namespace OwTranslator.Ocr;

// RapidOcrNet 3.0.0's detector has no public "input tensor" overload. Keep its
// box extraction intact, but fill a reusable dense tensor without per-pixel
// index arrays. Fall back to the public entry point if the binding changes.
internal sealed class RapidBoxDetector : IDisposable
{
    private readonly TextDetector detector = new();
    private DenseTensor<float>? tensor;
    private bool usePublicApi;

    internal RapidBoxDetector(string model, SessionOptions options)
    {
        try { detector.InitModel(model, options); }
        catch
        {
            // Version 3.0.0 assumes a session was created when disposing.
            try { detector.Dispose(); } catch (NullReferenceException) { }
            throw;
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_dbNet")]
    private static extern ref InferenceSession Session(TextDetector instance);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_meanValues")]
    private static extern ref float[] Mean(TextDetector instance);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_normValues")]
    private static extern ref float[] Norm(TextDetector instance);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetTextBoxes")]
    private static extern IReadOnlyList<TextBox> Boxes(TextDetector instance, DisposableNamedOnnxValue output,
        int rows, int cols, ScaleParam scale, float score, float threshold, float unclip);

    public IReadOnlyList<TextBox> Detect(SKBitmap image, ScaleParam scale, RapidOcrOptions options)
    {
        if (!usePublicApi)
        {
            try
            {
                int w = scale.DstWidth, h = scale.DstHeight;
                if (tensor == null || tensor.Dimensions[2] != h || tensor.Dimensions[3] != w)
                    tensor = new DenseTensor<float>([1, 3, h, w]);
                using var resized = image.Resize(new SKSizeI(w, h), new SKSamplingOptions(SKCubicResampler.Mitchell));
                RapidLineReader.Normalize(resized, tensor.Buffer.Span, Mean(detector), Norm(detector));
                var session = Session(detector);
                var input = NamedOnnxValue.CreateFromTensor(session.InputNames[0], tensor);
                using var output = session.Run([input]);
                return Boxes(detector, output[0], h, w, scale, options.BoxScoreThresh, options.BoxThresh, options.UnClipRatio);
            }
            catch (MissingMemberException)
            {
                tensor = null;
                usePublicApi = true;
            }
        }
        return detector.GetTextBoxes(image, scale, options.BoxScoreThresh, options.BoxThresh, options.UnClipRatio)
            ?? throw new InvalidOperationException("RapidOCR detection failed.");
    }

    public void Dispose() => detector.Dispose();
}
