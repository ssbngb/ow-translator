using System.Runtime.InteropServices;
using System.Text;
using OwTranslator.Core.Models;
using OwTranslator.Core.Parsing;
using OwTranslator.Ocr.Imaging;

namespace OwTranslator.Ocr.OneOcr;

internal readonly record struct OcrWordToken(string Text, RectD Box, float Confidence);

internal readonly record struct PrefixCropSpec(int X, int Y, int Width, int Height, float MinConfidence,
    int OpenBracketIndex, int CloseBracketIndex, string OldSender);

internal static class OneOcrSenderPrefixRecovery
{
    internal const float LowConfidenceThreshold = 0.72f;
    internal const float MinAcceptedConfidence = 0.80f;
    internal const float MinConfidenceGain = 0.15f;
    internal const float MinAsciiAcceptedConfidence = 0.90f;
    internal const float MinBracketlessEastAsianConfidence = 0.85f;
    internal const float MinBracketlessConfidenceGain = 0.20f;

    private static readonly char[] OpenBrackets = ['[', '［', '(', '（', '【'];
    private static readonly char[] CloseBrackets = [']', '］', ')', '）', '】'];
    private static readonly char[] ColonChars = [':', '：'];

    internal static bool MayNeedRecovery(string lineText) =>
        TryLocatePrefixSpan(lineText, out _, out _, out _);

    internal static bool TryBuildCropSpec(string lineText, IReadOnlyList<OcrWordToken> words,
        int imageWidth, int imageHeight, out PrefixCropSpec spec, int minTop = 0, int maxBottom = int.MaxValue)
    {
        spec = default;
        if (string.IsNullOrWhiteSpace(lineText) || words.Count == 0 || imageWidth <= 0 || imageHeight <= 0)
            return false;
        if (!TryLocatePrefixSpan(lineText, out int openIdx, out int closeIdx, out string oldSender))
            return false;

        float minSenderConf = 1f;
        int senderWordCount = 0;
        double px0 = double.PositiveInfinity, py0 = double.PositiveInfinity, px1 = 0, py1 = 0;
        bool sawOpen = false;
        bool closed = false;
        double? nextWordLeft = null;

        for (int i = 0; i < words.Count; i++)
        {
            var word = words[i];
            if (word.Box.IsEmpty || !float.IsFinite(word.Confidence)) continue;
            string wt = word.Text;
            int contentStart = 0;
            if (!sawOpen)
            {
                int openPos = wt.IndexOfAny(OpenBrackets);
                if (openPos < 0) continue;
                sawOpen = true;
                contentStart = openPos + 1;
            }
            int closePos = FindPrefixClosingBracketInWord(wt, words, i);
            ReadOnlySpan<char> beforeClose = closePos >= contentStart
                ? wt.AsSpan(contentStart, closePos - contentStart)
                : wt.AsSpan(contentStart);
            if (HasSenderContent(beforeClose))
            {
                minSenderConf = Math.Min(minSenderConf, word.Confidence);
                senderWordCount++;
            }

            if (closePos >= contentStart)
            {
                // If body text is glued into the same word token after "]:" (e.g. "]:67" or "[Tht]:hi"),
                // we cannot cleanly isolate the prefix box without including body characters.
                if (HasBodyAfterClosingBracket(wt.AsSpan(closePos + 1)))
                    return false;
                px0 = Math.Min(px0, word.Box.Left);
                py0 = Math.Min(py0, word.Box.Top);
                px1 = Math.Max(px1, word.Box.Right);
                py1 = Math.Max(py1, word.Box.Bottom);
                if (i + 1 < words.Count && !words[i + 1].Box.IsEmpty)
                    nextWordLeft = words[i + 1].Box.Left;
                closed = true;
                break;
            }

            px0 = Math.Min(px0, word.Box.Left);
            py0 = Math.Min(py0, word.Box.Top);
            px1 = Math.Max(px1, word.Box.Right);
            py1 = Math.Max(py1, word.Box.Bottom);
        }

        if (!closed || senderWordCount == 0 || minSenderConf >= LowConfidenceThreshold ||
            !double.IsFinite(px0) || !double.IsFinite(py0) || px1 <= px0 || py1 <= py0)
            return false;

        double height = Math.Max(1.0, py1 - py0);
        int padX = Math.Max(4, (int)Math.Round(height * 0.25));
        int padY = Math.Max(4, (int)Math.Round(height * 0.25));
        int clampedMinTop = Math.Clamp(minTop, 0, imageHeight);
        int clampedMaxBottom = Math.Clamp(maxBottom, clampedMinTop, imageHeight);
        int cx0 = Math.Max(0, (int)Math.Floor(px0) - padX);
        int cy0 = Math.Max(clampedMinTop, (int)Math.Floor(py0) - padY);
        int maxRight = nextWordLeft is double nextLeft && nextLeft > px1
            ? Math.Min(imageWidth, (int)Math.Floor(nextLeft))
            : imageWidth;
        int cx1 = Math.Min(maxRight, Math.Max((int)Math.Ceiling(px1), Math.Min(maxRight, (int)Math.Ceiling(px1) + padX)));
        int cy1 = Math.Min(clampedMaxBottom, (int)Math.Ceiling(py1) + padY);
        int cw = cx1 - cx0;
        int ch = cy1 - cy0;
        if (cw < 16 || ch < 12) return false;

        spec = new(cx0, cy0, cw, ch, minSenderConf, openIdx, closeIdx, oldSender);
        return true;
    }

