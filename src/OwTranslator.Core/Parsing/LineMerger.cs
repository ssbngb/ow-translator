using OwTranslator.Core.Models;

namespace OwTranslator.Core.Parsing;

public sealed record MergedChatLine(OcrLine Line, bool HadSameColorAdjacentPrev = false)
{
    internal RectD FirstRowBounds { get; init; } = Line.BBox;
    internal bool HasWrappedBody { get; init; }
    internal bool HasUncertainContinuation { get; init; }
    internal bool HasWithheldContinuation { get; init; }
    // A known standalone sign cannot be a player prefix. Don't let a system-event
    // regex timeout turn it into an ambiguous local chat row during startup.
    internal ChatLinePrefix Prefix { get; init; } = LineMerger.IsMapSign(Line.Text)
        ? new(ChatLinePrefixKind.None, null, Line.Text.Trim())
        : ChatLinePrefixRecognizer.Recognize(Line.Text);
}

public static class LineMerger
{
    public static IReadOnlyList<MergedChatLine> Merge(IEnumerable<OcrLine> lines)
    {
        var ordered = lines.OrderBy(line => line.BBox.Top).ThenBy(line => line.BBox.Left).ToArray();
        List<MergedChatLine> physicalRows = [];
        List<int> rowNumbers = [];
        int rowNumber = 0;
        for (int start = 0; start < ordered.Length;)
        {
            int end = start + 1;
            while (end < ordered.Length && IsSamePhysicalRow(ordered[start].BBox, ordered[end].BBox)) end++;
            if (end == start + 1)
                physicalRows.Add(new(ordered[start]));
            else
                MergeHorizontal(ordered[start..end].OrderBy(line => line.BBox.Left)
                    .Select(line => new MergedChatLine(line)).ToArray(), physicalRows);
            while (rowNumbers.Count < physicalRows.Count) rowNumbers.Add(rowNumber);
            rowNumber++;
            start = end;
        }

        return MergeVertical(physicalRows, rowNumbers);
    }

    private static void MergeHorizontal(IReadOnlyList<MergedChatLine> rows, List<MergedChatLine> result)
    {
        OcrLine? previous = null;
        double anchorLeft = 0;
        for (int i = 0; i < rows.Count; i++)
        {
            var (row, _, end) = ReadWrappedEvent(rows, i);
            i = end;
            bool adjacent = previous != null && AreAdjacent(previous, row.Line, anchorLeft, horizontal: true);
            row = row with { HadSameColorAdjacentPrev = adjacent || row.HadSameColorAdjacentPrev };
            if (adjacent && !row.Prefix.IsStrongBoundary && !IsMapSign(row.Line.Text) && !IsMapSign(result[^1].Line.Text))
            {
                result[^1] = Join(result[^1], row, horizontal: true);
            }
            else
            {
                result.Add(row);
                anchorLeft = row.Line.BBox.Left;
            }
            previous = rows[i].Line;
        }
    }

    private static IReadOnlyList<MergedChatLine> MergeVertical(IReadOnlyList<MergedChatLine> rows, List<int> rowNumbers)
    {
        List<MergedChatLine> result = [];
        var blockIndices = new int[rows.Count];
        Array.Fill(blockIndices, -1);
        for (int i = 0; i < rows.Count; i++)
        {
            if (blockIndices[i] >= 0) continue;
            var (row, firstTail, end) = ReadWrappedEvent(rows, i, rowNumbers, blockIndices);
            int predecessor = -1;
            double closest = double.PositiveInfinity;
            for (int j = i - 1; j >= 0 && rowNumbers[j] >= rowNumbers[i] - 1; j--)
            {
                if (blockIndices[j] < 0) continue;
                var block = result[blockIndices[j]];
                double anchor = block.FirstRowBounds.Left;
                double distance = Math.Abs(row.Line.BBox.Left - anchor);
                if (distance < closest && AreAdjacent(rows[j].Line, rows[i].Line, anchor, horizontal: false))
                {
                    closest = distance;
                    predecessor = blockIndices[j];
                }
            }
            row = row with { HadSameColorAdjacentPrev = predecessor >= 0 || row.HadSameColorAdjacentPrev };
            if (predecessor >= 0 && !row.Prefix.IsStrongBoundary && !IsMapSign(row.Line.Text) && !IsMapSign(result[predecessor].Line.Text))
            {
                result[predecessor] = Join(result[predecessor], row, horizontal: false);
                blockIndices[i] = predecessor;
            }
            else
            {
                blockIndices[i] = result.Count;
                result.Add(row);
            }
            if (firstTail >= 0)
            {
                blockIndices[firstTail] = blockIndices[i];
                blockIndices[end] = blockIndices[i];
            }
        }
        return result;
    }

