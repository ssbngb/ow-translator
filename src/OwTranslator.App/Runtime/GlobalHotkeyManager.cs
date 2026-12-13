using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OwTranslator.Core.Models;

[assembly: InternalsVisibleTo("OwTranslator.Core.Tests")]

namespace OwTranslator.App.Runtime;

public enum HotkeyAction { Reply, Calibrate, Pause, ToggleOverlay }
public readonly record struct HotkeyChord(uint Modifiers, uint VirtualKey);

internal interface IHotkeyRegistrar
{
    int Register(nint hwnd, int id, HotkeyChord chord);
    int Unregister(nint hwnd, int id);
}

/// <summary>Bind, rebind and dispose on the thread that owns the HWND. Handle WM_HOTKEY via TryGetAction.</summary>
public sealed class GlobalHotkeyManager : IDisposable
{
    public const int WmHotkey = 0x0312;
    private const uint Alt = 1, Control = 2, Shift = 4, Win = 8;

    private readonly nint hwnd;
    private readonly IHotkeyRegistrar registrar;
    private readonly int ownerThread = Environment.CurrentManagedThreadId;
    private readonly HashSet<HotkeyChord> registered = [];
    private Dictionary<int, HotkeyAction> actions = [];
    private HotkeySettings? boundSettings;
    private bool disposed;

    public GlobalHotkeyManager(nint hwnd) : this(hwnd, new Win32Registrar()) { }

    internal GlobalHotkeyManager(nint hwnd, IHotkeyRegistrar registrar)
    {
        if (hwnd == 0) throw new ArgumentException("A message-receiving window handle is required.", nameof(hwnd));
        this.hwnd = hwnd;
        this.registrar = registrar;
    }

