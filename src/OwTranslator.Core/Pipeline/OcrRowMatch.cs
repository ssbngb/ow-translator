using System.Text;
using OwTranslator.Core.Models;
using OwTranslator.Core.Parsing;

namespace OwTranslator.Core.Pipeline;

internal sealed class MatchRow(ParsedMessage row)
{
    private EditText? senderEdit;
    private EditText? bodyEdit;
    private string? sender;
    private string? body;

    internal ParsedMessage Value { get; } = row;
    internal string? Sender => Value.SenderName is { } name ? sender ??= OcrRowMatch.NormalizeSender(name) : null;
    internal string Body => body ??= OcrRowMatch.NormalizeForMatch(Value.Body);
    internal string BodyDistinctKey => BodyEdit.Text.Length > 0 ? BodyEdit.Text : Body;
    private EditText SenderEdit => senderEdit ??= new(Sender!);
    private EditText BodyEdit
    {
        get
        {
            if (bodyEdit != null) return bodyEdit;
            var trimmed = Body.AsSpan().Trim(" .,!?…'\"。、！？‘’“”");
            return bodyEdit = new(trimmed.Length == Body.Length ? Body : trimmed.ToString());
        }
    }

    internal bool SameSender(MatchRow other) =>
        string.Equals(Sender, other.Sender, StringComparison.OrdinalIgnoreCase);

    internal bool IsVariantOf(MatchRow other, bool stationary)
    {
        if (Value.Status != other.Value.Status || Value.SenderName == null || other.Value.SenderName == null ||
            !RowAlignment.CanIgnoreHistoryColor(this, other)) return false;

        if (!SameSender(other))
            return string.Equals(BodyEdit.Text, other.BodyEdit.Text, StringComparison.OrdinalIgnoreCase) &&
                SenderEdit.IsOneEditFrom(other.SenderEdit, sender: true);
        return IsBodyVariantOf(other, stationary) || stationary && OcrRowMatch.IsKoreanStrokeJitter(Value, other.Value);
    }

    internal bool IsSameBodySenderVariantOf(MatchRow other, bool stationary = true) =>
        Value.Status == other.Value.Status &&
        Value.SenderName != null && other.Value.SenderName != null &&
        !SameSender(other) &&
        RowAlignment.CanIgnoreHistoryColor(this, other) &&
        (BodyEdit.Text.Length > 0
            ? IsBodyVariantOf(other, stationary)
            : string.Equals(Body, other.Body, StringComparison.OrdinalIgnoreCase));

    private bool IsBodyVariantOf(MatchRow other, bool stationary)
    {
        var a = BodyEdit;
        var b = other.BodyEdit;
        return string.Equals(a.Text, b.Text, StringComparison.OrdinalIgnoreCase) ||
            OcrRowMatch.SameWithoutSpaces(a.Text, b.Text, ignoreCase: true) ||
            Value.HasWrappedBody && StartsWithCompleteWords(a.Text, b.Text) ||
            other.Value.HasWrappedBody && StartsWithCompleteWords(b.Text, a.Text) ||
            OcrRowMatch.SameHangulJamoSkeleton(a.Text, b.Text) ||
            OcrRowMatch.SameReportBracketVariant(a.Text, b.Text) ||
            stationary && (OcrRowMatch.IsStationaryHangulJamoDrop(a.Text, b.Text) ||
                IsClippedJamoSuffix(a.Text, b.Text)) ||
            a.IsOneEditFrom(b);
    }

    // Only a previously complete jamo ending can explain a clipped ring (ㅇ).
    // Do not normalize digits globally: e.g. 궁 0 and 궁 90 are distinct callouts.
    private static bool IsClippedJamoSuffix(string full, string faded)
    {
        if (faded.Length < 2 || faded[^1] is not ('0' or 'o' or 'O')) return false;
        var prefix = faded.AsSpan(0, faded.Length - 1).TrimEnd();
        if (prefix.IsEmpty || !full.AsSpan().StartsWith(prefix)) return false;
        var suffix = full.AsSpan(prefix.Length).TrimStart();
        return suffix.Length == 2 && suffix[0] == 'ㅇ' && suffix[1] is >= 'ㄱ' and <= 'ㅎ';
    }

    private static bool StartsWithCompleteWords(string full, string prefix) =>
        prefix.Length != 0 && full.Length > prefix.Length && full[prefix.Length] == ' ' &&
        full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
}

