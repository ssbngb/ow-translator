using OwTranslator.Core.Models;

namespace OwTranslator.Core.Parsing;

internal enum ChatParseMode { Game, Demo, Sandbox }

public static class OwChatParser
{
    public static ParsedMessage? Parse(MergedChatLine line, FilterSettings settings) =>
        Parse(line, settings, ChatParseMode.Game);

    internal static ParsedMessage? Parse(MergedChatLine line, FilterSettings settings, ChatParseMode mode)
    {
        var row = line.Line;
        var prefix = line.Prefix;
        if (prefix.Body.Length == 0) return null;

        bool playerChannel = row.Channel is ChatChannel.Team or ChatChannel.All
            or ChatChannel.Group or ChatChannel.Whisper;
        // A short name can disappear between intact brackets. Treat the row as
        // recoverable, never as an identified player or an AI context source.
        bool emptyName = playerChannel && prefix.Kind == ChatLinePrefixKind.Ambiguous && mode == ChatParseMode.Game &&
            row.ChannelConfidence >= settings.HighChannelConfidence && !row.InconclusiveColorSample &&
            !line.HasUncertainContinuation && !line.HasWrappedBody && !line.FirstRowBounds.IsEmpty &&
            (prefix.Body.StartsWith("[]:", StringComparison.Ordinal) || prefix.Body.StartsWith("[]：", StringComparison.Ordinal));
        if (emptyName)
        {
            string body = prefix.Body[3..].Trim();
            if (LanguageDetector.Analyze(body).Language == DetectedLanguage.Korean &&
                ChatLinePrefixRecognizer.Recognize(body).Kind == ChatLinePrefixKind.None)
                prefix = new(ChatLinePrefixKind.StrongResidual, null, body);
            else emptyName = false;
        }
        if (prefix.Kind == ChatLinePrefixKind.Player && prefix.Body is "ㄹo?" or "ㄹO?" or "ㄹ0?")
            prefix = prefix with { Body = "ㄹㅇ?" };
        var language = LanguageDetector.Analyze(prefix.Body);
        bool enabled = settings.IsChannelEnabled(row.Channel);

        bool keep = prefix.Kind switch
        {
            ChatLinePrefixKind.VoiceWheel => !settings.EnableSystemFilter && enabled,
            ChatLinePrefixKind.System => !settings.EnableSystemFilter,
            ChatLinePrefixKind.Player => enabled,
            ChatLinePrefixKind.Ambiguous => playerChannel && enabled,
            ChatLinePrefixKind.StrongResidual => mode != ChatParseMode.Sandbox && enabled && language.HasSubstantiveForeignText
                && (row.Channel != ChatChannel.SystemAlert || !settings.EnableSystemFilter)
                && (!prefix.IsParenthesisResidual || !settings.EnableSystemFilter),
            ChatLinePrefixKind.BareColon => false,
            ChatLinePrefixKind.None => enabled && language.HasSubstantiveForeignText &&
                (mode == ChatParseMode.Sandbox || mode == ChatParseMode.Demo && !line.HadSameColorAdjacentPrev &&
                    (playerChannel && row.ChannelConfidence >= settings.HighChannelConfidence ||
                     row.Channel == ChatChannel.Unknown && row.ChannelConfidence == 0 && !row.InconclusiveColorSample)),
            _ => false
        };

        if (!keep) return null;
        bool localOnly = prefix.Kind is ChatLinePrefixKind.Ambiguous or ChatLinePrefixKind.System or ChatLinePrefixKind.VoiceWheel
            || prefix.IsParenthesisResidual;
        var status = !localOnly && language.HasSubstantiveForeignText
            ? MessageStatus.Pending : MessageStatus.SkippedLocal;
        return new(prefix.SenderName, prefix.Body, row.Channel, language.Language, status)
        {
            PrimaryLanguage = language.PrimaryLanguage,
            AllowLocalGlossary = emptyName,
            MayTranslateRemotely = !localOnly && (prefix.Kind == ChatLinePrefixKind.Player ||
                mode != ChatParseMode.Game && prefix.Kind == ChatLinePrefixKind.None),
            PlayerRowAnchor = prefix.Kind == ChatLinePrefixKind.Player ? line.FirstRowBounds : default,
            ClosingBracketResidualAnchor = prefix.Kind == ChatLinePrefixKind.StrongResidual && !prefix.IsParenthesisResidual
                ? line.FirstRowBounds : default,
            HasWrappedBody = line.HasWrappedBody,
            IsAiContextEligible = !line.HasUncertainContinuation && prefix.Kind == ChatLinePrefixKind.Player && playerChannel &&
                ChatLinePrefixRecognizer.Recognize(prefix.Body).Kind == ChatLinePrefixKind.None
        };
    }
}
