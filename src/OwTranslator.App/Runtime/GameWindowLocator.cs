using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using OwTranslator.Core.Models;
using OwTranslator.Ocr.Capture;

namespace OwTranslator.App.Runtime;

public sealed record GameWindowInfo(nint Handle, uint ProcessId, PhysicalRect ClientRect, bool IsMinimized);

public interface IGameWindowLocator
{
    GameWindowInfo? Find();
    ForegroundState GetForegroundState(nint gameHwnd, nint replyBarHwnd);
}

public sealed class GameWindowLocator(TimeProvider? clock = null) : IGameWindowLocator
{
    private readonly TimeProvider clock = clock ?? TimeProvider.System;
    private readonly object sync = new();
    private GameWindowInfo? cached;
    private long? lastSearch;

    public GameWindowInfo? Find()
    {
        lock (sync)
        {
            if (cached != null)
            {
                cached = ReadClient(cached.Handle, cached.ProcessId);
                if (cached != null) return cached;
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
                        var candidate = ReadClient(process.MainWindowHandle, (uint)process.Id);
                        if (candidate == null) continue;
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

    public ForegroundState GetForegroundState(nint gameHwnd, nint replyBarHwnd) =>
        ClassifyForeground(GetForegroundWindow(), gameHwnd, replyBarHwnd);

    internal static ForegroundState ClassifyForeground(nint foreground, nint game, nint reply) =>
        foreground == 0 ? ForegroundState.ExternalForeground :
        foreground == reply ? ForegroundState.ReplyBarForeground :
        foreground == game ? ForegroundState.GameForeground : ForegroundState.ExternalForeground;

    private static GameWindowInfo? ReadClient(nint hwnd, uint pid)
    {
        if (hwnd == 0 || GetWindowThreadProcessId(hwnd, out var actualPid) == 0 || actualPid != pid ||
            !IsWindowVisible(hwnd)) return null;
        if (IsIconic(hwnd)) return new(hwnd, pid, default, true);
        if (!GetClientRect(hwnd, out var rect)) return null;
        Point origin = default;
        if (!ClientToScreen(hwnd, ref origin)) return null;
        return new(hwnd, pid, new(origin.X, origin.Y, rect.Right - rect.Left, rect.Bottom - rect.Top), false);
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
