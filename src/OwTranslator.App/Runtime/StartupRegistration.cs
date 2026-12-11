using Microsoft.Win32;
using OwTranslator.Core.Models;

namespace OwTranslator.App.Runtime;

internal static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Entry = "OWTranslator";

    internal static string Command(string path, bool minimized)
    {
        string command = $"\"{path}\"" + (minimized ? " --minimized" : "");
        if (!System.IO.Path.IsPathFullyQualified(path) || path.Contains('"') || path.Any(char.IsControl) || command.Length > 260)
            throw new ArgumentException("登录启动命令无效或超过 260 字符。");
        return command;
    }

    internal static Action Apply(bool enabled, bool minimized) =>
        Apply(Registry.CurrentUser, RunKey, enabled ? Command(Environment.ProcessPath ?? "", minimized) : null);

    internal static void Reconcile(AppConfig config, Func<bool, bool, Action> apply)
    {
        if (config.HasAcceptedPrivacyNotice) _ = apply(config.LaunchAtStartup, config.StartMinimizedToTray);
    }

    private static (object? Value, RegistryValueKind Kind) Read(RegistryKey key)
    {
        object? value = key.GetValue(Entry, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        return (value, value == null ? RegistryValueKind.None : key.GetValueKind(Entry));
    }

    internal static Action Apply(RegistryKey root, string subkey, string? command)
    {
        using var key = command == null ? root.OpenSubKey(subkey, writable: true) : root.CreateSubKey(subkey);
        if (key == null) return () => { };
        var (previous, kind) = Read(key);
        var writtenKind = command == null ? RegistryValueKind.None : RegistryValueKind.String;
        if (Equals(previous, command) && kind == writtenKind) return () => { };
        if (command == null) key.DeleteValue(Entry, throwOnMissingValue: false);
        else key.SetValue(Entry, command, RegistryValueKind.String);
        return () =>
        {
            using var restore = root.OpenSubKey(subkey, writable: true);
            if (restore == null) return;
            var (current, currentKind) = Read(restore);
            if (!Equals(current, command) || currentKind != writtenKind) return;
            if (previous == null) restore.DeleteValue(Entry, throwOnMissingValue: false);
            else restore.SetValue(Entry, previous, kind);
        };
    }
}
