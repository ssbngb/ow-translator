using OwTranslator.Core.Models;
using OwTranslator.Core.Parsing;

namespace OwTranslator.Core.Pipeline;

internal static class RowAlignment
{
    internal readonly record struct Alignment(int Length, int Exact, int End);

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

    internal static double FindVerticalOffset(MatchRow[] prior, MatchRow[] visible)
    {
        // A unique unchanged row anchors chat movement or bottom-up growth.
        for (int j = 0; j < visible.Length; j++)
        {
            var current = visible[j];
            if (current.Value.PlayerRowAnchor.IsEmpty) continue;
            int index = -1;
            for (int i = 0; i < prior.Length; i++)
            {
                if (!SamePlayerHistoryText(prior[i], current)) continue;
                if (index >= 0) { index = -1; break; }
                index = i;
            }
            if (index < 0) continue;
            bool unique = true;
            for (int k = 0; k < visible.Length && unique; k++)
                if (k != j && SamePlayerHistoryText(visible[k], current)) unique = false;
            if (!unique) continue;
            double offset = VerticalOffset(prior[index], current);
            if (offset != 0) return offset;
        }
        return 0;
    }

    internal static double VerticalOffset(MatchRow old, MatchRow current)
    {
        double offset = current.Value.PlayerRowAnchor.Top - old.Value.PlayerRowAnchor.Top;
        return !OcrRowMatch.SameHistorySlot(old.Value, current.Value) &&
            OcrRowMatch.SameHistorySlot(old.Value, current.Value, offset) ? offset : 0;
    }

    internal static bool CanAnchorTailScroll(MatchRow old, MatchRow shifted, MatchRow bottom) =>
        SamePlayerHistoryText(old, shifted) ||
        OcrRowMatch.SameHistorySlot(old.Value, bottom.Value) && old.SameSender(shifted) &&
            old.IsVariantOf(shifted, stationary: false);

    internal static bool IsUnanchoredLocal(MatchRow row) =>
        row.Value.Status == MessageStatus.SkippedLocal && row.Value.PlayerRowAnchor.IsEmpty;

    private readonly record struct DpCell(int Length, int Exact, int End, bool UsesBroadSenderVariant,
        int DistinctBodies, int FirstVisibleIndex);

