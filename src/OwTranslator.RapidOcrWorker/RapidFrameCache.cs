using System.Numerics;
using OwTranslator.Core.Models;

namespace OwTranslator.Ocr;

// Owned by the engine under its frame lock. Parallel recognition workers only read this snapshot.
internal sealed class RapidFrameCache
{
    private const long NeutralRefreshIntervalMs = 1000;
    private const long ShortRowRefreshIntervalMs = 1000;
    private const long ColoredRowRefreshIntervalMs = 3500;
    private const int MaxStaggeredRefreshesPerFrame = 1;

    private sealed record CachedRow(OcrLine Line, RowInkMask? Ink, long VerifiedAtMs);

    private sealed class RowInkMask(ChatChannel channel, int absLeft, int absTop, int width, int height,
        int wordsPerRow, int inkCount, ulong[] bits)
    {
        internal ChatChannel Channel { get; } = channel;
        internal int AbsLeft { get; } = absLeft;
        internal int AbsTop { get; } = absTop;
        internal int Width { get; } = width;
        internal int Height { get; } = height;
        internal int WordsPerRow { get; } = wordsPerRow;
        internal int InkCount { get; } = inkCount;
        internal ulong[] Bits { get; } = bits;
    }

    private (int Width, int Height, int Stride, int ScaledWidth, int ScaledHeight, long Generation, long Epoch) key;
    private byte[] pixels = [];
    private IReadOnlyList<OcrLine> lines = [];
    private CachedRow[] rows = [];
    private long? lastNeutralRefresh;
    private bool allowNeutralApprox;
    private int staggeredRefreshesThisFrame;

    private long? lastDetection;
    private bool skipped;
    private int approximate;

    public bool CanSkipEmpty(CaptureFrame frame)
    {
        if (lines.Count != 0 || lastDetection is not long last ||
            frame.CapturedAtMs - last is < 0 or >= NeutralRefreshIntervalMs) return false;
        var data = frame.BgraData;
        for (int y = 0; y < frame.Height; y++)
        {
            int start = y * frame.Stride;
            int edges = 0;
            for (int p = start + 4; p < start + frame.Width * 4; p += 4)
            {
                if (Math.Abs(data[p] - data[p - 4]) < 24 &&
                    Math.Abs(data[p + 1] - data[p - 3]) < 24 &&
                    Math.Abs(data[p + 2] - data[p - 2]) < 24) continue;
                if (++edges >= 4) return false;
            }
        }
        return true;
    }

    public IReadOnlyList<OcrLine>? Begin(CaptureFrame frame, int scaledWidth, int scaledHeight)
    {
        var next = (frame.Width, frame.Height, frame.Stride, scaledWidth, scaledHeight,
            frame.CaptureGeneration, frame.TimelineEpoch);
        allowNeutralApprox = lastNeutralRefresh is long last && frame.CapturedAtMs - last is >= 0 and < NeutralRefreshIntervalMs;
        staggeredRefreshesThisFrame = 0;
        if (key == next)
        {
            if (!skipped && (approximate == 0 || allowNeutralApprox) &&
                pixels.AsSpan().SequenceEqual(frame.BgraData)) return lines;
            if (approximate != 0 && !allowNeutralApprox)
            {
                // Expire neutral rows after 1s; colored rows govern themselves via per-row VerifiedAtMs.
                rows = rows.Where(r => r.Ink != null).ToArray();
                lines = rows.Select(r => r.Line).ToArray();
            }
            return null;
        }
        key = next;
        approximate = 0;
        lastDetection = null;
        lastNeutralRefresh = null;
        allowNeutralApprox = false;
        pixels = [];
        lines = [];
        rows = [];
        return null;
    }

    public string? FindText(CaptureFrame frame, RectD box) => FindMatch(frame, box)?.Text;

    private readonly record struct MatchCandidate(string Text, long VerifiedAtMs, bool IsColoredApprox, bool IsShort);

