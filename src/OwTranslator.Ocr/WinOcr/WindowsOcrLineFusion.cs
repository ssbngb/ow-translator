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
            if (index < 0) clusters.Add(new(candidate));
            else
            {
                used[index] = true;
                if (candidate.Beats(clusters[index].Best)) clusters[index].Best = candidate;
            }
        }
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

    public IReadOnlyList<OcrLine> Result() => clusters.Select(cluster => cluster.Best.Line)
        .OrderBy(line => line.BBox.Top).ThenBy(line => line.BBox.Left).ToArray();

    private static int Score(string text, string language)
    {
        var prefix = ChatLinePrefixRecognizer.Recognize(text);
        int score = prefix.Kind is ChatLinePrefixKind.Player or ChatLinePrefixKind.System or ChatLinePrefixKind.VoiceWheel ? 4 : 0;
        bool hangul = false, inLatinWord = false;
        int latinWords = 0, hanCount = 0, kanaCount = 0;
        foreach (var rune in prefix.Body.Normalize(NormalizationForm.FormKC).EnumerateRunes())
        {
            int c = rune.Value;
            hangul |= LanguageDetector.IsHangul(c);
            if (LanguageDetector.IsKana(c)) kanaCount++;
            if (LanguageDetector.IsHan(c)) hanCount++;
            bool latin = Rune.IsLetter(rune) && LanguageDetector.IsLatin(c);
            if (latin && !inLatinWord) latinWords++;
            inLatinWord = latin;
            if (c == Rune.ReplacementChar.Value) score -= 3;
        }
        if (hangul) score += 3;
        bool kana = kanaCount > 1 || kanaCount == 1 && (hanCount > 0 || latinWords == 0);
        if (kana) score += 3;
        // A lone Han stroke in Latin text commonly comes from a misread I or l.
        // A short standalone CJK reply still supplies script evidence.
        bool han = hanCount > 1 || (hanCount == 1 && latinWords == 0);
        if (han) score += 3;
        score += Math.Min(latinWords, 2);
        string primary = language.Split('-')[0].ToLowerInvariant();
        bool matches = primary switch
        {
            "ko" => hangul, "ja" => kana || han, "zh" => han, "en" => latinWords > 0, _ => false
        };
        return score + (matches ? 1 : 0);
    }
}
