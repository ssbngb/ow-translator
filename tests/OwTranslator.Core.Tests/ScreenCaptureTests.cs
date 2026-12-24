using System.Runtime.InteropServices;
using OwTranslator.Ocr.Capture;
using Xunit;

namespace OwTranslator.Core.Tests;

[Collection("ProcessGdi")]
public class ScreenCaptureTests
{
    private static readonly CaptureSelection Game = new(new(2, 3, 4, 2, 100, 90), 10, 25, 2048, 0,
        ReplyBarWindow: 11, TranslationOverlayWindow: 12);
    private static readonly DesktopCaptureState Clear = new(10, 25, true, false,
        new(-250, 40, 100, 90), new(-800,0,1600,600), []);

    [Fact]
    public void RealSiblingWalkDistinguishesEndOfListFromAWindowDestroyedDuringCopy()
    {
        nint parent = CreateWindowExW(0, "STATIC", null, 0x80000000 /* WS_POPUP */, 0, 0, 1, 1, 0, 0, 0, 0);
        Assert.NotEqual(0, parent);
        try
        {
            nint child = CreateWindowExW(0, "STATIC", null, 0x40000000 /* WS_CHILD */, 0, 0, 1, 1, parent, 0, 0, 0);
            Assert.NotEqual(0, child);
            var desktop = new Desktop(Clear, Clear);
            desktop.BeforeInspect = () =>
            {
                SetLastError(5);
                Assert.Equal(0, Win32WindowMonitor.GetPreviousWindow(child));
            };
            desktop.DuringCopy = () => Assert.True(DestroyWindow(child));
            var result = desktop.CreateCapturer().Capture(Game, 0, 0);
            Assert.Equal(CaptureStatus.ChangedDuringCapture, result.Status);
            Assert.Null(result.Frame);
        }
        finally { DestroyWindow(parent); }
    }