    internal (string Text, long VerifiedAtMs)?[] MatchBoxes(CaptureFrame frame, IReadOnlyList<RectD> boxes)
    {
        var hits = new (string Text, long VerifiedAtMs)?[boxes.Count];
        if (rows.Length == 0 || boxes.Count == 0) return hits;

        int oldestExpiredIdx = -1;
        long oldestExpiredAge = -1;
        var coloredApprox = new bool[boxes.Count];

        for (int i = 0; i < boxes.Count; i++)
        {
            if (FindCandidate(frame, boxes[i]) is not { } cand) continue;
            if (!cand.IsColoredApprox)
            {
                hits[i] = (cand.Text, cand.VerifiedAtMs);
                continue;
            }

            long age = frame.CapturedAtMs - cand.VerifiedAtMs;
            long ttl = cand.IsShort ? ShortRowRefreshIntervalMs : ColoredRowRefreshIntervalMs;
            if (age < 0 || age >= ttl * 2) continue;

            hits[i] = (cand.Text, cand.VerifiedAtMs);
            coloredApprox[i] = true;
            if (age >= ttl && age > oldestExpiredAge)
            {
                oldestExpiredAge = age;
                oldestExpiredIdx = i;
            }
        }

        // Stagger historical refreshes deterministically: at most one expired row per frame (oldest first).
        if (oldestExpiredIdx >= 0)
        {
            hits[oldestExpiredIdx] = null;
            coloredApprox[oldestExpiredIdx] = false;
        }

        for (int i = 0; i < coloredApprox.Length; i++)
        {
            if (coloredApprox[i])
            {
                approximate = 1;
                break;
            }
        }
        return hits;
    }

    internal (string Text, long VerifiedAtMs)? FindMatch(CaptureFrame frame, RectD box)
    {
        if (rows.Length == 0 || FindCandidate(frame, box) is not { } cand) return null;
        if (!cand.IsColoredApprox) return (cand.Text, cand.VerifiedAtMs);

        long age = frame.CapturedAtMs - cand.VerifiedAtMs;
        long ttl = cand.IsShort ? ShortRowRefreshIntervalMs : ColoredRowRefreshIntervalMs;
        if (age < 0) return null;
        if (age >= ttl)
        {
            if (Interlocked.Increment(ref staggeredRefreshesThisFrame) <= MaxStaggeredRefreshesPerFrame)
                return null;
            if (age >= ttl * 2) return null;
        }
        Interlocked.Exchange(ref approximate, 1);
        return (cand.Text, cand.VerifiedAtMs);
    }

    private MatchCandidate? FindCandidate(CaptureFrame frame, RectD box)
    {
        // Pass 1: Fast raw-pixel exact match (and dark-backdrop neutral match for stationary rows).
        foreach (var entry in rows)
        {
            var line = entry.Line;
            var old = line.BBox;
            if (Math.Abs(old.Left - box.Left) > 3 || Math.Abs(old.Right - box.Right) > 3 ||
                Math.Abs(old.Height - box.Height) > 4) continue;
            bool allowApproximate = allowNeutralApprox && !IsShortOrUnparsed(line.Text);
            int shift = (int)Math.Round((old.Top + old.Bottom - box.Top - box.Bottom) / 2);
            for (int delta = -2; delta <= 2; delta++)
            {
                int dy = shift + delta;
                int top = (int)Math.Floor(Math.Min(box.Top, old.Top - dy)) - 1;
                int end = (int)Math.Ceiling(Math.Max(box.Bottom, old.Bottom - dy)) + 1;
                if (top < 0 || top + dy < 0 || end > frame.Height || end + dy > frame.Height) continue;
                int left = Math.Max(0, (int)Math.Floor(Math.Min(box.Left, old.Left)) - 1);
                int right = Math.Min(frame.Width, (int)Math.Ceiling(Math.Max(box.Right, old.Right)) + 1);
                if (MatchesRaw(frame, left, right, top, end, dy, allowApproximate))
                    return new MatchCandidate(line.Text, entry.VerifiedAtMs, IsColoredApprox: false, IsShort: false);
            }
        }

        // Pass 2: Translation-invariant OW chat foreground-ink bitmask matching.
        // Survives moving bright/dark translucent 3D game backdrops AND vertical scrolling.
        var currentInk = ExtractColoredInkMask(frame, box);
        if (currentInk == null) return null;

        CachedRow? bestEntry = null;
        double bestIoU = 0;
        foreach (var entry in rows)
        {
            var oldInk = entry.Ink;
            if (oldInk == null || oldInk.Channel != currentInk.Channel) continue;
            bool shortRow = IsShortOrUnparsed(entry.Line.Text);
            int maxDimDelta = shortRow ? 1 : 4;
            if (Math.Abs(oldInk.AbsLeft - currentInk.AbsLeft) > 5 ||
                Math.Abs(oldInk.Width - currentInk.Width) > maxDimDelta ||
                Math.Abs(oldInk.Height - currentInk.Height) > maxDimDelta) continue;

            int maxInk = Math.Max(oldInk.InkCount, currentInk.InkCount);
            double countDeltaRatio = Math.Abs(oldInk.InkCount - currentInk.InkCount) / (double)maxInk;
            if (countDeltaRatio > (shortRow ? 0.08 : 0.20)) continue;

            double iou = BestMaskIoU(oldInk, currentInk);
            double minIoU = shortRow ? 0.90 : 0.80;
            if (iou >= minIoU && iou > bestIoU)
            {
                bestIoU = iou;
                bestEntry = entry;
            }
        }

        if (bestEntry == null) return null;
        return new MatchCandidate(bestEntry.Line.Text, bestEntry.VerifiedAtMs,
            IsColoredApprox: true, IsShort: IsShortOrUnparsed(bestEntry.Line.Text));
    }