internal sealed class EditText(string text)
{
    private Rune[]? composed;
    private Rune[]? decomposed;
    private bool? enoughLetters;

    internal string Text { get; } = text;
    private Rune[] Composed => composed ??= Text.EnumerateRunes().ToArray();
    private Rune[] Decomposed => decomposed ??= Text.IsNormalized(NormalizationForm.FormD)
        ? Composed : Text.Normalize(NormalizationForm.FormD).EnumerateRunes().ToArray();
    private bool EnoughLetters => enoughLetters ??= OcrRowMatch.HasEnoughLetters(Text);

    internal bool IsOneEditFrom(EditText other, bool sender = false)
    {
        var a = Decomposed;
        var b = other.Decomposed;
        bool shortBodyEdit = !sender && EnoughLetters && other.EnoughLetters;
        if (shortBodyEdit && OcrRowMatch.IsSingleEdit(Composed, other.Composed, letterEdit: true, glyphSwap: true))
            return true;
        int minLength = Math.Min(a.Length, b.Length);
        bool longEnough = minLength >= (sender ? 4 : 8);
        return OcrRowMatch.IsSingleEdit(a, b, longEnough || shortBodyEdit, sender ? longEnough : minLength >= 2);
    }
}

internal static class OcrRowMatch
{
    internal static bool Exact(ParsedMessage first, ParsedMessage second) =>
        first.Channel == second.Channel && SameText(first, second);

    internal static bool SameText(ParsedMessage first, ParsedMessage second) =>
        first.SenderName == second.SenderName && first.Body == second.Body;

    internal static bool IsKnownPlayerChannelAndUnknown(ChatChannel a, ChatChannel b) =>
        a == ChatChannel.Unknown && b is ChatChannel.Team or ChatChannel.All or ChatChannel.Group or ChatChannel.Whisper ||
        b == ChatChannel.Unknown && a is ChatChannel.Team or ChatChannel.All or ChatChannel.Group or ChatChannel.Whisper;

    internal static bool SamePlayerSlot(ParsedMessage first, ParsedMessage second)
    {
        var a = first.PlayerRowAnchor;
        var b = second.PlayerRowAnchor;
        double height = Math.Min(a.Height, b.Height);
        return !a.IsEmpty && !b.IsEmpty && Math.Abs(a.Top - b.Top) <= height * 0.35 &&
            Math.Abs(a.Left - b.Left) <= height * 0.75;
    }

    internal static bool SameHistorySlot(ParsedMessage first, ParsedMessage second, double yOffset = 0) =>
        SameHistorySlot(first.PlayerRowAnchor, second.PlayerRowAnchor, yOffset);

    internal static bool SameHistorySlot(RectD a, RectD b, double yOffset = 0)
    {
        double height = Math.Min(a.Height, b.Height);
        double centerDifference = a.Top + a.Height / 2 + yOffset - (b.Top + b.Height / 2);
        // OCR may include the channel icon in one bounding box.
        return !a.IsEmpty && !b.IsEmpty && Math.Abs(centerDifference) <= height * 0.5 &&
            Math.Abs(a.Left - b.Left) <= height * 1.5;
    }

