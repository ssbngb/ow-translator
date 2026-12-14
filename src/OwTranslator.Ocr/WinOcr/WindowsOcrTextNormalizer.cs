using System.Text;
using OwTranslator.Core.Models;
using OwTranslator.Core.Parsing;

namespace OwTranslator.Ocr.WinOcr;

/// <summary>
/// Reconstructs natural spacing from WinRT OCR output, removing artificial spaces
/// that Windows.Media.Ocr inserts between individual CJK/Japanese words while
/// preserving genuine word boundaries using word bounding-box gaps and script rules.
/// </summary>
internal static class WindowsOcrTextNormalizer
{
    internal static string Normalize(WindowsOcrLine line, string language)
    {
        string primary = PrimarySubtag(language);
        if (line.WordTexts is { Count: > 0 } words && words.Count == line.WordBounds.Count)
            return JoinWords(words, line.WordBounds, primary);
        return NormalizeFallback(line.Text.Trim(), primary);
    }

    private static string JoinWords(IReadOnlyList<string> words, IReadOnlyList<RectD> bounds, string primary)
    {
        bool cjkLanguage = primary is "ja" or "zh";
        var sb = new StringBuilder(words.Count * 2);
        string? prevWord = null;
        RectD prevBox = default;

        for (int i = 0; i < words.Count; i++)
        {
            string word = words[i].Trim();
            if (word.Length == 0) continue;
            var box = bounds[i];
            if (prevWord is not null)
            {
                if (NeedsSpaceBetween(sb, prevWord, prevBox, word, box, cjkLanguage))
                    sb.Append(' ');
            }
            sb.Append(word);
            prevWord = word;
            prevBox = box;
        }

        return sb.ToString().Trim();
    }

    private static bool NeedsSpaceBetween(StringBuilder accumulated, string prevWord, RectD prevBox,
        string nextWord, RectD nextBox, bool cjkLanguage)
    {
        if (!TryLastRune(prevWord, out Rune prev) || !TryFirstRune(nextWord, out Rune next))
            return true;

        // Chat prefix delimiter `]: ` always takes a single space before the message body.
        if (prev.Value is ':' or '：' && EndsWithChatPrefixColon(accumulated))
            return true;

        // Opening bracket never has a space after it; closing bracket or trailing punctuation never has a space before it.
        if (IsOpeningDelimiter(prevWord, prev.Value) || IsClosingOrTightBeforePunctuation(prev.Value, nextWord, next.Value))
            return false;

        double refHeight = Math.Max(1.0, Math.Max(prevBox.Height, nextBox.Height));
        bool validGeometry = !prevBox.IsEmpty && !nextBox.IsEmpty &&
            double.IsFinite(prevBox.Right) && double.IsFinite(nextBox.Left) &&
            double.IsFinite(refHeight) && refHeight > 0;
        double gapRatio = validGeometry ? (nextBox.Left - prevBox.Right) / refHeight : double.NaN;

        bool prevCjk = IsNonSpaceCjk(prev.Value);
        bool nextCjk = IsNonSpaceCjk(next.Value);

        // Adjacent Japanese/Chinese characters (Han/Kana/CJK punctuation) have no inter-word spaces
        // unless separated by a wide intentional gap.
        if (prevCjk && nextCjk)
            return validGeometry && gapRatio > 0.65;

        // Boundary between Han/Kana and Latin/Digit (e.g. "Anaを守って" vs "Ana 在右侧"):
        // use the physical gap ratio to distinguish character kerning (~0.10-0.26) from an intentional space (~0.35+).
        if (prevCjk || nextCjk)
        {
            if (validGeometry) return gapRatio >= 0.30;
            return !cjkLanguage;
        }

        // In ja/zh passes, WinRT may split a single-character ASCII fragment tightly from its neighbor
        // (e.g. "[M" + "ei]" -> "[Mei]"), whereas two multi-letter words (e.g. "Tracer left") keep a space.
        if (cjkLanguage && validGeometry && gapRatio < 0.16 &&
            (((IsSingleAsciiToken(prevWord) || IsSingleAsciiToken(nextWord)) &&
              IsAsciiLetterOrDigit(prev.Value) && IsAsciiLetterOrDigit(next.Value)) ||
             prev.Value is '.' or '\'' or '-' || next.Value is '.' or '\'' or '%' or '?' or '!'))
            return false;

        if (validGeometry && gapRatio < 0.16 && next.Value is '%' or '?' or '!')
            return false;

        return true;
    }

