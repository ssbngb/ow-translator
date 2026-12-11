using OwTranslator.Core.Models;

namespace OwTranslator.Core.Parsing;

public static class OwChatParser
{
    public static ParsedMessage? Parse(MergedChatLine line, FilterSettings settings)
    {
        var row = line.Line;
        var prefix = line.Prefix;
        if (prefix.Body.Length == 0) return null;

        var language = LanguageDetector.Analyze(prefix.Body);
        bool playerChannel = row.Channel is ChatChannel.Team or ChatChannel.All
            or ChatChannel.Group or ChatChannel.Whisper;
        bool enabled = settings.IsChannelEnabled(row.Channel);

        bool keep = prefix.Kind switch
        {
            ChatLinePrefixKind.VoiceWheel => !settings.EnableSystemFilter && enabled,
            ChatLinePrefixKind.System => !settings.EnableSystemFilter,
            ChatLinePrefixKind.Player => enabled,
            ChatLinePrefixKind.Ambiguous => playerChannel && enabled,
            ChatLinePrefixKind.StrongResidual => enabled && language.HasSubstantiveForeignText
                && (row.Channel != ChatChannel.SystemAlert || !settings.EnableSystemFilter),
            ChatLinePrefixKind.BareColon => !line.HadSameColorAdjacentPrev && enabled
                && row.Channel != ChatChannel.SystemAlert && language.HasSubstantiveForeignText,
            ChatLinePrefixKind.None => !line.HadSameColorAdjacentPrev && playerChannel && enabled
                && row.ChannelConfidence >= settings.HighChannelConfidence && language.HasSubstantiveForeignText,
            _ => false
        };

        if (!keep) return null;
        var status = prefix.Kind != ChatLinePrefixKind.Ambiguous && language.HasSubstantiveForeignText
            ? MessageStatus.Pending : MessageStatus.SkippedLocal;
        return new(prefix.SenderName, prefix.Body, row.Channel, language.Language, status)
        {
            IsAiContextEligible = !line.HasUncertainContinuation && prefix.Kind == ChatLinePrefixKind.Player && playerChannel &&
                ChatLinePrefixRecognizer.Recognize(prefix.Body).Kind == ChatLinePrefixKind.None
        };
    }
}
