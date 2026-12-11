using System.Text.RegularExpressions;

namespace OwTranslator.Core.Parsing;

public enum ChatLinePrefixKind
{
    None, Player, VoiceWheel, System, StrongResidual, BareColon
}

public readonly record struct ChatLinePrefix(ChatLinePrefixKind Kind, string? SenderName, string Body)
{
    public bool IsStrongBoundary =>
        Kind is ChatLinePrefixKind.Player or ChatLinePrefixKind.VoiceWheel
            or ChatLinePrefixKind.System or ChatLinePrefixKind.StrongResidual;
}

public static partial class ChatLinePrefixRecognizer
{
    private static readonly HashSet<string> SystemNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "系统", "系統", "시스템", "システム"
    };

    [GeneratedRegex(@"^[\[［](?<name>[^\[\]［］()（）:：\r\n]+)[\]］]\s*[（(](?<hero>[^()（）\r\n]+)[）)]\s*[:：]")]
    private static partial Regex VoiceWheel();

    [GeneratedRegex(@"^(?:[\[(](?<name>[^\[\]():：\r\n]+)[\])]|\[(?<name>[^\[\]():：\r\n]+))\s*[:：]")]
    private static partial Regex Player();

    [GeneratedRegex(@"^[\])]\s*[:：]\s*(?=\S)")]
    private static partial Regex StrongResidual();

    [GeneratedRegex(@"^[:：]\s+(?=\S)")]
    private static partial Regex BareColon();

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

        if (SystemMessageFilter.IsCompleteSystemEvent(text)) return new(ChatLinePrefixKind.System, null, text);

        match = StrongResidual().Match(text);
        if (match.Success) return new(ChatLinePrefixKind.StrongResidual, null, text[match.Length..]);

        match = BareColon().Match(text);
        if (match.Success) return new(ChatLinePrefixKind.BareColon, null, text[match.Length..]);

        return new(ChatLinePrefixKind.None, null, text);
    }
}
