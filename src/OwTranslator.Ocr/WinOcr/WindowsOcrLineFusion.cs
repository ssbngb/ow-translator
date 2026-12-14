using System.Text;
using OwTranslator.Core.Models;
using OwTranslator.Core.Parsing;

namespace OwTranslator.Ocr.WinOcr;

internal sealed class WindowsOcrLineFusion
{
    private sealed record Candidate(OcrLine Line, int Score, int Priority)
    {
        internal bool Beats(Candidate other) => Score != other.Score ? Score > other.Score :
            Priority != other.Priority ? Priority < other.Priority : Line.Text.Length > other.Line.Text.Length;
    }

    private sealed class Cluster(Candidate first)
    {
        internal RectD Anchor { get; } = first.Line.BBox;
        internal Candidate Best { get; set; } = first;
    }

    private readonly List<Cluster> clusters = [];

    public void AddLanguage(string language, int priority, IEnumerable<OcrLine> lines)
    {
        // New clusters from this language cannot absorb another line from the same pass.
        var used = new bool[clusters.Count];
        var readingOrder = lines.OrderBy(line => line.BBox.Top).ThenBy(line => line.BBox.Left);
        var ordered = priority == 0 ? readingOrder : readingOrder.OrderByDescending(line => line.BBox.Height);
        foreach (var line in ordered)
        {
            var candidate = new Candidate(line, Score(line.Text, language), priority);
            int index = FindMatch(line.BBox, used);
            if (index < 0)
            {
                if (IsLosingSubFragment(candidate, used)) continue;
                clusters.Add(new(candidate));
            }
            else
            {
                used[index] = true;
                if (candidate.Beats(clusters[index].Best)) clusters[index].Best = candidate;
            }
        }
    }

    private bool IsLosingSubFragment(Candidate candidate, bool[] used)
    {
        var box = candidate.Line.BBox;
        for (int i = 0; i < used.Length; i++)
        {
            if (!used[i]) continue;
            var best = clusters[i].Best;
            if (best.Priority == candidate.Priority) continue;
            var winningBox = best.Line.BBox;
            double xOverlap = Math.Min(winningBox.Right, box.Right) - Math.Max(winningBox.Left, box.Left);
            if (xOverlap > 0 && winningBox.ComputeYIoU(box) >= 0.5 && !candidate.Beats(best))
                return true;
        }
        return false;
    }

    private int FindMatch(RectD box, bool[] used)
    {
        int best = -1;
        double bestIoU = 0.5, bestDistance = double.PositiveInfinity;
        for (int i = 0; i < used.Length; i++)
        {
            if (used[i]) continue;
            var anchor = clusters[i].Anchor;
            double gap = Math.Max(anchor.Left, box.Left) - Math.Min(anchor.Right, box.Right);
            if (gap > Math.Min(anchor.Height, box.Height)) continue;
            double iou = anchor.ComputeYIoU(box);
            double distance = Math.Abs(anchor.Top - box.Top);
            if (iou > bestIoU || (iou == bestIoU && distance < bestDistance))
            {
                best = i;
                bestIoU = iou;
                bestDistance = distance;
            }
        }
        return best;
    }

    public IReadOnlyList<OcrLine> Result()
    {
        var kept = new List<OcrLine>(clusters.Count);
        for (int i = 0; i < clusters.Count; i++)
        {
            var candidate = clusters[i].Best;
            if (IsEnclosedByStrongerCrossLanguageLine(candidate)) continue;
            kept.Add(candidate.Line);
        }
        return kept.OrderBy(line => line.BBox.Top).ThenBy(line => line.BBox.Left).ToArray();
    }

    private bool IsEnclosedByStrongerCrossLanguageLine(Candidate fragment)
    {
        var box = fragment.Line.BBox;
        if (box.Width <= 0 || box.Height <= 0) return false;
        for (int i = 0; i < clusters.Count; i++)
        {
            var other = clusters[i].Best;
            if (other.Priority == fragment.Priority || other.Score <= fragment.Score) continue;
            var wider = other.Line.BBox;
            if (wider.Width <= box.Width * 1.1 || wider.Height < box.Height) continue;
            double xOverlap = Math.Min(wider.Right, box.Right) - Math.Max(wider.Left, box.Left);
            double yOverlap = Math.Min(wider.Bottom, box.Bottom) - Math.Max(wider.Top, box.Top);
            if (xOverlap >= box.Width * 0.85 && yOverlap >= box.Height * 0.85)
                return true;
        }
        return false;
    }