    private static bool IsShortOrUnparsed(string rawText)
    {
        var text = rawText.AsSpan().Trim();
        int separator = text.IndexOfAny(':', '：');
        return (separator < 0 && text.StartsWith("[")) || text[(separator + 1)..].Trim().Length <= 3;
    }

    private static RowInkMask? ExtractColoredInkMask(CaptureFrame frame, RectD box)
    {
        var channel = RapidImageOps.DominantChatChannel(frame, box, out int colored);
        if (channel == ChatChannel.Unknown || colored < 40) return null;

        var (left, top, right, bottom) = box.ToDiscretePixelBounds(frame.Width, frame.Height);
        if (right <= left || bottom <= top) return null;

        int minX = right, maxX = left - 1, minY = bottom, maxY = top - 1;
        var data = frame.BgraData;
        for (int y = top; y < bottom; y++)
        {
            int row = y * frame.Stride;
            for (int x = left; x < right; x++)
            {
                int p = row + x * 4;
                if (RapidImageOps.ClassifyChatInk(data[p + 2], data[p + 1], data[p]) != channel) continue;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }
        }
        if (maxX < minX || maxY < minY) return null;

        int w = maxX - minX + 1;
        int h = maxY - minY + 1;
        if (w < 8 || h < 5) return null;

        int wordsPerRow = (w + 63) >> 6;
        var bits = new ulong[h * wordsPerRow];
        int inkCount = 0;
        for (int y = 0; y < h; y++)
        {
            int srcRow = (minY + y) * frame.Stride;
            int dstRow = y * wordsPerRow;
            for (int x = 0; x < w; x++)
            {
                int p = srcRow + (minX + x) * 4;
                if (RapidImageOps.ClassifyChatInk(data[p + 2], data[p + 1], data[p]) != channel) continue;
                bits[dstRow + (x >> 6)] |= 1UL << (x & 63);
                inkCount++;
            }
        }
        return inkCount >= 40 ? new RowInkMask(channel, minX, minY, w, h, wordsPerRow, inkCount, bits) : null;
    }

    private static double BestMaskIoU(RowInkMask a, RowInkMask b)
    {
        double best = 0;
        for (int dy = -1; dy <= 1; dy++)
        for (int dx = -1; dx <= 1; dx++)
        {
            double iou = MaskIoU(a, b, dx, dy);
            if (iou > best) best = iou;
            if (best >= 0.96) return best;
        }
        return best;
    }