    [DllImport("kernel32", ExactSpelling = true)]
    private static extern void SetLastError(uint code);
    [DllImport("user32", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(uint extendedStyle, string className, string? title, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32")]
    private static extern bool DestroyWindow(nint hwnd);

    [Fact]
    public void ClientRelativeAnchorFollowsGameToANegativeScreenCoordinate()
    {
        var desktop = new Desktop(Clear, Clear);
        var clock = new ManualTimeProvider();
        clock.Advance(TimeSpan.FromMilliseconds(1350));
        var result = desktop.CreateCapturer(clock).Capture(Game, 2, 3);
        var frame = Assert.IsType<OwTranslator.Core.Models.CaptureFrame>(result.Frame);
        Assert.Equal(new PhysicalRect(-248,43,4,2), desktop.Copied);
        Assert.Equal((8,4,2,16,1350L,2L,3L), (frame.BgraData.Length / 4,frame.Width,frame.Height,frame.Stride,
            frame.CapturedAtMs, frame.CaptureGeneration,frame.TimelineEpoch));
        Assert.Equal(255, frame.BgraData[3]);
    }

    [Theory]
    [InlineData("foreground", CaptureStatus.ExternalForeground)]
    [InlineData("pid", CaptureStatus.TargetChanged)]
    [InlineData("identity", CaptureStatus.TargetChanged)]
    [InlineData("minimized", CaptureStatus.GameMinimized)]
    [InlineData("hidden", CaptureStatus.GameHidden)]
    [InlineData("resize", CaptureStatus.ClientSizeChanged)]
    [InlineData("foreign", CaptureStatus.Occluded)]
    [InlineData("overlay", CaptureStatus.Occluded)]
    [InlineData("reply", CaptureStatus.ReplyBarIntersects)]
    [InlineData("offscreen", CaptureStatus.InvalidSelection)]
    public void EachGuardSkipsBeforeCopyAndDiscardsAfterCopy(string change, CaptureStatus expected)
    {
        var covers = new PhysicalRect(-248,43,1,1);
        var changed = change switch
        {
            "foreground" => Clear with { ForegroundWindow = 42 },
            "pid" => Clear with { GameProcessId = 26 },
            "identity" => Clear with { IsOverwatch = false },
            "minimized" => Clear with { GameMinimized = true },
            "hidden" => Clear with { GameVisible = false },
            "resize" => Clear with { Client = new(-250,40,101,90) },
            "foreign" => Clear with { Windows = [new(42,covers,false)] },
            "overlay" => Clear with { Windows = [new(12,covers,true)] },
            "reply" => Clear with { Windows = [new(11,covers,true)] },
            "offscreen" => Clear with { Client = new(-9999,40,100,90) },
            _ => throw new ArgumentException()
        };
        var pre = new Desktop(changed);
        Assert.Equal(expected, pre.CreateCapturer().Capture(Game,0,0).Status);
        Assert.Null(pre.Copied);
        var post = new Desktop(Clear, changed).CreateCapturer().Capture(Game,0,0);
        Assert.Equal(expected, post.Status);
        Assert.Null(post.Frame);
    }

    [Fact]
    public void MovementOrLegalForegroundChangeDuringBlitDiscardsFrame()
    {
        foreach (var after in new[] { Clear with { Client = new(-251,40,100,90) }, Clear with { ForegroundWindow = 11 }})
        {
            var result = new Desktop(Clear,after).CreateCapturer().Capture(Game,0,0);
            Assert.Null(result.Frame);
            Assert.Equal(CaptureStatus.ChangedDuringCapture, result.Status);
        }
    }

    [Fact]
    public void ReplyMayBeForegroundWhenClearAndTouchingOverlayDoesNotIntersect()
    {
        var state = Clear with { ForegroundWindow = 11, Windows =
            [new(11,new(-244,43,2,3),false),new(12,new(-248,45,4,4),true),new(49,new(-248,43,4,2),true)] };
        Assert.NotNull(new Desktop(state,state).CreateCapturer().Capture(Game,0,0).Frame);
    }

    [Theory]
    [InlineData(0x20, false, 0, 0, CaptureStatus.Occluded)]
    [InlineData(0x80020, false, 0, 0, CaptureStatus.Occluded)]
    [InlineData(0x80020, true, 1, 0, CaptureStatus.Occluded)]
    [InlineData(0x80020, true, 2, 1, CaptureStatus.Occluded)]
    [InlineData(0x80020, true, 2, 0, CaptureStatus.Captured)]
    public void ClickThroughWindowsMustHaveProvenZeroOpacityToBeSkipped(int style, bool queried,
        uint flags, byte alpha, CaptureStatus expected)
    {
        var window = CaptureWindow.FromLayerAttributes(42, new(-248,43,4,2), style, queried, flags, alpha);
        var state = Clear with { Windows = [window] };
        Assert.Equal(expected, new Desktop(state,state).CreateCapturer().Capture(Game,0,0).Status);
    }

    [Fact]
    public void DemoSkipsGameChecksButStillBlocksIntersectingReplyBar()
    {
        var demo = Game with { DemoMode = true, Anchor = new(-248,43,4,2,0,0) };
        var state = Clear with { ForegroundWindow = 92, GameProcessId = 0, IsOverwatch = false, GameMinimized = true,
            Windows = [new(42,new(-248,43,4,2),false)] };
        Assert.NotNull(new Desktop(state,state).CreateCapturer().Capture(demo,0,0).Frame);
        var covered = state with { Windows = [new(11,new(-248,43,4,2),true)] };
        Assert.Equal(CaptureStatus.ReplyBarIntersects,
            new Desktop(state,covered).CreateCapturer().Capture(demo,0,0).Status);
    }

    [Fact]
    public void DisplayChangeWhileCopyingInvalidatesFrameAndCalibratedSelection()
    {
        var desktop = new Desktop(Clear,Clear);
        var capture = desktop.CreateCapturer();
        desktop.DuringCopy = capture.NotifyDisplayChanged;
        Assert.Equal(CaptureStatus.DisplayChanged, capture.Capture(Game,0,0).Status);
        Assert.Null(capture.Capture(Game,0,0).Frame);
        Assert.NotEqual(Game.DisplayGeneration, capture.DisplayGeneration);
    }

    [Fact]
    public void MultiMonitorSelectionCanStraddleAdjoiningScreensButCannotIncludeAnUnmappedGap()
    {
        var adjoining = Clear with { Monitors = [new(-800,0,554,600), new(-246,0,1046,600)] };
        var gap = adjoining with { Monitors = [new(-800,0,552,600), new(-246,0,1046,600)] };
        Assert.NotNull(new Desktop(adjoining,adjoining).CreateCapturer().Capture(Game,0,0).Frame);
        Assert.Equal(CaptureStatus.InvalidSelection, new Desktop(adjoining,gap).CreateCapturer().Capture(Game,0,0).Status);
    }

    [Theory]
    [InlineData(2048,2048,2048,true)]
    [InlineData(2049,2048,4096,false)]
    [InlineData(10,1025,1024,false)]
    [InlineData(0,2,2000,false)]
    [InlineData(int.MaxValue,int.MaxValue,int.MaxValue,false)]
    public void CalibrationChecksBackendDimensionsAndSixteenMiB(int w,int h,int limit,bool valid)
    {
        Assert.Equal(valid, CaptureSelection.IsSizeAllowed(w,h,limit));
    }

    [Theory]
    [InlineData(1000, 2048, 8192, true)]
    [InlineData(1000, 2048, 8193, false)]
    [InlineData(1000, 2048, 3999, false)]
    [InlineData(int.MaxValue, 1, int.MaxValue, false)]
    public void CalibrationCountsRowPaddingAndRejectsShortStrides(int width, int height, int stride, bool valid)
    {
        Assert.Equal(valid, CaptureSelection.IsSizeAllowed(width, height, stride, int.MaxValue));
    }

    [Fact]
    public void Win32CaptureDesktopReusesSurfaceAcrossCapturesAndReleasesGdiHandlesOnDispose()
    {
        nint process = GetCurrentProcess();
        uint before = GetGuiResources(process, 0 /* GR_GDIOBJECTS */);
        using (var native = new Win32CaptureDesktop())
        {
            byte[]? buf = null;
            for (int i = 0; i < 60; i++)
            {
                var rect = i < 30 ? new PhysicalRect(0, 0, 16, 16) : new PhysicalRect(0, 0, 24, 12);
                buf = native.CopyPixels(rect, buf, displayGeneration: i < 45 ? 0 : 1);
                Assert.Equal(rect.Width * rect.Height * 4, buf.Length);
            }
            native.InvalidateSurface();
        }
        uint after = GetGuiResources(process, 0 /* GR_GDIOBJECTS */);
        // Allow small unrelated OS noise (+4), but 60 captures must never leak 60+ DC/DIB handles.
        Assert.True(after <= before + 4, $"GDI handle count grew from {before} to {after}.");
    }

    [Fact]
    public void Win32WindowMonitorIgnoresStaleLastErrorForTopmostOrZeroExStyleWindows()
    {
        // Create a real visible zero-exstyle window (GWL_EXSTYLE == 0) so GetWindowLongW returns 0 legitimately.
        nint zeroExStyleWindow = CreateWindowExW(0, "STATIC", null, 0x90000000 /* WS_POPUP | WS_VISIBLE */, 0, 0, 4, 4, 0, 0, 0, 0);
        Assert.NotEqual(0, zeroExStyleWindow);
        try
        {
            nint top = GetTopWindow(0);
            if (top != 0)
            {
                SetLastError(5 /* ERROR_ACCESS_DENIED */);
                Assert.Equal(0, Win32WindowMonitor.GetPreviousWindow(top));
            }

            // Exercise AddVisibleWindow -> GetWindowLong(GWL_EXSTYLE) with a poisoned thread LastError.
            SetLastError(5 /* ERROR_ACCESS_DENIED */);
            var monitor = new Win32WindowMonitor();
            var state = monitor.ReadState(new CaptureSelection(
                new(0, 0, 16, 16, 0, 0), 0, 0, 1024, 0, DemoMode: true,
                ReplyBarWindow: zeroExStyleWindow, TranslationOverlayWindow: 0));
            Assert.True(state.Desktop.Width > 0 && state.Desktop.Height > 0);
            Assert.Contains(state.Windows, w => w.Handle == zeroExStyleWindow);
        }
        finally { DestroyWindow(zeroExStyleWindow); }
    }

    [Fact]
    public void ForeignWindowUsesDwmExtendedFrameBoundsWhileOwnWindowsKeepFullWindowRect()
    {
        var capture = new PhysicalRect(-248, 43, 4, 2);
        var windowRectWithShadow = new PhysicalRect(-246, 40, 100, 90); // 7px invisible left shadow overlaps [-248..-244)
        var visibleFrame = new PhysicalRect(-239, 40, 86, 83);         // actual visible edge starts at -239 (clear!)

        var foreignBounds = Win32WindowMonitor.ResolveWindowBounds(windowRectWithShadow, visibleFrame, useExtendedFrameBounds: true);
        Assert.Equal(visibleFrame, foreignBounds);
        Assert.False(foreignBounds.Intersects(capture));

        var ownBounds = Win32WindowMonitor.ResolveWindowBounds(windowRectWithShadow, visibleFrame, useExtendedFrameBounds: false);
        Assert.Equal(windowRectWithShadow, ownBounds);
        Assert.True(ownBounds.Intersects(capture));

        Assert.Equal(windowRectWithShadow, Win32WindowMonitor.ResolveWindowBounds(windowRectWithShadow, null, useExtendedFrameBounds: true));
        Assert.Equal(windowRectWithShadow, Win32WindowMonitor.ResolveWindowBounds(windowRectWithShadow, new PhysicalRect(0, 0, 0, 10), useExtendedFrameBounds: true));
    }

    [Fact]
    public void RealWindowBoundsAndProcessDescriptionNeverExposeWindowTitle()
    {
        nint hwnd = CreateWindowExW(0, "STATIC", "SECRET_PRIVATE_TITLE",
            0x10CF0000 /* WS_OVERLAPPEDWINDOW | WS_VISIBLE */, 40, 40, 200, 120, 0, 0, 0, 0);
        Assert.NotEqual(0, hwnd);
        try
        {
            Assert.True(Win32WindowMonitor.TryGetWindowBounds(hwnd, useExtendedFrameBounds: false, out var raw));
            Assert.True(Win32WindowMonitor.TryGetWindowBounds(hwnd, useExtendedFrameBounds: true, out var visible));
            Assert.True(visible.Width > 0 && visible.Height > 0);
            Assert.True(visible.Width <= raw.Width && visible.Height <= raw.Height);

            string? description = Win32WindowMonitor.DescribeWindowProcess(hwnd);
            Assert.Equal("本软件窗口", description);
            Assert.DoesNotContain("SECRET_PRIVATE_TITLE", description ?? "");
        }
        finally { DestroyWindow(hwnd); }
    }

    [Fact]
    public void OccludedCaptureReportsProcessNameOnlyOnOcclusionPath()
    {
        int resolverCalls = 0;
        string? Resolve(nint hwnd)
        {
            resolverCalls++;
            return hwnd == 42 ? "Discord.exe" : null;
        }

        var clearDesktop = new Desktop(Clear, Clear);
        var clearCapturer = new BitBltScreenCapturer(new WindowOcclusionChecker(clearDesktop, Resolve), clearDesktop);
        var clearResult = clearCapturer.Capture(Game, 0, 0);
        Assert.Equal(CaptureStatus.Captured, clearResult.Status);
        Assert.Null(clearResult.OccludingProcess);
        Assert.Equal(0, resolverCalls);

        var covers = new PhysicalRect(-248, 43, 1, 1);
        var foreignOccluded = Clear with { Windows = [new(42, covers, false)] };
        var preDesktop = new Desktop(foreignOccluded);
        var preResult = new BitBltScreenCapturer(new WindowOcclusionChecker(preDesktop, Resolve), preDesktop).Capture(Game, 0, 0);
        Assert.Equal(CaptureStatus.Occluded, preResult.Status);
        Assert.Equal("Discord.exe", preResult.OccludingProcess);
        Assert.Equal(1, resolverCalls);

        var postDesktop = new Desktop(Clear, foreignOccluded);
        var postResult = new BitBltScreenCapturer(new WindowOcclusionChecker(postDesktop, Resolve), postDesktop).Capture(Game, 0, 0);
        Assert.Equal(CaptureStatus.Occluded, postResult.Status);
        Assert.Equal("Discord.exe", postResult.OccludingProcess);
        Assert.Equal(2, resolverCalls);

        var overlayOccluded = Clear with { Windows = [new(12, covers, true)] };
        var overlayDesktop = new Desktop(overlayOccluded);
        var overlayResult = new BitBltScreenCapturer(new WindowOcclusionChecker(overlayDesktop, Resolve), overlayDesktop).Capture(Game, 0, 0);
        Assert.Equal(CaptureStatus.Occluded, overlayResult.Status);
        Assert.Equal("译文悬浮窗", overlayResult.OccludingProcess);
        Assert.Equal(2, resolverCalls);
    }

    [DllImport("kernel32.dll")] private static extern nint GetCurrentProcess();
    [DllImport("user32.dll")] private static extern uint GetGuiResources(nint hProcess, uint uiFlags);
    [DllImport("user32.dll")] private static extern nint GetTopWindow(nint hWnd);

    private sealed class Desktop(params DesktopCaptureState[] states) : ICaptureDesktop, IWindowMonitor
    {
        internal BitBltScreenCapturer CreateCapturer(TimeProvider? clock = null) =>
            new(new WindowOcclusionChecker(this), this, clock);
        private int next;
        public PhysicalRect? Copied { get; private set; }
        public Action? DuringCopy { get; set; }
        public Action? BeforeInspect { get; set; }
        public DesktopCaptureState ReadState(CaptureSelection selection)
        {
            BeforeInspect?.Invoke();
            return states[next++];
        }
        public byte[] CopyPixels(PhysicalRect rect)
        {
            Copied = rect;
            DuringCopy?.Invoke();
            return new byte[rect.Width * rect.Height * 4];
        }
    }
}
