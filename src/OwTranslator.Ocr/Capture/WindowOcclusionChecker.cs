namespace OwTranslator.Ocr.Capture;

public sealed record WindowCaptureInspection(CaptureStatus Status, PhysicalRect Region, PhysicalRect Desktop,
    nint ForegroundWindow, string? OccludingProcess = null);

public interface IWindowOcclusionChecker
{
    WindowCaptureInspection Inspect(CaptureSelection selection);
}

public sealed class WindowOcclusionChecker(IWindowMonitor monitor,
    Func<nint, string?>? describeOccludingWindow = null) : IWindowOcclusionChecker
{
    public WindowCaptureInspection Inspect(CaptureSelection selection)
    {
        DesktopCaptureState state;
        try { state = monitor.ReadState(selection); }
        catch (WindowStackChangedException) { return new(CaptureStatus.ChangedDuringCapture, default, default, 0); }
        var status = Check(selection, state, out var rect, out var occludingProcess);
        return new(status, rect, state.Desktop, state.ForegroundWindow, occludingProcess);
    }

    private CaptureStatus Check(CaptureSelection selection, DesktopCaptureState state,
        out PhysicalRect rect, out string? occludingProcess)
    {
        occludingProcess = null;
        var anchor = selection.Anchor;
        rect = new(anchor.X, anchor.Y, anchor.Width, anchor.Height);
        if (!selection.DemoMode)
        {
            if (selection.GameWindow == 0 || selection.GameProcessId == 0 ||
                selection.GameProcessId != state.GameProcessId || !state.IsOverwatch) return CaptureStatus.TargetChanged;
            if (state.GameMinimized) return CaptureStatus.GameMinimized;
            if (!state.GameVisible) return CaptureStatus.GameHidden;
            if (state.Client.Width != anchor.ClientWidth || state.Client.Height != anchor.ClientHeight)
                return CaptureStatus.ClientSizeChanged;
            if (state.ForegroundWindow == 0 || (state.ForegroundWindow != selection.GameWindow &&
                state.ForegroundWindow != selection.ReplyBarWindow)) return CaptureStatus.ExternalForeground;
            if (!new PhysicalRect(0, 0, state.Client.Width, state.Client.Height).Contains(rect))
                return CaptureStatus.InvalidSelection;
            long x = (long)state.Client.X + anchor.X, y = (long)state.Client.Y + anchor.Y;
            if (x > int.MaxValue || y > int.MaxValue) return CaptureStatus.InvalidSelection;
            rect = new((int)x, (int)y, anchor.Width, anchor.Height);
        }
        if (!state.Desktop.Contains(rect) || !OnMonitors(rect, state.Monitors)) return CaptureStatus.InvalidSelection;
        foreach (var window in state.Windows)
        {
            if (!window.Bounds.Intersects(rect)) continue;
            if (window.Handle == selection.ReplyBarWindow) return CaptureStatus.ReplyBarIntersects;
            if (window.Handle == selection.TranslationOverlayWindow)
            {
                occludingProcess = "译文悬浮窗";
                return CaptureStatus.Occluded;
            }
            if (!selection.DemoMode && !window.Transparent)
            {
                occludingProcess = describeOccludingWindow?.Invoke(window.Handle);
                return CaptureStatus.Occluded;
            }
        }
        return CaptureStatus.Captured;
    }

    public static bool OnMonitors(PhysicalRect rect, IReadOnlyList<PhysicalRect>? monitors)
    {
        if (monitors is null || monitors.Any(monitor => monitor.Contains(rect))) return true;

        // In a staggered display layout the bounding desktop can contain unmapped gaps. Within each
        // vertical strip between monitor edges the contributing monitors have constant Y intervals.
        var stripStarts = new SortedSet<long> { rect.X };
        foreach (var monitor in monitors)
        {
            if (monitor.X > rect.X && monitor.X < rect.Right) stripStarts.Add(monitor.X);
            if (monitor.Right > rect.X && monitor.Right < rect.Right) stripStarts.Add(monitor.Right);
        }
        var byTop = monitors.OrderBy(m => m.Y).ToArray();
        foreach (long left in stripStarts)
        {
            long bottom = rect.Y;
            foreach (var monitor in byTop)
                if (monitor.X <= left && left < monitor.Right && monitor.Y <= bottom)
                    bottom = Math.Max(bottom, monitor.Bottom);
            if (bottom < rect.Bottom) return false;
        }
        return true;
    }
}
