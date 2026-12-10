using OwTranslator.Core.Models;

namespace OwTranslator.Ocr.Imaging;

public static class ChannelColorSampler
{
    public static OcrLine Apply(CaptureFrame frame, OcrLine line)
    {
        var sample = Sample(frame, line.BBox);
        return line with { Channel = sample.Channel, ChannelConfidence = sample.Confidence };
    }

    public static (ChatChannel Channel, double Confidence) Sample(CaptureFrame frame, RectD bbox)
    {
        var (left, top, right, bottom) = bbox.ToDiscretePixelBounds(frame.Width, frame.Height);
        Span<int> counts = stackalloc int[(int)ChatChannel.SystemAlert + 1];
        counts.Clear();
        int colored = 0;
        for (int y = top; y < bottom; y++)
        {
            int row = y * frame.Stride;
            for (int x = left; x < right; x++)
            {
                int pixel = row + x * 4;
                var channel = Classify(frame.BgraData[pixel + 2], frame.BgraData[pixel + 1], frame.BgraData[pixel]);
                if (channel == ChatChannel.Unknown) continue;
                counts[(int)channel]++;
                colored++;
            }
        }
        // A lone colored background pixel in a mostly neutral line is weak evidence,
        // even if no other channel received a vote.
        int evidenceTarget = Math.Min(16, (right - left) * (bottom - top));
        for (int i = 1; i < counts.Length; i++)
            if (counts[i] > colored / 2)
            {
                double support = Math.Min(1, colored / (double)evidenceTarget);
                return ((ChatChannel)i, support * counts[i] / colored);
            }
        return (ChatChannel.Unknown, 0);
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
