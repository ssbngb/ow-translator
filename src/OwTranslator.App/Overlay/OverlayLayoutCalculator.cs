using OwTranslator.Core.Models;
using OwTranslator.Ocr.Capture;

namespace OwTranslator.App.Overlay;

public enum LayoutSide { Above, Below, Left, Right }

/// <summary>DIP offsets are relative to the selected monitor's work-area origin.</summary>
public readonly record struct DipRect(double X, double Y, double Width, double Height);
public sealed record OverlayLayoutResult(PhysicalRect PhysicalBounds, DipRect WorkAreaBoundsDip,
    LayoutSide? ActualPosition, double MaxHeightDip, bool SuspendedNoSpace);
public sealed record ReplyBarLayoutResult(PhysicalRect PhysicalBounds, DipRect WorkAreaBoundsDip,
    bool IntersectsCaptureRect);

public static class OverlayLayoutCalculator
{
    public static (OverlayLayoutResult Overlay, ReplyBarLayoutResult ReplyBar) Calculate(
        PhysicalRect captureRect, PhysicalRect workArea, double dpiScaleX, double dpiScaleY,
        OverlayPosition preferredPosition, double desiredContentHeightDip, double replyBarWidthDip,
        double replyBarHeightDip, double gapDip = 8, double minOverlayHeightDip = 48,
        double? preferredWidthDip = null, bool overlayVisible = true)
    {
        if (captureRect.Width <= 0 || captureRect.Height <= 0) throw new ArgumentOutOfRangeException(nameof(captureRect));
        if (workArea.Width <= 0 || workArea.Height <= 0) throw new ArgumentOutOfRangeException(nameof(workArea));
        if (!double.IsFinite(dpiScaleX) || dpiScaleX <= 0) throw new ArgumentOutOfRangeException(nameof(dpiScaleX));
        if (!double.IsFinite(dpiScaleY) || dpiScaleY <= 0) throw new ArgumentOutOfRangeException(nameof(dpiScaleY));
        if (!Enum.IsDefined(preferredPosition)) throw new ArgumentOutOfRangeException(nameof(preferredPosition));
        if (!(minOverlayHeightDip > 0)) throw new ArgumentOutOfRangeException(nameof(minOverlayHeightDip));
        if (!(replyBarWidthDip > 0)) throw new ArgumentOutOfRangeException(nameof(replyBarWidthDip));
        if (!(replyBarHeightDip > 0)) throw new ArgumentOutOfRangeException(nameof(replyBarHeightDip));

        int minHeight = Pixels(minOverlayHeightDip, dpiScaleY);
        int minSideWidth = Pixels(minOverlayHeightDip, dpiScaleX);
        int desiredHeight = Math.Max(minHeight, Pixels(desiredContentHeightDip, dpiScaleY));
        var slots = new FreeSpace(captureRect, workArea, Pixels(gapDip, dpiScaleX), Pixels(gapDip, dpiScaleY));
        var preferred = preferredPosition switch
        {
            OverlayPosition.Below => LayoutSide.Below,
            OverlayPosition.Right => LayoutSide.Right,
            OverlayPosition.Left => LayoutSide.Left,
            _ => LayoutSide.Above
        };
        int targetWidth = preferredWidthDip is double w && double.IsFinite(w) && w > 0
            ? Pixels(w, dpiScaleX) : captureRect.Width;

        OverlayLayoutResult overlay = new(default, default, null, 0, true);
        var side = ChooseOverlaySide(slots, preferred, desiredHeight, minHeight, minSideWidth, targetWidth);
        if (side.HasValue)
        {
            var space = slots.Area(side.Value);
            int height = Math.Min(desiredHeight, space.Height);
            int width = Math.Min(targetWidth, space.Width);
            var bounds = slots.Place(side.Value, width, height, outerEdge: false);
            overlay = new(bounds, ToDip(bounds, workArea, dpiScaleX, dpiScaleY), side,
                space.Height / dpiScaleY, false);
        }

        int replyWidth = Math.Min(workArea.Width, Pixels(replyBarWidthDip, dpiScaleX));
        int replyHeight = Math.Min(workArea.Height, Pixels(replyBarHeightDip, dpiScaleY));
        // Anchor at the outer edge farthest from capture. For equal clearance, keep the
        // reply bar on the opposite side from the overlay.
        var first = (overlayVisible ? overlay.ActualPosition : null) switch
        {
            LayoutSide.Above => LayoutSide.Below,
            LayoutSide.Below => LayoutSide.Above,
            _ => preferred == LayoutSide.Below ? LayoutSide.Above : LayoutSide.Below
        };
        int above = slots.Area(LayoutSide.Above).Height, below = slots.Area(LayoutSide.Below).Height;
        if (above != below) first = above > below ? LayoutSide.Above : LayoutSide.Below;
        PhysicalRect replyBounds = TryPlaceReply(slots, first, replyWidth, replyHeight)
            ?? TryPlaceReply(new FreeSpace(captureRect, workArea, 0, 0), first, replyWidth, replyHeight)
            ?? PlaceOverlappingReply(slots, first, replyWidth, replyHeight);
        if (overlayVisible && !overlay.SuspendedNoSpace && overlay.PhysicalBounds.Intersects(replyBounds))
            replyBounds = AvoidOverlay(replyBounds, captureRect, overlay.PhysicalBounds, workArea);
        return (overlay, new(replyBounds, ToDip(replyBounds, workArea, dpiScaleX, dpiScaleY),
            captureRect.Intersects(replyBounds)));
    }

