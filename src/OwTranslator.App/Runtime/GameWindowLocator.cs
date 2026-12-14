using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using OwTranslator.Core.Models;
using OwTranslator.Ocr.Capture;

namespace OwTranslator.App.Runtime;

public sealed record GameWindowInfo(nint Handle, uint ProcessId, PhysicalRect ClientRect, bool IsMinimized)
{
    public long ProcessStartedAtUtcTicks { get; init; }
    internal (uint Pid, long StartTime) ProcessIdentity => (ProcessId, ProcessStartedAtUtcTicks);
}

public interface IGameWindowLocator
{
    GameWindowInfo? Find();
    GameWindowInfo? Find(Func<GameWindowInfo, bool> accept) =>
        Find() is { } game && accept(game) ? game : null;
    bool HasExited(uint pid, long startTimeUtcTicks) => false;
    ForegroundState GetForegroundState(nint gameHwnd, nint replyBarHwnd);
}

public sealed class GameWindowLocator(TimeProvider? clock = null) : IGameWindowLocator
{
    private readonly TimeProvider clock = clock ?? TimeProvider.System;
    private readonly object sync = new();
    private GameWindowInfo? cached;
    private long? lastSearch;

    public GameWindowInfo? Find() => Find(static _ => true);

    public GameWindowInfo? Find(Func<GameWindowInfo, bool> accept)
    {
        lock (sync)
        {
            if (cached != null)
            {
                cached = ReadClient(cached.Handle, cached.ProcessId, cached.ProcessStartedAtUtcTicks);
                if (cached != null && accept(cached)) return cached;
                cached = null;
                lastSearch = null;
            }
            long now = clock.GetTimestamp();
            if (lastSearch.HasValue && clock.GetElapsedTime(lastSearch.Value, now) < TimeSpan.FromSeconds(1))
                return null;
            lastSearch = now;
            // Process.MainWindowHandle identifies the visible, unowned top-level window.
            // Release every Process wrapper, including when several game processes are present.
            var matches = Process.GetProcessesByName("Overwatch");
            try
            {
                nint foreground = GetForegroundWindow();
                foreach (var process in matches)
                {
                    try
                    {
                        nint window = process.MainWindowHandle;
                        if (window == 0) continue;
                        var candidate = ReadClient(window, (uint)process.Id, ReadStartTime(process));
                        if (candidate == null || !accept(candidate)) continue;
                        cached ??= candidate;
                        if (candidate.Handle == foreground) return cached = candidate;
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                    {
                        // A process can disappear during discovery.
                    }
                }
                return cached;
            }
            finally
            {
                foreach (var process in matches) process.Dispose();
            }
        }
    }

    public bool HasExited(uint pid, long startTimeUtcTicks)
    {
        try
        {
            using var process = Process.GetProcessById(checked((int)pid));
            if (process.HasExited) return true;
            long currentStart = ReadStartTime(process);
            return startTimeUtcTicks != 0 && currentStart != 0 && currentStart != startTimeUtcTicks;
        }
        catch (ArgumentException) { return true; }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException) { return false; }
    }

    public ForegroundState GetForegroundState(nint gameHwnd, nint replyBarHwnd) =>
        ClassifyForeground(GetForegroundWindow(), gameHwnd, replyBarHwnd);

    internal static ForegroundState ClassifyForeground(nint foreground, nint game, nint reply) =>
        foreground == 0 ? ForegroundState.ExternalForeground :
        foreground == reply ? ForegroundState.ReplyBarForeground :
        foreground == game ? ForegroundState.GameForeground : ForegroundState.ExternalForeground;

    private static long ReadStartTime(Process process)
    {
        try { return process.StartTime.ToUniversalTime().Ticks; }
        catch (Win32Exception) { return 0; }
    }

    private static GameWindowInfo? ReadClient(nint hwnd, uint pid, long startTime)
    {
        if (hwnd == 0 || GetWindowThreadProcessId(hwnd, out var actualPid) == 0 || actualPid != pid ||
            !IsWindowVisible(hwnd)) return null;
        if (IsIconic(hwnd)) return new(hwnd, pid, default, true) { ProcessStartedAtUtcTicks = startTime };
        if (!GetClientRect(hwnd, out var rect)) return null;
        int width = rect.Right - rect.Left, height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0) return null;
        Point origin = default;
        if (!ClientToScreen(hwnd, ref origin)) return null;
        return new(hwnd, pid, new(origin.X, origin.Y, width, height), false)
            { ProcessStartedAtUtcTicks = startTime };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd, ref Point point);
}