    internal static Alignment AlignRecentRows(MatchRow[] prior, MatchRow[] visible, double yOffset, int[]? residuals = null,
        bool allowShiftedTop = false)
    {
        if (prior.Length == 0) return default;
        // Ordered one-to-one matches can cross an OCR dropout. Prefer the earliest
        // end for equal coverage so an identical copy below the old rows stays new.
        Span<DpCell> alignments = stackalloc DpCell[prior.Length + 1];
        alignments.Clear();
        int anchoredRowCount = 0;
        for (int k = 0; k < visible.Length; k++)
            if (!IsUnanchoredLocal(visible[k])) anchoredRowCount++;
        bool precedingOnlyUnanchored = true;
        Alignment best = default;
        for (int j = 0; j < visible.Length; j++)
        {
            DpCell diagonal = default;
            var current = visible[j];
            bool currentUnanchoredLocal = IsUnanchoredLocal(current);
            bool soleAnchoredRow = anchoredRowCount == 1 && !currentUnanchoredLocal;
            string currentBodyKey = current.BodyDistinctKey;
            for (int i = 0; i < prior.Length; i++)
            {
                var old = prior[i];
                bool sameSlot = OcrRowMatch.SameHistorySlot(old.Value, current.Value, yOffset);
                bool samePlayerText = SamePlayerHistoryText(old, current);
                bool singleCompatible = CompatibleColor(old, current) && old.SameSender(current);
                bool soleJamoEquivalent = soleAnchoredRow && old.Value.Status == current.Value.Status &&
                    singleCompatible && OcrRowMatch.SameHangulJamoSkeleton(old.Body, current.Body);
                bool residual = residuals != null && residuals[j] == i;
                bool exact = samePlayerText || old.Value.Status == current.Value.Status && OcrRowMatch.Exact(old.Value, current.Value);
                bool standardVariant = sameSlot && old.IsVariantOf(current, yOffset == 0);
                bool broadSenderVariant = !exact && !residual && !standardVariant && sameSlot &&
                    old.IsSameBodySenderVariantOf(current, yOffset == 0);
                DpCell matched;
                if (exact && (yOffset == 0 || sameSlot) || residual ||
                    standardVariant || broadSenderVariant || soleJamoEquivalent)
                {
                    int distinctBodies = diagonal.Length == 0 ? 1
                        : diagonal.DistinctBodies >= 2 ? 2
                        : string.Equals(visible[diagonal.FirstVisibleIndex].BodyDistinctKey, currentBodyKey, StringComparison.OrdinalIgnoreCase) ? 1 : 2;
                    matched = new(diagonal.Length + 1, diagonal.Exact + (exact || residual ? 1 : 0), j + 1,
                        diagonal.UsesBroadSenderVariant || broadSenderVariant,
                        distinctBodies, diagonal.Length == 0 ? j : diagonal.FirstVisibleIndex);
                }
                else
                {
                    matched = default;
                }
                diagonal = alignments[i + 1];
                alignments[i + 1] = Stronger(matched, Stronger(diagonal, alignments[i]));
                // A sole surviving player row can come from anywhere in the active view,
                // even when an unanchored Ambiguous/SkippedLocal line sits above it.
                // With multiple player rows, keep the stronger interior-anchor requirement.
                // Broad cross-script/short sender OCR variants require either an exact row anchor,
                // >= 2 stationary rows at identical slots with distinct bodies (rejecting "[Kim,Ana]: gg -> [Ana,Bob]: gg"),
                // or a lone surviving stationary cross-script sender misread (e.g. "[てんい]" -> "[Thl]") on the exact same
                // compatible-channel non-trivial body (preserving "[Scout] -> [Sc0ut]" and short "[てんい]: gg -> [Bob]: gg").
                bool soleCrossScriptSenderJitter = soleAnchoredRow && yOffset == 0 && sameSlot &&
                    broadSenderVariant && CompatibleColor(old, current) &&
                    OcrRowMatch.IsCrossScriptSenderPair(old.Sender, current.Sender) &&
                    OcrRowMatch.HasEnoughLetters(current.Body) &&
                    string.Equals(old.Body, current.Body, StringComparison.OrdinalIgnoreCase);
                bool anchored = matched.UsesBroadSenderVariant
                    ? matched.Length >= 2 && (matched.Exact >= 1 || yOffset == 0 && matched.DistinctBodies >= 2) ||
                        soleCrossScriptSenderJitter
                    : matched.Length >= 2 || residual && precedingOnlyUnanchored ||
                        soleAnchoredRow && singleCompatible && (samePlayerText || soleJamoEquivalent) ||
                        precedingOnlyUnanchored && (yOffset == 0
                            ? singleCompatible && (sameSlot || exact && visible.Length == 1 && i == 0 && current.Value.PlayerRowAnchor.IsEmpty)
                            : sameSlot && (allowShiftedTop && singleCompatible && samePlayerText ||
                                i == prior.Length - 1 && visible.Length > 1 && CanAnchorTailScroll(old, current, visible[^1])));
                if (anchored && (matched.Length > best.Length || matched.Length == best.Length &&
                    (matched.End < best.End || matched.End == best.End && matched.Exact > best.Exact)))
                    best = new(matched.Length, matched.Exact, matched.End);
            }
            if (!currentUnanchoredLocal) precedingOnlyUnanchored = false;
        }
        return best;

        static DpCell Stronger(DpCell a, DpCell b) =>
            b.Length > a.Length || b.Length == a.Length &&
            (b.Exact > a.Exact || b.Exact == a.Exact &&
            (!b.UsesBroadSenderVariant && a.UsesBroadSenderVariant ||
             b.UsesBroadSenderVariant == a.UsesBroadSenderVariant &&
             (b.DistinctBodies > a.DistinctBodies || b.DistinctBodies == a.DistinctBodies && b.End < a.End))) ? b : a;
    }

    internal static bool MatchesSuffix(int visibleStart, int priorStart, int length, Func<int, int, bool> matches)
    {
        for (int i = 0; i < length; i++)
            if (!matches(priorStart + i, visibleStart + i)) return false;
        return true;
    }

    internal static int[] FindClosingBracketMatches(MatchRow[] prior, MatchRow[] visible, MatchRow[]? lastView)
    {
        int[] matches = new int[visible.Length];
        Array.Fill(matches, -1);
        for (int j = 0; j < visible.Length; j++)
        {
            var current = visible[j];
            // A nameless history row supplies no identity when the last
            // recognized sender at that slot was a different player.
            if (!current.Value.PlayerRowAnchor.IsEmpty && lastView != null && lastView.Any(old =>
                OcrRowMatch.SameHistorySlot(old.Value, current.Value) &&
                string.Equals(old.Body, current.Body, StringComparison.OrdinalIgnoreCase) &&
                (!old.SameSender(current) || !CompatibleColor(old, current)))) continue;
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

        static bool SameResidualAndPlayer(MatchRow residual, MatchRow player) =>
            residual.Value.Status == player.Value.Status && CompatibleColor(residual, player) &&
            OcrRowMatch.SameHistorySlot(residual.Value.ClosingBracketResidualAnchor, player.Value.PlayerRowAnchor) &&
            residual.Body == player.Body;
    }
}