    private static PhysicalRect AvoidOverlay(PhysicalRect initial, PhysicalRect capture, PhysicalRect hud, PhysicalRect work)
    {
        int w = initial.Width, h = initial.Height;
        // Rectangular obstacles change the legal intervals only at their edges.
        ReadOnlySpan<long> xs = [initial.X, work.X, ((long)work.X + work.Width) - w, ((long)hud.X + hud.Width), (long)hud.X - w,
            ((long)capture.X + capture.Width), (long)capture.X - w];
        ReadOnlySpan<long> ys = [initial.Y, work.Y, ((long)work.Y + work.Height) - h, ((long)hud.Y + hud.Height), (long)hud.Y - h,
            ((long)capture.Y + capture.Height), (long)capture.Y - h];
        foreach (long x in xs)
        foreach (long y in ys)
        {
            if (x < work.X || y < work.Y || x + w > ((long)work.X + work.Width) || y + h > ((long)work.Y + work.Height) ||
                x > int.MaxValue || y > int.MaxValue) continue;
            var candidate = new PhysicalRect((int)x, (int)y, w, h);
            if (!candidate.Intersects(capture) && !candidate.Intersects(hud)) return candidate;
        }
        return initial;
    }

    private static LayoutSide? ChooseOverlaySide(FreeSpace slots, LayoutSide preferred,
        int desired, int minHeight, int minWidth, int desiredWidth)
    {
        bool lateral = preferred is LayoutSide.Right or LayoutSide.Left;
        if (lateral && slots.WorkArea.Height >= minHeight)
        {
            var other = preferred == LayoutSide.Right ? LayoutSide.Left : LayoutSide.Right;
            int preferredWidth = slots.Area(preferred).Width, otherWidth = slots.Area(other).Width;
            if (preferredWidth >= desiredWidth) return preferred;
            if (otherWidth >= desiredWidth) return other;
            if (Math.Max(preferredWidth, otherWidth) >= Math.Min(minWidth, desiredWidth))
                return preferredWidth >= otherWidth ? preferred : other;
        }
        if (lateral) preferred = LayoutSide.Above;
        var opposite = preferred == LayoutSide.Above ? LayoutSide.Below : LayoutSide.Above;
        int primary = slots.Area(preferred).Height, second = slots.Area(opposite).Height;
        if (primary >= desired) return preferred;
        if (second >= desired) return opposite;
        if (Math.Max(primary, second) >= minHeight) return primary >= second ? preferred : opposite;

        int left = slots.Area(LayoutSide.Left).Width, right = slots.Area(LayoutSide.Right).Width;
        if (slots.WorkArea.Height < minHeight || Math.Max(left, right) < minWidth) return null;
        return left >= right ? LayoutSide.Left : LayoutSide.Right;
    }

