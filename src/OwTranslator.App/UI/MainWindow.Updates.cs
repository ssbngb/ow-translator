using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Windows;
using OwTranslator.App.Updates;
using OwTranslator.Core.Models;

namespace OwTranslator.App.UI;

public partial class MainWindow
{
    private readonly Func<ProxyConfig, CancellationToken, Task<UpdateCheckResult>> checkUpdates;
    private readonly Action<Uri> openReleasePage;
    private readonly CancellationTokenSource updateLifetime = new();
    private bool checkingUpdates, refreshingUpdatePreference;
    private UpdateRelease? latestRelease;
    private string? remindedRelease;

    private void InitializeUpdatesPage()
    {
        CurrentVersionText.Text = $"当前版本 {AppRelease.CurrentVersion} · 发布标签 {AppRelease.CurrentReleaseTag}";
        RefreshUpdatePreference();
    }

    private void RefreshUpdatePreference()
    {
        refreshingUpdatePreference = true;
        try { AutoUpdateCheck.IsChecked = host.Config.CheckUpdatesOnStartup; }
        finally { refreshingUpdatePreference = false; }
    }

    private void AutoUpdateCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (refreshingUpdatePreference || loadingControls || isExiting) return;
        TryApplyConfig(host.Config with { CheckUpdatesOnStartup = AutoUpdateCheck.IsChecked == true }, null);
        RefreshUpdatePreference();
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e) => await CheckForUpdatesAsync();

    internal async Task CheckForUpdatesAsync()
    {
        if (checkingUpdates || isExiting) return;
        checkingUpdates = true;
        CheckUpdatesButton.IsEnabled = false;
        CheckUpdatesButton.Content = "正在检查…";
        UpdateStatusText.Text = "正在查询 GitHub Releases…";
        try
        {
            var result = await checkUpdates(host.Config.Proxy, updateLifetime.Token);
            if (isExiting) return;
            ApplyUpdateResult(result);
        }
        catch (OperationCanceledException) when (updateLifetime.IsCancellationRequested) { }
        catch (OperationCanceledException)
        { if (!isExiting) ApplyUpdateResult(new(UpdateCheckStatus.Failed, Failure: UpdateCheckFailure.Timeout)); }
        catch (Exception error) when (error is HttpRequestException or IOException or ArgumentException or InvalidOperationException)
        { if (!isExiting) ApplyUpdateResult(new(UpdateCheckStatus.Failed, Failure: UpdateCheckFailure.Network)); }
        finally
        {
            checkingUpdates = false;
            if (!isExiting)
            {
                CheckUpdatesButton.IsEnabled = true;
                CheckUpdatesButton.Content = "检查更新";
            }
        }
    }

    private void ApplyUpdateResult(UpdateCheckResult result)
    {
        UpdateLastCheckedText.Text = $"上次检查 {DateTime.Now:yyyy-MM-dd HH:mm:ss}";
        UpdateStatusText.Text = result.Status switch
        {
            UpdateCheckStatus.UpdateAvailable => $"发现新版本 {result.Release?.Tag}",
            UpdateCheckStatus.UpToDate => "当前已是最新版本。",
            UpdateCheckStatus.NoReleases => "尚未找到适合当前更新通道的发布版本。",
            _ => result.Failure switch
            {
                UpdateCheckFailure.RateLimited => "GitHub 访问受限或触发限流，请稍后重试。",
                UpdateCheckFailure.Timeout => "检查更新超时，请检查网络和代理后重试。",
                UpdateCheckFailure.InvalidResponse => "GitHub 返回的发布信息无法识别，请稍后重试。",
                UpdateCheckFailure.InvalidCurrentVersion => "当前版本信息无法识别，请前往 GitHub Releases 查看。",
                UpdateCheckFailure.Http => "GitHub 暂时无法提供发布信息，请稍后重试。",
                _ => "检查更新失败，请检查网络和已保存的代理设置后重试。"
            }
        };
        // A failed refresh must preserve an update that was already discovered.
        if (result.Status == UpdateCheckStatus.Failed) return;
        latestRelease = result.Release;
        UpdateReleaseNotesText.Text = !string.IsNullOrWhiteSpace(latestRelease?.Notes)
            ? latestRelease.Notes : "此版本未提供发布说明，可前往 GitHub Releases 查看。";
        OpenReleaseButton.Content = latestRelease == null ? "前往 GitHub Releases" : "前往 GitHub Release 下载";
        bool available = result.Status == UpdateCheckStatus.UpdateAvailable && latestRelease != null;
        UpdateAvailableBanner.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        if (!available) return;
        UpdateAvailableText.Text = $"发现新版本 {latestRelease!.Tag}，可前往 GitHub Release 下载。";
        if (remindedRelease == latestRelease.Tag) return;
        remindedRelease = latestRelease.Tag;
        if (!IsVisible || WindowState == WindowState.Minimized || !IsActive)
            tray.ShowBalloon("OW Translator 有新版本", $"发现 {latestRelease.Tag}，点击查看更新。", () => QueueUi(OpenUpdatesPage));
    }

    private void ViewUpdate_Click(object sender, RoutedEventArgs e) => OpenUpdatesPage();

    private void OpenUpdatesPage()
    {
        RestoreFromTray();
        NavUpdates.IsChecked = true;
    }

    private void OpenRelease_Click(object sender, RoutedEventArgs e)
    {
        try { openReleasePage(latestRelease?.PageUri ?? GitHubUpdateChecker.ReleasesPage); }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or IOException)
        { ShowFeedback("无法打开默认浏览器，请检查系统的浏览器设置。", isError: true); }
    }
}