    internal static bool TryApplyRecoveredPrefix(string originalLineText, PrefixCropSpec spec,
        string cropLineText, IReadOnlyList<OcrWordToken> cropWords, out string updatedLineText)
    {
        updatedLineText = originalLineText;
        if (string.IsNullOrWhiteSpace(cropLineText) || cropWords.Count == 0)
            return false;

        string trimmed = cropLineText.Trim();
        int cOpen = trimmed.IndexOfAny(OpenBrackets);
        int cClose = cOpen is >= 0 and <= 2 ? trimmed.IndexOfAny(CloseBrackets, cOpen + 1) : -1;
        if (cOpen is >= 0 and <= 2 && cClose > cOpen + 1)
        {
            string newSender = trimmed[(cOpen + 1)..cClose].Trim();
            if (!IsValidRecoveredSender(newSender, spec.OldSender))
                return false;

            float newMinConf = 1f;
            int newSenderWords = 0;
            bool sawOpen = false;
            foreach (var word in cropWords)
            {
                if (!float.IsFinite(word.Confidence)) continue;
                ReadOnlySpan<char> span = word.Text.AsSpan();
                if (!sawOpen)
                {
                    int openPos = span.IndexOfAny(OpenBrackets);
                    if (openPos < 0) continue;
                    sawOpen = true;
                    span = span[(openPos + 1)..];
                }
                int closePos = span.IndexOfAny(CloseBrackets);
                ReadOnlySpan<char> beforeClose = closePos >= 0 ? span[..closePos] : span;
                if (HasSenderContent(beforeClose))
                {
                    newMinConf = Math.Min(newMinConf, word.Confidence);
                    newSenderWords++;
                }
                if (closePos >= 0) break;
            }

            if (newSenderWords == 0 || newMinConf < MinAcceptedConfidence ||
                newMinConf < spec.MinConfidence + MinConfidenceGain)
                return false;
            if (!HasNonAsciiLetter(newSender) && newMinConf < MinAsciiAcceptedConfidence)
                return false;

            updatedLineText = ReplaceSender(originalLineText, spec, newSender);
            return true;
        }

        // On bright/low-contrast backgrounds (snow/sky), thin '[' and ']' strokes can drop out in the tight crop
        // while the East Asian sender glyphs recover cleanly (e.g. "あおい:", "てんい!"). Accept only pure East Asian
        // core text at elevated confidence.
        string stripped = TrimBracketlessEdges(trimmed);
        if (!IsValidRecoveredSender(stripped, spec.OldSender) || !IsPureEastAsianSender(stripped))
            return false;

        float eaMinConf = 1f;
        int eaWords = 0;
        foreach (var word in cropWords)
        {
            if (!float.IsFinite(word.Confidence) || !ContainsEastAsianRune(word.Text)) continue;
            eaMinConf = Math.Min(eaMinConf, word.Confidence);
            eaWords++;
        }
        if (eaWords == 0 || eaMinConf < MinBracketlessEastAsianConfidence ||
            eaMinConf < spec.MinConfidence + MinBracketlessConfidenceGain)
            return false;

        updatedLineText = ReplaceSender(originalLineText, spec, stripped);
        return true;
    }

