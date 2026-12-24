using Microsoft.ML.OnnxRuntime;
using OwTranslator.Core.Models;
using RapidOcrNet;
using SkiaSharp;

namespace OwTranslator.Ocr;

internal readonly record struct RapidScanStats(string Path, int Boxes, int Reused, int Korean);

internal sealed class RapidChatRecognizer : IDisposable
{
    private readonly RapidBoxDetector detector;
    private readonly RapidLineReader general;
    private readonly RapidLineReader korean;
    private readonly RapidFrameCache cache = new();
    internal RapidScanStats Stats { get; private set; }

    internal IReadOnlyList<OcrLine>? TryReuse(CaptureFrame frame, int width, int height)
    {
        if (cache.Begin(frame, width, height) is { } cached)
        {
            Stats = new("identical", 0, cached.Count, 0);
            return cached;
        }
        if (cache.CanSkipEmpty(frame))
        {
            Stats = new("blank", 0, 0, 0);
            return cache.Save(frame, [], skippedDetection: true);
        }
        return null;
    }

    public RapidChatRecognizer(string detection, string generalModel, string generalKeys,
        string koreanModel, string koreanKeys)
    {
        using var options = RapidOcr.GetDefaultSessionOptions(4);
        options.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        detector = new(detection, options);
        try
        {
            // Parallelize independent chat lines instead of creating a thread pool per recognizer.
            options.IntraOpNumThreads = 1;
            options.EnableMemoryPattern = false;
            options.EnableCpuMemArena = false;
            general = new(generalModel, generalKeys, options);
            korean = new(koreanModel, koreanKeys, options);
        }
        catch
        {
            general?.Dispose();
            detector.Dispose();
            throw;
        }
    }

