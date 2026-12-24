using OwTranslator.Core.Models;

namespace OwTranslator.Ocr;

// Owned by the engine under its frame lock. Parallel recognition workers only read this snapshot.
internal sealed class RapidFrameCache
{
    private (int Width, int Height, int Stride, int ScaledWidth, int ScaledHeight, long Generation, long Epoch) key;
    private byte[] pixels = [];
    private IReadOnlyList<OcrLine> lines = [];
    private long? lastRefresh;
    private bool allowBackgroundChanges;

    private long? lastDetection;
    private bool skipped;
    private int approximate;

    // Do not treat a single bright window edge as text. A low-detail frame can be
    // skipped only after an empty detection. Force another look within one second,
    // even if that frame stays unchanged (small/fading text).
    public bool CanSkipEmpty(CaptureFrame frame)
    {
        if (lines.Count != 0 || lastDetection is not long last ||
            frame.CapturedAtMs - last is < 0 or >= 1000) return false;
        var pixels = frame.BgraData;
        for (int y = 0; y < frame.Height; y++)
        {
            int start = y * frame.Stride;
            int edges = 0;
            for (int p = start + 4; p < start + frame.Width * 4; p += 4)
            {
                if (Math.Abs(pixels[p] - pixels[p - 4]) < 24 &&
                    Math.Abs(pixels[p + 1] - pixels[p - 3]) < 24 &&
                    Math.Abs(pixels[p + 2] - pixels[p - 2]) < 24) continue;
                if (++edges >= 4) return false;
            }
        }
        return true;
    }

    public IReadOnlyList<OcrLine>? Begin(CaptureFrame frame, int scaledWidth, int scaledHeight)
    {
        var next = (frame.Width, frame.Height, frame.Stride, scaledWidth, scaledHeight,
            frame.CaptureGeneration, frame.TimelineEpoch);
        allowBackgroundChanges = lastRefresh is long last && frame.CapturedAtMs - last is >= 0 and < 1000;
        if (key == next)
        {
            if (!skipped && (approximate == 0 || allowBackgroundChanges) &&
                pixels.AsSpan().SequenceEqual(frame.BgraData)) return lines;
            if (approximate != 0 && !allowBackgroundChanges) lines = [];
            return null;
        }
        key = next;
        approximate = 0;
        lastDetection = null;
        lastRefresh = null;
        allowBackgroundChanges = false;
        pixels = [];
        lines = [];
        return null;
    }

    public string? FindText(CaptureFrame frame, RectD box)
    {
        foreach (var line in lines)
        {
            var old = line.BBox;
            // A scroll can move the detector's edges slightly. Match only integer vertical
            // translations and verify all original pixels across both boxes, including a halo.
            if (Math.Abs(old.Left - box.Left) > 3 || Math.Abs(old.Right - box.Right) > 3 ||
                Math.Abs(old.Height - box.Height) > 4) continue;
            // A short body can change meaning with a single dim stroke. The
            // Korean recheck reads pixels below the background-reuse threshold.
            var text = line.Text.AsSpan().Trim();
            int separator = text.IndexOfAny(':', '：');
            bool allowApproximate = allowBackgroundChanges &&
                !(separator < 0 && text.StartsWith("[")) && text[(separator + 1)..].Trim().Length > 3;
            int shift = (int)Math.Round((old.Top + old.Bottom - box.Top - box.Bottom) / 2);
            for (int delta = -2; delta <= 2; delta++)
            {
                int dy = shift + delta;
                int top = (int)Math.Floor(Math.Min(box.Top, old.Top - dy)) - 1;
                int end = (int)Math.Ceiling(Math.Max(box.Bottom, old.Bottom - dy)) + 1;
                if (top < 0 || top + dy < 0 || end > frame.Height || end + dy > frame.Height) continue;
                int left = Math.Max(0, (int)Math.Floor(Math.Min(box.Left, old.Left)) - 1);
                int right = Math.Min(frame.Width, (int)Math.Ceiling(Math.Max(box.Right, old.Right)) + 1);
                // Detection edges jitter by fractions of a pixel even on static
                // characters. Matches verifies the union plus a one-pixel halo.
                if (Matches(frame, left, right, top, end, dy, allowApproximate)) return line.Text;
            }
        }
        return null;
    }

    private bool Matches(CaptureFrame frame, int left, int right, int top, int end, int dy, bool allowApproximate)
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
            // Only tolerate motion in the dark backdrop. Even a single changed
            // bright pixel (punctuation, a digit, a new stroke) invalidates the hit.
            for (int i = 0; i < bytes; i += 4)
            {
                if (before[i] == after[i] && before[i + 1] == after[i + 1] && before[i + 2] == after[i + 2]) continue;
                if (Bright(before, i) || Bright(after, i)) return false;
            }
        }
        if (!changed) return true;
        // A dim or fading line without enough stable foreground is ambiguous.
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

    public IReadOnlyList<OcrLine> Save(CaptureFrame frame, OcrLine[] result, bool skippedDetection = false)
    {
        skipped = skippedDetection;
        if (!skipped) lastDetection = frame.CapturedAtMs;
        if (!allowBackgroundChanges)
        {
            lastRefresh = frame.CapturedAtMs;
            approximate = 0;
        }
        if (pixels.Length != frame.BgraData.Length) pixels = new byte[frame.BgraData.Length];
        frame.BgraData.CopyTo(pixels, 0);
        return lines = Array.AsReadOnly(result);
    }
}