    private static string ReplaceSender(string originalLineText, PrefixCropSpec spec, string newSender) =>
        string.Concat(
            originalLineText.AsSpan(0, spec.OpenBracketIndex + 1),
            newSender,
            originalLineText.AsSpan(spec.CloseBracketIndex));

    private static bool TryLocatePrefixSpan(string lineText, out int openIdx, out int closeIdx, out string oldSender)
    {
        openIdx = -1;
        closeIdx = -1;
        oldSender = "";
        int i = ChatLinePrefixRecognizer.FindLeadingBracketStart(lineText);
        if (i < 0 || Array.IndexOf(OpenBrackets, lineText[i]) < 0)
            return false;
        openIdx = i;

        var parsed = ChatLinePrefixRecognizer.Recognize(lineText);
        if (parsed.Kind == ChatLinePrefixKind.Player && !string.IsNullOrEmpty(parsed.SenderName) && !string.IsNullOrEmpty(parsed.Body))
        {
            closeIdx = lineText.IndexOfAny(CloseBrackets, openIdx + 1);
            if (closeIdx <= openIdx + 1) return false;
            oldSender = parsed.SenderName;
            return true;
        }

        // Recover corrupted bracket prefixes where Latin bias inserted a stray '(' or ']' inside "[...]:"
        // (e.g. "[(3]: nice shot" or "[]1-]: nice shot"), while skipping VoiceWheel / System / "[Name] (Hero):".
        if (parsed.Kind != ChatLinePrefixKind.Ambiguous)
            return false;
        int limit = Math.Min(lineText.Length, openIdx + 36);
        int colonIdx = lineText.IndexOfAny(ColonChars, openIdx + 2, limit - (openIdx + 2));
        if (colonIdx <= openIdx + 2) return false;
        if (lineText.AsSpan(colonIdx + 1).IsWhiteSpace()) return false;
        int c = colonIdx - 1;
        while (c > openIdx && char.IsWhiteSpace(lineText[c])) c--;
        if (c <= openIdx + 1 || Array.IndexOf(CloseBrackets, lineText[c]) < 0) return false;
        // Skip "[Name] (InventedHero):" parenthetical wheel-like shapes.
        if (lineText[c] is ')' or '）' && lineText.AsSpan(openIdx + 1, c - openIdx - 1).IndexOfAny([']', '］', '】']) >= 0)
            return false;
        string rawSender = lineText[(openIdx + 1)..c].Trim();
        if (rawSender.Length == 0) return false;
        closeIdx = c;
        oldSender = rawSender;
        return true;
    }

    private static int FindPrefixClosingBracketInWord(string wt, IReadOnlyList<OcrWordToken> words, int wordIndex)
    {
        int lastClose = wt.LastIndexOfAny(CloseBrackets);
        if (lastClose < 0) return -1;
        // Prefer a closing bracket followed by ':' or '：' (with optional body glued, which caller checks).
        int colonAfter = wt.IndexOfAny(ColonChars, lastClose + 1);
        if (colonAfter >= 0 && wt.AsSpan(lastClose + 1, colonAfter - lastClose - 1).IsWhiteSpace())
            return lastClose;
        // Or closing bracket at the end of the word when the next word starts with ':' or '：'.
        if (wt.AsSpan(lastClose + 1).IsWhiteSpace() && wordIndex + 1 < words.Count)
        {
            string next = words[wordIndex + 1].Text.TrimStart();
            if (next.Length > 0 && Array.IndexOf(ColonChars, next[0]) >= 0)
                return lastClose;
        }
        // Fallback: if this is the first close bracket in a normal clean prefix word with no stray inner close bracket
        int firstClose = wt.IndexOfAny(CloseBrackets);
        return firstClose == lastClose ? lastClose : -1;
    }

    private static bool IsValidRecoveredSender(string newSender, string oldSender)
    {
        if (newSender.Length == 0 || string.Equals(newSender, oldSender, StringComparison.Ordinal))
            return false;
        foreach (var rune in newSender.Normalize(NormalizationForm.FormKC).EnumerateRunes())
            if (IsInvalidSenderChar(rune.Value))
                return false;
        return true;
    }

    private static string TrimBracketlessEdges(string text)
    {
        int start = 0, end = text.Length;
        while (start < end && (char.IsWhiteSpace(text[start]) || Array.IndexOf(OpenBrackets, text[start]) >= 0 || text[start] is '|' or '¦'))
            start++;
        while (end > start && (char.IsWhiteSpace(text[end - 1]) || Array.IndexOf(CloseBrackets, text[end - 1]) >= 0 ||
            text[end - 1] is ':' or '：' or '!' or '！' or '|' or '¦' or '.'))
            end--;
        return text[start..end].Trim();
    }

