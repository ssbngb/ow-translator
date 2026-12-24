using System.Buffers;
using System.IO;
using System.Numerics;
using System.Text;
using Microsoft.ML.OnnxRuntime;
using SkiaSharp;

namespace OwTranslator.Ocr;

// PP-OCRv5 Mobile, BGR/NCHW. Read ONNX output directly: indexing Tensor[0,t,c]
// allocates an index array for each score in the large multilingual alphabet.
internal sealed class RapidLineReader : IDisposable
{
    private const int Height = 48;
    private readonly InferenceSession session;
    private readonly string[] alphabet;

    internal RapidLineReader(string model, string keys, SessionOptions options)
    {
        alphabet = ["", .. File.ReadAllLines(keys), " "];
        session = new InferenceSession(model, options);
    }

    internal (string Text, float Score) Read(SKBitmap crop)
    {
        // Bound the output tensor for spurious, extremely thin horizontal HUD lines.
        int width = Math.Clamp((int)(crop.Width * (Height / (float)crop.Height)), 1, 2048);
        int plane = checked(width * Height);
        float[] buffer = ArrayPool<float>.Shared.Rent(checked(plane * 3));
        try
        {
            using var scaled = crop.Resize(new SKSizeI(width, Height), new SKSamplingOptions(SKCubicResampler.Mitchell));
            Normalize(scaled, buffer, [127.5f, 127.5f, 127.5f], [1f / 127.5f, 1f / 127.5f, 1f / 127.5f]);
            using var input = OrtValue.CreateTensorValueFromMemory(buffer, [1, 3, Height, width]);
            using var run = new RunOptions();
            using var outputs = session.Run(run, session.InputNames, [input], session.OutputNames);
            var output = outputs[0];
            var shape = output.GetTensorTypeAndShape().Shape;
            int classes = checked((int)shape[2]);
            if (classes != alphabet.Length && classes != alphabet.Length - 1)
                throw new InvalidDataException($"Unexpected class count {classes} for dictionary of {alphabet.Length}.");
            return Decode(output.GetTensorDataAsSpan<float>(), classes, alphabet);
        }
        finally { ArrayPool<float>.Shared.Return(buffer); }
    }

    internal static void Normalize(SKBitmap scaled, Span<float> buffer, ReadOnlySpan<float> mean, ReadOnlySpan<float> norm)
    {
        var pixels = scaled.GetPixelSpan();
        int width = scaled.Width, plane = width * scaled.Height;
        for (int y = 0; y < scaled.Height; y++)
        {
            int p = y * scaled.RowBytes;
            for (int i = y * width; i < (y + 1) * width; i++, p += 4)
            {
                buffer[i] = (pixels[p] - mean[0]) * norm[0];
                buffer[plane + i] = (pixels[p + 1] - mean[1]) * norm[1];
                buffer[2 * plane + i] = (pixels[p + 2] - mean[2]) * norm[2];
            }
        }
    }

    internal static (string Text, float Score) Decode(ReadOnlySpan<float> probabilities, int classes, string[] alphabet)
    {
        var text = new StringBuilder();
        int previous = 0, count = 0;
        double total = 0;
        for (int offset = 0; offset < probabilities.Length; offset += classes)
        {
            var step = probabilities.Slice(offset, classes);
            int best = ArgMax(step);
            float score = step[best];
            // CTC collapses repeated symbols unless a blank separates them.
            if (best != 0 && best != previous)
            {
                text.Append(alphabet[best]);
                total += score;
                count++;
            }
            previous = best;
        }
        return (text.ToString(), count == 0 ? 0 : (float)(total / count));
    }

    private static int ArgMax(ReadOnlySpan<float> values)
    {
        // Scan the large vocabulary in SIMD blocks; IndexOf keeps the first tie.
        int size = Vector<float>.Count;
        var max = new Vector<float>(float.NegativeInfinity);
        int i = 0;
        for (; i <= values.Length - size; i += size)
            max = Vector.Max(max, new Vector<float>(values.Slice(i, size)));
        float score = float.NegativeInfinity;
        for (int j = 0; j < size; j++) score = Math.Max(score, max[j]);
        for (; i < values.Length; i++) score = Math.Max(score, values[i]);
        return values.IndexOf(score);
    }

    public void Dispose() => session.Dispose();
}
