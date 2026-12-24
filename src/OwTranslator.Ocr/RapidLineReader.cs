using System.Buffers;
using System.IO;
using System.Numerics;
using System.Text;
using Microsoft.ML.OnnxRuntime;
using OwTranslator.Core.Models;

namespace OwTranslator.Ocr;

internal readonly record struct RapidDecodedToken(string Text, float Score, int StartStep, int EndStep);

internal readonly record struct RapidDecodedLine(string Text, float Score, int Steps, RapidDecodedToken[] Tokens)
{
    internal bool TryFindPrefixColon(out string prefix, out string body, out float prefixScore,
        out float bodyScore, out double bodyStartFraction)
    {
        prefix = "";
        body = "";
        prefixScore = 0;
        bodyScore = 0;
        bodyStartFraction = 0;
        if (Steps <= 0 || Tokens.Length < 3) return false;

        int openIdx = FindOpenBracketToken();
        if (openIdx < 0) return false;

        int closeIdx = -1;
        for (int i = openIdx + 1; i < Tokens.Length; i++)
        {
            if (Tokens[i].Text.IndexOfAny([']', '］', '】', ')', '）']) >= 0)
            {
                closeIdx = i;
                break;
            }
        }
        if (closeIdx <= openIdx + 1) return false;

        int colonIdx = -1;
        // Handle both combined "]:" token and separate "]" + optional spaces + ":" tokens.
        if (Tokens[closeIdx].Text.IndexOfAny([':', '：']) >= 0)
        {
            colonIdx = closeIdx;
        }
        else
        {
            for (int i = closeIdx + 1; i < Tokens.Length && i <= closeIdx + 2; i++)
            {
                string t = Tokens[i].Text;
                if (string.IsNullOrWhiteSpace(t)) continue;
                if (t is ":" or "：" || t.StartsWith(':') || t.StartsWith('：'))
                    colonIdx = i;
                break;
            }
        }
        if (colonIdx < 0) return false;

        BuildSplit(colonIdx, out prefix, out body, out prefixScore, out bodyScore, out bodyStartFraction);
        return true;
    }

    internal bool TryFindBracketWithoutColon(out string prefixBracket, out string remainder,
        out float prefixScore, out float remainderScore, out double afterBracketFraction)
    {
        prefixBracket = "";
        remainder = "";
        prefixScore = 0;
        remainderScore = 0;
        afterBracketFraction = 0;
        if (Steps <= 0 || Tokens.Length < 2) return false;

        int openIdx = FindOpenBracketToken();
        if (openIdx < 0) return false;

        int closeIdx = -1;
        for (int i = openIdx + 1; i < Tokens.Length; i++)
        {
            if (Tokens[i].Text.IndexOfAny([']', '］', '】']) >= 0)
            {
                closeIdx = i;
                break;
            }
        }
        if (closeIdx <= openIdx + 1) return false;

        BuildSplit(closeIdx, out prefixBracket, out remainder, out prefixScore, out remainderScore, out afterBracketFraction);
        return true;
    }

    private int FindOpenBracketToken()
    {
        for (int i = 0; i < Math.Min(Tokens.Length, 3); i++)
        {
            string t = Tokens[i].Text;
            if (string.IsNullOrWhiteSpace(t)) continue;
            if (t.IndexOfAny(['[', '［', '【', '(', '（']) >= 0) return i;
        }
        return -1;
    }

    private void BuildSplit(int splitTokenIndex, out string left, out string right,
        out float leftScore, out float rightScore, out double rightStartFraction)
    {
        var leftBuilder = new StringBuilder();
        double leftSum = 0;
        int leftCount = 0;
        for (int i = 0; i <= splitTokenIndex; i++)
        {
            leftBuilder.Append(Tokens[i].Text);
            leftSum += Tokens[i].Score;
            leftCount++;
        }
        left = leftBuilder.ToString().Trim();
        leftScore = leftCount > 0 ? (float)(leftSum / leftCount) : 0;

        var rightBuilder = new StringBuilder();
        double rightSum = 0;
        int rightCount = 0;
        for (int i = splitTokenIndex + 1; i < Tokens.Length; i++)
        {
            rightBuilder.Append(Tokens[i].Text);
            if (!string.IsNullOrWhiteSpace(Tokens[i].Text))
            {
                rightSum += Tokens[i].Score;
                rightCount++;
            }
        }
        right = rightBuilder.ToString().Trim();
        rightScore = rightCount > 0 ? (float)(rightSum / rightCount) : 0;
        rightStartFraction = Math.Clamp((Tokens[splitTokenIndex].EndStep + 0.5) / Steps, 0.0, 0.95);
    }
}

// PP-OCRv5 Mobile, BGR/NCHW, pure ONNX Runtime without SkiaSharp.
internal sealed class RapidLineReader : IDisposable
{
    private const int Height = 48;
    private static readonly float[] MeanValues = [127.5f, 127.5f, 127.5f];
    private static readonly float[] NormValues = [1f / 127.5f, 1f / 127.5f, 1f / 127.5f];

    private readonly InferenceSession session;
    private readonly string[] alphabet;

    internal RapidLineReader(string model, string keys, SessionOptions options)
    {
        alphabet = ["", .. File.ReadAllLines(keys), " "];
        session = new InferenceSession(model, options);
    }