    private static int Score(string text, string language)
    {
        var prefix = ChatLinePrefixRecognizer.Recognize(text);
        int score = prefix.Kind is ChatLinePrefixKind.Player or ChatLinePrefixKind.System or ChatLinePrefixKind.VoiceWheel ? 4 : 0;
        int senderKana = 0, senderHan = 0, senderHangul = 0, senderHangulSyllables = 0, senderGarbage = 0;
        if (prefix.Kind == ChatLinePrefixKind.Player && !string.IsNullOrEmpty(prefix.SenderName))
        {
            foreach (var rune in prefix.SenderName.Normalize(NormalizationForm.FormKC).EnumerateRunes())
            {
                int cp = rune.Value;
                if (LanguageDetector.IsKana(cp)) senderKana++;
                else if (LanguageDetector.IsHan(cp)) senderHan++;
                else if (LanguageDetector.IsHangul(cp))
                {
                    senderHangul++;
                    if (cp is >= 0xAC00 and <= 0xD7A3) senderHangulSyllables++;
                }
                if (cp == Rune.ReplacementChar.Value || IsOcrGarbageSymbol(cp) || cp is '「' or '」')
                    senderGarbage++;
            }
            score -= Math.Min(senderGarbage * 2, 4);
        }
        bool inLatinWord = false;
        int latinWords = 0, latinCount = 0, hangulCount = 0, hangulSyllableCount = 0, hanCount = 0, kanaCount = 0;
        int garbagePenalty = 0, openParens = 0, openBrackets = 0, openCornerBrackets = 0, prevCodePoint = 0;
        foreach (var rune in prefix.Body.Normalize(NormalizationForm.FormKC).EnumerateRunes())
        {
            int c = rune.Value;
            if (LanguageDetector.IsHangul(c))
            {
                hangulCount++;
                if (c is >= 0xAC00 and <= 0xD7A3) hangulSyllableCount++;
            }
            if (LanguageDetector.IsKana(c)) kanaCount++;
            if (LanguageDetector.IsHan(c)) hanCount++;
            bool latin = Rune.IsLetter(rune) && LanguageDetector.IsLatin(c);
            if (latin)
            {
                latinCount++;
                if (!inLatinWord) latinWords++;
            }
            inLatinWord = latin;
            if (c == Rune.ReplacementChar.Value) score -= 3;
            else if (IsOcrGarbageSymbol(c)) garbagePenalty++;
            else if (c == '(' && prevCodePoint is not (':' or ';')) openParens++;
            else if (c == ')' && prevCodePoint is not (':' or ';'))
            {
                if (openParens > 0) openParens--;
                else garbagePenalty++;
            }
            else if (c == '[') openBrackets++;
            else if (c == ']')
            {
                if (openBrackets > 0) openBrackets--;
                else garbagePenalty++;
            }
            else if (c == '「') openCornerBrackets++;
            else if (c == '」')
            {
                if (openCornerBrackets > 0) openCornerBrackets--;
                else garbagePenalty++;
            }
            prevCodePoint = c;
        }
        garbagePenalty += openParens + openBrackets + openCornerBrackets;
        score -= Math.Min(garbagePenalty, 3);

        // Require corroborated script evidence so a single misread glyph inside another script
        // (e.g. a stray Hangul/Han/Kana stroke in English or Japanese) cannot claim script ownership,
        // while preserving genuine single-syllable Korean callouts after one English hero name (e.g. "Ana 힐").
        bool hangul = hangulCount > 1 ||
            (hangulCount == 1 && hanCount == 0 && (latinWords == 0 || (latinWords == 1 && hangulSyllableCount == 1)));
        bool kana = kanaCount > 1 || (kanaCount == 1 && (hanCount > 0 || latinWords == 0));
        bool han = hanCount > 1 || (hanCount == 1 && latinWords == 0);

        // Cross-script hallucination penalties:
        // 1) Korean chat does not mix Hanja and Hangul; WinRT produces that when ko-KR misreads JA/ZH.
        if (hangulCount > 0 && hanCount > 0) score -= 2;
        // 2) An English sentence with 1-2 hallucinated Hangul glyphs (e.g. "Group up 이가 point").
        if (hangulCount > 0 && latinWords >= 3 && latinCount >= hangulCount * 4) score -= 2;

        // East Asian scripts share a single native-script bonus and do not stack extra
        // Latin points on top, preventing Japanese kanji+noise misreads (e.g. "留 OI 豆")
        // from outranking genuine Korean readings.
        bool eastAsian = hangul || kana || han;
        score += eastAsian ? 3 : Math.Min(latinWords, 2);
        string primary = language.Split('-')[0].ToLowerInvariant();
        bool matches = primary switch
        {
            "ko" => hangul, "ja" => kana || han, "zh" => han, "en" => latinWords > 0, _ => false
        };
        // When a non-English pass reads both a clean native East Asian sender and a clean body,
        // prefer it over an English pass that misread the East Asian sender as clean ASCII/digits (e.g. "[360]").
        if (prefix.Kind == ChatLinePrefixKind.Player && senderGarbage == 0 && garbagePenalty == 0 &&
            !(senderHangul > 0 && senderHan > 0))
        {
            bool senderMatchesNative = primary switch
            {
                "ja" => (senderKana >= 1 || senderHan >= 2) && senderHangul == 0,
                "ko" => senderHangulSyllables >= 2 && senderHan == 0 && senderKana == 0,
                "zh" => senderHan >= 2 && senderKana == 0 && senderHangul == 0,
                _ => false
            };
            if (senderMatchesNative) score += 2;
        }
        return score + (matches ? 1 : 0);
    }

    private static bool IsOcrGarbageSymbol(int cp) =>
        cp is '`' or '\\' or '§' or '{' or '}' or '|' or '¦' or '¬';
}
