using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OwTranslator.Core.Models;
using OwTranslator.Core.Parsing;

namespace OwTranslator.Core.Translation;

/// <summary>An immutable dictionary revision, shared by L0 lookup, protection, and the L1 cache key.</summary>
public sealed partial class GlossaryEngine
{
    internal readonly record struct Key(DetectedLanguage Source, DetectedLanguage Target, string Text);
    private readonly FrozenDictionary<Key, GlossaryEntry> entries;
    private readonly ConcurrentDictionary<(DetectedLanguage, DetectedLanguage), TermNode> matchers = new();

    // The exact dictionary also contains conversational aliases ("sleep", "明白", "네", "ロー").
    // Only these callouts and distinctive hero names have a stable meaning inside a sentence.
    private static readonly FrozenSet<string> InlineCallouts = new string[]
    {
        "C9", "1hp", "tank diff", "tank gap", "dps diff", "supp diff", "support diff", "mtd",
        "ult", "nano", "nano boost", "anti", "anti-heal", "nanoblade", "nano blade", "shatter", "earthshatter",
        "sleep dart", "dragonblade", "suzu", "hitscan", "backcap", "turret", "EMP", "dva bomb",
        "坦克差距", "坦差", "辅助差距", "输出差距", "辅助", "輔助", "大招", "禁疗", "禁療", "激素刀", "纳米龙刃",
        "睡眠针", "睡眠針", "睡针", "裂地猛击", "炮台", "砲台", "毛妹盾", "龙刃", "龍刃",
        "탱차이", "탱 차이", "딜차이", "힐차이", "한타", "궁온", "뽕검", "용검", "라인", "방벽", "앞라인",
        "브리핑", "포탑", "힐밴", "대지분쇄", "タンク差", "DPS差", "サポート差", "ナノブレード", "ナノ龍剣",
        "アース・シャター", "ブリザード", "タレット", "ディフェンス・マトリックス"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> AmbiguousHeroNames = new string[]
    {
        "Mercy", "Echo", "Venture", "Hazard", "Reaper", "Bastion", "Tracer", "Ashe", "Doctrine",
        "闪光", "閃光", "美", "天使", "慈悲", "回声", "迴音", "堡垒", "无畏", "無畏", "災害", "宿怨"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly string[] ExcludedHanCompounds =
    [
        "大招牌", "大招揽", "大招攬", "辅助线", "輔助線", "辅助器", "輔助器", "辅助工具", "輔助工具", "炮台山", "砲台山"
    ];

    internal GlossaryEngine(IEnumerable<GlossaryEntry> values)
    {
        entries = values.ToFrozenDictionary(e => GetKey(e.Source, e.SourceLang, e.TargetLang));
        Entries = Array.AsReadOnly(entries.Values.OrderBy(e => e.SourceLang).ThenBy(e => e.TargetLang)
            .ThenBy(e => e.Source, StringComparer.Ordinal).ToArray());
        GlossaryVersionHash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(Entries)));
    }

    public IReadOnlyList<GlossaryEntry> Entries { get; }
    public string GlossaryVersionHash { get; }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
    internal static Key GetKey(string text, DetectedLanguage source, DetectedLanguage target) =>
        new(source, target, Spaces().Replace(text.Normalize(NormalizationForm.FormKC).Trim(), " ").ToUpperInvariant());

    public bool TryTranslate(string text, DetectedLanguage source, DetectedLanguage target, out string translation)
    {
        if (TryTranslateExact(text, source, target, out translation))
            return true;
        if (source is DetectedLanguage.Korean or DetectedLanguage.Unknown or DetectedLanguage.Mixed &&
            text.Any(c => LanguageDetector.IsHangul(c)))
        {
            string resyllabified = OwTranslator.Core.Pipeline.OcrRowMatch.ResyllabifyHangulLiaison(text);
            if (resyllabified != text && TryTranslateExact(resyllabified, source, target, out translation))
                return true;
            string compact = OwTranslator.Core.Pipeline.OcrRowMatch.CollapseHangulSpaces(resyllabified);
            if (compact != resyllabified && compact != text && TryTranslateExact(compact, source, target, out translation))
                return true;
        }
        translation = "";
        return false;
    }

