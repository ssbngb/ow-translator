using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using OwTranslator.Core.Models;

namespace OwTranslator.Core.Parsing;

public readonly record struct LanguageAnalysis(DetectedLanguage Language, bool HasSubstantiveForeignText);

public static partial class LanguageDetector
{
    private static readonly HashSet<string> ShortSlang = new(StringComparer.OrdinalIgnoreCase)
    {
        "tank", "diff", "c9", "hp", "1hp", "dps", "sup", "supp", "ult", "cd", "cc",
        "gg", "ggwp", "wp", "glhf", "ez", "nt", "ns", "mb", "aoe", "op", "ow", "ow2",
        "afk", "dc", "ot", "tp", "emp", "nano", "suzu", "anti", "grav", "mtd", "otp",
        "potg", "mvp", "dva", "jq", "dj", "kiri", "rein", "bap", "zen", "sig", "hog", "brig"
    };

    [GeneratedRegex("[A-Za-z0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex AlphanumericTokens();

    public static LanguageAnalysis Analyze(string body)
    {
        string text = NormalizeLanguageEvidence(body);
        int hanCount = 0;
        bool kana = false, hangul = false, latin = false, extendedLatin = false;
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (!Rune.IsLetter(rune))
                continue;

            int c = rune.Value;
            if (IsHan(c))
                hanCount++;
            else if (IsHangul(c))
                hangul = true;
            else if (IsKana(c))
                kana = true;
            else if (IsLatin(c))
            {
                latin = true;
                extendedLatin |= !rune.IsAscii;
            }
        }

        // Kana and kanji together are ordinary Japanese. Without kana, Han alone is ambiguous.
        // In short kanji-only chat, require a whole distinctive Japanese token;
        // common shared words like 集合 remain ambiguous and keep the Chinese default.
        bool japanese = kana || hanCount > 0 && JapaneseChatTerms().IsMatch(text);
        bool chinese = hanCount > 0 && !japanese;
        int languages = (chinese ? 1 : 0) + (japanese ? 1 : 0) + (hangul ? 1 : 0) + (latin ? 1 : 0);
        var language = languages switch
        {
            0 => DetectedLanguage.Unknown,
            > 1 => DetectedLanguage.Mixed,
            _ when japanese => DetectedLanguage.Japanese,
            _ when hangul => DetectedLanguage.Korean,
            _ when chinese => DetectedLanguage.Chinese,
            _ => DetectedLanguage.English
        };

        bool needsTranslation = latin || japanese || hangul;
        if (chinese && latin && !hangul && !extendedLatin)
            needsTranslation = !IsChineseWithShortSlang(text, hanCount);

        return new(language, needsTranslation);
    }

    private static string NormalizeLanguageEvidence(string body)
    {
        // Only letters, decimal digits and combining marks contribute to words.
        // Other characters separate tokens, even when NFKC would expand them to letters (™ or ㎏).
        var words = new StringBuilder(body.Length);
        Span<char> chars = stackalloc char[2];
        foreach (Rune rune in body.EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune) || Rune.GetUnicodeCategory(rune) is
                UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
            {
                int length = rune.EncodeToUtf16(chars);
                words.Append(chars[..length]);
            }
            else
            {
                words.Append(' ');
            }
        }
        return words.ToString().Normalize(NormalizationForm.FormKC);
    }

    private static bool IsChineseWithShortSlang(string text, int hanCount)
    {
        int tokens = 0;
        foreach (Match match in AlphanumericTokens().Matches(text))
        {
            if (match.Value.All(char.IsAsciiDigit))
                continue;
            tokens++;
            if (tokens > Math.Min(2, hanCount) || (!ShortSlang.Contains(match.Value) && !HeroNames.Contains(match.Value)))
                return false;
        }
        return tokens > 0;
    }

    [GeneratedRegex(@"(?<![\p{Lo}])(?:味方|利敵)(?![\p{Lo}])")]
    private static partial Regex JapaneseChatTerms();

    public static bool IsHan(int c) =>
        c is >= 0x3400 and <= 0x4DBF or >= 0x4E00 and <= 0x9FFF or
            >= 0xF900 and <= 0xFAFF or >= 0x20000 and <= 0x2FA1F or >= 0x30000 and <= 0x3347F;

    public static bool IsHangul(int c) =>
        c is >= 0x1100 and <= 0x11FF or >= 0x3130 and <= 0x318F or
            >= 0xA960 and <= 0xA97F or >= 0xAC00 and <= 0xD7FF;

    public static bool IsKana(int c) =>
        c is >= 0x3040 and <= 0x30FF or >= 0x31F0 and <= 0x31FF or
            >= 0x1AFF0 and <= 0x1AFFF or >= 0x1B000 and <= 0x1B16F;

    public static bool IsLatin(int c) =>
        c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= 0x00C0 and <= 0x024F or
            >= 0x1E00 and <= 0x1EFF or >= 0x2C60 and <= 0x2C7F or >= 0xA720 and <= 0xA7FF or
            >= 0xAB30 and <= 0xAB6F or >= 0x10780 and <= 0x107BF or >= 0x1DF00 and <= 0x1DFFF;
}
