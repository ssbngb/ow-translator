using System.Windows.Media;
using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;

namespace OwTranslator.App.UI;

internal sealed record HistoryRow(TranslationHistoryEntry Entry, string Heading, Brush ChannelBrush);

internal sealed class HistoryProjection
{
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<TranslationHistoryEntry, HistoryRow> rows = new();

    internal HistoryRow[] Filter(IEnumerable<TranslationHistoryEntry> history, string query, string channelTag)
    {
        bool filterChannel = Enum.TryParse(channelTag, out ChatChannel channel);
        return history.Reverse().Where(entry =>
            (!filterChannel || entry.Message.Channel == channel) &&
            (query.Length == 0 || entry.Message.Body.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                entry.Message.TranslatedText?.Contains(query, StringComparison.OrdinalIgnoreCase) == true ||
                entry.Message.SenderName?.Contains(query, StringComparison.OrdinalIgnoreCase) == true))
            .Select(entry => rows.GetValue(entry, static item => new HistoryRow(item,
                $"{item.ObservedAt:HH:mm:ss}  {ChannelLabel(item.Message.Channel)}  {item.Message.SenderName ?? "未知发送者"}",
                TranslationOverlayWindow.GetChannelBrushes(item.Message.Channel).Channel))).ToArray();
    }

    private static string ChannelLabel(ChatChannel channel) => channel switch
    {
        ChatChannel.Team => "队伍", ChatChannel.All => "全局", ChatChannel.Group => "小队",
        ChatChannel.Whisper => "私聊", ChatChannel.SystemAlert => "系统", _ => "未知频道"
    };
}
