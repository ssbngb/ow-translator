using System.Text;
using System.Text.RegularExpressions;
using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;

namespace OwTranslator.Core.Parsing;

public sealed partial class SelfEchoFilter
{
    private const int MaxEntries = 5;
    private const int CandidateMinimumLength = 4;
    private const long WindowMs = 10_000;
    private readonly object sync = new();
    private readonly List<CopiedReply> recent = new(MaxEntries);

    private sealed record CopiedReply(string Body, long CopiedAtMs);

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();

    /// <summary>Call only after a successful clipboard write, using the frame capture clock.</summary>
    public void RecordCopiedReply(string text, long copiedAtMs)
    {
        string normalized = NormalizeBody(text);
        if (normalized.EnumerateRunes().Count(rune => !Rune.IsWhiteSpace(rune)) < 2 ||
            !normalized.EnumerateRunes().Any(Rune.IsLetter) ||
            normalized.Equals("gg", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("c9", StringComparison.OrdinalIgnoreCase))
            return;

        lock (sync)
        {
            if (recent.Count == MaxEntries)
                recent.RemoveAt(0);
            recent.Add(new(normalized, copiedAtMs));
        }
    }

    internal void Reset() { lock (sync) recent.Clear(); }

    // Called once while committing a newly assigned sequence under the timeline lock.
    internal CommitResult ApplyCommitted(ChatMessage message, FilterSettings settings, string? firstSpelling = null)
    {
        string sender = TrimName(message.SenderName);
        if (sender.Length == 0)
            return new(message);

        string configured = TrimName(settings.DisplayName);
        int tag = configured.IndexOfAny(['#', '＃']);
        if (tag >= 0)
            configured = TrimName(configured[..tag]);

        bool suggestBinding = configured.Length == 0;
        string normalized = NormalizeBody(message.Body);
        // RapidOCR can collapse a Korean handle into a single Han glyph. Require an
        // exact, long copied sentence for this case, never a fuzzy or short reply.
        bool uncertainSender = !suggestBinding && !MatchesSenderName(configured, sender);
        if (uncertainSender && !(sender.Length == 1 && LanguageDetector.IsHan(sender[0]) &&
            configured.Length >= 2 && configured.All(c => LanguageDetector.IsHangul(c)) &&
            normalized.Count(c => c is >= '가' and <= '힣') >= 8)) return new(message);
        string? normalizedFirst = !string.IsNullOrEmpty(firstSpelling) && firstSpelling != message.Body
            ? NormalizeBody(firstSpelling) : null;
        if (suggestBinding && normalized.EnumerateRunes().Count(rune => !Rune.IsWhiteSpace(rune)) < CandidateMinimumLength)
            return new(message);
        lock (sync)
        {
            int index = recent.FindIndex(entry =>
                message.FirstObservedAtMs >= entry.CopiedAtMs &&
                unchecked((ulong)(message.FirstObservedAtMs - entry.CopiedAtMs)) <= WindowMs &&
                (uncertainSender ? normalized == entry.Body : MatchesBody(normalized, entry.Body, suggestBinding) ||
                    normalizedFirst != null && MatchesBody(normalizedFirst, entry.Body, suggestBinding)));
            if (index < 0)
                return new(message);
            if (suggestBinding)
                return new(message with { IsAiContextEligible = false }, true, sender);

            if (!settings.EnableSelfEchoFilter) return new(message with { IsAiContextEligible = false });

            recent.RemoveAt(index);
            return new(message with { Status = MessageStatus.SuppressedSelfEcho, IsAiContextEligible = false });
        }
    }

    private static bool MatchesSenderName(string configured, string sender)
    {
        if (string.Equals(configured, sender, StringComparison.OrdinalIgnoreCase))
            return true;
        return configured.Any(c => LanguageDetector.IsHan(c) || LanguageDetector.IsHangul(c) || LanguageDetector.IsKana(c)) &&
            string.Equals(OcrRowMatch.CollapseCjkSpaces(configured), OcrRowMatch.CollapseCjkSpaces(sender),
                StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesBody(string observed, string copied, bool suggestBinding) =>
        string.Equals(observed, copied, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(OcrRowMatch.NormalizeForMatch(observed), OcrRowMatch.NormalizeForMatch(copied),
            StringComparison.OrdinalIgnoreCase) ||
        !suggestBinding && OcrRowMatch.SameHangulJamoSkeleton(observed, copied) ||
        OcrRowMatch.IsHangulEchoMatch(observed, copied);

    private static string NormalizeBody(string text) =>
        Whitespace().Replace(text.Normalize(NormalizationForm.FormKC).Trim(), " ");

    private static string TrimName(string? name)
    {
        if (name is null)
            return string.Empty;
        int start = 0;
        int end = name.Length;
        while (start < end && IsNameEdge(name[start]))
            start++;
        while (end > start && IsNameEdge(name[end - 1]))
            end--;
        return name[start..end];
    }

    private static bool IsNameEdge(char c) =>
        char.IsWhiteSpace(c) || c is '[' or ']' or '(' or ')' or '［' or '］' or '（' or '）' or '【' or '】';
}