    private static string NormalizeFallback(string text, string primary)
    {
        if (text.Length == 0 || !text.Contains(' ')) return text;
        bool cjkLanguage = primary is "ja" or "zh";
        var sb = new StringBuilder(text.Length);
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == ' ' && sb.Length > 0 && i + 1 < text.Length)
            {
                if (TryLastRune(sb, out Rune prev) && Rune.DecodeFromUtf16(text.AsSpan(i + 1), out Rune next, out _) == System.Buffers.OperationStatus.Done)
                {
                    if (prev.Value is ':' or '：' && EndsWithChatPrefixColon(sb))
                    {
                        sb.Append(c);
                        i++;
                        continue;
                    }
                    if (IsNonSpaceCjk(prev.Value) && IsNonSpaceCjk(next.Value))
                    {
                        i++;
                        continue;
                    }
                    if (cjkLanguage)
                    {
                        char beforePrev = sb.Length >= 2 ? sb[^2] : '\0';
                        char afterNext = i + 2 < text.Length ? text[i + 2] : '\0';
                        bool opening = prev.Value == '('
                            ? beforePrev is not (':' or ';' or '-' or '=')
                            : IsNonParenOpeningDelimiter(prev.Value);
                        bool closing = next.Value == ':'
                            ? afterNext is '\0' or ' ' || prev.Value is ']' or '］' or ')' or '）' or '】'
                            : IsNonColonClosingOrTightPunctuation(next.Value);
                        if (opening || closing)
                        {
                            i++;
                            continue;
                        }
                    }
                }
            }
            sb.Append(c);
            i++;
        }
        return sb.Length == text.Length ? text : sb.ToString();
    }

    private static bool EndsWithChatPrefixColon(StringBuilder accumulated)
    {
        if (accumulated.Length < 2) return false;
        char last = accumulated[^1];
        if (last is not (':' or '：')) return false;
        int j = accumulated.Length - 2;
        while (j >= 0 && accumulated[j] == ' ') j--;
        return j >= 0 && accumulated[j] is ']' or '］' or ')' or '）' or '】';
    }

    private static bool IsNonSpaceCjk(int cp) =>
        LanguageDetector.IsHan(cp) || LanguageDetector.IsKana(cp) ||
        cp is 0x3005 /* 々 */ or 0x30FC /* ー */ or 0x30FB /* ・ */ or 0x3001 /* 、 */ or 0x3002 /* 。 */;

    private static bool IsNonParenOpeningDelimiter(int cp) =>
        cp is '[' or '［' or '（' or '【' or '「' or '『';

    private static bool IsOpeningDelimiter(string prevWord, int cp) =>
        cp == '('
            ? prevWord.Length == 1 || prevWord[^2] is not (':' or ';' or '-' or '=')
            : IsNonParenOpeningDelimiter(cp);

    private static bool IsNonColonClosingOrTightPunctuation(int cp) =>
        cp is ']' or '］' or ')' or '）' or '】' or '」' or '』' or '：' or '、' or '。' or '，' or '！' or '？';

    private static bool IsClosingOrTightBeforePunctuation(int prevCp, string nextWord, int nextCp) =>
        nextCp == ':'
            ? nextWord.Length == 1 || prevCp is ']' or '］' or ')' or '）' or '】'
            : IsNonColonClosingOrTightPunctuation(nextCp);

    private static bool IsAsciiLetterOrDigit(int cp) =>
        cp is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9';

    private static bool IsSingleAsciiToken(string word)
    {
        var trimmed = word.AsSpan().Trim("[]()［］（）【】");
        return trimmed.Length == 1 && IsAsciiLetterOrDigit(trimmed[0]);
    }

    private static bool TryFirstRune(string text, out Rune rune) =>
        Rune.DecodeFromUtf16(text.AsSpan(), out rune, out _) == System.Buffers.OperationStatus.Done;

    private static bool TryLastRune(string text, out Rune rune) =>
        Rune.DecodeLastFromUtf16(text.AsSpan(), out rune, out _) == System.Buffers.OperationStatus.Done;

    private static bool TryLastRune(StringBuilder sb, out Rune rune)
    {
        if (sb.Length == 0) { rune = default; return false; }
        if (sb.Length >= 2 && char.IsLowSurrogate(sb[^1]) && char.IsHighSurrogate(sb[^2]))
        {
            rune = new Rune(sb[^2], sb[^1]);
            return true;
        }
        return Rune.TryCreate(sb[^1], out rune);
    }

    private static string PrimarySubtag(string language)
    {
        int dash = language.IndexOf('-');
        return (dash < 0 ? language : language[..dash]).ToLowerInvariant();
    }
}
