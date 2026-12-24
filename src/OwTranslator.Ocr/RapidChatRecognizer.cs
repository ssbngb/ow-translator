using Microsoft.ML.OnnxRuntime;
using OwTranslator.Core.Models;

namespace OwTranslator.Ocr;

internal readonly record struct RapidScanStats(string Path, int Boxes, int Reused, int Korean);

internal sealed class RapidChatRecognizer : IDisposable
{
    internal const float DefaultTextScore = 0.5f;
    private const int MaxWorkerThreads = 2;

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
        // Detector sees a fixed capture-region shape every frame: enable ORT memory pattern & arena
        // so it does not malloc/free ~25 MiB of intermediate activations on every scan.
        using var detOptions = CreateSessionOptions(threads: MaxWorkerThreads, fixedInputShape: true);
        detector = new(detection, detOptions);
        try
        {
            // Recognizers see dynamic widths: disable arena/pattern to avoid working-set fragmentation,
            // and cap concurrency for Win10 4-6 core CPUs running Overwatch 2.
            using var recOptions = CreateSessionOptions(threads: 1, fixedInputShape: false);
            general = new(generalModel, generalKeys, recOptions);
            korean = new(koreanModel, koreanKeys, recOptions);
        }
        catch
        {
            general?.Dispose();
            detector.Dispose();
            throw;
        }
    }

    internal static SessionOptions CreateSessionOptions(int threads, bool fixedInputShape = false)
    {
        var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            IntraOpNumThreads = threads,
            InterOpNumThreads = 1,
            EnableMemoryPattern = fixedInputShape,
            EnableCpuMemArena = fixedInputShape
        };
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        return options;
    }

    public IReadOnlyList<OcrLine> Read(CaptureFrame frame, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int reused = 0, retries = 0;
        var boxes = detector.Detect(frame, maxSide: 640, boxThresh: 0.28f, boxScoreThresh: 0.45f,
            unclipRatio: 1.40f, extendChatRows: true);
        var lines = new OcrLine?[boxes.Count];
        var verifiedTimes = new long[boxes.Count];

        // Resolve cache hits sequentially so staggered TTL refresh is 100% deterministic
        // (oldest expired row first) and Parallel.For only runs on genuine cache misses.
        var cached = cache.MatchBoxes(frame, boxes);
        var misses = new List<int>(boxes.Count);
        for (int i = 0; i < boxes.Count; i++)
        {
            if (cached[i] is { } hit)
            {
                reused++;
                lines[i] = new OcrLine(hit.Text, boxes[i]);
                verifiedTimes[i] = hit.VerifiedAtMs;
            }
            else if (boxes[i].Width >= 3 && boxes[i].Height >= 5)
            {
                misses.Add(i);
            }
        }

        void RecognizeBox(int i)
        {
            var bounds = boxes[i];
            var first = general.Read(frame, bounds);
            token.ThrowIfCancellationRequested();
            (string Text, float Score) best = (first.Text, first.Score);

            if (ShouldRecheckBodyKorean(first, out string prefix, out string body, out double bodyFrac))
            {
                Interlocked.Increment(ref retries);
                var bodyCrop = BuildBodyCrop(frame, bounds, bodyFrac);
                var koreanBody = ReadKoreanBody(frame, bounds, bodyCrop);
                best = CombinePrefixAndKoreanBody(first, prefix, body, BodyScoreOf(first), koreanBody);
            }
            else if (first.TryFindBracketWithoutColon(out string bracketPrefix, out string remainder,
                out float prefixScore, out float remScore, out double afterBracketFrac) &&
                prefixScore >= 0.85f &&
                (remainder.Length == 0 || remScore < 0.95f || remainder.Length <= 4))
            {
                Interlocked.Increment(ref retries);
                var tailCrop = BuildBodyCrop(frame, bounds, afterBracketFrac);
                var koreanTail = ReadKoreanBody(frame, bounds, tailCrop);
                string cleaned = CleanBodyEdgeNoise(koreanTail.Text);
                if (koreanTail.Score >= 0.72f && cleaned.Length > 0 && ContainsHangul(cleaned))
                    best = ($"{bracketPrefix}:{cleaned}", Math.Min(prefixScore, koreanTail.Score));
            }

            // Full-line Korean fallback ONLY when the prefix itself failed or had no bracket structure
            // (for example, a pure Korean player nickname + Korean body).
            if (best == (first.Text, first.Score) && NeedsFullLineKorean(first))
            {
                Interlocked.Increment(ref retries);
                double inset = bounds.Height / 14.0;
                var tight = bounds.Height > 14
                    ? new RectD(bounds.Left, bounds.Top + inset, bounds.Right, bounds.Bottom - inset)
                    : bounds;
                var second = korean.Read(frame, tight);
                best = Select((first.Text, first.Score), (second.Text, second.Score));
            }

            if (best.Score >= DefaultTextScore && best.Text.Length > 0)
            {
                lines[i] = new OcrLine(best.Text, bounds);
                verifiedTimes[i] = frame.CapturedAtMs;
            }
        }

        if (misses.Count == 1)
            RecognizeBox(misses[0]);
        else if (misses.Count > 1)
            Parallel.For(0, misses.Count, new ParallelOptions { MaxDegreeOfParallelism = MaxWorkerThreads, CancellationToken = token },
                idx => RecognizeBox(misses[idx]));
        token.ThrowIfCancellationRequested();
        Stats = new("detected", boxes.Count, reused, retries);
        var keptLines = new List<OcrLine>(boxes.Count);
        var keptTimes = new List<long>(boxes.Count);
        for (int i = 0; i < lines.Length; i++)
            if (lines[i] is { } line)
            {
                keptLines.Add(line);
                keptTimes.Add(verifiedTimes[i]);
            }
        return cache.Save(frame, keptLines.ToArray(), keptTimes.ToArray());
    }

    private static float BodyScoreOf(RapidDecodedLine line) =>
        line.TryFindPrefixColon(out _, out _, out _, out float bodyScore, out _) ? bodyScore : line.Score;

    private (string Text, float Score) ReadKoreanBody(CaptureFrame frame, RectD lineBounds, RectD bodyCrop)
    {
        var raw = korean.Read(frame, bodyCrop);
        var rawClean = (CleanBodyEdgeNoise(raw.Text), raw.Score);
        // For short or low-confidence bodies over translucent OW chat backgrounds, isolate the
        // channel-colored foreground ink onto clean white padding so bare jamo and small Hangul
        // are not drowned by bright moving 3D scenery.
        bool shortCrop = bodyCrop.Width <= lineBounds.Height * 4.5;
        if ((rawClean.Score >= 0.92f && ContainsHangul(rawClean.Item1)) ||
            (!shortCrop && rawClean.Score >= 0.86f))
            return rawClean;

        var channel = RapidImageOps.DominantChatChannel(frame, lineBounds, out _);
        if (channel != ChatChannel.Unknown &&
            RapidImageOps.TryBuildChannelMatteCrop(frame, bodyCrop, channel) is { } matte)
        {
            var matted = korean.Read(matte, new RectD(0, 0, matte.Width, matte.Height));
            var matteClean = (CleanBodyEdgeNoise(matted.Text), matted.Score);
            if (matteClean.Item1.Length > 0 &&
                (ContainsHangul(matteClean.Item1) && !ContainsHangul(rawClean.Item1) && matteClean.Score >= 0.70f ||
                 matteClean.Score > rawClean.Score + 0.04f))
                return matteClean;
        }
        return rawClean;
    }

    private static string CleanBodyEdgeNoise(string text)
    {
        var span = text.AsSpan().Trim();
        while (!span.IsEmpty && span[0] is ':' or '：' or ']' or '］' or '】' or '·' or '…' or '‘' or '’' or '\'' or ' ')
            span = span[1..];
        return span.Trim().ToString();
    }

    private static RectD BuildBodyCrop(CaptureFrame frame, RectD lineBounds, double bodyStartFraction)
    {
        double h = lineBounds.Height;
        int estX = (int)Math.Round(lineBounds.Left + lineBounds.Width * bodyStartFraction);
        double left = SnapBodyLeftAfterColon(frame, lineBounds, estX);
        double right = Math.Min(frame.Width, lineBounds.Right + Math.Max(2.0, h * 0.12));
        double inset = h > 14 ? h / 14.0 : 0;
        return new RectD(left, lineBounds.Top + inset, Math.Max(left + 4, right),
            Math.Max(lineBounds.Top + inset + 4, lineBounds.Bottom - inset));
    }

    private static double SnapBodyLeftAfterColon(CaptureFrame frame, RectD lineBounds, int estX)
    {
        double h = lineBounds.Height;
        int y0 = Math.Clamp((int)Math.Floor(lineBounds.Top + h * 0.12), 0, frame.Height - 1);
        int y1 = Math.Clamp((int)Math.Ceiling(lineBounds.Bottom - h * 0.12), y0 + 1, frame.Height);
        int searchStart = Math.Clamp(estX - (int)Math.Round(h * 0.28), (int)Math.Floor(lineBounds.Left), frame.Width - 1);
        int searchEnd = Math.Clamp(estX + (int)Math.Round(h * 0.55), searchStart + 1, frame.Width);

        var channel = RapidImageOps.DominantChatChannel(frame, lineBounds, out _);
        var data = frame.BgraData;
        bool HasInk(int x)
        {
            for (int y = y0; y < y1; y++)
            {
                int p = y * frame.Stride + x * 4;
                if (channel != ChatChannel.Unknown)
                {
                    if (RapidImageOps.ClassifyChatInk(data[p + 2], data[p + 1], data[p], minHigh: 105, minChroma: 30) == channel)
                        return true;
                }
                else if (Math.Max(data[p], Math.Max(data[p + 1], data[p + 2])) >= 150)
                {
                    return true;
                }
            }
            return false;
        }

        // Find the widest ink-free gap near the colon (between `:` and the first body character).
        int bestGapStart = -1, bestGapLen = 0;
        int curStart = -1, curLen = 0;
        for (int x = searchStart; x < searchEnd; x++)
        {
            if (!HasInk(x))
            {
                if (curStart < 0) curStart = x;
                curLen++;
                if (curLen > bestGapLen)
                {
                    bestGapLen = curLen;
                    bestGapStart = curStart;
                }
            }
            else
            {
                curStart = -1;
                curLen = 0;
            }
        }

        if (bestGapStart >= 0 && bestGapLen >= 2)
        {
            int gapEnd = bestGapStart + bestGapLen;
            return Math.Clamp(gapEnd - 1.5, lineBounds.Left, Math.Max(lineBounds.Left, lineBounds.Right - 6));
        }
        return Math.Clamp(estX + h * 0.06, lineBounds.Left, Math.Max(lineBounds.Left, lineBounds.Right - 6));
    }

    internal static bool ShouldRecheckBodyKorean(RapidDecodedLine general, out string prefix, out string body, out double bodyStartFraction)
    {
        if (!general.TryFindPrefixColon(out prefix, out body, out float prefixScore, out float bodyScore, out bodyStartFraction))
            return false;
        if (prefixScore < 0.80f) return false;
        if (body.Length == 0 || bodyScore < 0.95f) return true;
        // Short bodies (<= 4 chars) can be Korean jamo/numbers hallucinated cleanly as Han/digits/symbols (e.g. "1日", "20", "2奇").
        if (body.Length <= 4)
        {
            if (NumericBody(body) || char.IsAsciiDigit(body[0])) return true;
            foreach (char c in body)
                if (!IsStandardChineseOrJapaneseChar(c) && !char.IsAsciiLetter(c) && !char.IsWhiteSpace(c))
                    return true;
            // Short 1-2 char Han (like "日", "天") can be misread 2-char Korean jamo (ㄲㅂ / ㅇㅈ).
            if (body.Length <= 2 && body.AsSpan().ContainsAnyInRange('一', '鿿'))
                return true;
        }
        return false;
    }

    internal static (string Text, float Score) CombinePrefixAndKoreanBody(
        RapidDecodedLine general, string prefix, string generalBody, float generalBodyScore,
        (string Text, float Score) koreanBody)
    {
        string ko = CleanBodyEdgeNoise(koreanBody.Text);
        if (ko.Length == 0 || koreanBody.Score < DefaultTextScore)
            return (general.Text, general.Score);

        bool koHasHangul = ContainsHangul(ko);
        if (generalBody.Length == 0)
            return koHasHangul || koreanBody.Score >= 0.70f ? (prefix + ko, koreanBody.Score) : (general.Text, general.Score);

        // Guard against Korean dropping a Chinese/Japanese suffix on a numeric callout (e.g. "3人" -> "3").
        if (generalBodyScore >= 0.95f && !NumericBody(generalBody) && NumericBody(ko))
            return (general.Text, general.Score);

        // Preserve digits when expanding a confident numeric body (e.g. "90" -> "궁 90퍼").
        if (generalBodyScore >= 0.95f && NumericBody(generalBody))
        {
            if (koHasHangul && koreanBody.Score >= 0.85f && SameDigits(generalBody, ko))
                return (prefix + ko, koreanBody.Score);
            // Allow bare jamo like "ㄹㅇ" misread as "20" if Korean is very confident and has Hangul.
            if (koHasHangul && koreanBody.Score >= 0.85f && !ContainsAsciiDigit(ko) && generalBody.Length <= 2)
                return (prefix + ko, koreanBody.Score);
            return (general.Text, general.Score);
        }

        if (koHasHangul)
        {
            // When general body was high-confidence Han/Kana/Latin, require strong Korean score.
            float minRequired = generalBodyScore >= 0.95f ? 0.85f : 0.72f;
            if (koreanBody.Score >= minRequired)
                return (prefix + ko, koreanBody.Score);
        }

        return koreanBody.Score > generalBodyScore + 0.08f
            ? (prefix + ko, koreanBody.Score)
            : (general.Text, general.Score);
    }

    private static bool NeedsFullLineKorean(RapidDecodedLine general)
    {
        if (general.TryFindPrefixColon(out _, out _, out float prefixScore, out _, out _))
            return prefixScore < 0.82f;
        return NeedsKorean((general.Text, general.Score));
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

    private static bool ContainsAsciiDigit(ReadOnlySpan<char> text)
    {
        foreach (char c in text) if (char.IsAsciiDigit(c)) return true;
        return false;
    }

    private static bool SameDigits(ReadOnlySpan<char> digits, ReadOnlySpan<char> candidate)
    {
        int count = 0;
        foreach (char c in candidate) if (char.IsAsciiDigit(c)) count++;
        return count == digits.Length && candidate.Contains(digits, StringComparison.Ordinal);
    }

    private static bool ContainsHangul(ReadOnlySpan<char> text) =>
        text.ContainsAnyInRange('가', '힣') || text.ContainsAnyInRange('ㄱ', 'ㅎ') || text.ContainsAnyInRange('ㅏ', 'ㅣ');

    private static bool IsStandardChineseOrJapaneseChar(char c) =>
        c is (>= '一' and <= '鿿') or (>= '\u3040' and <= '\u30FF');

    private static ReadOnlySpan<char> Body(string text)
    {
        int separator = text.AsSpan().IndexOfAny(':', '：');
        if (separator < 0 && text.StartsWith('[') && text.TrimEnd().EndsWith(']')) return default;
        return text.AsSpan(separator + 1).Trim();
    }

    internal static (string Text, float Score) Select((string Text, float Score) first, (string Text, float Score) second)
    {
        bool firstBody = !Body(first.Text).IsEmpty, secondBody = !Body(second.Text).IsEmpty;
        var prefix = first.Text.AsSpan().TrimEnd();
        if (!firstBody && secondBody && first.Score >= .9f && second.Score >= .85f &&
            first.Text.StartsWith('[') && first.Text.IndexOf(']') > 1 &&
            (prefix.EndsWith("]:") || prefix.EndsWith("]：")) &&
            (second.Text.StartsWith("[]:", StringComparison.Ordinal) || second.Text.StartsWith("[]：", StringComparison.Ordinal)) &&
            ContainsHangul(Body(second.Text)))
            return (string.Concat(prefix, Body(second.Text)), Math.Min(first.Score, second.Score));
        if (firstBody != secondBody && Math.Min(first.Score, second.Score) >= DefaultTextScore)
            return firstBody ? first : second;
        var body = Body(second.Text);
        if (first.Score >= .95f && firstBody && !NumericBody(Body(first.Text)) && NumericBody(body))
            return first;
        if (second.Score >= .85f && ContainsHangul(body))
        {
            if (first.Score >= .95f && NumericBody(Body(first.Text)))
                return second.Score >= .90f && SameDigits(Body(first.Text), body) ? second : first;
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