    internal static string Normalize(string text)
    {
        if (text.Length == 0) return text;
        bool hasFullwidth = false;
        bool needsWhitespaceNormalize = false;
        bool prevSpace = true;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c is >= '\uff01' and <= '\uff5e') hasFullwidth = true;
            if (char.IsWhiteSpace(c))
            {
                if (c != ' ' || prevSpace || i == text.Length - 1) needsWhitespaceNormalize = true;
                prevSpace = true;
            }
            else
            {
                prevSpace = false;
            }
        }
        if (!hasFullwidth && !needsWhitespaceNormalize && text.IsNormalized())
            return text;
        if (hasFullwidth)
            text = string.Create(text.Length, text, static (folded, input) =>
            {
                for (int i = 0; i < input.Length; i++)
                    folded[i] = input[i] is >= '\uff01' and <= '\uff5e' ? (char)(input[i] - 0xfee0) : input[i];
            });
        return string.Join(' ', text.Normalize().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    // Collapses spaces adjacent to punctuation (e.g. "really ?" -> "really?") for OCR alignment
    // without changing digits, punctuation characters, or stored message text.
    internal static string NormalizeForMatch(string text)
    {
        string normalized = Normalize(text);
        if (!normalized.Contains(' ')) return normalized;
        bool hasRemovable = false;
        for (int i = 0; i < normalized.Length; i++)
        {
            if (normalized[i] != ' ') continue;
            if (i + 1 < normalized.Length && IsClosingOrSentencePunctuation(normalized[i + 1]) ||
                i > 0 && IsOpeningPunctuation(normalized[i - 1]))
            {
                hasRemovable = true;
                break;
            }
        }
        if (!hasRemovable) return normalized;
        var sb = new StringBuilder(normalized.Length);
        for (int i = 0; i < normalized.Length; i++)
        {
            char c = normalized[i];
            if (c == ' ')
            {
                bool dropBefore = i + 1 < normalized.Length && IsClosingOrSentencePunctuation(normalized[i + 1]);
                bool dropAfter = sb.Length > 0 && IsOpeningPunctuation(sb[^1]);
                if (dropBefore || dropAfter) continue;
            }
            sb.Append(c);
        }
        return sb.Length == normalized.Length ? normalized : sb.ToString();
    }

    private static bool IsClosingOrSentencePunctuation(char c) =>
        c is '?' or '!' or '.' or ',' or ';' or ':' or ')' or ']' or '}' or '…'
            or '。' or '，' or '！' or '？' or '、' or '；' or '：' or '）' or '】';

    private static bool IsOpeningPunctuation(char c) =>
        c is '(' or '[' or '{' or '（' or '【';

    internal static string NormalizeSender(string text) => CollapseCjkSpaces(Normalize(text));

    internal static bool HasEastAsianScript(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (var rune in text.EnumerateRunes())
        {
            int cp = rune.Value;
            if (LanguageDetector.IsKana(cp) || LanguageDetector.IsHan(cp) || LanguageDetector.IsHangul(cp))
                return true;
        }
        return false;
    }

    internal static bool IsCrossScriptSenderPair(string? a, string? b) =>
        !string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b) &&
        HasEastAsianScript(a) != HasEastAsianScript(b);

    internal static bool SameWithoutSpaces(string a, string b, bool ignoreCase = false)
    {
        int i = 0, j = 0;
        while (true)
        {
            while (i < a.Length && a[i] == ' ') i++;
            while (j < b.Length && b[j] == ' ') j++;
            if (i == a.Length || j == b.Length) return i == a.Length && j == b.Length;
            char ca = a[i], cb = b[j];
            if (ca != cb && (!ignoreCase || char.ToUpperInvariant(ca) != char.ToUpperInvariant(cb))) return false;
            i++;
            j++;
        }
    }

    // For new candidates, compare individual Hangul Jamo and keep digits and punctuation distinct.
    internal static bool IsOneLetterEdit(string first, string second)
    {
        Rune[] a = first.Normalize(NormalizationForm.FormD).EnumerateRunes().ToArray();
        Rune[] b = second.Normalize(NormalizationForm.FormD).EnumerateRunes().ToArray();
        return IsSingleEdit(a, b, Math.Min(a.Length, b.Length) >= 8, glyphSwap: false);
    }

    internal static bool IsSingleEdit(Rune[] a, Rune[] b, bool letterEdit, bool glyphSwap)
    {
        if (SequenceEqualIgnoreCase(a, b)) return true;
        if ((!letterEdit && !glyphSwap) || Math.Abs(a.Length - b.Length) > 1) return false;
        if (a.Length > b.Length) (a, b) = (b, a);
        int i = 0;
        while (i < a.Length && SameRuneIgnoreCase(a[i], b[i])) i++;
        if (a.Length < b.Length) return letterEdit && Rune.IsLetter(b[i]) && SequenceEqualIgnoreCase(a.AsSpan(i), b.AsSpan(i + 1));
        return (letterEdit && Rune.IsLetter(a[i]) && Rune.IsLetter(b[i]) || glyphSwap && AreSimilarGlyphs(a[i], b[i])) &&
            SequenceEqualIgnoreCase(a.AsSpan(i + 1), b.AsSpan(i + 1));
    }

    private static bool SameRuneIgnoreCase(Rune x, Rune y) =>
        x == y || Rune.IsLetter(x) && Rune.IsLetter(y) && Rune.ToLowerInvariant(x) == Rune.ToLowerInvariant(y);

    private static bool SequenceEqualIgnoreCase(ReadOnlySpan<Rune> a, ReadOnlySpan<Rune> b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
            if (!SameRuneIgnoreCase(a[i], b[i])) return false;
        return true;
    }

    internal static bool HasEnoughLetters(string text)
    {
        int letters = 0, cjk = 0;
        foreach (Rune rune in text.EnumerateRunes())
        {
            int c = rune.Value;
            if (LanguageDetector.IsHan(c) || LanguageDetector.IsKana(c) || LanguageDetector.IsHangul(c)) cjk++;
            if (Rune.IsLetter(rune)) letters++;
        }
        return letters >= 5 || cjk >= 3;
    }

    private static bool AreSimilarGlyphs(Rune a, Rune b) =>
        a.Value is '0' or 'O' or 'o' && b.Value is '0' or 'O' or 'o' ||
        a.Value is '1' or 'I' or 'l' && b.Value is '1' or 'I' or 'l';

    // Restrict short edits to almost identical boxes. In a scrolled list a second
    // row with a similar spelling still represents a separate occurrence.
    internal static bool IsKoreanStrokeJitter(ParsedMessage first, ParsedMessage second)
    {
        var box = first.PlayerRowAnchor;
        if (!SamePlayerSlot(first, second) || Math.Abs(box.Right - second.PlayerRowAnchor.Right) > box.Height * .25)
            return false;
        var a = first.Body.AsSpan().TrimEnd('.');
        var b = second.Body.AsSpan().TrimEnd('.');
        if (a.Length == 2 && b.Length == 2 && a[0] == b[0] && a[0] is >= '가' and <= '힣' &&
            a[1] is >= '가' and <= '힣' && b[1] is >= '가' and <= '힣')
        {
            // Same initial/final consonants; a single extra bar in ㅓ/ㅔ or ㅔ/ㅖ.
            int x = a[1] - '가', y = b[1] - '가';
            return x / 588 == y / 588 && x % 28 == y % 28 &&
                (x / 28 % 21, y / 28 % 21) is (4, 5) or (5, 4) or (5, 7) or (7, 5);
        }
        if (a.Length < b.Length)
        {
            var shorter = a;
            a = b;
            b = shorter;
        }
        if (a.Length is < 3 or > 6 || a[0] is < '가' or > '힣' || !char.IsAsciiLetter(a[1]) ||
            !a[2..].ContainsAnyInRange('가', '힣')) return false;
        return a[1..].SequenceEqual(b) || a.Length == b.Length && a[1..].SequenceEqual(b[1..]) &&
            a[0] != b[0] && (a[0] - '가') / 28 == (b[0] - '가') / 28;
    }

    internal static bool SameHangulJamoSkeleton(string first, string second)
    {
        Span<int> a = stackalloc int[16];
        Span<int> b = stackalloc int[16];
        if (TryFoldHangulConsonants(first, a, out int countA, allowJi: false) &&
            TryFoldHangulConsonants(second, b, out int countB, allowJi: false) &&
            countA >= 2 && countA == countB && a[..countA].SequenceEqual(b[..countB]))
            return true;

        // "ㅈㅈ" <-> "지지" ("GG") OCR drift over bright backgrounds: only allow folding '지' -> ㅈ
        // when at least one side contains bare Hangul jamo (prevents collapsing unrelated syllables).
        bool hasBareJamo = ContainsBareHangulJamo(first) || ContainsBareHangulJamo(second);
        return hasBareJamo &&
            TryFoldHangulConsonants(first, a, out countA, allowJi: true) &&
            TryFoldHangulConsonants(second, b, out countB, allowJi: true) &&
            countA >= 2 && countA == countB && a[..countA].SequenceEqual(b[..countB]);
    }

    internal static bool SameReportBracketVariant(string first, string second)
    {
        if (!first.Contains("report)", StringComparison.OrdinalIgnoreCase) ||
            !second.Contains("report)", StringComparison.OrdinalIgnoreCase))
            return false;
        return string.Equals(StripReportBracketNoise(first), StripReportBracketNoise(second),
            StringComparison.OrdinalIgnoreCase);
    }

    private static string StripReportBracketNoise(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
            if (c is not ('[' or ']' or '［' or '］' or '(' or ')' or '（' or '）' or ' '))
                sb.Append(c);
        return sb.ToString();
    }

    private static bool ContainsBareHangulJamo(string text)
    {
        foreach (char c in text)
            if (c is (>= '\u3131' and <= '\u314E') or (>= '\u1100' and <= '\u1112'))
                return true;
        return false;
    }

    internal static bool IsStationaryHangulJamoDrop(string first, string second)
    {
        Span<int> a = stackalloc int[16];
        Span<int> b = stackalloc int[16];
        if (!TryFoldHangulConsonants(first, a, out int countA, allowJi: false) ||
            !TryFoldHangulConsonants(second, b, out int countB, allowJi: false) ||
            Math.Min(countA, countB) < 1 || Math.Abs(countA - countB) != 1)
            return false;
        var shorter = countA < countB ? a[..countA] : b[..countB];
        var longer = countA < countB ? b[..countB] : a[..countA];
        return longer[..shorter.Length].SequenceEqual(shorter) || longer[1..].SequenceEqual(shorter);
    }

    private static bool TryFoldHangulConsonants(string text, Span<int> buffer, out int count, bool allowJi)
    {
        count = 0;
        if (string.IsNullOrEmpty(text)) return false;
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (count >= buffer.Length || !TryFoldBareHangulConsonant(rune.Value, allowJi, out int choseong))
                return false;
            buffer[count++] = choseong;
        }
        return count > 0;
    }

    private static bool TryFoldBareHangulConsonant(int cp, bool allowJi, out int choseong)
    {
        if (cp is >= 0x1100 and <= 0x1112)
        {
            choseong = cp - 0x1100;
            return true;
        }
        if (cp is >= 0xAC00 and <= 0xD7A3)
        {
            int offset = cp - 0xAC00;
            int jung = (offset % 588) / 28;
            int jong = offset % 28;
            int cho = offset / 588;
            // Open neutral-vowel 'ㅡ' syllables (e.g., 즈/스/그) are common OCR reads for bare jamo (ㅈ/ㅅ/ㄱ);
            // '지' (cho=12, jung=20) is also a common read for bare 'ㅈ' in "ㅈㅈ" -> "지지".
            if (jong == 0 && (jung == 18 || (allowJi && cho == 12 && jung == 20)))
            {
                choseong = cho;
                return true;
            }
            choseong = -1;
            return false;
        }
        choseong = cp switch
        {
            0x3131 => 0, 0x3132 => 1, 0x3134 => 2, 0x3137 => 3, 0x3138 => 4,
            0x3139 => 5, 0x3141 => 6, 0x3142 => 7, 0x3143 => 8, 0x3145 => 9,
            0x3146 => 10, 0x3147 => 11, 0x3148 => 12, 0x3149 => 13, 0x314A => 14,
            0x314B => 15, 0x314C => 16, 0x314D => 17, 0x314E => 18,
            _ => -1
        };
        return choseong >= 0;
    }

    internal static string CollapseCjkSpaces(string text) => CollapseAdjacentSpaces(text, cjkAndHangul: true);

    internal static string CollapseHangulSpaces(string text) => CollapseAdjacentSpaces(text, cjkAndHangul: false);

    private static string CollapseAdjacentSpaces(string text, bool cjkAndHangul)
    {
        if (!text.Contains(' ')) return text;
        bool hasRemovable = false;
        for (int i = 1; i + 1 < text.Length; i++)
        {
            if (text[i] == ' ' && MatchesScript(text[i - 1], cjkAndHangul) && MatchesScript(text[i + 1], cjkAndHangul))
            {
                hasRemovable = true;
                break;
            }
        }
        if (!hasRemovable) return text;
        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == ' ' && sb.Length > 0 && i + 1 < text.Length &&
                MatchesScript(sb[^1], cjkAndHangul) && MatchesScript(text[i + 1], cjkAndHangul))
                continue;
            sb.Append(c);
        }
        return sb.Length == text.Length ? text : sb.ToString();
    }

    private static bool MatchesScript(char c, bool cjkAndHangul) =>
        LanguageDetector.IsHangul(c) || cjkAndHangul && (LanguageDetector.IsHan(c) || LanguageDetector.IsKana(c));

    // Moves a single-consonant batchim onto a following silent-ㅇ syllable (e.g. 넏우 -> 너두, 곰아워 -> 고마워).
    internal static string ResyllabifyHangulLiaison(string text)
    {
        if (text.Length < 2) return text;
        StringBuilder? sb = null;
        for (int i = 0; i < text.Length; i++)
        {
            char curr = text[i];
            if (i + 1 < text.Length && curr is >= '\uAC00' and <= '\uD7A3' && text[i + 1] is >= '\uAC00' and <= '\uD7A3')
            {
                int firstOffset = curr - 0xAC00;
                int jong = firstOffset % 28;
                int nextOffset = text[i + 1] - 0xAC00;
                int nextCho = nextOffset / 588;
                if (nextCho == 11 && TryJongseongToChoseong(jong, out int shiftedCho))
                {
                    sb ??= new StringBuilder(text.Length).Append(text, 0, i);
                    sb.Append((char)(curr - jong));
                    sb.Append((char)(0xAC00 + shiftedCho * 588 + nextOffset % 588));
                    i++;
                    continue;
                }
            }
            sb?.Append(curr);
        }
        return sb?.ToString() ?? text;
    }

    private static bool TryJongseongToChoseong(int jongseong, out int choseong)
    {
        choseong = jongseong switch
        {
            1 => 0, 2 => 1, 4 => 2, 7 => 3, 8 => 5, 16 => 6, 17 => 7,
            19 => 9, 20 => 10, 22 => 12, 23 => 14, 24 => 15, 25 => 16, 26 => 17, 27 => 18,
            _ => -1
        };
        return choseong >= 0;
    }

    internal static bool IsHangulEchoMatch(string observed, string expected)
    {
        string a = CollapseHangulSpaces(NormalizeForMatch(observed));
        string b = CollapseHangulSpaces(NormalizeForMatch(expected));
        int syllablesA = CountHangulSyllables(a);
        int syllablesB = CountHangulSyllables(b);
        if (syllablesA == 0 && syllablesB == 0) return false;
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;
        if (Math.Min(syllablesA, syllablesB) >= 2 &&
            string.Equals(ResyllabifyHangulLiaison(a), ResyllabifyHangulLiaison(b), StringComparison.OrdinalIgnoreCase))
            return true;

        int minSyllables = Math.Min(syllablesA, syllablesB);
        if (minSyllables < 3) return false;

        Rune[] runesA = a.ToUpperInvariant().Normalize(NormalizationForm.FormD).EnumerateRunes().ToArray();
        Rune[] runesB = b.ToUpperInvariant().Normalize(NormalizationForm.FormD).EnumerateRunes().ToArray();
        int minJamos = Math.Min(CountHangulRunes(runesA), CountHangulRunes(runesB));
        if (minJamos < 7) return false;

        int maxEdits = minSyllables >= 7 && minJamos >= 18 ? 2 : 1;
        return HangulOnlyEditDistanceWithin(runesA, runesB, maxEdits);
    }

    private static int CountHangulSyllables(string text)
    {
        int count = 0;
        foreach (char c in text)
            if (c is >= '\uAC00' and <= '\uD7A3') count++;
        return count;
    }

    private static int CountHangulRunes(Rune[] runes)
    {
        int count = 0;
        foreach (Rune rune in runes)
            if (LanguageDetector.IsHangul(rune.Value)) count++;
        return count;
    }

    private static bool HangulOnlyEditDistanceWithin(Rune[] a, Rune[] b, int maxEdits)
    {
        if (Math.Abs(a.Length - b.Length) > maxEdits) return false;
        int inf = maxEdits + 1;
        int[] prev = new int[b.Length + 1];
        int[] curr = new int[b.Length + 1];
        prev[0] = 0;
        for (int j = 1; j <= b.Length; j++)
            prev[j] = LanguageDetector.IsHangul(b[j - 1].Value) && prev[j - 1] < inf ? prev[j - 1] + 1 : inf;

        for (int i = 1; i <= a.Length; i++)
        {
            bool hangulA = LanguageDetector.IsHangul(a[i - 1].Value);
            curr[0] = hangulA && prev[0] < inf ? prev[0] + 1 : inf;
            int rowMin = curr[0];
            for (int j = 1; j <= b.Length; j++)
            {
                bool hangulB = LanguageDetector.IsHangul(b[j - 1].Value);
                int cost = a[i - 1] == b[j - 1]
                    ? prev[j - 1]
                    : hangulA && hangulB && prev[j - 1] < inf ? prev[j - 1] + 1 : inf;
                if (hangulA && prev[j] < inf) cost = Math.Min(cost, prev[j] + 1);
                if (hangulB && curr[j - 1] < inf) cost = Math.Min(cost, curr[j - 1] + 1);
                curr[j] = cost;
                if (cost < rowMin) rowMin = cost;
            }
            if (rowMin > maxEdits) return false;
            (prev, curr) = (curr, prev);
        }
        return prev[b.Length] <= maxEdits;
    }
}
