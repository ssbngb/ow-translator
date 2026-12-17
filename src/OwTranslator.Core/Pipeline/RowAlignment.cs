using OwTranslator.Core.Models;
using OwTranslator.Core.Parsing;

namespace OwTranslator.Core.Pipeline;

internal static class RowAlignment
{
    // Only a recognized player prefix supplies an anchor. Color can change
    // between observations of that same chat row (including All orange bleeding into red SystemAlert over explosions).
    internal static bool CompatibleColor(MatchRow old, MatchRow current) =>
        old.Value.Channel == current.Value.Channel ||
        OcrRowMatch.IsKnownPlayerChannelAndUnknown(old.Value.Channel, current.Value.Channel) ||
        !old.Value.PlayerRowAnchor.IsEmpty && !current.Value.PlayerRowAnchor.IsEmpty &&
        (old.Value.Channel == ChatChannel.All && current.Value.Channel == ChatChannel.SystemAlert ||
         old.Value.Channel == ChatChannel.SystemAlert && current.Value.Channel == ChatChannel.All);

    internal static bool CanIgnoreHistoryColor(MatchRow old, MatchRow current) =>
        !old.Value.PlayerRowAnchor.IsEmpty && !current.Value.PlayerRowAnchor.IsEmpty;

    internal static bool ExactHistoryText(MatchRow old, MatchRow current) =>
        old.Value.Status == current.Value.Status &&
        (OcrRowMatch.Exact(old.Value, current.Value) || SamePlayerHistoryText(old, current));

    internal static bool SamePlayerHistoryText(MatchRow old, MatchRow current) =>
        old.Value.Status == current.Value.Status && CanIgnoreHistoryColor(old, current) &&
        old.SameSender(current) &&
        (old.Value.Body == current.Value.Body || string.Equals(old.Body, current.Body, StringComparison.OrdinalIgnoreCase));

    private enum MatchQuality { None, Variant, Exact }
    private readonly record struct Cell(int Count, int PositionCost, int Exact, int Geometry, byte Step);

