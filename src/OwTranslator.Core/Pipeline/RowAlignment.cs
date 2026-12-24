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
        var fragments = new bool[n, m];
        for (int i = 0; i < n; i++)
            for (int j = 0; j < m; j++)
            {
                exact[i, j] = ExactHistoryText(canonical[i], visible[j]) || ExactHistoryText(prior[i], visible[j]) ||
                    canonical[i].Value.Status == visible[j].Value.Status && canonical[i].SameSender(visible[j]) &&
                    string.Equals(firstSpellings[i], visible[j].Value.Body, StringComparison.OrdinalIgnoreCase) &&
                    (CompatibleColor(canonical[i], visible[j]) || CanIgnoreHistoryColor(canonical[i], visible[j]));
                fragments[i, j] = !exact[i, j] && (IsFragment(prior[i], visible[j]) ||
                    canonical[i] != prior[i] && IsFragment(canonical[i], visible[j]));
            }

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
            bool iconNoise = IsIconNoise(old, current);
            bool needsSupport = fragments[i, j] || iconNoise;
            bool anchored = stationary;
            bool corroborated = false;
            bool independentExact = false;
            for (int a = 0; a < n; a++)
                for (int b = 0; b < m; b++)
                {
                    if (a == i || b == j || (a < i) != (b < j)) continue;
                    if (!exact[a, b] && !(needsSupport && fragments[a, b])) continue;
                    independentExact |= exact[a, b];
                    double offset = visible[b].Value.PlayerRowAnchor.Top - prior[a].Value.PlayerRowAnchor.Top;
                    if (iconNoise && OcrRowMatch.SameHistorySlot(prior[a].Value, visible[b].Value))
                        corroborated = true;
                    if (OcrRowMatch.SameHistorySlot(old.Value, current.Value, offset))
                    {
                        anchored = true;
                        corroborated |= CanIgnoreHistoryColor(prior[a], visible[b]);
                    }
                }
            bool soleJamo = playerRows == 1 && old.SameSender(current) && compatible &&
                old.Value.Status == current.Value.Status && OcrRowMatch.SameHangulJamoSkeleton(old.Body, current.Body);
            if (soleJamo) return MatchQuality.Variant;
            // A surviving row can shift upward while a new copy occupies its old bottom slot.
            bool tailScroll = j + 1 < m && old.SameSender(current) &&
                !old.Value.PlayerRowAnchor.IsEmpty && !current.Value.PlayerRowAnchor.IsEmpty &&
                current.Value.PlayerRowAnchor.Top < old.Value.PlayerRowAnchor.Top &&
                OcrRowMatch.SameHistorySlot(old.Value, visible[^1].Value);
            bool fragment = needsSupport && corroborated ||
                fragments[i, j] && HasFragmentGeometry(old, canonical[i], current, stationary);
            if (!anchored && !tailScroll && !fragment) return MatchQuality.None;
            // Exact row identity takes precedence over explaining it as another row's OCR edit.
            for (int a = 0; a < n; a++)
                if (a != i && exact[a, j]) return MatchQuality.None;
            if (fragment) return MatchQuality.Variant;
            if ((old.IsVariantOf(current, stationary) || canonical[i].IsVariantOf(current, stationary)) &&
                (old.SameSender(current) && (compatible || independentExact || tailScroll) || independentExact)) return MatchQuality.Variant;
            if (!old.IsSameBodySenderVariantOf(current, stationary) &&
                !canonical[i].IsSameBodySenderVariantOf(current, stationary)) return MatchQuality.None;
            if (independentExact) return MatchQuality.Variant;
            // A fading opening bracket can absorb the first vertical stroke of the name.
            // Only trust this on the latest isolated row, with both edges still in place.
            if (i == n - 1 && m == 1 && stationary && IsNarrowInitialJitter(canonical[i], old, current))
                return MatchQuality.Variant;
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

    private static bool IsNarrowInitialJitter(MatchRow canonical, MatchRow old, MatchRow current)
    {
        // The last observation may include a stray trailing glyph. Compare the committed text.
        if (canonical.Value.Channel != current.Value.Channel || canonical.Value.Body != current.Value.Body ||
            canonical.Sender is not { Length: >= 5 } a || current.Sender is not { Length: >= 5 } b) return false;
        var before = old.Value.PlayerRowAnchor;
        var after = current.Value.PlayerRowAnchor;
        double tolerance = Math.Min(before.Height, after.Height) * 0.1;
        if (Math.Abs(before.Left - after.Left) > tolerance || Math.Abs(before.Right - after.Right) > tolerance ||
            Math.Abs(before.Top - after.Top) > tolerance || Math.Abs(before.Bottom - after.Bottom) > tolerance)
            return false;
        if (a.Length < b.Length) (a, b) = (b, a);
        if (a[0] is not ('l' or 'I')) return false;
        return a.Length == b.Length
            ? b[0] is 'l' or 'I' && a.AsSpan(1).SequenceEqual(b.AsSpan(1))
            : a.AsSpan(1).SequenceEqual(b);
    }

    // Without a neighboring row, a text prefix alone is insufficient evidence.
    private static bool HasFragmentGeometry(MatchRow old, MatchRow canonical, MatchRow current, bool stationary)
    {
        var a = old.Value.PlayerRowAnchor;
        var b = current.Value.PlayerRowAnchor;
        if (IsBrokenName(old, current)) return true;
        bool narrower = a.Width - b.Width > a.Height;
        if (stationary && (old.SameSender(current) || canonical.SameSender(current)))
            return narrower || IsMergedEnding(old, current);
        return narrower && old.SameSender(current) && b.Top > a.Top &&
            Math.Abs(a.Left - b.Left) < a.Height && OcrRowMatch.HasEnoughLetters(current.Body) &&
            old.Body.Length > current.Body.Length && old.Body[current.Body.Length] == ' ' &&
            old.Body.StartsWith(current.Body, StringComparison.OrdinalIgnoreCase);
    }

    internal static MatchRow PreserveFullRow(MatchRow old, MatchRow current)
    {
        if (old.Value.Body == current.Value.Body && old.SameSender(current)) return current;
        // Keep the last full snapshot intact. Updating just one clipped row's
        // position would corrupt the relative spacing on the next frame.
        if (IsIconNoise(old, current)) return old;
        bool partial = current.Body.Length != old.Body.Length || IsBrokenName(old, current);
        return partial && IsFragment(old, current) ? old : current;
    }

    private static bool IsIconNoise(MatchRow old, MatchRow current)
    {
        var a = old.Value.PlayerRowAnchor;
        var b = current.Value.PlayerRowAnchor;
        // The channel icon has been included in the name box, with only
        // scattered glyphs left in the body. Require a stationary neighbor too.
        return !a.IsEmpty && !b.IsEmpty && a.Left - b.Left > a.Height &&
            Math.Abs(a.Top - b.Top) < a.Height * 0.5 && Math.Abs(a.Right - b.Right) < a.Height &&
            old.Value.Status == current.Value.Status && old.SameSender(current) && CompatibleColor(old, current) &&
            current.Body.Length * 2 < old.Body.Length && current.Body.Contains(' ') &&
            current.Body.Split(' ').All(word => word.Length == 1);
    }

    // Reopening chat can move every row while OCR loses parts of several lines at
    // once. Use the ordered alignment above to check their relative spacing.
    private static bool IsFragment(MatchRow old, MatchRow current)
    {
        if (!CanIgnoreHistoryColor(old, current) || !CompatibleColor(old, current) ||
            old.Value.Status != current.Value.Status || old.Sender == null || current.Sender == null)
            return false;
        if (!old.SameSender(current) && !SimilarName(old.Sender, current.Sender)) return false;

        var full = old.Body.AsSpan().TrimStart("• ");
        var part = current.Body.AsSpan().TrimStart("• ");
        if (part.Length == 0) return false;
        if (full.StartsWith(part, StringComparison.OrdinalIgnoreCase))
            return full.Length == part.Length || full[part.Length] == ' ';
        if (part.Length >= 4 && full.EndsWith(part, StringComparison.OrdinalIgnoreCase) &&
            full[^(part.Length + 1)] == ' ') return true;
        int noise = part.IndexOfAny('.', ',', '「');
        if (noise > 0 && part.Length - noise <= 2 && part[..noise].Contains(' ') &&
            !char.IsDigit(part[noise - 1]) && !char.IsDigit(part[^1]) &&
            full.StartsWith(part[..noise].TrimEnd(), StringComparison.OrdinalIgnoreCase)) return true;
        return IsMergedEnding(old, current);
    }

    private static bool IsMergedEnding(MatchRow old, MatchRow current)
    {
        // A pair of final glyphs can merge even though the box still spans the entire line.
        var full = old.Body.AsSpan();
        var part = current.Body.AsSpan();
        return part.Length >= 8 && full.Length == part.Length + 1 &&
            full.StartsWith(part[..^1], StringComparison.OrdinalIgnoreCase) && char.IsLetter(part[^1]) &&
            char.IsLetter(full[^1]) && char.IsLetter(full[^2]) &&
            Math.Abs(old.Value.PlayerRowAnchor.Right - current.Value.PlayerRowAnchor.Right) <= 2;
    }

    private static bool SimilarName(string name, string observed)
    {
        if (name.Length < 5 || observed.Length < 5 || Math.Abs(name.Length - observed.Length) > 2) return false;
        int index = 0, matched = 0, extra = 0;
        foreach (char c in observed)
        {
            if (!char.IsLetterOrDigit(c)) continue;
            if (index < name.Length && char.ToUpperInvariant(name[index]) == char.ToUpperInvariant(c))
                index++;
            else if (index + 1 < name.Length && char.ToUpperInvariant(name[index + 1]) == char.ToUpperInvariant(c))
                index += 2;
            else
            {
                if (char.IsDigit(c) || ++extra > 2) return false;
                continue;
            }
            matched++;
        }
        return matched >= 5 && matched >= name.Length - 2;
    }

    private static bool IsBrokenName(MatchRow old, MatchRow current) =>
        current.Sender != null && current.Sender.Any(char.IsWhiteSpace) &&
        OcrRowMatch.HasEnoughLetters(old.Body) &&
        string.Equals(old.Body, current.Body, StringComparison.OrdinalIgnoreCase) &&
        Math.Abs(old.Value.PlayerRowAnchor.Right - current.Value.PlayerRowAnchor.Right) <= 2 &&
        Math.Abs(old.Value.PlayerRowAnchor.Top - current.Value.PlayerRowAnchor.Top) <= old.Value.PlayerRowAnchor.Height;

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
