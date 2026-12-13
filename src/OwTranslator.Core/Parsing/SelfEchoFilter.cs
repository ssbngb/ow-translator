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
    internal CommitResult ApplyCommitted(ChatMessage message, FilterSettings settings)
    {
        string sender = TrimName(message.SenderName);
        if (sender.Length == 0)
            return new(message);

        string configured = TrimName(settings.DisplayName);
        int tag = configured.IndexOf('#');
        if (tag >= 0)
            configured = TrimName(configured[..tag]);

        bool suggestBinding = configured.Length == 0;
        if (!suggestBinding && !string.Equals(configured, sender, StringComparison.OrdinalIgnoreCase))
            return new(message);

        string normalized = NormalizeBody(message.Body);
        if (suggestBinding && normalized.EnumerateRunes().Count(rune => !Rune.IsWhiteSpace(rune)) < CandidateMinimumLength)
            return new(message);
        lock (sync)
        {
            int index = recent.FindIndex(entry =>
                message.FirstObservedAtMs >= entry.CopiedAtMs &&
                unchecked((ulong)(message.FirstObservedAtMs - entry.CopiedAtMs)) <= WindowMs &&
                (string.Equals(normalized, entry.Body, StringComparison.OrdinalIgnoreCase) ||
                    !suggestBinding && OcrRowMatch.SameHangulJamoSkeleton(normalized, entry.Body)));
            if (index < 0)
                return new(message);
            if (suggestBinding)
                return new(message with { IsAiContextEligible = false }, true, sender);

            if (!settings.EnableSelfEchoFilter) return new(message with { IsAiContextEligible = false });

            recent.RemoveAt(index);
            return new(message with { Status = MessageStatus.SuppressedSelfEcho, IsAiContextEligible = false });
        }
    }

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