    internal static bool IsMapSign(string text)
    {
        var sign = text.AsSpan().Trim();
        return sign is "WELCOME TO BUSAN" or "ON THE AIR";
    }

    private static (MergedChatLine Row, int FirstTail, int End) ReadWrappedEvent(IReadOnlyList<MergedChatLine> rows,
        int index, List<int>? rowNumbers = null, int[]? blockIndices = null)
    {
        var first = rows[index];
        if (first.Prefix.Kind != ChatLinePrefixKind.None || first.HasUncertainContinuation) return (first, -1, index);

        // Recognize a split event before adding its first fragment to a player block.
        var candidate = first;
        bool horizontal = rowNumbers == null;
        double anchor = first.Line.BBox.Left;
        int previous = index, firstTail = -1;
        for (int part = 0; part < 2; part++)
        {
            int next = horizontal ? previous + 1 : FindNextInColumn(previous);
            if (next < 0 || next >= rows.Count) break;
            var tail = rows[next];
            if (tail.Prefix.Kind is not (ChatLinePrefixKind.None or ChatLinePrefixKind.VoiceWheel) || tail.HasUncertainContinuation ||
                !AreAdjacent(rows[previous].Line, tail.Line, anchor, horizontal)) break;
            if (firstTail < 0) firstTail = next;
            previous = next;
            candidate = Join(candidate, tail, horizontal);
            if (tail.Prefix.Kind == ChatLinePrefixKind.VoiceWheel)
            {
                // The target plus "says" can look like a standalone wheel
                // event. Require a complete event with the preceding fragment.
                var wholeEvent = ChatLinePrefixRecognizer.Recognize(candidate.Line.Text);
                if (wholeEvent.Kind == ChatLinePrefixKind.VoiceWheel)
                    return (candidate with { Prefix = wholeEvent }, firstTail, next);
                break;
            }
            if (candidate.Prefix.Kind is ChatLinePrefixKind.System or ChatLinePrefixKind.VoiceWheel or ChatLinePrefixKind.Ambiguous)
                return (candidate, firstTail, next);
        }
        return (first, -1, index);

        int FindNextInColumn(int prior)
        {
            int group = rowNumbers![prior] + 1;
            int nearest = -1;
            double closest = double.PositiveInfinity;
            for (int j = prior + 1; j < rows.Count && rowNumbers[j] <= group; j++)
            {
                if (rowNumbers[j] != group || blockIndices![j] >= 0) continue;
                double distance = Math.Abs(rows[j].Line.BBox.Left - anchor);
                if (distance < closest && AreAdjacent(rows[prior].Line, rows[j].Line, anchor, horizontal: false))
                {
                    closest = distance;
                    nearest = j;
                }
            }
            return nearest;
        }
    }

    private static bool IsSamePhysicalRow(RectD first, RectD next)
    {
        double height = Math.Min(first.Height, next.Height);
        double centerOffset = (next.Top - first.Top + next.Bottom - first.Bottom) / 2;
        return height > 0 && Math.Abs(centerOffset) <= height * 0.35 &&
            Math.Min(first.Bottom, next.Bottom) - Math.Max(first.Top, next.Top) >= height * 0.65;
    }