    // One ordered, one-to-one alignment over the entire retained history.
    // Skips on either side represent OCR omissions or newly revealed history.
    internal static int[] Align(MatchRow[] canonical, MatchRow[] prior, MatchRow[] visible, string[] firstSpellings)
    {
        int n = prior.Length, m = visible.Length;
        int[] mapping = new int[m];
        Array.Fill(mapping, -1);
        if (n == 0 || m == 0) return mapping;
        int[] residuals = FindClosingBracketMatches(canonical, visible);
        var exact = new bool[n, m];
        for (int i = 0; i < n; i++)
            for (int j = 0; j < m; j++)
                exact[i, j] = ExactHistoryText(canonical[i], visible[j]) || ExactHistoryText(prior[i], visible[j]) ||
                    canonical[i].Value.Status == visible[j].Value.Status && canonical[i].SameSender(visible[j]) &&
                    string.Equals(firstSpellings[i], visible[j].Value.Body, StringComparison.OrdinalIgnoreCase) &&
                    (CompatibleColor(canonical[i], visible[j]) || CanIgnoreHistoryColor(canonical[i], visible[j]));

        int playerRows = visible.Count(row => !row.Value.PlayerRowAnchor.IsEmpty);
        // Earlier visible matches leave surplus identical bottom rows available as new occurrences.
        // Geometry disambiguates a stationary view wider than retained history.
        var cells = new Cell[n + 1, m + 1];
        for (int i = 1; i <= n; i++)
            for (int j = 1; j <= m; j++)
            {
                var best = cells[i - 1, j] with { Step = 1 };
                Consider(cells[i, j - 1] with { Step = 2 });
                var quality = ClassifyMatch(i - 1, j - 1);
                if (quality != MatchQuality.None)
                {
                    var previous = cells[i - 1, j - 1];
                    int geometry = m > TimelineAligner.Capacity && OcrRowMatch.SameHistorySlot(prior[i - 1].Value, visible[j - 1].Value) ? 1 : 0;
                    Consider(new(previous.Count + 1, previous.PositionCost + j, previous.Exact + (quality == MatchQuality.Exact ? 1 : 0), previous.Geometry + geometry, 3));
                }
                cells[i, j] = best;
                void Consider(Cell candidate)
                {
                    if (candidate.Count > best.Count || candidate.Count == best.Count &&
                        (candidate.Geometry > best.Geometry || candidate.Geometry == best.Geometry &&
                        (candidate.PositionCost < best.PositionCost || candidate.PositionCost == best.PositionCost && candidate.Exact > best.Exact)))
                        best = candidate;
                }
            }
        for (int i = n, j = m; i > 0 && j > 0;)
        {
            switch (cells[i, j].Step)
            {
                case 3: mapping[--j] = --i; break;
                case 2: j--; break;
                default: i--; break;
            }
        }
        return mapping;

        MatchQuality ClassifyMatch(int i, int j)
        {
            var old = prior[i];
            var current = visible[j];
            if (residuals[j] == i) return MatchQuality.Exact;
            bool compatible = CompatibleColor(old, current);
            if (exact[i, j] && (compatible || m > 1)) return MatchQuality.Exact;
            bool stationary = OcrRowMatch.SameHistorySlot(old.Value, current.Value);
            bool anchored = stationary;
            bool independentExact = false;
            for (int a = 0; a < n; a++)
                for (int b = 0; b < m; b++)
                {
                    if (a == i || b == j || !exact[a, b] || (a < i) != (b < j)) continue;
                    independentExact = true;
                    double offset = visible[b].Value.PlayerRowAnchor.Top - prior[a].Value.PlayerRowAnchor.Top;
                    if (OcrRowMatch.SameHistorySlot(old.Value, current.Value, offset)) anchored = true;
                }
            bool soleJamo = playerRows == 1 && old.SameSender(current) && compatible &&
                old.Value.Status == current.Value.Status && OcrRowMatch.SameHangulJamoSkeleton(old.Body, current.Body);
            if (soleJamo) return MatchQuality.Variant;
            // A surviving row can shift upward while a new copy occupies its old bottom slot.
            bool tailScroll = j + 1 < m && old.SameSender(current) &&
                !old.Value.PlayerRowAnchor.IsEmpty && !current.Value.PlayerRowAnchor.IsEmpty &&
                current.Value.PlayerRowAnchor.Top < old.Value.PlayerRowAnchor.Top &&
                OcrRowMatch.SameHistorySlot(old.Value, visible[^1].Value);
            if (!anchored && !tailScroll) return MatchQuality.None;
            // Exact row identity takes precedence over explaining it as another row's OCR edit.
            for (int a = 0; a < n; a++)
                if (a != i && exact[a, j]) return MatchQuality.None;
            if ((old.IsVariantOf(current, stationary) || canonical[i].IsVariantOf(current, stationary)) &&
                (old.SameSender(current) && (compatible || independentExact || tailScroll) || independentExact)) return MatchQuality.Variant;
            if (!old.IsSameBodySenderVariantOf(current, stationary) &&
                !canonical[i].IsSameBodySenderVariantOf(current, stationary)) return MatchQuality.None;
            if (independentExact) return MatchQuality.Variant;
            if (stationary && CompatibleColor(old, current) &&
                OcrRowMatch.IsCrossScriptSenderPair(old.Sender, current.Sender) &&
                OcrRowMatch.HasEnoughLetters(current.Body) &&
                string.Equals(old.Body, current.Body, StringComparison.OrdinalIgnoreCase)) return MatchQuality.Variant;
            // Two different stationary bodies corroborate broad sender OCR jitter.
            if (stationary)
                for (int a = 0; a < n; a++)
                    for (int b = 0; b < m; b++)
                        if (a != i && b != j && (a < i) == (b < j) &&
                            !string.Equals(current.BodyDistinctKey, visible[b].BodyDistinctKey, StringComparison.OrdinalIgnoreCase) &&
                            OcrRowMatch.SameHistorySlot(prior[a].Value, visible[b].Value) &&
                            prior[a].IsSameBodySenderVariantOf(visible[b])) return MatchQuality.Variant;
            return MatchQuality.None;
        }
    }

    internal static int[] FindClosingBracketMatches(MatchRow[] prior, MatchRow[] visible)
    {
        int[] matches = new int[visible.Length];
        Array.Fill(matches, -1);
        for (int j = 0; j < visible.Length; j++)
        {
            var current = visible[j];
            // Only a committed player can disambiguate this slot. A tentative
            // name in the previous frame may itself have been misread.
            if (!current.Value.PlayerRowAnchor.IsEmpty && prior.Any(old =>
                OcrRowMatch.SameHistorySlot(old.Value, current.Value) &&
                string.Equals(old.Body, current.Body, StringComparison.OrdinalIgnoreCase))) continue;
            for (int i = 0; i < prior.Length; i++)
            {
                if (!SameClosingBracketSlot(prior[i], current)) continue;
                if (matches[j] >= 0)
                {
                    matches[j] = -1;
                    break;
                }
                matches[j] = i;
            }
        }
        return matches;

        static bool SameClosingBracketSlot(MatchRow old, MatchRow current)
        {
            var a = old.Value;
            var b = current.Value;
            if (!a.ClosingBracketResidualAnchor.IsEmpty)
                return SameResidualAndPlayer(old, current);
            return !b.ClosingBracketResidualAnchor.IsEmpty && SameResidualAndPlayer(current, old);
        }
    }

    internal static bool SameResidualAndPlayer(MatchRow residual, MatchRow player) =>
        residual.Value.Status == player.Value.Status && CompatibleColor(residual, player) &&
        OcrRowMatch.SameHistorySlot(residual.Value.ClosingBracketResidualAnchor, player.Value.PlayerRowAnchor) &&
        residual.Body == player.Body;
}
