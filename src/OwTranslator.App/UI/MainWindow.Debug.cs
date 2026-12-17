using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace OwTranslator.App.UI;

public partial class MainWindow
{
    private readonly DispatcherTimer debugRecordingTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private bool refreshingDebugRecording;

    private void InitializeDebugPage()
    {
        debugRecordingTimer.Tick += (_, _) => RefreshDebugRecording();
        RefreshDebugRecording();
    }

    private void DebugModeCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (refreshingDebugRecording || DebugRecordingStateText == null || isExiting) return;
        host.SetDebugRecording(DebugModeCheck.IsChecked == true);
        RefreshDebugRecording();
    }

    private void RefreshDebugRecording()
    {
        if (isExiting) return;
        var state = host.DebugRecording;
        refreshingDebugRecording = true;
        try { DebugModeCheck.IsChecked = state.Enabled; }
        finally { refreshingDebugRecording = false; }
        DebugRecordingStateText.Text = state.FailureCode != null ? "录制失败，已停止"
            : state.Waiting ? "已开启，等待有效游戏画面"
            : state.Enabled ? $"正在录制 · {TimeSpan.FromMilliseconds(state.ElapsedMs):hh\\:mm\\:ss}"
            : state.Saving ? "已停止，正在保存录制文件…"
            : state.Started ? "调试模式已关闭 · 录制保存完成" : "调试模式已关闭";
        DebugRecordingDetailsText.Text = state.Started
            ? $"已录制 {state.ElapsedMs / 1000} 秒 · PNG {state.Images} 张 · 图片合计 {state.Bytes / 1048576d:F1} MiB"
            : "在游戏模式下采集，不录制演示画面。";
        var warnings = new List<string>();
        if (state.FailureCode != null) warnings.Add($"文件写入失败（{state.FailureCode}），请检查目录权限和剩余磁盘空间后重新开启。现有文件可能不完整。");
        if (state.ImageLimit) warnings.Add("图片已达到上限，JSONL 日志继续记录。");
        if (state.ImageErrors > 0) warnings.Add($"{state.ImageErrors} 张图片保存失败。");
        if (state.SkippedImages > 0) warnings.Add($"{state.SkippedImages} 张图片因写入繁忙被跳过。");
        if (state.Dropped > 0) warnings.Add($"{state.Dropped} 条日志因队列已满被丢弃，离线回放可能不完整。");
        DebugRecordingWarningText.Text = string.Join("\n", warnings);
        DebugRecordingWarningText.Visibility = warnings.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        DebugRecordingPathText.Text = state.Directory;
        if (state.Enabled || state.Saving) debugRecordingTimer.Start();
        else debugRecordingTimer.Stop();
    }

    private void DebugOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string directory = host.DebugRecording.Directory;
            if (!Directory.Exists(directory)) directory = host.DiagnosticsDirectory;
            Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            ShowFeedback("无法打开录制目录，请检查目录权限和磁盘状态。", isError: true);
        }
    }
}
