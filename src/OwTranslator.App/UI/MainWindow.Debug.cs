using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using OwTranslator.Core.Pipeline;

namespace OwTranslator.App.UI;

public partial class MainWindow
{
    private const int DiagnosticMarkerHotkeyId = 0x2F01;
    private const uint ModControlAltNoRepeat = 0x0002 | 0x0001 | 0x4000;
    private const uint VkF9 = 0x78;

    private readonly DispatcherTimer debugRecordingTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private bool refreshingDebugRecording;
    private bool exportingFeedback;
    private bool markerHotkeyRegistered;
    private bool markerHotkeyConflict;

    private void InitializeDebugPage()
    {
        debugRecordingTimer.Tick += (_, _) => RefreshDebugRecording();
        PageDebug.IsVisibleChanged += (_, _) => RefreshDebugRecording();
        RefreshDebugRecording();
    }

    internal void RefreshDebugRecordingForTest() => RefreshDebugRecording();

    private void DetailedOptions_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (refreshingDebugRecording || DebugRecordingStateText == null || DetailedCapacityCombo == null ||
            ScreenshotModeCombo == null || isExiting) return;
        long capacityMiB = DetailedCapacityCombo.SelectedItem is ComboBoxItem capItem &&
            long.TryParse(capItem.Tag?.ToString(), out long parsed) ? parsed : 128;
        var mode = ScreenshotModeCombo.SelectedItem is ComboBoxItem modeItem &&
            string.Equals(modeItem.Tag?.ToString(), "Periodic500ms", StringComparison.Ordinal)
            ? ScreenshotCaptureMode.Periodic500ms
            : ScreenshotCaptureMode.SmartKeyframe;
        host.SetDetailedOptions(capacityMiB * 1024L * 1024L, mode);
        RefreshDebugRecording();
    }

    private void DebugModeCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (refreshingDebugRecording || DebugRecordingStateText == null || isExiting) return;
        if (sender == BasicLogCheck) host.SetBasicLogging(BasicLogCheck.IsChecked == true);
        else if (sender == ScreenshotCheck) host.SetFeedbackScreenshots(ScreenshotCheck.IsChecked == true);
        else host.SetDebugRecording(DebugModeCheck.IsChecked == true);
        RefreshDebugRecording();
    }

    private void MarkMoment_Click(object sender, RoutedEventArgs e)
    {
        if (isExiting) return;
        if (host.MarkDiagnosticMoment("界面手动标记"))
        {
            RefreshDebugRecording();
            ShowFeedback("已标记当前问题时刻并保存最近有效游戏画面（已写入 summary.txt）。");
        }
        else
        {
            ShowFeedback("当前尚未进入详细录制状态，请先开启详细诊断并开始监控。", isError: true);
        }
    }

    internal void HandleMarkerHotkey()
    {
        if (isExiting) return;
        if (host.MarkDiagnosticMoment("游戏内热键标记"))
            RefreshDebugRecording();
    }

    private void SyncMarkerHotkey(bool shouldRegister)
    {
        if (isExiting || hwndSource == null || hwndSource.Handle == 0)
        {
            UnregisterMarkerHotkey();
            return;
        }
        if (shouldRegister)
        {
            if (markerHotkeyRegistered) return;
            markerHotkeyRegistered = RegisterDiagnosticHotKey(hwndSource.Handle, DiagnosticMarkerHotkeyId, ModControlAltNoRepeat, VkF9);
            markerHotkeyConflict = !markerHotkeyRegistered;
        }
        else
        {
            UnregisterMarkerHotkey();
            markerHotkeyConflict = false;
        }
    }

    private void UnregisterMarkerHotkey()
    {
        if (!markerHotkeyRegistered) return;
        if (hwndSource != null && hwndSource.Handle != 0)
            UnregisterDiagnosticHotKey(hwndSource.Handle, DiagnosticMarkerHotkeyId);
        markerHotkeyRegistered = false;
    }

    private static string FormatBytes(long bytes) =>
        bytes >= 1024L * 1024L ? $"{bytes / 1048576d:F1} MiB" : $"{bytes / 1024d:F1} KiB";

    private void RefreshDebugRecording()
    {
        if (isExiting) return;
        var state = host.DebugRecording;
        var basic = host.FeedbackStatus;
        bool legacy = host.LegacyRecording;
        SyncMarkerHotkey(!legacy && state.Enabled);

        refreshingDebugRecording = true;
        try
        {
            BasicLogCheck.IsChecked = host.BasicEnabled;
            DebugModeCheck.IsChecked = state.Enabled;
            ScreenshotCheck.IsChecked = host.ScreenshotsEnabled;
            ScreenshotCheck.IsEnabled = !legacy && (state.Enabled || host.ScreenshotsEnabled);
            DetailedCapacityCombo.IsEnabled = !legacy && !state.Enabled;
            ScreenshotModeCombo.IsEnabled = !legacy;
            SelectComboByTag(DetailedCapacityCombo, (host.DetailedCapacityBytes / (1024L * 1024L)).ToString());
            SelectComboByTag(ScreenshotModeCombo, host.DetailedScreenshotMode.ToString());
        }
        finally { refreshingDebugRecording = false; }

        BasicLogStateText.Text = (basic.Enabled ? "记录中" : !host.BasicEnabled ? "已关闭" :
            state.Enabled ? "详细诊断期间暂停" : "等待游戏监控")
            + (basic.Started ? $" · {TimeSpan.FromMilliseconds(basic.ElapsedMs):hh\\:mm\\:ss} · {FormatBytes(basic.Bytes)}" : "");

        DebugRecordingStateText.Text = state.Waiting ? "已开启，等待有效游戏或演示画面"
            : state.Enabled ? "正在记录详细日志（手动停止前保持录制）"
            : state.Saving ? "正在整理日志…" : state.Started ? "详细诊断已停止，保留本次临时记录" : "详细诊断已关闭";

        long capBytes = state.CapacityBytes > 0 ? state.CapacityBytes : host.DetailedCapacityBytes;
        DebugRecordingDetailsText.Text = state.Started
            ? $"{TimeSpan.FromMilliseconds(state.ElapsedMs):hh\\:mm\\:ss} · {FormatBytes(state.Bytes)} / {FormatBytes(capBytes)} · 截图 {state.Images} 张 · 标记 {state.Markers} 处"
            : $"默认关闭，仅本次运行有效；容量上限 {FormatBytes(capBytes)}。";

        if (markerHotkeyConflict && state.Enabled)
        {
            MarkerHotkeyHintText.Text = "提示：游戏内热键 Ctrl+Alt+F9 已被其他程序占用，切出后点击「标记此刻」仍会自动附带切出前的最新游戏画面。";
            MarkerHotkeyHintText.Visibility = Visibility.Visible;
        }
        else
        {
            MarkerHotkeyHintText.Visibility = Visibility.Collapsed;
        }

        var warnings = new List<string>();
        if (legacy) warnings.Add("已通过环境变量指定传统录制，日志和截图直接写入录制文件夹。");
        foreach (var log in new[] { basic, state })
        {
            string name = log == basic ? "基础日志" : "详细日志";
            if (log.FailureCode != null) warnings.Add($"{name}异常（{log.FailureCode}），记录可能不完整。");
            if (log.EventsTrimmed) warnings.Add($"{name}已按 2 小时/容量窗口滚动移除较早事件。");
            if (log.ImagesCapped) warnings.Add($"{name}截图已达容量上限，正滚动覆盖较早的未标记截图（手动标记原图会优先保留）。");
            if (log.ImageErrors + log.SkippedImages > 0) warnings.Add($"跳过或无法保存的截图共 {log.ImageErrors + log.SkippedImages} 张。");
            if (log.Dropped > 0) warnings.Add($"{name}丢失 {log.Dropped} 条事件，回放可能不完整。");
        }
        DebugRecordingWarningText.Text = string.Join("\n", warnings);
        DebugRecordingWarningText.Visibility = warnings.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        DebugRecordingPathText.Text = host.DiagnosticsDirectory;
        BasicExportButton.IsEnabled = basic.Started && !exportingFeedback;
        DetailExportButton.IsEnabled = !legacy && state.Started && !exportingFeedback;
        MarkMomentButton.IsEnabled = !legacy && state.Enabled && state.Started && !exportingFeedback;
        ClearFeedbackButton.IsEnabled = !exportingFeedback && (basic.Started || state.Started || state.Waiting);
        if (PageDebug.IsVisible) debugRecordingTimer.Start();
        else debugRecordingTimer.Stop();
    }

    private static void SelectComboByTag(ComboBox combo, string tag)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item && string.Equals(item.Tag?.ToString(), tag, StringComparison.Ordinal))
            {
                if (combo.SelectedIndex != i) combo.SelectedIndex = i;
                return;
            }
        }
    }

    private async void ExportFeedback_Click(object sender, RoutedEventArgs e)
    {
        if (exportingFeedback || isExiting) return;
        exportingFeedback = true;
        RefreshDebugRecording();
        try
        {
            string path = await host.ExportFeedbackAsync(sender == DetailExportButton);
            if (!isExiting) ShowFeedback($"已导出 {Path.GetFileName(path)}，点击「打开反馈文件夹」可直接定位该文件。");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (!isExiting) ShowFeedback("未能导出。请确认已有日志、文件夹可写且磁盘空间充足。缓存仍可重试导出。", isError: true);
        }
        finally { exportingFeedback = false; RefreshDebugRecording(); }
    }

    private void ClearFeedback_Click(object sender, RoutedEventArgs e)
    {
        host.ClearFeedback();
        RefreshDebugRecording();
        ShowFeedback("已清空日志缓存并清理未导出的临时录制。已导出的 ZIP 仍保留。");
    }

    private void DebugOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string directory = host.DiagnosticsDirectory;
            Directory.CreateDirectory(directory);
            string? latestZip = host.LastExportedFeedbackPath;
            if (!string.IsNullOrWhiteSpace(latestZip) && File.Exists(latestZip))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{latestZip}\"") { UseShellExecute = false });
                return;
            }
            Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            ShowFeedback("无法打开反馈文件夹，请检查目录权限和磁盘状态。", isError: true);
        }
    }

    [DllImport("user32.dll", EntryPoint = "RegisterHotKey", SetLastError = true)]
    private static extern bool RegisterDiagnosticHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", EntryPoint = "UnregisterHotKey", SetLastError = true)]
    private static extern bool UnregisterDiagnosticHotKey(nint hWnd, int id);
}