    private static bool AreAdjacent(OcrLine previous, OcrLine current, double anchorLeft, bool horizontal)
    {
        if (previous.Channel != current.Channel) return false;
        var first = previous.BBox;
        var next = current.BBox;
        double avgHeight = (first.Height + next.Height) / 2;
        double minHeight = Math.Min(first.Height, next.Height);
        double maxHeight = Math.Max(first.Height, next.Height);
        if (horizontal)
        {
            double gap = next.Left - first.Right;
            return IsSamePhysicalRow(first, next) && maxHeight <= minHeight * 2.2 &&
                gap >= -avgHeight * 0.5 && gap <= avgHeight * 1.8;
        }

        double yGap = next.Top - first.Bottom;
        double xOffset = Math.Abs(next.Left - anchorLeft);
        return !IsSamePhysicalRow(first, next) && (minHeight <= 0 ||
                maxHeight <= minHeight * (xOffset <= avgHeight ? 2.5 : 2.2)) &&
            yGap >= -avgHeight * 0.5 && yGap <= Math.Round(avgHeight * 0.45, 4) &&
            xOffset <= avgHeight * 3.0;
    }

    private static MergedChatLine Join(MergedChatLine block, MergedChatLine tail, bool horizontal)
    {
        var first = block.Line.BBox;
        var next = tail.Line.BBox;
        var bounds = new RectD(Math.Min(first.Left, next.Left), Math.Min(first.Top, next.Top),
            Math.Max(first.Right, next.Right), Math.Max(first.Bottom, next.Bottom));
        string rawText = block.Line.Text.TrimEnd() + " " + tail.Line.Text.TrimStart();
        // MergeHorizontal already checked color and geometry. A standalone colon on
        // the next physical row is never evidence for a player's name.
        if (horizontal && block.Prefix.Kind == ChatLinePrefixKind.Ambiguous &&
            tail.Prefix.Kind == ChatLinePrefixKind.BareColon && !block.HasWithheldContinuation &&
            !tail.HasWithheldContinuation && IsPairedName(block.Line.Text.AsSpan().Trim()) &&
            ChatLinePrefixRecognizer.Recognize(rawText) is { Kind: ChatLinePrefixKind.Player, Body.Length: > 0 } player &&
            block.Line.Text.AsSpan().Trim()[1..^1].Trim().SequenceEqual(player.SenderName))
        {
            return block with
            {
                Line = block.Line with { Text = rawText, BBox = bounds },
                FirstRowBounds = bounds,
                HasUncertainContinuation = block.HasUncertainContinuation || tail.HasUncertainContinuation,
                Prefix = player
            };
        }
        bool withholdTail = block.HasWithheldContinuation || tail.Prefix.Kind == ChatLinePrefixKind.BareColon;
        string body = withholdTail ? block.Prefix.Body : (block.Prefix.Body + " " + tail.Prefix.Body).Trim();
        var prefix = block.Prefix.Kind == ChatLinePrefixKind.None
            ? ChatLinePrefixRecognizer.Recognize(body)
            : block.Prefix with { Body = body };
        return block with
        {
            Line = block.Line with { Text = rawText, BBox = bounds,
                InconclusiveColorSample = block.Line.InconclusiveColorSample || tail.Line.InconclusiveColorSample },
            FirstRowBounds = horizontal && !withholdTail ? bounds : block.FirstRowBounds,
            HasWrappedBody = block.HasWrappedBody || !horizontal && !withholdTail && tail.Prefix.Body.Length > 0,
            HasUncertainContinuation = block.HasUncertainContinuation || tail.HasUncertainContinuation ||
                tail.Prefix.Kind != ChatLinePrefixKind.None,
            HasWithheldContinuation = withholdTail || tail.HasWithheldContinuation,
            Prefix = prefix
        };
    }

    private static bool IsPairedName(ReadOnlySpan<char> text) => text.Length > 2 &&
        (text[0], text[^1]) is ('[', ']') or ('［', '］') or ('【', '】') or ('(', ')') or ('（', '）');
}