    private static bool IsPureEastAsianSender(string text)
    {
        int eaLetters = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            int cp = rune.Value;
            if (Rune.IsWhiteSpace(rune)) continue;
            if (IsEastAsianLetter(cp)) eaLetters++;
            else if (cp is not (0x30FC /* ー */ or 0x3005 /* 々 */ or 0x30FB /* ・ */))
                return false;
        }
        return eaLetters >= 1;
    }

    private static bool ContainsEastAsianRune(string text)
    {
        foreach (var rune in text.EnumerateRunes())
            if (IsEastAsianLetter(rune.Value))
                return true;
        return false;
    }

    private static bool IsEastAsianLetter(int cp) =>
        LanguageDetector.IsKana(cp) || LanguageDetector.IsHan(cp) || LanguageDetector.IsHangul(cp);

    private static bool HasSenderContent(ReadOnlySpan<char> text)
    {
        foreach (char c in text)
            if (Array.IndexOf(OpenBrackets, c) < 0 && Array.IndexOf(CloseBrackets, c) < 0 &&
                c is not (':' or '：' or ' '))
                return true;
        return false;
    }

    private static bool HasBodyAfterClosingBracket(ReadOnlySpan<char> text)
    {
        foreach (char c in text)
            if (c is not (':' or '：' or ' '))
                return true;
        return false;
    }

    private static bool HasNonAsciiLetter(string text)
    {
        foreach (var rune in text.EnumerateRunes())
            if (rune.Value > 0x7F && Rune.IsLetter(rune))
                return true;
        return false;
    }

    private static bool IsInvalidSenderChar(int cp) =>
        cp == Rune.ReplacementChar.Value ||
        cp is '\\' or '`' or '{' or '}' or '|' or '§' or '¦' or '¬' or
            '[' or ']' or '［' or '］' or '(' or ')' or '（' or '）' or '【' or '】' or
            ':' or '：' or '\r' or '\n';
}

internal sealed class OneOcrNativeStatusException(long status)
    : Exception($"ScreenSketch OCR returned native status {status}.");

/// <summary>The native runtime is owned by the single-threaded worker request loop.</summary>
public sealed class OneOcrNativeEngine : IDisposable
{
    // The fixed initialization argument for the ScreenSketch model format.
    private const string ModelArgument = "kj)TGtrK>f]b[Piow.gU+nC@s\"\"\"\"\"\"4";