    public static bool TryParse(string? text, out HotkeyChord chord, out string? error)
    {
        chord = default;
        string[] parts = (text ?? "").Split('+', StringSplitOptions.TrimEntries);
        uint modifiers = 0;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            uint flag = parts[i].ToUpperInvariant() switch
            {
                "ALT" => Alt, "CTRL" or "CONTROL" => Control, "SHIFT" => Shift, "WIN" => Win, _ => 0
            };
            if (flag == 0 || (modifiers & flag) != 0)
            {
                error = "快捷键修饰键无效或重复。";
                return false;
            }
            modifiers |= flag;
        }
        uint key = ParseVirtualKey(parts[^1]);
        if (key is 0 or 0x7b)
        {
            error = key == 0x7b ? "F12 由 Windows 保留。" : "不支持此快捷键。";
            return false;
        }
        if (modifiers == 0 && (key is 0x20 or >= '0' and <= '9' or >= 'A' and <= 'Z'))
        {
            error = "单独使用字母、数字或空格会占用聊天输入，请添加修饰键。";
            return false;
        }
        if ((modifiers == Alt && key is >= '1' and <= '9') ||
            (modifiers is Control or Shift && key == 0x09) ||
            (modifiers == 0 && key is 0x08 or 0x09 or 0x0d or 0x1b or 0x2e))
        {
            error = "该按键组合由回话条或快捷键录入器保留。";
            return false;
        }
        chord = new(modifiers, key);
        error = null;
        return true;
    }

    private static uint ParseVirtualKey(string name)
    {
        if (name.Any(c => c > 127)) return 0;
        string key = name.ToUpperInvariant();
        if (key.Length == 1 && char.IsAsciiLetterOrDigit(key[0])) return key[0];
        if (key.Length >= 2 && key[0] == 'F' && key[1] != '0' && uint.TryParse(key.AsSpan(1),
            NumberStyles.None, CultureInfo.InvariantCulture, out uint number) && number is >= 1 and <= 24)
            return 0x70 + number - 1;
        return key switch
        {
            "ESC" or "ESCAPE" => 0x1b, "TAB" => 0x09, "ENTER" or "RETURN" => 0x0d,
            "SPACE" => 0x20, "PAGEUP" => 0x21, "PAGEDOWN" => 0x22, "END" => 0x23,
            "HOME" => 0x24, "LEFT" => 0x25, "UP" => 0x26, "RIGHT" => 0x27, "DOWN" => 0x28,
            "INSERT" => 0x2d, "DELETE" => 0x2e, "BACKSPACE" => 0x08, _ => 0
        };
    }

    // The ID belongs to the chord, so swapping actions needs no unregister/register gap.
    private static int Id(HotkeyChord chord) => 0x2000 + (int)((chord.Modifiers << 8) | chord.VirtualKey);

    internal static string FormatChord(HotkeyChord chord)
    {
        string key = chord.VirtualKey switch
        {
            >= 0x70 and <= 0x87 => $"F{chord.VirtualKey - 0x70 + 1}",
            >= 'A' and <= 'Z' or >= '0' and <= '9' => ((char)chord.VirtualKey).ToString(),
            0x1b => "Esc", 0x09 => "Tab", 0x0d => "Enter", 0x20 => "Space", 0x21 => "PageUp",
            0x22 => "PageDown", 0x23 => "End", 0x24 => "Home", 0x25 => "Left", 0x26 => "Up",
            0x27 => "Right", 0x28 => "Down", 0x2d => "Insert", 0x2e => "Delete", 0x08 => "Backspace",
            _ => ""
        };
        if (key.Length == 0) return key;
        string prefix = ((chord.Modifiers & Control) != 0 ? "Ctrl+" : "") +
            ((chord.Modifiers & Alt) != 0 ? "Alt+" : "") + ((chord.Modifiers & Shift) != 0 ? "Shift+" : "") +
            ((chord.Modifiers & Win) != 0 ? "Win+" : "");
        return prefix + key;
    }

    internal string? ActiveBinding(HotkeyAction action)
    {
        CheckThread();
        foreach (var chord in registered)
            if (actions.TryGetValue(Id(chord), out var active) && active == action) return FormatChord(chord);
        return null;
    }

    public bool IsFullyBound(HotkeySettings settings)
    {
        CheckThread();
        return !disposed && boundSettings == settings && registered.Count == actions.Count;
    }

    public bool TryRebind(HotkeySettings settings, out string? error)
        => TryRebind(settings, null, out error);

    internal bool TryRebind(HotkeySettings settings, Func<bool>? persist, out string? error)
    {
        CheckThread();
        ObjectDisposedException.ThrowIf(disposed, this);
        var requested = new Dictionary<HotkeyChord, (HotkeyAction Action, string Text)>();
        (HotkeyAction Action, string Text)[] bindings = [
            (HotkeyAction.Reply, settings.Reply), (HotkeyAction.Calibrate, settings.Calibrate),
            (HotkeyAction.Pause, settings.Pause), (HotkeyAction.ToggleOverlay, settings.ToggleOverlay)];
        foreach (var binding in bindings)
        {
            if (!TryParse(binding.Text, out var chord, out error)) return false;
            if (!requested.TryAdd(chord, binding))
            {
                error = $"快捷键「{binding.Text}」重复，请为每项操作选择不同的组合。";
                return false;
            }
        }

        // At startup each action can stand alone. Edits still replace the saved set atomically.
        bool initialBinding = actions.Count == 0 && persist == null;
        var conflicts = new List<string>();
        var added = new List<HotkeyChord>();
        foreach (var (chord, binding) in requested)
        {
            if (registered.Contains(chord)) continue;
            int code = registrar.Register(hwnd, Id(chord), chord);
            if (code != 0)
            {
                error = $"无法注册快捷键「{binding.Text}」，可能已被 Windows 或其他应用占用（错误 {code}）。";
                if (initialBinding)
                {
                    conflicts.Add(error);
                    continue;
                }
                foreach (var staged in added) Release(staged);
                error += DescribeBindings();
                return false;
            }
            registered.Add(chord);
            added.Add(chord);
        }

        if (conflicts.Count != 0)
        {
            foreach (var chord in added) actions[Id(chord)] = requested[chord].Action;
            error = string.Concat(conflicts) + DescribeBindings();
            return false;
        }

        if (persist != null && !persist())
        {
            foreach (var staged in added) Release(staged);
            error = "配置写入失败。" + DescribeBindings();
            return false;
        }

        var released = new List<HotkeyChord>();
        bool retirementFailed = false;
        foreach (var retired in registered.Except(requested.Keys).ToArray())
        {
            int code = Release(retired);
            if (code == 0)
            {
                released.Add(retired);
                continue;
            }
            if (persist != null)
            {
                retirementFailed = true;
                continue;
            }
            error = $"无法释放原快捷键（错误 {code}）。";
            foreach (var staged in added) Release(staged);
            foreach (var previous in released)
            {
                int id = Id(previous);
                int restore = registrar.Register(hwnd, id, previous);
                if (restore == 0) registered.Add(previous);
                else
                {
                    actions.Remove(id);
                    boundSettings = null;
                    error += $" 无法恢复快捷键「{FormatChord(previous)}」（错误 {restore}）。";
                }
            }
            error += DescribeBindings();
            return false;
        }
        actions = requested.ToDictionary(pair => Id(pair.Key), pair => pair.Value.Action);
        boundSettings = settings;
        error = retirementFailed ? DescribeBindings() : null;
        return true;
    }

    private string DescribeBindings()
    {
        int pendingRelease = registered.Count(chord => !actions.ContainsKey(Id(chord)));
        string active = boundSettings is { } settings
            ? $"当前生效：{settings.Reply} · {settings.Calibrate} · {settings.Pause} · {settings.ToggleOverlay}。"
            : actions.Count == 0 ? "当前没有生效的热键。" : $"当前有 {actions.Count} 个热键生效。";
        return pendingRelease == 0 ? active :
            $"{active}Windows 尚未释放 {pendingRelease} 个无动作注册，下次保存时重试。";
    }

    public bool TryGetAction(nint wParam, out HotkeyAction action)
    {
        CheckThread();
        action = default;
        long id = wParam;
        return !disposed && id is >= 0 and <= 0xbfff && actions.TryGetValue((int)id, out action);
    }

    private int Release(HotkeyChord chord)
    {
        int code = registrar.Unregister(hwnd, Id(chord));
        if (code is 0 or 1419) { registered.Remove(chord); return 0; } // Already unregistered.
        return code;
    }

    private void CheckThread()
    {
        if (Environment.CurrentManagedThreadId != ownerThread)
            throw new InvalidOperationException("Global hotkeys must be changed and dispatched on the HWND owner thread.");
    }

    public void Dispose()
    {
        CheckThread();
        if (disposed) return;
        actions.Clear();
        foreach (var chord in registered.ToArray()) Release(chord);
        disposed = true;
    }

    private sealed class Win32Registrar : IHotkeyRegistrar
    {
        public int Register(nint hwnd, int id, HotkeyChord chord) =>
            RegisterHotKey(hwnd, id, chord.Modifiers | 0x4000 /* MOD_NOREPEAT */, chord.VirtualKey)
                ? 0 : LastError();
        public int Unregister(nint hwnd, int id) => UnregisterHotKey(hwnd, id) ? 0 : LastError();
        private static int LastError()
        {
            int error = Marshal.GetLastPInvokeError();
            return error != 0 ? error : 31;
        }
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint vk);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool UnregisterHotKey(nint hwnd, int id);
    }
}
