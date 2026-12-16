using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using OwTranslator.Core.Models;

namespace OwTranslator.Core.Parsing;

public readonly record struct LanguageAnalysis(DetectedLanguage Language, bool HasSubstantiveForeignText,
    DetectedLanguage PrimaryLanguage = DetectedLanguage.Unknown);

public static partial class LanguageDetector
{
    private static readonly HashSet<string> ShortSlang = new(StringComparer.OrdinalIgnoreCase)
    {
        "tank", "diff", "c9", "hp", "1hp", "dps", "sup", "supp", "ult", "cd", "cc",
        "gg", "ggwp", "wp", "glhf", "ez", "nt", "ns", "mb", "aoe", "op", "ow", "ow2",
        "afk", "dc", "ot", "tp", "emp", "nano", "suzu", "anti", "grav", "mtd", "otp", "rez", "swap",
        "potg", "mvp", "dva", "jq", "dj", "kiri", "rein", "bap", "zen", "sig", "hog", "brig"
    };

    [GeneratedRegex("[A-Za-z0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex AlphanumericTokens();

    private const string LatinWordCharacters = @"A-Za-z0-9\p{M}\u00C0-\u024F\u1E00-\u1EFF";
    private static readonly Regex LatinHeroNames = new(
        $"(?<![{LatinWordCharacters}])(?:" +
        string.Join("|", HeroNames.LatinSpellings.Select(NormalizeLanguageEvidence)
            .OrderByDescending(name => name.Length)
            .Select(name => string.Join(" +", name.Split(' ').Select(Regex.Escape)))) +
        $")(?![{LatinWordCharacters}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static LanguageAnalysis Analyze(string body)
    {
        string text = NormalizeLanguageEvidence(body);
        int hanCount = 0, kanaCount = 0, hangulCount = 0, latinCount = 0;
        bool kana = false, hangul = false, latin = false, extendedLatin = false;
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (!Rune.IsLetter(rune))
                continue;

            int c = rune.Value;
            if (IsHan(c))
                hanCount++;
            else if (IsHangul(c))
            {
                hangul = true;
                hangulCount++;
            }
            else if (IsKana(c))
            {
                kana = true;
                kanaCount++;
            }
            else if (IsLatin(c))
            {
                latin = true;
                latinCount++;
                extendedLatin |= !rune.IsAscii;
            }
        }

        // Kana and kanji together are ordinary Japanese. Without kana, Han alone is ambiguous.
        // In short kanji-only chat, require a whole distinctive Japanese token;
        // common shared words like 集合 remain ambiguous and keep the Chinese default.
        // These exact glossary keys consist entirely of BMP Han characters. Reject
        // punctuation or damaged OCR that became spaces during normalization.
        bool wholeCallout = hanCount is 3 or 4 && body.AsSpan().Trim().Length == hanCount &&
            text.AsSpan().Trim() is "集団戦" or "延長戦" or "回復阻害";
        bool japanese = kana || wholeCallout || hanCount > 0 && JapaneseChatTerms().IsMatch(text);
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
            needsTranslation = !HasOnlyShortGameTerms(text, hanCount);

        if (language != DetectedLanguage.Mixed) return new(language, needsTranslation, language);

        int nonNameLatinCount = latinCount;
        if (japanese && !hangul || hangul && !japanese && !chinese)
            foreach (ValueMatch name in LatinHeroNames.EnumerateMatches(text))
                foreach (char c in text.AsSpan(name.Index, name.Length))
                    if (IsLatin(c)) nonNameLatinCount--;

        var primary = hangul && !japanese && !chinese &&
            (hangulCount >= nonNameLatinCount || HasOnlyShortGameTerms(text, hangulCount)) ? DetectedLanguage.Korean :
            japanese && !hangul && kanaCount + hanCount >= nonNameLatinCount ? DetectedLanguage.Japanese :
            chinese && !hangul && !needsTranslation ? DetectedLanguage.Chinese : DetectedLanguage.Unknown;
        if (primary == DetectedLanguage.Unknown && hangul && !chinese && !japanese)
        {
            string withoutNames = LatinHeroNames.Replace(text, " ");
            if (EnglishWithLaughter().IsMatch(withoutNames) && HasOrdinaryEnglishWords(withoutNames, minimumWords: 3))
                primary = DetectedLanguage.English;
        }
        return new(language, needsTranslation, primary);
    }

    // NFKC turns the compatibility jamo ㅋ and ㅎ into ᄏ and ᄒ.
    [GeneratedRegex(@"^[a-zA-Z0-9 ]+[ᄏᄒ][ᄏᄒ ]*$")]
    private static partial Regex EnglishWithLaughter();

    internal static bool HasEnglishPhrase(string body) =>
        HasOrdinaryEnglishWords(LatinHeroNames.Replace(NormalizeLanguageEvidence(body), " "), minimumWords: 2);

    private static bool HasOrdinaryEnglishWords(string text, int minimumWords)
    {
        int words = 0, letters = 0;
        foreach (Match match in AlphanumericTokens().Matches(text))
        {
            string word = match.Value;
            if (!word.All(char.IsAsciiLetter) || ShortSlang.Contains(word)) continue;
            words++;
            letters += word.Length;
            if (words >= minimumWords && letters >= 8) return true;
        }
        return false;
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

    private static bool HasOnlyShortGameTerms(string text, int scriptLetters)
    {
        int tokens = 0;
        foreach (Match match in AlphanumericTokens().Matches(text))
        {
            if (match.Value.All(char.IsAsciiDigit))
                continue;
            tokens++;
            if (tokens > Math.Min(2, scriptLetters) || (!ShortSlang.Contains(match.Value) && !HeroNames.Contains(match.Value)))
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