    private static double MaskIoU(RowInkMask a, RowInkMask b, int dx, int dy)
    {
        int inter = 0;
        int yStart = Math.Max(0, -dy);
        int yEnd = Math.Min(a.Height, b.Height - dy);
        if (yEnd <= yStart) return 0;

        int words = Math.Min(a.WordsPerRow, b.WordsPerRow);
        for (int y = yStart; y < yEnd; y++)
        {
            int aRow = y * a.WordsPerRow;
            int bRow = (y + dy) * b.WordsPerRow;
            if (dx == 0)
            {
                for (int w = 0; w < words; w++)
                    inter += BitOperations.PopCount(a.Bits[aRow + w] & b.Bits[bRow + w]);
            }
            else if (dx == 1)
            {
                ulong carry = 0;
                for (int w = 0; w < words; w++)
                {
                    ulong aw = a.Bits[aRow + w];
                    ulong shifted = (aw << 1) | carry;
                    carry = aw >> 63;
                    inter += BitOperations.PopCount(shifted & b.Bits[bRow + w]);
                }
            }
            else
            {
                for (int w = 0; w < words; w++)
                {
                    ulong aw = a.Bits[aRow + w];
                    ulong next = w + 1 < a.WordsPerRow ? a.Bits[aRow + w + 1] : 0;
                    ulong shifted = (aw >> 1) | (next << 63);
                    inter += BitOperations.PopCount(shifted & b.Bits[bRow + w]);
                }
            }
        }
        int union = a.InkCount + b.InkCount - inter;
        return union > 0 ? inter / (double)union : 0;
    }

    private bool MatchesRaw(CaptureFrame frame, int left, int right, int top, int end, int dy, bool allowApproximate)
    {
        int bytes = (right - left) * 4;
        bool changed = false;
        for (int row = top; row < end; row++)
        {
            int start = row * frame.Stride + left * 4;
            var before = pixels.AsSpan(start + dy * frame.Stride, bytes);
            var after = frame.BgraData.AsSpan(start, bytes);
            if (before.SequenceEqual(after)) continue;
            if (!allowApproximate || dy != 0) return false;
            changed = true;
            for (int i = 0; i < bytes; i += 4)
            {
                if (before[i] == after[i] && before[i + 1] == after[i + 1] && before[i + 2] == after[i + 2]) continue;
                if (Bright(before, i) || Bright(after, i)) return false;
            }
        }
        if (!changed) return true;
        int strokes = 0;
        for (int row = top; row < end; row++)
        for (int x = left; x < right; x++)
            if (Bright(frame.BgraData, row * frame.Stride + x * 4) && ++strokes >= 32)
            {
                Interlocked.Exchange(ref approximate, 1);
                return true;
            }
        return false;
    }

    private static bool Bright(ReadOnlySpan<byte> data, int p) =>
        data[p] >= 140 || data[p + 1] >= 140 || data[p + 2] >= 140;

    public IReadOnlyList<OcrLine> Save(CaptureFrame frame, OcrLine[] result, bool skippedDetection = false) =>
        Save(frame, result, null, skippedDetection);

    internal IReadOnlyList<OcrLine> Save(CaptureFrame frame, OcrLine[] result, long[]? verifiedAtMs,
        bool skippedDetection = false)
    {
        skipped = skippedDetection;
        if (!skipped) lastDetection = frame.CapturedAtMs;
        if (!allowNeutralApprox)
        {
            lastNeutralRefresh = frame.CapturedAtMs;
            approximate = 0;
        }
        if (pixels.Length != frame.BgraData.Length) pixels = new byte[frame.BgraData.Length];
        frame.BgraData.CopyTo(pixels, 0);
        rows = new CachedRow[result.Length];
        for (int i = 0; i < result.Length; i++)
        {
            long verified = verifiedAtMs != null ? verifiedAtMs[i] : frame.CapturedAtMs;
            rows[i] = new CachedRow(result[i], ExtractColoredInkMask(frame, result[i].BBox), verified);
        }
        return lines = Array.AsReadOnly(result);
    }
}
