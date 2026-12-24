using OwTranslator.Core.Models;

namespace OwTranslator.Ocr.Imaging;

public static class ChannelColorSampler
{
    public static OcrLine Apply(CaptureFrame frame, OcrLine line) => Apply(frame, line, true, true);

    public static OcrLine Apply(CaptureFrame frame, OcrLine line, bool subtractBackground, bool measureInk)
    {
        var sample = Analyze(frame, line.RawBox, subtractBackground, measureInk, out var ink, out bool inconclusive);
        return line with { Channel = sample.Channel, ChannelConfidence = sample.Confidence, InkBox = ink,
            InconclusiveColorSample = inconclusive };
    }

    public static (ChatChannel Channel, double Confidence) Sample(CaptureFrame frame, RectD bbox) =>
        Analyze(frame, bbox, false, false, out _, out _);

    private static (ChatChannel Channel, double Confidence) Analyze(CaptureFrame frame, RectD bbox,
        bool subtractBackground, bool measureInk, out RectD? ink, out bool inconclusive)
    {
        ink = null;
        inconclusive = false;
        var (left, top, right, bottom) = bbox.ToDiscretePixelBounds(frame.Width, frame.Height);
        Span<int> counts = stackalloc int[(int)ChatChannel.SystemAlert + 1];
        counts.Clear();
        int ring = 0, ringNeutralBright = 0;
        if (subtractBackground)
        {
            for (int y = Math.Max(0, top - 1); y <= Math.Min(frame.Height - 1, bottom); y++)
            for (int x = Math.Max(0, left - 1); x <= Math.Min(frame.Width - 1, right); x++)
            {
                if (x >= left && x < right && y >= top && y < bottom) continue;
                int p = y * frame.Stride + x * 4;
                int r = frame.BgraData[p + 2], g = frame.BgraData[p + 1], b = frame.BgraData[p];
                counts[(int)Classify(r, g, b)]++;
                if (IsBrightNeutral(r, g, b)) ringNeutralBright++;
                ring++;
            }
        }
        // A strict majority outside the box is evidence of a continuous backdrop.
        ChatChannel backdrop = ChatChannel.Unknown;
        for (int i = 1; i < counts.Length; i++)
            if (counts[i] > ring / 2) backdrop = (ChatChannel)i;
        counts.Clear();
        int x0 = right, y0 = bottom, x1 = left, y1 = top;
        int colored = 0, neutralBright = 0;
        for (int y = top; y < bottom; y++)
        {
            int row = y * frame.Stride;
            for (int x = left; x < right; x++)
            {
                int pixel = row + x * 4;
                int r = frame.BgraData[pixel + 2], g = frame.BgraData[pixel + 1], b = frame.BgraData[pixel];
                var channel = Classify(r, g, b);
                if (channel == ChatChannel.Unknown || channel == backdrop)
                {
                    if (subtractBackground && IsBrightNeutral(r, g, b)) neutralBright++;
                    continue;
                }
                if (measureInk)
                {
                    x0 = Math.Min(x0, x); x1 = Math.Max(x1, x + 1);
                    y0 = Math.Min(y0, y); y1 = Math.Max(y1, y + 1);
                }
                counts[(int)channel]++;
                colored++;
            }
        }
        // Bright white HUD text on a dark backdrop (e.g. rank badge "翡翠1") with minor edge bleed
        // from an adjacent colored border must stay Unknown rather than adopting that border's channel.
        if (subtractBackground && ring > 0 && ringNeutralBright <= ring / 4 &&
            neutralBright >= 16 && neutralBright >= colored * 4)
        {
            inconclusive = colored > 0;
            return (ChatChannel.Unknown, 0);
        }
        // A lone colored background pixel in a mostly neutral line is weak evidence,
        // even if no other channel received a vote.
        int evidenceTarget = Math.Min(16, (right - left) * (bottom - top));
        for (int i = 1; i < counts.Length; i++)
            if (counts[i] > colored / 2)
            {
                if (measureInk && colored >= evidenceTarget && counts[i] == colored && x1 > x0 && y1 > y0)
                    ink = new(x0, y0, x1, y1);
                double support = Math.Min(1, colored / (double)evidenceTarget);
                return ((ChatChannel)i, support * counts[i] / colored);
            }
        inconclusive = colored > 0 || evidenceTarget == 0;
        return (ChatChannel.Unknown, 0);
    }

    private static bool IsBrightNeutral(int r, int g, int b)
    {
        int high = Math.Max(r, Math.Max(g, b)), low = Math.Min(r, Math.Min(g, b));
        return high >= 180 && high - low < 45;
    }

    private static ChatChannel Classify(int r, int g, int b)
    {
        int high = Math.Max(r, Math.Max(g, b)), low = Math.Min(r, Math.Min(g, b));
        int chroma = high - low;
        // Dark background, drop shadows and near-neutral text offer no channel-color evidence.
        if (high < 140 || chroma < 45) return ChatChannel.Unknown;
        double hue = high == r ? (g - b) * 60.0 / chroma :
            high == g ? 120 + (b - r) * 60.0 / chroma : 240 + (r - g) * 60.0 / chroma;
        if (hue < 0) hue += 360;
        return hue switch
        {
            >= 175 and <= 245 => ChatChannel.Team,
            >= 16 and <= 53 => ChatChannel.All,
            >= 75 and <= 165 => ChatChannel.Group,
            >= 275 and <= 345 => ChatChannel.Whisper,
            < 16 or > 345 => ChatChannel.SystemAlert,
            _ => ChatChannel.Unknown
        };
    }
}