    private static PhysicalRect? TryPlaceReply(FreeSpace slots, LayoutSide first, int width, int height)
    {
        LayoutSide second = first == LayoutSide.Above ? LayoutSide.Below : LayoutSide.Above;
        LayoutSide lateral = slots.Area(LayoutSide.Left).Width >= slots.Area(LayoutSide.Right).Width
            ? LayoutSide.Left : LayoutSide.Right;
        LayoutSide otherLateral = lateral == LayoutSide.Left ? LayoutSide.Right : LayoutSide.Left;
        foreach (var side in new[] { first, second, lateral, otherLateral })
        {
            var area = slots.Area(side);
            if (area.Width >= width && area.Height >= height) return slots.Place(side, width, height, outerEdge: true);
        }
        return null;
    }

    private static PhysicalRect PlaceOverlappingReply(FreeSpace slots, LayoutSide first, int width, int height)
    {
        var work = slots.WorkArea;
        long x = Math.Clamp((long)slots.Capture.X + ((long)slots.Capture.Width - width) / 2,
            work.X, (long)work.X + work.Width - width);
        long y = first == LayoutSide.Below ? (long)work.Y + work.Height - height : work.Y;
        return new(checked((int)x), checked((int)y), width, height);
    }

    private static int Pixels(double dips, double scale)
    {
        if (!double.IsFinite(dips) || dips < 0) throw new ArgumentOutOfRangeException(nameof(dips));
        double pixels = Math.Ceiling(dips * scale);
        if (pixels > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(dips));
        return (int)pixels;
    }

    private static DipRect ToDip(PhysicalRect bounds, PhysicalRect work, double sx, double sy) =>
        new(((long)bounds.X - work.X) / sx, ((long)bounds.Y - work.Y) / sy,
            bounds.Width / sx, bounds.Height / sy);

    private sealed class FreeSpace(PhysicalRect capture, PhysicalRect work, int gapX, int gapY)
    {
        public PhysicalRect WorkArea => work;
        public PhysicalRect Capture => capture;

        public PhysicalRect Area(LayoutSide side)
        {
            long left = work.X, top = work.Y, right = left + work.Width, bottom = top + work.Height;
            switch (side)
            {
                case LayoutSide.Above: bottom = Math.Clamp((long)capture.Y - gapY, top, bottom); break;
                case LayoutSide.Below: top = Math.Clamp((long)capture.Y + capture.Height + gapY, top, bottom); break;
                case LayoutSide.Left: right = Math.Clamp((long)capture.X - gapX, left, right); break;
                case LayoutSide.Right: left = Math.Clamp((long)capture.X + capture.Width + gapX, left, right); break;
            }
            return new(checked((int)left), checked((int)top), (int)(right - left), (int)(bottom - top));
        }

        public PhysicalRect Place(LayoutSide side, int width, int height, bool outerEdge)
        {
            var area = Area(side);
            long farX = (long)area.X + area.Width - width, farY = (long)area.Y + area.Height - height;
            long x = Math.Clamp((long)capture.X, area.X, farX);
            long y = Math.Clamp((long)capture.Y, area.Y, farY);
            switch (side)
            {
                case LayoutSide.Above: y = outerEdge ? area.Y : farY; break;
                case LayoutSide.Below: y = outerEdge ? farY : area.Y; break;
                case LayoutSide.Left: x = outerEdge ? area.X : farX; break;
                case LayoutSide.Right: x = outerEdge ? farX : area.X; break;
            }
            return new(checked((int)x), checked((int)y), width, height);
        }
    }
}
