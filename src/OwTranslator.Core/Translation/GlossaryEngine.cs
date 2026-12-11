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
        List<string> replacements = [];
        var body = new StringBuilder(text.Length);
        var literal = InputMarker().Match(text);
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
                for (int j = i; j < text.Length && node.Children.TryGetValue(char.ToUpperInvariant(text[j]), out node); j++)
                {
                    if (node.Translation is { } candidate && !EmbeddedInWord(text, i, j + 1))
                        (translation, end) = (candidate, j + 1);
                }
            }
            if (translation is null) { body.Append(text[i++]); continue; }
            body.Append("⟪OW").Append(replacements.Count).Append('⟫');
            replacements.Add(translation);
            i = end;
        }
        return new ProtectedPhrase(body.ToString(), replacements);
    }

    [GeneratedRegex(ProtectedPhrase.MarkerPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InputMarker();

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
            if (!InlineCallouts.Contains(term) && (!HeroNames.Contains(term) || term.Length < 2 ||
                AmbiguousHeroNames.Contains(term))) continue;
            if (!TryTranslate(term, source, target, out var translation)) continue;
            var node = root;
            foreach (char c in term)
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
        return (start > 0 && Joins(text[start - 1], text[start])) ||
            (end < text.Length && Joins(text[end - 1], text[end]));
    }
}

public sealed partial class ProtectedPhrase
{
    internal const string MarkerPattern = @"⟪OW(0|[1-9][0-9]*)⟫";
    private readonly IReadOnlyList<string> replacements;
    internal ProtectedPhrase(string text, IReadOnlyList<string> replacements)
    {
        Text = text;
        this.replacements = replacements;
    }
    public string Text { get; }

    [GeneratedRegex(MarkerPattern, RegexOptions.CultureInvariant)]
    private static partial Regex Marker();

    public bool TryRestore(string? response, out string translation)
    {
        translation = "";
        if (string.IsNullOrWhiteSpace(response)) return false;
        var seen = new bool[replacements.Count];
        var output = new StringBuilder(response.Length);
        int start = 0;
        foreach (Match m in Marker().Matches(response))
        {
            var plain = response.AsSpan(start, m.Index - start);
            if (plain.Contains("⟪OW", StringComparison.OrdinalIgnoreCase) ||
                !int.TryParse(m.Groups[1].ValueSpan, out int i) || i >= seen.Length || seen[i])
                return false;
            seen[i] = true;
            output.Append(plain).Append(replacements[i]);
            start = m.Index + m.Length;
        }
        var tail = response.AsSpan(start);
        if (tail.Contains("⟪OW", StringComparison.OrdinalIgnoreCase) || seen.Contains(false)) return false;
        translation = output.Append(tail).ToString().Trim();
        return translation.Length != 0;
    }
}