    private bool TryTranslateExact(string text, DetectedLanguage source, DetectedLanguage target, out string translation)
    {
        var key = GetKey(text, source, target);
        if (source is not (DetectedLanguage.Unknown or DetectedLanguage.Mixed))
        {
            if (entries.TryGetValue(key, out var entry))
            {
                translation = entry.Translation;
                return true;
            }
        }
        else
        {
            string? found = null;
            foreach (var language in GlossaryStore.Languages)
            {
                if (!entries.TryGetValue(key with { Source = language }, out var candidate)) continue;
                if (found is not null && found != candidate.Translation)
                {
                    translation = "";
                    return false;
                }
                found = candidate.Translation;
            }
            if (found is not null) { translation = found; return true; }
        }
        translation = "";
        return false;
    }

    public ProtectedPhrase Protect(string text, DetectedLanguage source, DetectedLanguage target)
    {
        var matcher = matchers.GetOrAdd((source, target), pair => BuildMatcher(pair.Item1, pair.Item2));
        List<string>? replacements = null;
        StringBuilder? body = null;
        string? markerPrefix = null;
        int copied = 0;
        var literal = ProtectedPhrase.InputMarker().Match(text);
        var normalized = NormalizeForLookup(text, out int[]? boundaries);
        int cursor = 0;
        for (int i = 0; i < text.Length;)
        {
            string? translation = null;
            int end = i;
            if (literal.Success && i == literal.Index)
            {
                translation = literal.Value;
                end += literal.Length;
                literal = literal.NextMatch();
            }
            else
            {
                var node = matcher;
                if (boundaries == null) cursor = i;
                else while (cursor < normalized.Length && boundaries[cursor] < i) cursor++;
                if (boundaries == null || boundaries[cursor] == i)
                {
                    for (int j = cursor; j < normalized.Length &&
                        node.Children.TryGetValue(char.ToUpperInvariant(normalized[j]), out node); j++)
                    {
                        if (node.Translation is not { } candidate ||
                            boundaries != null && boundaries[j] == boundaries[j + 1] ||
                            EmbeddedInWord(normalized, cursor, j + 1)) continue;
                        (translation, end) = (candidate, boundaries?[j + 1] ?? j + 1);
                    }
                }
            }
            if (translation is null) { i++; continue; }
            replacements ??= [];
            body ??= new StringBuilder(text.Length);
            markerPrefix ??= CreatePrefix();
            body.Append(text.AsSpan(copied, i - copied));
            copied = end;
            body.Append('⟪').Append(markerPrefix).Append('_')
                .Append(replacements.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('⟫');
            replacements.Add(translation);
            i = end;
        }
        return body == null ? new ProtectedPhrase(text, "", []) :
            new ProtectedPhrase(body.Append(text.AsSpan(copied)).ToString(), markerPrefix!, replacements!);
    }

    private static string CreatePrefix()
    {
        Span<byte> bytes = stackalloc byte[4];
        RandomNumberGenerator.Fill(bytes);
        return "OWX" + Convert.ToHexString(bytes);
    }

    // Each normalized code unit maps to its original grapheme. Never emit the normalized copy.
    private static string NormalizeForLookup(string text, out int[]? boundaries)
    {
        boundaries = null;
        if (text.IsNormalized(NormalizationForm.FormKC) && !text.Contains("  ") &&
            !text.Any(c => c != ' ' && char.IsWhiteSpace(c))) return text;
        var result = new StringBuilder();
        var offsets = new List<int>();
        var parts = System.Globalization.StringInfo.GetTextElementEnumerator(text);
        while (parts.MoveNext())
        {
            foreach (char c in parts.GetTextElement().Normalize(NormalizationForm.FormKC))
            {
                bool space = char.IsWhiteSpace(c);
                if (space && result.Length > 0 && result[^1] == ' ') continue;
                offsets.Add(parts.ElementIndex);
                result.Append(space ? ' ' : c);
            }
        }
        offsets.Add(text.Length);
        boundaries = offsets.ToArray();
        return result.ToString();
    }

    private sealed class TermNode
    {
        internal Dictionary<char, TermNode> Children { get; } = [];
        internal string? Translation;
    }

    private TermNode BuildMatcher(DetectedLanguage source, DetectedLanguage target)
    {
        var root = new TermNode();
        foreach (var entry in Entries)
        {
            string term = entry.Source;
            if (entry.TargetLang != target || (entry.SourceLang != source &&
                source is not (DetectedLanguage.Mixed or DetectedLanguage.Unknown))) continue;
            if (!entry.ProtectInline && !InlineCallouts.Contains(term) && (!HeroNames.Contains(term) || term.Length < 2 ||
                AmbiguousHeroNames.Contains(term))) continue;
            if (!TryTranslate(term, source, target, out var translation)) continue;
            var node = root;
            foreach (char c in GetKey(term, entry.SourceLang, target).Text)
            {
                char key = char.ToUpperInvariant(c);
                if (!node.Children.TryGetValue(key, out var child)) node.Children.Add(key, child = new());
                node = child;
            }
            node.Translation = translation;
        }
        return root;
    }

    private static bool EmbeddedInWord(string text, int start, int end)
    {
        static bool Katakana(char c) => c is >= '\u30A0' and <= '\u30FF' or >= '\u31F0' and <= '\u31FF';
        bool Joins(char a, char b) => char.IsLetterOrDigit(a) && char.IsLetterOrDigit(b) &&
            ((LanguageDetector.IsLatin(a) || char.IsDigit(a)) && (LanguageDetector.IsLatin(b) || char.IsDigit(b)) ||
             LanguageDetector.IsHangul(a) && LanguageDetector.IsHangul(b) || Katakana(a) && Katakana(b));
        if (start > 0 && Joins(text[start - 1], text[start])) return true;
        if (end == text.Length) return false;
        if (LanguageDetector.IsHangul(text[end - 1]) && "이가을를은는도와과에로".Contains(text[end]) &&
            (end + 1 == text.Length || !LanguageDetector.IsHangul(text[end + 1]))) return false;
        if (LanguageDetector.IsHan(text[end - 1]) && LanguageDetector.IsHan(text[end]))
        {
            ReadOnlySpan<char> tail = text.AsSpan(start);
            foreach (string compound in ExcludedHanCompounds)
                if (tail.StartsWith(compound, StringComparison.Ordinal)) return true;
        }
        return Joins(text[end - 1], text[end]);
    }
}

public sealed partial class ProtectedPhrase
{
    private const string Gap = @"[\s\p{Cf}]{0,8}";
    private const string Digit = "[0-9０-９]";
    private const string Hex = "[A-F0-9Ａ-Ｆ０-９]";
    private const string Slot = Digit + "(?:" + Gap + Digit + "){0,9}";
    private const string Open = "[⟪＜［（]";
    private const string Close = "[⟫＞］）]";
    private const string Separator = "[_＿]";
    private const RegexOptions MarkerOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string PrefixPattern = "[OＯ]" + Gap + "[WＷ]" + Gap + "[XＸ]" + Gap + "(?:" + Hex + Gap + "){8}";
    [GeneratedRegex(Open + Gap + PrefixPattern + Separator + Gap + Slot + Gap + Close + "|" + PrefixPattern, MarkerOptions)]
    private static partial Regex Marker();
    private readonly string prefix;
    [GeneratedRegex(Open + Gap + "[OＯ]" + Gap + "[WＷ]" + Gap + "[XＸ]" + Gap + "(?:" + Hex + Gap + "){4,7}(?!" + Gap + Hex + ")", MarkerOptions)]
    private static partial Regex PartialMarker();
    private readonly IReadOnlyList<string> replacements;