    [StructLayout(LayoutKind.Sequential)]
    private struct Image
    {
        public int Type, Width, Height, Reserved;
        public long Step;
        public nint Pixels;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Quad
    {
        public float X1, Y1, X2, Y2, X3, Y3, X4, Y4;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long Create(out long handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long SetByte(long handle, byte value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long SetCount(long handle, long value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long CreatePipeline([MarshalAs(UnmanagedType.LPUTF8Str)] string model,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string argument, long options, out long pipeline);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long Run(long pipeline, in Image image, long options, out long result);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long Count(long result, out long count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long LineAt(long result, long index, out long line);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long LineValue(long line, out nint pointer);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long WordConfidence(long word, out float confidence);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void Release(long handle);

    private const int MaxPrefixRecoveriesPerFrame = 8;
    private const int MaxPrefixCandidatesPerFrame = 16;

    private nint library;
    private long init, pipeline, processOptions;
    private readonly Run recognize;
    private readonly Count lineCount;
    private readonly LineAt lineAt;
    private readonly LineValue content, boundingBox;
    private readonly Count? wordCount;
    private readonly LineAt? wordAt;
    private readonly LineValue? wordContent, wordBoundingBox;
    private readonly WordConfidence? wordConfidence;
    private readonly bool hasWordApi;
    private readonly Release releaseResult, releaseInit, releasePipeline, releaseOptions;

    public OneOcrNativeEngine(OneOcrRuntime runtime)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("The ScreenSketch OCR binding requires x64.");
        library = NativeLibrary.Load(Path.Combine(runtime.DirectoryPath, "oneocr.dll"),
            typeof(OneOcrNativeEngine).Assembly, DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32);
        try
        {
            releaseResult = Bind<Release>("ReleaseOcrResult");
            releaseInit = Bind<Release>("ReleaseOcrInitOptions");
            releasePipeline = Bind<Release>("ReleaseOcrPipeline");
            releaseOptions = Bind<Release>("ReleaseOcrProcessOptions");
            recognize = Bind<Run>("RunOcrPipeline");
            lineCount = Bind<Count>("GetOcrLineCount");
            lineAt = Bind<LineAt>("GetOcrLine");
            content = Bind<LineValue>("GetOcrLineContent");
            boundingBox = Bind<LineValue>("GetOcrLineBoundingBox");
            wordCount = TryBind<Count>("GetOcrLineWordCount");
            wordAt = TryBind<LineAt>("GetOcrWord");
            wordContent = TryBind<LineValue>("GetOcrWordContent");
            wordBoundingBox = TryBind<LineValue>("GetOcrWordBoundingBox");
            wordConfidence = TryBind<WordConfidence>("GetOcrWordConfidence");
            hasWordApi = wordCount != null && wordAt != null && wordContent != null &&
                wordBoundingBox != null && wordConfidence != null;
            Check(Bind<Create>("CreateOcrInitOptions")(out init));
            Check(Bind<SetByte>("OcrInitOptionsSetUseModelDelayLoad")(init, 0));
            Check(Bind<CreatePipeline>("CreateOcrPipeline")(Path.Combine(runtime.DirectoryPath, "oneocr.onemodel"),
                ModelArgument, init, out pipeline));
            Check(Bind<Create>("CreateOcrProcessOptions")(out processOptions));
            Check(Bind<SetCount>("OcrProcessOptionsSetMaxRecognitionLineCount")(processOptions, 1000));
        }
        catch { Dispose(); throw; }
    }

    private T Bind<T>(string name) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, name));

    private T? TryBind<T>(string name) where T : Delegate =>
        NativeLibrary.TryGetExport(library, name, out nint address)
            ? Marshal.GetDelegateForFunctionPointer<T>(address)
            : null;

    private static void Check(long status)
    {
        if (status != 0) throw new OneOcrNativeStatusException(status);
    }

    // ListenAsync processes one request at a time and waits for native result cleanup.
    private byte[]? scaledPixels;
    private byte[]? prefixCropPixels;
    public IReadOnlyList<OcrLine> Recognize(CaptureFrame frame, double scaleOverride, bool includeGeometry)
    {
        ObjectDisposedException.ThrowIf(library == 0, this);
        var input = OcrImagePreprocessor.ResizeInto(frame, scaleOverride == 0 ? 1.5 : scaleOverride, scaledPixels);
        scaledPixels = input.BgraData;
        var pinned = GCHandle.Alloc(input.BgraData, GCHandleType.Pinned);
        long result = 0;
        List<OcrLine> lines;
        List<RectD> scaledBoxes;
        List<(int Index, string Text, RectD Box, List<OcrWordToken> Words)>? candidates = null;
        try
        {
            var image = new Image { Type = 3, Width = input.Width, Height = input.Height,
                Step = input.Stride, Pixels = pinned.AddrOfPinnedObject() };
            Check(recognize(pipeline, image, processOptions, out result));
            Check(lineCount(result, out long count));
            if (count is < 0 or > 1000) throw new InvalidDataException("Invalid native line count.");
            lines = new List<OcrLine>((int)count);
            scaledBoxes = new List<RectD>((int)count);
            for (long i = 0; i < count; i++)
            {
                Check(lineAt(result, i, out long line));
                Check(content(line, out nint textPointer));
                Check(boundingBox(line, out nint boxPointer));
                if (boxPointer == 0 || Marshal.PtrToStringUTF8(textPointer) is not { Length: > 0 } text) continue;
                var box = Marshal.PtrToStructure<Quad>(boxPointer);
                var scaled = BBoxNormalizer.FromPolygon((box.X1, box.Y1), (box.X2, box.Y2),
                    (box.X3, box.Y3), (box.X4, box.Y4));
                var original = BBoxNormalizer.ToOriginal(scaled, frame.Width, frame.Height, input.Width, input.Height);
                if (original.IsEmpty) continue;
                int lineIndex = lines.Count;
                lines.Add(new OcrLine(text, original)
                {
                    NativeGeometry = includeGeometry ? new(box.X1, box.Y1, box.X2, box.Y2, box.X3, box.Y3,
                        box.X4, box.Y4, input.Width, input.Height) : null
                });
                scaledBoxes.Add(scaled);
                if (hasWordApi && (candidates?.Count ?? 0) < MaxPrefixCandidatesPerFrame &&
                    OneOcrSenderPrefixRecovery.MayNeedRecovery(text))
                {
                    var words = ReadLineWords(line);
                    if (words.Count > 0)
                        (candidates ??= []).Add((lineIndex, text, scaled, words));
                }
            }
        }
        finally
        {
            if (result != 0) releaseResult(result);
            pinned.Free();
        }

        if (candidates != null)
        {
            // Prioritize newest bottom-most rows first so a tall chat box never starves active lines.
            candidates.Sort((a, b) => b.Box.Top.CompareTo(a.Box.Top));
            int recoveredCount = 0;
            foreach (var (index, text, box, words) in candidates)
            {
                if (recoveredCount >= MaxPrefixRecoveriesPerFrame) break;
                var (minTop, maxBottom) = ComputeRowVerticalBounds(index, box, scaledBoxes, input.Height);
                if (!OneOcrSenderPrefixRecovery.TryBuildCropSpec(text, words, input.Width, input.Height,
                        out var spec, minTop, maxBottom))
                    continue;
                recoveredCount++;
                if (TryRecoverPrefixText(input, lines[index].Text, spec, out string updated))
                    lines[index] = lines[index] with { Text = updated };
            }
        }
        return lines.OrderBy(l => l.BBox.Top).ThenBy(l => l.BBox.Left).ToArray();
    }

    private static (int MinTop, int MaxBottom) ComputeRowVerticalBounds(int index, RectD box,
        List<RectD> allBoxes, int imageHeight)
    {
        int minTop = 0;
        int maxBottom = imageHeight;
        double myCenterY = (box.Top + box.Bottom) * 0.5;
        for (int i = 0; i < allBoxes.Count; i++)
        {
            if (i == index) continue;
            var other = allBoxes[i];
            if (other.Right <= box.Left || other.Left >= box.Right) continue;
            double otherCenterY = (other.Top + other.Bottom) * 0.5;
            if (otherCenterY < myCenterY && other.Bottom <= myCenterY)
            {
                int mid = (int)Math.Ceiling((other.Bottom + box.Top) * 0.5);
                if (mid > minTop) minTop = mid;
            }
            else if (otherCenterY > myCenterY && other.Top >= myCenterY)
            {
                int mid = (int)Math.Floor((box.Bottom + other.Top) * 0.5);
                if (mid < maxBottom) maxBottom = mid;
            }
        }
        if (minTop >= (int)Math.Floor(box.Top)) minTop = Math.Max(0, (int)Math.Floor(box.Top));
        if (maxBottom <= (int)Math.Ceiling(box.Bottom)) maxBottom = Math.Min(imageHeight, (int)Math.Ceiling(box.Bottom));
        return (minTop, maxBottom);
    }

    private List<OcrWordToken> ReadLineWords(long line)
    {
        var words = new List<OcrWordToken>();
        if (!hasWordApi || wordCount!(line, out long count) != 0 || count is <= 0 or > 256)
            return words;
        for (long i = 0; i < count; i++)
        {
            if (wordAt!(line, i, out long word) != 0) continue;
            if (wordContent!(word, out nint textPtr) != 0 || textPtr == 0) continue;
            if (wordBoundingBox!(word, out nint boxPtr) != 0 || boxPtr == 0) continue;
            if (wordConfidence!(word, out float conf) != 0 || !float.IsFinite(conf)) continue;
            if (Marshal.PtrToStringUTF8(textPtr) is not { Length: > 0 } wordText) continue;
            var q = Marshal.PtrToStructure<Quad>(boxPtr);
            var box = BBoxNormalizer.FromPolygon((q.X1, q.Y1), (q.X2, q.Y2), (q.X3, q.Y3), (q.X4, q.Y4));
            if (!box.IsEmpty) words.Add(new(wordText, box, conf));
        }
        return words;
    }

    private bool TryRecoverPrefixText(ScaledOcrImage input, string originalLineText, PrefixCropSpec spec, out string updated)
    {
        updated = originalLineText;
        const int padX = 12;
        int padY = Math.Max(12, (60 - spec.Height + 1) / 2);
        int cropWidth = spec.Width + padX * 2;
        int cropHeight = spec.Height + padY * 2;
        int cropStride = cropWidth * 4;
        int requiredBytes = cropStride * cropHeight;
        if (prefixCropPixels == null || prefixCropPixels.Length < requiredBytes)
            prefixCropPixels = new byte[requiredBytes];

        // Copy only the target row's tight prefix pixels and border-replicate the outer margin
        // so neighboring chat rows can never bleed into the isolated prefix crop.
        int srcLastY = spec.Y + spec.Height - 1;
        int srcRowBytes = spec.Width * 4;
        int leftOffset = spec.X * 4;
        int rightOffset = (spec.X + spec.Width - 1) * 4;
        for (int y = 0; y < cropHeight; y++)
        {
            int srcY = Math.Clamp(spec.Y + y - padY, spec.Y, srcLastY);
            int srcRow = srcY * input.Stride;
            int dstRow = y * cropStride;
            int lp = srcRow + leftOffset;
            byte lb = input.BgraData[lp], lg = input.BgraData[lp + 1], lr = input.BgraData[lp + 2];
            for (int x = 0; x < padX; x++)
            {
                int dp = dstRow + x * 4;
                prefixCropPixels[dp] = lb;
                prefixCropPixels[dp + 1] = lg;
                prefixCropPixels[dp + 2] = lr;
                prefixCropPixels[dp + 3] = 255;
            }
            Buffer.BlockCopy(input.BgraData, lp, prefixCropPixels, dstRow + padX * 4, srcRowBytes);
            int rp = srcRow + rightOffset;
            byte rb = input.BgraData[rp], rg = input.BgraData[rp + 1], rr = input.BgraData[rp + 2];
            int dstRightStart = dstRow + (padX + spec.Width) * 4;
            for (int x = 0; x < padX; x++)
            {
                int dp = dstRightStart + x * 4;
                prefixCropPixels[dp] = rb;
                prefixCropPixels[dp + 1] = rg;
                prefixCropPixels[dp + 2] = rr;
                prefixCropPixels[dp + 3] = 255;
            }
        }

        var pinned = GCHandle.Alloc(prefixCropPixels, GCHandleType.Pinned);
        long cropResult = 0;
        try
        {
            var cropImage = new Image
            {
                Type = 3,
                Width = cropWidth,
                Height = cropHeight,
                Step = cropStride,
                Pixels = pinned.AddrOfPinnedObject()
            };
            if (recognize(pipeline, cropImage, processOptions, out cropResult) != 0 || cropResult == 0)
                return false;
            if (lineCount(cropResult, out long count) != 0 || count is <= 0 or > 16)
                return false;
            double targetCenterY = cropHeight * 0.5;
            double maxCenterDelta = Math.Max(spec.Height * 0.65, 16.0);
            var cropCandidates = new List<(double Dist, string Text, List<OcrWordToken> Words)>((int)count);
            for (long i = 0; i < count; i++)
            {
                if (lineAt(cropResult, i, out long line) != 0) continue;
                if (content(line, out nint textPtr) != 0 || textPtr == 0) continue;
                if (Marshal.PtrToStringUTF8(textPtr) is not { Length: > 0 } cropText) continue;
                double dist = 0;
                if (boundingBox(line, out nint boxPtr) == 0 && boxPtr != 0)
                {
                    var q = Marshal.PtrToStructure<Quad>(boxPtr);
                    var b = BBoxNormalizer.FromPolygon((q.X1, q.Y1), (q.X2, q.Y2), (q.X3, q.Y3), (q.X4, q.Y4));
                    if (!b.IsEmpty)
                    {
                        dist = Math.Abs((b.Top + b.Bottom) * 0.5 - targetCenterY);
                        if (dist > maxCenterDelta) continue;
                    }
                }
                cropCandidates.Add((dist, cropText, ReadLineWords(line)));
            }
            cropCandidates.Sort((a, b) => a.Dist.CompareTo(b.Dist));
            foreach (var (_, cropText, cropWords) in cropCandidates)
            {
                if (OneOcrSenderPrefixRecovery.TryApplyRecoveredPrefix(originalLineText, spec, cropText, cropWords, out updated))
                    return true;
            }
            return false;
        }
        finally
        {
            if (cropResult != 0) releaseResult(cropResult);
            pinned.Free();
        }
    }

    public void Dispose()
    {
        if (library == 0) return;
        if (processOptions != 0) releaseOptions(processOptions);
        if (pipeline != 0) releasePipeline(pipeline);
        if (init != 0) releaseInit(init);
        NativeLibrary.Free(library);
        library = 0;
    }
}
