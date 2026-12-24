using System.Text.RegularExpressions;

namespace OwTranslator.Core.Parsing;

public enum ChatLinePrefixKind
{
    None, Player, VoiceWheel, System, StrongResidual, BareColon, Ambiguous
}

public readonly record struct ChatLinePrefix(ChatLinePrefixKind Kind, string? SenderName, string Body,
    bool IsParenthesisResidual = false)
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

    private const string BracketedName = @"^[\[［【(（](?<name>[^\[\]［］【】()（）\r\n]+)[\]］】)）]\s*";
    private const string HeroSuffix = @"[（(](?<hero>[^()（）\r\n]+)[）)]\s*[:：]";

    [GeneratedRegex(BracketedName + HeroSuffix)]
    private static partial Regex VoiceWheel();

    [GeneratedRegex(@"^(?<open>[\[［【（(])?(?<name>(?>[^\[\]［］()（）【】:：\r\n]+))(?:(?<close>[\]］)）】])[^\S\r\n]*)?[（(](?<hero>[^()（）\r\n]+)[）)]")]
    private static partial Regex WheelVariantPrefix();

    private const int WheelActionTimeoutMs = 150;
    private const string TargetNickname = @"[^\s\[\]［］()（）:：\r\n][^\[\]［］()（）:：\r\n]{0,47}?";
    private const string TargetHero = @"(?:\s*[（(][^()（）\r\n]{1,32}[）)])?";
    private const string ChineseTarget = @"(?:目[标標][点點]|[这這][里裡]|[这這][边邊]|[载載]具|[运運][载載]目[标標]|[敌敵]人|[敌敵]方)";
    private const string ChineseCountdown = @"[0-9０-９]{1,2}(?:[.．…、，,：: ]+[0-9０-９]{1,2}){0,9}";
    private const string ChineseWheelPunctuation = @"[!！。.?？…]{0,3}";

    [GeneratedRegex(
        @"\A(?:(?:[对對]" + TargetNickname + TargetHero + @")?[说說]\s*[:：]\s*)?(?:" +
        @"正在(?:等待)?[复復]活" + ChineseWheelPunctuation + @"(?:\s*[（(][0-9０-９]{1,3}\s*秒[）)])?|" +
        @"正在(?:[赶趕][来來]|[进進]攻|防守|撤退|倒[计計][时時]|[监監][视視]|盯防|前[进進]|[冲衝][锋鋒])|" +
        @"(?:想要|希望)(?:[进進]攻|攻[击擊]|防守|集合|撤退|推[车車]|占[点點]|[护護]送|停下|占[领領])" + ChineseTarget + @"?|" +
        @"(?:我)?需要(?:治[疗療]者?|[帮幫]助|支援|[护護]盾|增益)|" +
        @"(?:我?的)?[终終][极極]技能(?:[（(][^()（）\r\n]{1,20}[）)])?[^\r\n]{0,4}?(?:快要?[准準][备備]好了|[准準][备備]好了|已?就[绪緒]|(?:正在)?充能(?:\s*[:：]?\s*[0-9０-９]{1,3}[%％])?)|" +
        @"[发發][现現]了?[敌敵](?:人|方)|[标標][记記]了" + ChineseTarget + @"|我上了|我跟[着著]你|我?[准準][备備]好了|" +
        @"跟我[来來]|到我[这這][儿兒]?[来來]|快[来來]集合|向前推[进進]|[继繼][续續]攻[击擊]|撤退|回撤|" +
        @"(?:倒[计計][时時]|倒[数數])(?:\s*[:：]?\s*" + ChineseCountdown + @")?|" +
        @"(?:注意|防守|[进進]攻)" + ChineseTarget + @"|[敌敵]人[来來]了|" +
        @"你好|再[见見]|[谢謝][谢謝]|不用[谢謝]|不客[气氣]|我很抱歉|抱歉|干得好|做得好|收到|明白|好的|是的|不行|同意|反[对對])" +
        ChineseWheelPunctuation + @"\z", RegexOptions.CultureInvariant, WheelActionTimeoutMs)]
    private static partial Regex WheelAction();

    [GeneratedRegex(
        @"\A(?:wants to attack the objective|is waiting to respawn[!]?(?: \([0-9]{1,3}s\))?|" +
        @"is counting down:\s*[0-9]{1,2}(?:[. ]+[0-9]{1,2}){0,9}|is going in|is watching here|says thanks|" +
        @"my ultimate is ready|to\s+" + TargetNickname + TargetHero + @"\s*[:：]\s*hello)[.!?]{0,3}\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, WheelActionTimeoutMs)]
    private static partial Regex ClassicEnglishWheelAction();

    [GeneratedRegex(@"(?<=\p{IsCJKUnifiedIdeographs})[^\S\r\n]+|(?<![^\S\r\n])[^\S\r\n]+(?=\p{IsCJKUnifiedIdeographs})",
        RegexOptions.CultureInvariant, WheelActionTimeoutMs)]
    private static partial Regex ChineseWheelSpacing();

    [GeneratedRegex(BracketedName + @"[:：]")]
    private static partial Regex Player();

    [GeneratedRegex(@"^[\]］】)）]\s*[:：]\s*(?=\S)")]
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

    /// <summary>
    /// Returns the index of an opening chat prefix bracket, skipping at most one leading channel-badge glyph
    /// read by OCR right before '[' / '［' / '【' (e.g. "※[てんい]:", "i[てんい]:", "• [Kim]:").
    /// Returns -1 when no opening bracket is present at the start.
    /// </summary>
    public static int FindLeadingBracketStart(string text)
    {
        int i = 0;
        while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
        if (i >= text.Length) return -1;
        if (text[i] is '[' or '［' or '【' or '(' or '（') return i;
        if (!System.Text.Rune.TryGetRuneAt(text, i, out var first)) return -1;
        if (first.Value is ']' or '］' or '】' or ')' or '）' or ':' or '：' or '"' or '\'' or '“' or '”' or '‘' or '’')
            return -1;
        int next = i + first.Utf16SequenceLength;
        if (next >= text.Length) return -1;
        if (text[next] is '[' or '［' or '【') return next;
        if (!System.Text.Rune.IsLetterOrDigit(first))
        {
            while (next < text.Length && char.IsWhiteSpace(text[next])) next++;
            if (next < text.Length && text[next] is '[' or '［' or '【') return next;
        }
        return -1;
    }

    private static ChatLinePrefix? TryRecognizeBracketed(string text)
    {
        var match = VoiceWheel().Match(text);
        if (match.Success)
        {
            string name = match.Groups["name"].Value.Trim();
            string hero = match.Groups["hero"].Value.Trim();
            if (name.Length > 0 && !SystemNames.Contains(name) && HeroNames.Contains(hero))
                return new(ChatLinePrefixKind.VoiceWheel, $"{name} ({hero})", text[match.Length..].TrimStart());
        }

        match = Player().Match(text);
        if (match.Success)
        {
            string name = match.Groups["name"].Value.Trim();
            string body = text[match.Length..].TrimStart();
            if (SystemNames.Contains(name)) return new(ChatLinePrefixKind.System, null, body);
            if (name.Length > 0) return new(ChatLinePrefixKind.Player, name, body);
        }

        return null;
    }

    public static ChatLinePrefix Recognize(string text)
    {
        text = text.Trim();
        if (TryRecognizeBracketed(text) is { } direct) return direct;
        int bracketStart = FindLeadingBracketStart(text);
        if (bracketStart > 0 && TryRecognizeBracketed(text[bracketStart..]) is { } afterIcon)
            return afterIcon;

        if (RecognizeWheelVariant(text) is { } wheel) return wheel;

        if (MissingOpeningBracket().IsMatch(text))
            return new(ChatLinePrefixKind.Ambiguous, null, text);

        if (!SystemMessageFilter.TryIsCompleteSystemEvent(text, out bool isSystem))
            return new(ChatLinePrefixKind.Ambiguous, null, text);
        if (isSystem) return new(ChatLinePrefixKind.System, null, text);

        if (MissingBrackets().IsMatch(text) && !TimeOrScore().IsMatch(text))
            return new(ChatLinePrefixKind.Ambiguous, null, text);

        var match = StrongResidual().Match(text);
        if (match.Success) return new(ChatLinePrefixKind.StrongResidual, null, text[match.Length..],
            IsParenthesisResidual: text[0] is ')' or '）');

        match = BareColon().Match(text);
        if (match.Success) return new(ChatLinePrefixKind.BareColon, null, text[match.Length..]);

        var kind = UnparsedDelimiter().IsMatch(text) ? ChatLinePrefixKind.Ambiguous : ChatLinePrefixKind.None;
        return new(kind, null, text);
    }

    private static ChatLinePrefix? RecognizeWheelVariant(string text)
    {
        var match = WheelVariantPrefix().Match(text);
        if (!match.Success) return null;

        string action = text[match.Length..].TrimStart();
        if (action.Length == 0) return null;
        if (action[0] is ':' or '：') return new(ChatLinePrefixKind.Ambiguous, null, text);

        string name = match.Groups["name"].Value.Trim();
        if (name.Length == 0 || SystemNames.Contains(name))
            return new(ChatLinePrefixKind.Ambiguous, null, text);

        bool bracketed = match.Groups["open"].Success && match.Groups["close"].Success;
        string hero = match.Groups["hero"].Value.Trim();
        bool knownHero = HeroNames.Contains(hero);
        if (bracketed && knownHero) return new(ChatLinePrefixKind.VoiceWheel, $"{name} ({hero})", action);
        bool matchesAction;
        try
        {
            matchesAction = action[0] is >= '\u4e00' and <= '\u9fff'
                ? WheelAction().IsMatch(ChineseWheelSpacing().Replace(action, ""))
                : ClassicEnglishWheelAction().IsMatch(action);
        }
        catch (RegexMatchTimeoutException) { return new(ChatLinePrefixKind.Ambiguous, null, text); }
        if (!matchesAction || (!bracketed && name.Split((char[]?)null,
            StringSplitOptions.RemoveEmptyEntries).Length > 3)) return null;
        return knownHero
            ? new(ChatLinePrefixKind.VoiceWheel, $"{name} ({hero})", action)
            : new(ChatLinePrefixKind.Ambiguous, null, text);
    }
}
