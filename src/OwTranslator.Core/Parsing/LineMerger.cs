using OwTranslator.Core.Models;

namespace OwTranslator.Core.Parsing;

public sealed record MergedChatLine(OcrLine Line, bool HadSameColorAdjacentPrev = false)
{
    internal bool HasUncertainContinuation { get; init; }
    internal ChatLinePrefix Prefix { get; init; } = ChatLinePrefixRecognizer.Recognize(Line.Text);
}

public static class LineMerger
{
    public static IReadOnlyList<MergedChatLine> Merge(IEnumerable<OcrLine> lines)
    {
        List<MergedChatLine> result = [];
        OcrLine? previous = null;
        foreach (var current in lines.OrderBy(l => l.BBox.Top).ThenBy(l => l.BBox.Left))
        {
            bool adjacent = previous is not null && previous.Channel == current.Channel
                && current.BBox.Top - previous.BBox.Bottom
                    <= Math.Round((previous.BBox.Height + current.BBox.Height) / 2.0 * 0.45, 4);
            var row = new MergedChatLine(current, adjacent);
            bool isParentheticalContinuation = adjacent && row.Prefix.Kind == ChatLinePrefixKind.Ambiguous &&
                result[^1].Prefix.Kind == ChatLinePrefixKind.Player &&
                ChatLinePrefixRecognizer.IsParentheticalContinuation(current.Text);
            if (adjacent && (!row.Prefix.IsStrongBoundary || isParentheticalContinuation))
            {
                var block = result[^1];
                var bounds = block.Line.BBox;
                var extendedBounds = new RectD(
                    Math.Min(bounds.Left, current.BBox.Left), Math.Min(bounds.Top, current.BBox.Top),
                    Math.Max(bounds.Right, current.BBox.Right), Math.Max(bounds.Bottom, current.BBox.Bottom));
                string tail = current.Text.TrimStart();
                string joined = block.Line.Text.TrimEnd() + " " + tail;
                // A complete event is a strong boundary even after wrapping adds more text.
                // An initially unstructured fragment may itself become a complete event.
                var prefix = block.Prefix.Kind == ChatLinePrefixKind.None
                    ? ChatLinePrefixRecognizer.Recognize(joined)
                    : block.Prefix with { Body = (block.Prefix.Body + " " + tail).Trim() };
                result[^1] = block with
                {
                    Line = block.Line with { Text = joined, BBox = extendedBounds },
                    HasUncertainContinuation = block.HasUncertainContinuation || row.Prefix.Kind != ChatLinePrefixKind.None,
                    Prefix = prefix
                };
            }
            else
            {
                result.Add(row);
            }
            // The next gap is measured from this physical row, even if it was folded into a block.
            previous = current;
        }
        return result;
    }
}