    internal RapidDecodedLine Read(CaptureFrame frame, RectD crop)
    {
        double cropW = Math.Max(1.0, crop.Width);
        double cropH = Math.Max(1.0, crop.Height);
        int width = Math.Clamp((int)Math.Round(cropW * (Height / cropH)), 1, 2048);
        int required = checked(width * Height * 3);
        float[] buffer = ArrayPool<float>.Shared.Rent(required);
        try
        {
            RapidImageOps.CropResizeToNchw(frame.BgraData, frame.Width, frame.Height, frame.Stride,
                crop.Left, crop.Top, crop.Right, crop.Bottom,
                width, Height, buffer.AsSpan(0, required), MeanValues, NormValues, useBicubic: true);
            using var input = OrtValue.CreateTensorValueFromMemory(buffer, [1, 3, Height, width]);
            using var run = new RunOptions();
            using var outputs = session.Run(run, session.InputNames, [input], session.OutputNames);
            var output = outputs[0];
            var shape = output.GetTensorTypeAndShape().Shape;
            int classes = checked((int)shape[2]);
            if (classes != alphabet.Length && classes != alphabet.Length - 1)
                throw new InvalidDataException($"Unexpected class count {classes} for dictionary of {alphabet.Length}.");
            return DecodeDetailed(output.GetTensorDataAsSpan<float>(), classes, alphabet);
        }
        finally { ArrayPool<float>.Shared.Return(buffer); }
    }

    internal RapidDecodedLine[] ReadBatch(CaptureFrame frame, ReadOnlySpan<RectD> crops)
    {
        int count = crops.Length;
        if (count == 0) return [];
        if (count == 1) return [Read(frame, crops[0])];

        Span<int> widths = count <= 32 ? stackalloc int[count] : new int[count];
        int maxW = 1;
        for (int i = 0; i < count; i++)
        {
            double cw = Math.Max(1.0, crops[i].Width);
            double ch = Math.Max(1.0, crops[i].Height);
            int w = Math.Clamp((int)Math.Round(cw * (Height / ch)), 1, 2048);
            widths[i] = w;
            if (w > maxW) maxW = w;
        }

        int required = checked(count * 3 * Height * maxW);
        float[] buffer = ArrayPool<float>.Shared.Rent(required);
        try
        {
            var span = buffer.AsSpan(0, required);
            for (int i = 0; i < count; i++)
            {
                RapidImageOps.CropResizeToNchw(frame.BgraData, frame.Width, frame.Height, frame.Stride,
                    crops[i].Left, crops[i].Top, crops[i].Right, crops[i].Bottom,
                    widths[i], Height, span, MeanValues, NormValues, batchIndex: i, batchWidth: maxW, useBicubic: true);
            }
            using var input = OrtValue.CreateTensorValueFromMemory(buffer, [count, 3, Height, maxW]);
            using var run = new RunOptions();
            using var outputs = session.Run(run, session.InputNames, [input], session.OutputNames);
            var output = outputs[0];
            var shape = output.GetTensorTypeAndShape().Shape;
            int steps = checked((int)shape[1]);
            int classes = checked((int)shape[2]);
            if (classes != alphabet.Length && classes != alphabet.Length - 1)
                throw new InvalidDataException($"Unexpected class count {classes} for dictionary of {alphabet.Length}.");

            var allProbs = output.GetTensorDataAsSpan<float>();
            int itemStride = checked(steps * classes);
            var results = new RapidDecodedLine[count];
            for (int i = 0; i < count; i++)
            {
                // Ignore padded tail steps beyond the crop's actual width ratio.
                int validSteps = Math.Clamp((int)Math.Ceiling(steps * (widths[i] / (double)maxW)), 1, steps);
                results[i] = DecodeDetailed(allProbs.Slice(i * itemStride, validSteps * classes), classes, alphabet);
            }
            return results;
        }
        finally { ArrayPool<float>.Shared.Return(buffer); }
    }

    internal static (string Text, float Score) Decode(ReadOnlySpan<float> probabilities, int classes, string[] alphabet)
    {
        var detailed = DecodeDetailed(probabilities, classes, alphabet);
        return (detailed.Text, detailed.Score);
    }

    internal static RapidDecodedLine DecodeDetailed(ReadOnlySpan<float> probabilities, int classes, string[] alphabet)
    {
        int steps = classes > 0 ? probabilities.Length / classes : 0;
        var text = new StringBuilder();
        var tokens = new List<RapidDecodedToken>(Math.Min(steps, 64));
        int previous = 0, count = 0;
        double total = 0;
        for (int step = 0; step < steps; step++)
        {
            var slice = probabilities.Slice(step * classes, classes);
            int best = ArgMax(slice);
            float score = slice[best];
            if (best != 0 && best != previous)
            {
                string symbol = alphabet[best];
                text.Append(symbol);
                tokens.Add(new(symbol, score, step, step));
                total += score;
                count++;
            }
            else if (best != 0 && best == previous && tokens.Count > 0)
            {
                var last = tokens[^1];
                tokens[^1] = last with { EndStep = step };
            }
            previous = best;
        }
        return new(text.ToString(), count == 0 ? 0 : (float)(total / count), steps, tokens.ToArray());
    }

    private static int ArgMax(ReadOnlySpan<float> values)
    {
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
