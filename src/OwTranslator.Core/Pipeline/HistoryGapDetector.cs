using OwTranslator.Core.Models;
using OwTranslator.Core.Parsing;
using static OwTranslator.Core.Pipeline.RowAlignment;
using Entry = OwTranslator.Core.Pipeline.TimelineAligner.Entry;

namespace OwTranslator.Core.Pipeline;

internal static class HistoryGapDetector
{
    // Prefix alignment may bridge rows that OCR missed when both neighbors were
    // committed. Do not treat an unseen player row inside that gap as history.
    internal static Dictionary<int, long>? FindMissingRows(List<Entry> history, IReadOnlyList<ParsedMessage> visible, int prefix)
    {
        if (prefix < 3 || prefix > TimelineAligner.Capacity) return null;
        Dictionary<int, long>? missing = null;
        int previous = -1;
        int previousIndex = -1;
        for (int i = 0; i < prefix; i++)
        {
            var row = new MatchRow(visible[i]);
            int match = history.FindIndex(previous + 1, entry => MatchesHistoryEntry(entry, row));
            if (match < 0) continue;
            if (previous >= 0)
            {
                int gapCursor = previous + 1;
                for (int j = previousIndex + 1; j < i; j++)
                {
                    if (visible[j].Status != MessageStatus.Pending || visible[j].SenderName == null) continue;
                    var gap = new MatchRow(visible[j]);
                    // Only the unmatched interval between the two anchors can
                    // explain this row. Earlier copies have already been consumed.
                    int explained = history.FindIndex(gapCursor, match - gapCursor, entry =>
                    {
                        bool stationary = OcrRowMatch.SameHistorySlot(entry.Row.Value, gap.Value);
                        return MatchesHistoryEntry(entry, gap) ||
                            entry.Row.IsVariantOf(gap, stationary) ||
                            entry.Row.IsSameBodySenderVariantOf(gap, stationary);
                    });
                    if (explained >= 0)
                    {
                        gapCursor = explained + 1;
                        continue;
                    }
                    (missing ??= []).Add(j, history[match].Message.Seq);
                }
            }
            previous = match;
            previousIndex = i;
        }
        return missing;
    }

    internal static bool MatchesHistoryEntry(Entry entry, MatchRow row) =>
        ExactHistoryText(entry.Row, row) ||
        entry.Row.Value.Status == row.Value.Status && entry.Row.SameSender(row) &&
        string.Equals(entry.FirstSpelling, row.Value.Body, StringComparison.OrdinalIgnoreCase) &&
        (entry.Row.Value.Channel == row.Value.Channel || CanIgnoreHistoryColor(entry.Row, row));
}
