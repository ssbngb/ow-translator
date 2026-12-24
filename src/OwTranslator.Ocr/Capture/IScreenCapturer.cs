using OwTranslator.Core.Models;

namespace OwTranslator.Ocr.Capture;

public readonly record struct PhysicalRect(int X, int Y, int Width, int Height)
{
    internal long Right => (long)X + Width;
    internal long Bottom => (long)Y + Height;
    public bool Contains(PhysicalRect other) => other.Width > 0 && other.Height > 0 &&
        other.X >= X && other.Y >= Y && other.Right <= Right && other.Bottom <= Bottom;
    public bool Intersects(PhysicalRect other) => Width > 0 && Height > 0 && other.Width > 0 && other.Height > 0 &&
        X < other.Right && other.X < Right && Y < other.Bottom && other.Y < Bottom;
}

/// <summary>Anchor offsets are client-relative in game mode, absolute physical screen pixels in demo mode.</summary>
public sealed record CaptureSelection(CaptureAnchor Anchor, nint GameWindow, uint GameProcessId,
    int MaxImageDimension, long DisplayGeneration, bool DemoMode = false,
    nint ReplyBarWindow = 0, nint TranslationOverlayWindow = 0)
{
    public static bool IsSizeAllowed(int width, int height, int maxDimension) =>
        width > 0 && width <= int.MaxValue / 4 && IsSizeAllowed(width, height, width * 4, maxDimension);

    public static bool IsSizeAllowed(int width, int height, int stride, int maxDimension) =>
        width > 0 && height > 0 && width <= maxDimension && height <= maxDimension &&
        stride >= (long)width * 4 && (long)stride * height <= 16_777_216;
}

public enum CaptureStatus
{
    Captured, InvalidSelection, TargetChanged, GameMinimized, GameHidden, ClientSizeChanged, DisplayChanged,
    ExternalForeground, ReplyBarIntersects, Occluded, ChangedDuringCapture, DesktopUnavailable
}

public sealed record ScreenCaptureResult(CaptureStatus Status, CaptureFrame? Frame = null, string? OccludingProcess = null);

public interface IScreenCapturer
{
    long DisplayGeneration { get; }
    void NotifyDisplayChanged();
    ScreenCaptureResult Capture(CaptureSelection selection, long captureGeneration, long timelineEpoch);
}

/// <summary>Visible windows above the game and visible translator windows. All rectangles are in screen pixels.</summary>
public sealed record CaptureWindow(nint Handle, PhysicalRect Bounds, bool Transparent)
{
    internal const int LayeredStyle = 0x80000;

    public static CaptureWindow FromLayerAttributes(nint handle, PhysicalRect bounds, int extendedStyle,
        bool attributesKnown, uint layerFlags, byte alpha)
    {
        // WS_EX_TRANSPARENT controls painting order. Click-through windows may still draw opaque content.
        bool invisible = (extendedStyle & LayeredStyle) != 0 && attributesKnown &&
            (layerFlags & 2 /* LWA_ALPHA */) != 0 && alpha == 0;
        return new(handle, bounds, invisible);
    }
}
public sealed record DesktopCaptureState(nint ForegroundWindow, uint GameProcessId, bool IsOverwatch, bool GameMinimized,
    PhysicalRect Client, PhysicalRect Desktop, IReadOnlyList<CaptureWindow> Windows, bool GameVisible = true,
    IReadOnlyList<PhysicalRect>? Monitors = null);

public interface IWindowMonitor
{
    DesktopCaptureState ReadState(CaptureSelection selection);
}

public interface ICaptureDesktop
{
    byte[] CopyPixels(PhysicalRect rect);
}
