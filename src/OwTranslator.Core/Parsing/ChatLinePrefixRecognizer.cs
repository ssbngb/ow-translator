using System.Text.RegularExpressions;

namespace OwTranslator.Core.Parsing;

public enum ChatLinePrefixKind
{
    None, Player, VoiceWheel, System, StrongResidual, BareColon, Ambiguous
}

public readonly record struct ChatLinePrefix(ChatLinePrefixKind Kind, string? SenderName, string Body)
{
    public bool IsStrongBoundary =>
        Kind is ChatLinePrefixKind.Player or ChatLinePrefixKind.VoiceWheel
            or ChatLinePrefixKind.System or ChatLinePrefixKind.StrongResidual or ChatLinePrefixKind.Ambiguous;
}

public static partial class ChatLinePrefixRecognizer
{
    private static readonly HashSet<string> SystemNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "系统", "系統", "시스템", "システム"
    };

    private const string BracketedName = @"^[\[［(（](?<name>[^\[\]［］()（）\r\n]+)[\]］)）]\s*";
    private const string HeroSuffix = @"[（(](?<hero>[^()（）\r\n]+)[）)]\s*[:：]";

    [GeneratedRegex(BracketedName + HeroSuffix)]
    private static partial Regex VoiceWheel();

    [GeneratedRegex(@"^[\[［【（(]?[^\[\]［］()（）【】:：\r\n]+[\]］)）】]?\s*" + HeroSuffix)]
    private static partial Regex DamagedVoiceWheel();

    [GeneratedRegex(BracketedName + @"[:：]")]
    private static partial Regex Player();

    [GeneratedRegex(@"^[\]］)）]\s*[:：]\s*(?=\S)")]
    private static partial Regex StrongResidual();

    [GeneratedRegex(@"^[:：]\s+(?=\S)")]
    private static partial Regex BareColon();

    [GeneratedRegex(@"^[\[［(（\]］)）【】]")]
    private static partial Regex UnparsedDelimiter();

    [GeneratedRegex(@"^[^\[\]［］()（）【】:：\r\n]+[\]］)）】]")]
    private static partial Regex MissingOpeningBracket();

    [GeneratedRegex(@"^[\p{L}\p{M}\p{Nd}_·・.#'’-]+(?:[^\S\r\n]+[\p{L}\p{M}\p{Nd}_·・.#'’-]+){0,2}\s*[:：]")]
    private static partial Regex MissingBrackets();

    [GeneratedRegex(@"^[0-9０-９]{1,2}[:：][0-9０-９]{1,2}(?:$|[^\S\r\n]+[^\s:：])")]
    private static partial Regex TimeOrScore();

    [GeneratedRegex(@"^[（(](?<body>[^()\[\]（）［］:：\r\n]+)[）)]$")]
    private static partial Regex Parenthetical();

    [GeneratedRegex(@"\b(?:a|an|the|we|you|they|for|and|to|after|before|when|if)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SentenceWords();

    internal static bool IsParentheticalContinuation(string text)
    {
        var match = Parenthetical().Match(text.Trim());
        if (!match.Success) return false;

        var body = match.Groups["body"].Value.Trim();
        // A complete parenthesis with sentence words can continue a known
        // player row. A name-shaped fragment still starts an independent row.
        return SentenceWords().IsMatch(body) &&
            body.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .Count(word => word.Any(char.IsLetter)) >= 3;
    }

    public static ChatLinePrefix Recognize(string text)
    {
        text = text.Trim();
        var match = VoiceWheel().Match(text);
        if (match.Success)
        {
            string name = match.Groups["name"].Value.Trim();
            string hero = match.Groups["hero"].Value.Trim();
            if (name.Length > 0 && !SystemNames.Contains(name) && HeroNames.Contains(hero))
            {
                return new(ChatLinePrefixKind.VoiceWheel, $"{name} ({hero})", text[match.Length..].TrimStart());
            }
        }

        match = Player().Match(text);
        if (match.Success)
        {
            string name = match.Groups["name"].Value.Trim();
            string body = text[match.Length..].TrimStart();
            if (SystemNames.Contains(name)) return new(ChatLinePrefixKind.System, null, body);
            if (name.Length > 0) return new(ChatLinePrefixKind.Player, name, body);
        }

        match = DamagedVoiceWheel().Match(text);
        if (match.Success && HeroNames.Contains(match.Groups["hero"].Value.Trim()))
            return new(ChatLinePrefixKind.Ambiguous, null, text);

        if (MissingOpeningBracket().IsMatch(text) ||
            (MissingBrackets().IsMatch(text) && !TimeOrScore().IsMatch(text)))
            return new(ChatLinePrefixKind.Ambiguous, null, text);

        if (SystemMessageFilter.IsCompleteSystemEvent(text)) return new(ChatLinePrefixKind.System, null, text);

        match = StrongResidual().Match(text);
        if (match.Success) return new(ChatLinePrefixKind.StrongResidual, null, text[match.Length..]);

        match = BareColon().Match(text);
        if (match.Success) return new(ChatLinePrefixKind.BareColon, null, text[match.Length..]);

        var kind = UnparsedDelimiter().IsMatch(text) ? ChatLinePrefixKind.Ambiguous : ChatLinePrefixKind.None;
        return new(kind, null, text);
    }
}
