namespace OwTranslator.Core.Models;

/// <summary>Physical pixel coordinates with exclusive right and bottom edges.</summary>
public readonly record struct RectD(double Left, double Top, double Right, double Bottom)
{
    public double Width => Math.Max(0, Right - Left);
    public double Height => Math.Max(0, Bottom - Top);
    public bool IsEmpty => !(Left < Right && Top < Bottom);

    public RectD IntersectWith(RectD other)
    {
        double left = Math.Max(Left, other.Left);
        double top = Math.Max(Top, other.Top);
        return new RectD(left, top, Math.Max(left, Math.Min(Right, other.Right)),
            Math.Max(top, Math.Min(Bottom, other.Bottom)));
    }

    public double ComputeYIoU(RectD other)
    {
        double overlap = Math.Min(Bottom, other.Bottom) - Math.Max(Top, other.Top);
        if (!(overlap > 0)) return 0;
        return overlap / (Math.Max(Bottom, other.Bottom) - Math.Min(Top, other.Top));
    }

    public (int Left, int Top, int Right, int Bottom) ToDiscretePixelBounds(int maxW, int maxH)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxW);
        ArgumentOutOfRangeException.ThrowIfNegative(maxH);
        var x = DiscretizeAxis(Left, Right, maxW);
        var y = DiscretizeAxis(Top, Bottom, maxH);
        return (x.Start, y.Start, x.End, y.End);
    }

    private static (int Start, int End) DiscretizeAxis(double start, double end, int limit)
    {
        if (double.IsNaN(start) || double.IsNaN(end)) return default;
        start = Math.Clamp(start, 0, limit);
        end = Math.Clamp(end, 0, limit);
        int first = (int)Math.Floor(start);
        return (first, end > start ? (int)Math.Ceiling(end) : first);
    }
}