    [GeneratedRegex(Open + Gap + "[OＯ]" + Gap + "[WＷ]" + Gap + "(?:[XＸ]" + Gap + "(?:" + Hex + Gap +
        "){8}(?:(?:" + Hex + Gap + "){24})?" + Separator + Gap + ")?" + Slot + Gap + Close, MarkerOptions)]
    internal static partial Regex InputMarker();

    internal ProtectedPhrase(string text, string markerPrefix, IReadOnlyList<string> replacements)
    {
        Text = text;
        prefix = markerPrefix;
        this.replacements = replacements;

    }
    public string Text { get; }

    internal bool HasArtifact(ReadOnlySpan<char> response)
    {
        if (replacements.Count == 0) return false;
        if (ContainsPartial(response)) return true;
        foreach (var match in Marker().EnumerateMatches(response))
            if (MatchesPrefix(response.Slice(match.Index, match.Length))) return true;
        return false;
    }

    private bool MatchesPrefix(ReadOnlySpan<char> token)
    {
        int index = 0;
        foreach (char c in token)
        {
            if (c is '⟪' or '＜' or '［' or '（' || char.IsWhiteSpace(c) ||
                char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format) continue;
            char folded = c >= '！' && c <= '～' ? (char)(c - 0xfee0) : c;
            if (char.ToUpperInvariant(folded) != prefix[index++]) return false;
            if (index == prefix.Length) return true;
        }
        return false;
    }

