using OwTranslator.App.Runtime;
using OwTranslator.Core.Models;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class GlobalHotkeyParserTests
{
    [Theory]
    [InlineData("F6", 0, 0x75)]
    [InlineData(" ctrl + ShIfT + t ", 6, 0x54)]
    [InlineData("Alt+0", 1, 0x30)]
    [InlineData("Win+F24", 8, 0x87)]
    [InlineData("Control+Esc", 2, 0x1b)]
    [InlineData("Ctrl+PageDown", 2, 0x22)]
    public void ParsesCaseInsensitively(string binding, uint modifiers, uint key)
    {
        Assert.True(GlobalHotkeyManager.TryParse(binding, out var parsed, out var reason), reason);
        Assert.Equal(new HotkeyChord(modifiers, key), parsed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Ctrl")]
    [InlineData("Ctrl+Control+F6")]
    [InlineData("Alt++F9")]
    [InlineData("Ctrl+T+Y")]
    [InlineData("T+Ctrl")]
    [InlineData("F0")]
    [InlineData("F25")]
    [InlineData("F12")]
    [InlineData("Ctrl+한")]
    [InlineData("Ｆ６")]
    public void RejectsAmbiguousOrUnavailableBindings(string? binding)
    {
        Assert.False(GlobalHotkeyManager.TryParse(binding, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void ReplyAndRecorderChordsAreReservedBeforeAnyWin32Registration()
    {
        var api = new Registrar();
        using var manager = new GlobalHotkeyManager(5, api);
        IEnumerable<string> reserved = Enumerable.Range(1, 9).Select(n => $"Alt+{n}").Concat(
            ["Ctrl+Tab", "Shift+Tab", "Tab", "Esc", "Escape", "Enter", "Return", "Backspace", "Delete"]);
        foreach (string chord in reserved)
        {
            Assert.False(manager.TryRebind(new(Reply: chord), out string? error));
            Assert.Contains("保留", error);
        }
        Assert.Equal(0, api.RegisterCalls);
    }

    [Fact]
    public void SwapsActionsWithoutReleasingKeysAndIgnoresRetiredMessageIds()
    {
        var api = new Registrar();
        using var manager = new GlobalHotkeyManager((nint)5, api);
        Assert.True(manager.TryRebind(new(), out var error), error);
        int firstId = api.Find("F5");
        Assert.True(manager.TryRebind(new(Reply: "F6", Calibrate: "F5"), out error), error);
        Assert.Equal(4, api.RegisterCalls);
        Assert.True(manager.TryGetAction(firstId, out var action));
        Assert.Equal(HotkeyAction.Calibrate, action);
        Assert.True(manager.TryRebind(new(Reply: "F6", Calibrate: "Ctrl+T"), out error), error);
        Assert.False(manager.TryGetAction(firstId, out _));
        manager.Dispose();
        Assert.Empty(api.Keys);
    }

    [Fact]
    public void AnInitialConflictCanBeRetriedWithTheSameSavedSettings()
    {
        var api = new Registrar { BlockedKey = 0x76 }; // F7
        using var manager = new GlobalHotkeyManager((nint)5, api);
        var settings = new HotkeySettings();
        Assert.False(manager.TryRebind(settings, out _));
        Assert.False(manager.IsFullyBound(settings));
        Assert.Equal(3, api.Keys.Count);
        Assert.Equal("F5", manager.ActiveBinding(HotkeyAction.Reply));
        Assert.Equal("F6", manager.ActiveBinding(HotkeyAction.Calibrate));
        Assert.Null(manager.ActiveBinding(HotkeyAction.Pause));
        Assert.Equal("F8", manager.ActiveBinding(HotkeyAction.ToggleOverlay));
        api.BlockedKey = 0;
        Assert.True(manager.TryRebind(settings, out _));
        Assert.True(manager.IsFullyBound(settings));
        Assert.Equal(4, api.Keys.Count);
    }

    [Fact]
    public void ConflictOrDuplicateRetainsLastUsableBindings()
    {
        var api = new Registrar();
        using var manager = new GlobalHotkeyManager((nint)7, api);
        Assert.True(manager.TryRebind(new(), out _));
        int reply = api.Find("F5");
        api.BlockedKey = 0x42;
        Assert.False(manager.TryRebind(new(Reply: "Alt+A", Calibrate: "Ctrl+B"), out var error));
        Assert.Contains("Ctrl+B", error);
        Assert.Contains("1409", error);
        Assert.True(manager.TryGetAction(reply, out var action));
        Assert.Equal(HotkeyAction.Reply, action);
        Assert.Equal(4, api.Keys.Count);
        Assert.False(manager.TryRebind(new(Reply: "Ctrl+A", Calibrate: "control+a"), out error));
        Assert.False(string.IsNullOrEmpty(error));
        Assert.Equal(4, api.Keys.Count);
    }

    [Fact]
    public void ReleaseFailureRollsBackTheStagedRebind()
    {
        var api = new Registrar();
        using var manager = new GlobalHotkeyManager((nint)9, api);
        Assert.True(manager.TryRebind(new(), out _));
        int reply = api.Find("F5"), calibrate = api.Find("F6");
        api.FailRelease = calibrate;
        Assert.False(manager.TryRebind(new(Reply: "Alt+A", Calibrate: "Ctrl+B"), out var error));
        Assert.Contains("5", error);
        Assert.True(manager.TryGetAction(reply, out var action));
        Assert.Equal(HotkeyAction.Reply, action);
        Assert.True(manager.TryGetAction(calibrate, out action));
        Assert.Equal(HotkeyAction.Calibrate, action);
        Assert.Equal(4, api.Keys.Count);
    }

    [Fact]
    public void PersistedRebindReportsInactiveRegistrationAndRetriesItOnNextSave()
    {
        var api = new Registrar();
        using var manager = new GlobalHotkeyManager((nint)9, api);
        Assert.True(manager.TryRebind(new(), out _));
        int oldReply = api.Find("F5");
        api.FailRelease = oldReply;
        var next = new HotkeySettings(Reply: "Alt+A");
        Assert.True(manager.TryRebind(next, () => true, out var error));
        Assert.Contains("1 个无动作注册", error);
        Assert.Contains("Alt+A", error);
        Assert.Contains(oldReply, api.Keys.Keys);
        Assert.False(manager.TryGetAction(oldReply, out _));
        Assert.False(manager.IsFullyBound(next));
        Assert.True(manager.TryRebind(next, () => true, out error));
        Assert.Null(error);
        Assert.True(manager.IsFullyBound(next));
        Assert.DoesNotContain(oldReply, api.Keys.Keys);
    }

    [Fact]
    public void SecondGuardIsRejectedUntilTheOwnerReleasesTheName()
    {
        string name = @"Local\OWTranslator.Test." + Guid.NewGuid().ToString("N");
        using var first = new SingleInstanceGuard(name);
        Assert.True(first.IsFirstInstance);
        using (var duplicate = new SingleInstanceGuard(name)) Assert.False(duplicate.IsFirstInstance);
        first.Dispose();
        using var replacement = new SingleInstanceGuard(name);
        Assert.True(replacement.IsFirstInstance);
    }

    [Theory]
    [InlineData(0, 0, 0, ForegroundState.ExternalForeground)]
    [InlineData(10, 10, 20, ForegroundState.GameForeground)]
    [InlineData(20, 10, 20, ForegroundState.ReplyBarForeground)]
    [InlineData(30, 10, 20, ForegroundState.ExternalForeground)]
    public void ForegroundRequiresAnActualMatchingHandle(int foreground, int game, int reply, ForegroundState state)
    {
        Assert.Equal(state, GameWindowLocator.ClassifyForeground(foreground, game, reply));
    }

    private sealed class Registrar : IHotkeyRegistrar
    {
        internal readonly Dictionary<int, HotkeyChord> Keys = [];
        internal uint BlockedKey;
        internal int FailRelease;
        internal int RegisterCalls;
        public int Register(nint hwnd, int id, HotkeyChord chord)
        {
            RegisterCalls++;
            if (chord.VirtualKey == BlockedKey || Keys.ContainsValue(chord)) return 1409;
            Keys.Add(id, chord);
            return 0;
        }
        public int Unregister(nint hwnd, int id)
        {
            if (id == FailRelease) { FailRelease = 0; return 5; }
            return Keys.Remove(id) ? 0 : 1419;
        }
        internal int Find(string text)
        {
            Assert.True(GlobalHotkeyManager.TryParse(text, out var chord, out _));
            return Keys.Single(k => k.Value == chord).Key;
        }
    }

    [Theory]
    [InlineData("A")]
    [InlineData("7")]
    [InlineData("Space")]
    public void BareTypingKeysAreRejected(string key)
    {
        Assert.False(GlobalHotkeyManager.TryParse(key, out _, out _));
        Assert.True(GlobalHotkeyManager.TryParse("Ctrl+" + key, out _, out _));
    }
}
