using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OwTranslator.Core.Models;

namespace OwTranslator.Core.Translation;

/// <summary>An immutable dictionary revision, shared by L0 lookup, protection, and the L1 cache key.</summary>
public sealed partial class GlossaryEngine
{
    internal readonly record struct Key(DetectedLanguage Source, DetectedLanguage Target, string Text);
    private readonly FrozenDictionary<Key, GlossaryEntry> entries;
    private readonly ConcurrentDictionary<(DetectedLanguage, DetectedLanguage), Regex> matchers = new();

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
        var pattern = matchers.GetOrAdd((source, target), pair =>
        {
            var terms = Entries.Where(e => e.TargetLang == pair.Item2 &&
                    (e.SourceLang == pair.Item1 || pair.Item1 is DetectedLanguage.Mixed or DetectedLanguage.Unknown))
                .Select(e => e.Source).Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(s => s.Length)
                .Select(Regex.Escape);
            string alternatives = string.Join("|", terms.Prepend(ProtectedPhrase.MarkerPattern));
            return new Regex(alternatives, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        });
        List<string> replacements = [];
        string body = pattern.Replace(text, match =>
        {
            string replace;
            if (match.Value.StartsWith("⟪OW", StringComparison.OrdinalIgnoreCase))
                replace = match.Value; // Literal marker in chat gets its own slot.
            else if (EmbeddedInWord(text, match) || !TryTranslate(match.Value, source, target, out replace))
                return match.Value;
            int index = replacements.Count;
            replacements.Add(replace);
            return $"⟪OW{index}⟫";
        });
        return new ProtectedPhrase(body, replacements);
    }

    private static bool EmbeddedInWord(string text, Match match)
    {
        // Adjacent Han/Kana are normal in unspaced chat. Single-character aliases
        // need a word break there too (e.g. Chinese 乱 in 混乱).
        bool Joins(char a, char b) => char.IsLetterOrDigit(a) && char.IsLetterOrDigit(b) &&
            (match.Length == 1 || a <= '\u024f' && b <= '\u024f');
        int end = match.Index + match.Length;
        return (match.Index > 0 && Joins(text[match.Index - 1], text[match.Index])) ||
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

