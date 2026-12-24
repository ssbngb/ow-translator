using System.ComponentModel;
using OwTranslator.Core.Models;

namespace OwTranslator.Ocr.Capture;

public sealed class BitBltScreenCapturer : IScreenCapturer, IDisposable
{
    private readonly IWindowOcclusionChecker checker;
    private readonly ICaptureDesktop desktop;
    private readonly TimeProvider clock;
    private long displayGeneration;
    private byte[]? unused;
    internal void ReturnUnsubmitted(CaptureFrame frame)
    {
        if (desktop is Win32CaptureDesktop && frame.CaptureGeneration >= 0)
            Interlocked.CompareExchange(ref unused, frame.BgraData, null);
    }

    private void ReturnRaw(byte[] pixels)
    {
        if (desktop is Win32CaptureDesktop)
            Interlocked.CompareExchange(ref unused, pixels, null);
    }

    public BitBltScreenCapturer() : this(new WindowOcclusionChecker(new Win32WindowMonitor(), Win32WindowMonitor.DescribeWindowProcess), new Win32CaptureDesktop()) { }
    public BitBltScreenCapturer(IWindowMonitor monitor, TimeProvider clock)
        : this(new WindowOcclusionChecker(monitor), new Win32CaptureDesktop(), clock) { }
    public BitBltScreenCapturer(IWindowOcclusionChecker checker, ICaptureDesktop desktop, TimeProvider? clock = null)
    {
        this.checker = checker ?? throw new ArgumentNullException(nameof(checker));
        this.desktop = desktop ?? throw new ArgumentNullException(nameof(desktop));
        this.clock = clock ?? TimeProvider.System;
    }

    public long DisplayGeneration => Interlocked.Read(ref displayGeneration);
    public void NotifyDisplayChanged()
    {
        Interlocked.Increment(ref displayGeneration);
        Interlocked.Exchange(ref unused, null);
        if (desktop is Win32CaptureDesktop native) native.InvalidateSurface();
    }

    public ScreenCaptureResult Capture(CaptureSelection selection, long captureGeneration, long timelineEpoch)
    {
        ArgumentNullException.ThrowIfNull(selection);
        var anchor = selection.Anchor;
        if (!CaptureSelection.IsSizeAllowed(anchor.Width, anchor.Height, selection.MaxImageDimension))
            return new(CaptureStatus.InvalidSelection);
        if (selection.DisplayGeneration != DisplayGeneration) return new(CaptureStatus.DisplayChanged);
        try
        {
            var before = checker.Inspect(selection);
            if (before.Status != CaptureStatus.Captured) return new(before.Status, OccludingProcess: before.OccludingProcess);
            var rect = before.Region;
            long generation = DisplayGeneration;
            if (selection.DisplayGeneration != generation) return new(CaptureStatus.DisplayChanged);
            long capturedAt = clock.GetElapsedTime(0, clock.GetTimestamp()).Ticks / TimeSpan.TicksPerMillisecond;
            var pixels = desktop is Win32CaptureDesktop native
                ? native.CopyPixels(rect, Interlocked.Exchange(ref unused, null), generation)
                : desktop.CopyPixels(rect);
            var after = checker.Inspect(selection);
            if (selection.DisplayGeneration != DisplayGeneration)
            {
                ReturnRaw(pixels);
                return new(CaptureStatus.DisplayChanged);
            }
            if (after.Status != CaptureStatus.Captured)
            {
                ReturnRaw(pixels);
                return new(after.Status, OccludingProcess: after.OccludingProcess);
            }
            if (rect != after.Region || before.Desktop != after.Desktop ||
                (!selection.DemoMode && before.ForegroundWindow != after.ForegroundWindow))
            {
                ReturnRaw(pixels);
                return new(CaptureStatus.ChangedDuringCapture);
            }
            return new(CaptureStatus.Captured, new CaptureFrame(rect.Width, rect.Height, rect.Width * 4,
                pixels, capturedAt, captureGeneration, timelineEpoch));
        }
        catch (Win32Exception) { return new(CaptureStatus.DesktopUnavailable); }
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref unused, null);
        if (desktop is IDisposable disposable) disposable.Dispose();
    }
}