    public IReadOnlyList<OcrLine> Read(SKBitmap image, CaptureFrame frame, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        double scaleX = image.Width / (double)frame.Width;
        double scaleY = image.Height / (double)frame.Height;
        int reused = 0, retries = 0;
        var options = RapidOcrOptions.Default with { UnClipRatio = 1.35f };
        // Limit detection cost only. Recognizers still read the full-resolution horizontal crops.
        var scale = ScaleParam.GetScaleParam(image, Math.Min(640, Math.Max(image.Width, image.Height)));
        var boxes = detector.Detect(image, scale, options);
        var lines = new OcrLine?[boxes.Count];
        Parallel.For(0, boxes.Count, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token }, i =>
        {
            var points = boxes[i].BoxPoints;
            var rect = new SKRectI(Math.Max(0, points.Min(p => p.X)), Math.Max(0, points.Min(p => p.Y)),
                Math.Min(image.Width, points.Max(p => p.X) + 1), Math.Min(image.Height, points.Max(p => p.Y) + 1));
            var bounds = new RectD(rect.Left / scaleX, rect.Top / scaleY, rect.Right / scaleX, rect.Bottom / scaleY);
            if (cache.FindText(frame, bounds) is { } text)
            {
                Interlocked.Increment(ref reused);
                lines[i] = new OcrLine(text, bounds);
                return;
            }
            using var crop = new SKBitmap();
            if (rect.Width < 2 || rect.Height < 2 || !image.ExtractSubset(crop, rect)) return;
            var first = general.Read(crop);
            token.ThrowIfCancellationRequested();
            var best = first;
            using var shortBody = RapidJamoCrop.TryCreate(frame, bounds, first.Text);
            if (shortBody != null)
            {
                Interlocked.Increment(ref retries);
                var retry = korean.Read(shortBody);
                if (retry.Score >= .8f && retry.Text is "ㄲㅂ" or "ㄹㅇ" or "ㄱㄱ" or "ㅈㅅ" or "ㅋㅋ" or "ㅎㅎ")
                    best = (first.Text[..(first.Text.AsSpan().IndexOfAny(':', '：') + 1)] + retry.Text, first.Score);
            }
            if (best == first && NeedsKorean(first))
            {
                Interlocked.Increment(ref retries);
                // The detector includes generous vertical margins. Keep more horizontal
                // detail in the recognizer's fixed-height input for small Hangul strokes.
                int inset = (int)Math.Round(rect.Height / 12d);
                using var tight = new SKBitmap();
                var inner = new SKRectI(rect.Left, rect.Top + inset, rect.Right, rect.Bottom - inset);
                var second = korean.Read(image.ExtractSubset(tight, inner) ? tight : crop);
                best = Select(first, second);
            }
            if (best.Score >= options.TextScore && best.Text.Length > 0)
                lines[i] = new OcrLine(best.Text, bounds);
        });
        token.ThrowIfCancellationRequested();
        Stats = new("detected", boxes.Count, reused, retries);
        return cache.Save(frame, lines.OfType<OcrLine>().ToArray());
    }

    internal static bool NeedsKorean((string Text, float Score) candidate)
    {
        var body = Body(candidate.Text);
        return candidate.Score < .95f || body.IsEmpty || MissingSeparator(candidate.Text) ||
            (char.IsAsciiDigit(body[0]) && (NumericBody(body) || body.ContainsAnyInRange('一', '鿿')));
    }

    private static bool MissingSeparator(string text) =>
        text.StartsWith('[') && text.AsSpan().IndexOfAny(':', '：') < 0;

    private static bool NumericBody(ReadOnlySpan<char> body) =>
        !body.IsEmpty && !body.ContainsAnyExceptInRange('0', '9');

    private static ReadOnlySpan<char> Body(string text)
    {
        int separator = text.AsSpan().IndexOfAny(':', '：');
        if (separator < 0 && text.StartsWith('[') && text.TrimEnd().EndsWith(']')) return default;
        return text.AsSpan(separator + 1).Trim();
    }

    internal static (string Text, float Score) Select((string Text, float Score) first, (string Text, float Score) second)
    {
        bool firstBody = !Body(first.Text).IsEmpty, secondBody = !Body(second.Text).IsEmpty;
        // Both passes read the same detected box. Only splice a complete, confident
        // prefix when one reader lost exactly the name and the other lost the body.
        var prefix = first.Text.AsSpan().TrimEnd();
        if (!firstBody && secondBody && first.Score >= .9f && second.Score >= .85f &&
            first.Text.StartsWith('[') && first.Text.IndexOf(']') > 1 &&
            (prefix.EndsWith("]:") || prefix.EndsWith("]：")) &&
            (second.Text.StartsWith("[]:", StringComparison.Ordinal) || second.Text.StartsWith("[]：", StringComparison.Ordinal)) &&
            Body(second.Text).ContainsAnyInRange('가', '힣'))
            return (string.Concat(prefix, Body(second.Text)), Math.Min(first.Score, second.Score));
        if (firstBody != secondBody && Math.Min(first.Score, second.Score) >= RapidOcrOptions.Default.TextScore)
            return firstBody ? first : second;
        var body = Body(second.Text);
        // A Korean recheck may retain digits but drop the entire Chinese/Japanese suffix.
        if (first.Score >= .95f && firstBody && !NumericBody(Body(first.Text)) && NumericBody(body))
            return first;
        if (second.Score >= .85f && body.ContainsAnyInRange('가', '힣'))
        {
            if (first.Score >= .95f && NumericBody(Body(first.Text)))
            {
                var digits = Body(first.Text);
                int digitCount = 0;
                foreach (char c in body) if (char.IsAsciiDigit(c)) digitCount++;
                return second.Score >= .90f && digitCount == digits.Length &&
                    body.Contains(digits, StringComparison.Ordinal) ? second : first;
            }
            if (MissingSeparator(first.Text) && !MissingSeparator(second.Text)) return second;
        }
        return first.Score >= second.Score ? first : second;
    }

    public void Dispose()
    {
        korean.Dispose();
        general.Dispose();
        detector.Dispose();
    }
}