    private bool ContainsPartial(ReadOnlySpan<char> response)
    {
        foreach (var match in PartialMarker().EnumerateMatches(response))
        {
            int index = 0;
            foreach (char c in response.Slice(match.Index + 1, match.Length - 1))
            {
                if (char.IsWhiteSpace(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format) continue;
                char folded = c >= '！' && c <= '～' ? (char)(c - 0xfee0) : c;
                if (char.ToUpperInvariant(folded) != prefix[index++]) { index = 0; break; }
            }
            if (index >= 7) return true;
        }
        return false;
    }

    public bool TryRestore(string? response, out string translation)
    {
        translation = "";
        if (string.IsNullOrWhiteSpace(response)) return false;
        if (replacements.Count == 0)
        {
            translation = response.Trim();
            return true;
        }
        if (ContainsPartial(response)) return false;
        var seen = new bool[replacements.Count];
        var output = new StringBuilder(response.Length);
        int start = 0;
        foreach (var match in Marker().EnumerateMatches(response))
        {
            var token = response.AsSpan(match.Index, match.Length);
            if (!MatchesPrefix(token)) continue;
            int separator = token.IndexOfAny('_', '＿');
            if (separator < 0) return false;
            var digits = token[(separator + 1)..];
            if (!TryReadSlot(digits, out int slot) || slot >= seen.Length || seen[slot])
                return false;
            seen[slot] = true;
            output.Append(response.AsSpan(start, match.Index - start)).Append(replacements[slot]);
            start = match.Index + match.Length;
        }
        if (seen.Contains(false)) return false;
        translation = output.Append(response.AsSpan(start)).ToString().Trim();
        return translation.Length != 0;
    }

    private static bool TryReadSlot(ReadOnlySpan<char> spacedDigits, out int slot)
    {
        Span<char> digits = stackalloc char[10];
        int count = 0;
        foreach (char c in spacedDigits)
        {
            if (char.IsAsciiDigit(c)) digits[count++] = c;
            else if (c is >= '０' and <= '９') digits[count++] = (char)(c - 0xfee0);
        }

        slot = 0;
        return count > 0 && (count == 1 || digits[0] != '0') &&
            int.TryParse(digits[..count], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out slot);
    }
}
