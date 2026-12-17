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

    private bool exportingFeedback;
    private void InitializeDebugPage()
    {
        debugRecordingTimer.Tick += (_, _) => RefreshDebugRecording();
        PageDebug.IsVisibleChanged += (_, _) => RefreshDebugRecording();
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

    private void RefreshDebugRecording()
    {
        if (isExiting) return;
        var state = host.DebugRecording;
        var basic = host.FeedbackStatus;
        bool legacy = host.LegacyRecording;
        refreshingDebugRecording = true;
        try
        {
            BasicLogCheck.IsChecked = host.BasicEnabled;
            DebugModeCheck.IsChecked = state.Enabled;
            ScreenshotCheck.IsChecked = host.ScreenshotsEnabled;
            ScreenshotCheck.IsEnabled = !legacy && (state.Enabled || host.ScreenshotsEnabled);
        }
        finally { refreshingDebugRecording = false; }
        static string Usage(OwTranslator.Core.Pipeline.FieldRecording.Snapshot log) =>
            $"{TimeSpan.FromMilliseconds(log.ElapsedMs):hh\\:mm\\:ss} · {log.Bytes / 1024d:F1} KiB";
        BasicLogStateText.Text = (basic.Enabled ? "记录中" : !host.BasicEnabled ? "已关闭" :
            state.Enabled ? "详细诊断期间暂停" : "等待游戏监控") + (basic.Started ? $" · {Usage(basic)}" : "");
        DebugRecordingStateText.Text = state.Waiting ? "已开启，等待有效游戏画面"
            : state.Enabled ? "正在记录详细日志"
            : state.Saving ? "正在整理日志…" : state.Started ? "详细诊断已关闭，保留上次记录" : "详细诊断已关闭";
        DebugRecordingDetailsText.Text = state.Started ? $"{Usage(state)} · 截图 {state.Images} 张" : "默认关闭，仅本次运行有效。";
        var warnings = new List<string>();
        if (legacy) warnings.Add("已通过环境变量指定传统录制，日志和截图直接写入录制文件夹。");
        foreach (var log in new[] { basic, state })
        {
            string name = log == basic ? "基础日志" : "详细日志";
            if (log.FailureCode != null) warnings.Add($"{name}异常（{log.FailureCode}），记录可能不完整。");
            if (log.ImageLimit) warnings.Add($"{name}已达到时间或容量上限。");
            if (log.ImageErrors + log.SkippedImages > 0) warnings.Add($"跳过或无法保存的截图共 {log.ImageErrors + log.SkippedImages} 张。");
            if (log.Dropped > 0) warnings.Add($"{name}丢失 {log.Dropped} 条事件，回放可能不完整。");
        }
        DebugRecordingWarningText.Text = string.Join("\n", warnings);
        DebugRecordingWarningText.Visibility = warnings.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        DebugRecordingPathText.Text = host.DiagnosticsDirectory;
        BasicExportButton.IsEnabled = basic.Started && !exportingFeedback;
        DetailExportButton.IsEnabled = !legacy && state.Started && !exportingFeedback;
        ClearFeedbackButton.IsEnabled = !exportingFeedback && (basic.Started || state.Started || state.Waiting);
        if (PageDebug.IsVisible) debugRecordingTimer.Start();
        else debugRecordingTimer.Stop();
    }

    private async void ExportFeedback_Click(object sender, RoutedEventArgs e)
    {
        if (exportingFeedback || isExiting) return;
        exportingFeedback = true;
        RefreshDebugRecording();
        try
        {
            string path = await host.ExportFeedbackAsync(sender == DetailExportButton);
            if (!isExiting) ShowFeedback($"已导出 {Path.GetFileName(path)}，请打开反馈文件夹检查后分享。");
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
        ShowFeedback("已清空日志缓存并关闭详细诊断。已导出的文件仍保留。");
    }

    private void DebugOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string directory = host.DiagnosticsDirectory;
            Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            ShowFeedback("无法打开反馈文件夹，请检查目录权限和磁盘状态。", isError: true);
        }
    }
}
