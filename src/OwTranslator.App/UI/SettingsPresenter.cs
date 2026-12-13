using System.Globalization;
using System.Windows;
using System.Windows.Threading;
using OwTranslator.Core.Models;
using OwTranslator.App.Runtime;

namespace OwTranslator.App.UI;

[Flags]
internal enum Section { Dashboard = 1, Translation = 2, Network = 4, Appearance = 8, Ocr = 16, Theme = 32, All = 63 }

internal sealed class SettingsPresenter(MainWindow view, AppRuntimeHost host)
{
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private EventHandler? pending;
    private long revision;
    internal bool Loading { get; set; }

    internal void Schedule(Action commit)
    {
        Cancel();
        long version = revision;
        pending = (sender, args) =>
        {
            if (version != revision) return;
            Cancel();
            commit();
        };
        timer.Tick += pending;
        timer.Start();
    }

    internal void Cancel()
    {
        revision++;
        timer.Stop();
        if (pending != null) timer.Tick -= pending;
        pending = null;
    }

    internal void Flush() => pending?.Invoke(timer, EventArgs.Empty);

    internal void LoadConfigIntoControls(AppConfig cfg, Section sections = Section.All)
    {
        bool previous = Loading;
        Loading = true;
        try
        {
            if (sections.HasFlag(Section.Dashboard) || sections.HasFlag(Section.Appearance))
            {
                view.DashPosAboveRadio.IsChecked = cfg.OverlayPosition == OverlayPosition.Above;
                view.DashPosBelowRadio.IsChecked = cfg.OverlayPosition == OverlayPosition.Below;
                view.DashPosRightRadio.IsChecked = cfg.OverlayPosition == OverlayPosition.Right;
                view.DashPosLeftRadio.IsChecked = cfg.OverlayPosition == OverlayPosition.Left;
                view.SetPosAboveRadio.IsChecked = cfg.OverlayPosition == OverlayPosition.Above;
                view.SetPosBelowRadio.IsChecked = cfg.OverlayPosition == OverlayPosition.Below;
                view.SetPosRightRadio.IsChecked = cfg.OverlayPosition == OverlayPosition.Right;
                view.SetPosLeftRadio.IsChecked = cfg.OverlayPosition == OverlayPosition.Left;
            }
            if (sections.HasFlag(Section.Appearance))
            {
                view.ShowOriginalCheck.IsChecked = cfg.ShowOriginalInOverlay;
            }

            if (sections.HasFlag(Section.Dashboard))
            {
                view.DashGameModeRadio.IsChecked = !cfg.DemoMode;
                view.DashDemoModeRadio.IsChecked = cfg.DemoMode;
            }

            if (sections.HasFlag(Section.Theme))
            {
                view.ThemeDarkRadio.IsChecked = cfg.Theme == AppTheme.Dark;
                view.ThemeLightRadio.IsChecked = cfg.Theme == AppTheme.Light;
            }

            if (sections.HasFlag(Section.Translation))
            {
                view.ModeFreeRadio.IsChecked = cfg.TranslationMode == TranslationMode.Free;
                view.ModeAiRadio.IsChecked = cfg.TranslationMode == TranslationMode.Ai;
                view.ModeLocalRadio.IsChecked = cfg.TranslationMode == TranslationMode.LocalOnly;
                view.UpdateTranslationSectionsVisibility(cfg.TranslationMode, animate: false);

                view.AiBaseUrlBox.Text = cfg.HasUnreadableApiBaseUrl ? "" : cfg.ApiBaseUrl;
                view.AiModelBox.Text = cfg.Model;
                view.AiApiKeyBox.Password = "";
                view.clearApiKeyRequested = false;
                view.ApiKeyLabel.Text = MainWindow.SavedKeyLabel(cfg);
                view.DisableThinkingCheck.IsChecked = cfg.DisableDeepSeekThinking;
                view.AiTimeoutBox.Text = cfg.AiTimeoutMs.ToString(CultureInfo.InvariantCulture);
                view.EnableAiContextCheck.IsChecked = cfg.EnableAiContext;
                view.AllowAiFallbackCheck.IsChecked = cfg.AllowAiFallback;
            }
            if (sections.HasFlag(Section.Network))
            {
                view.EnableGoogleCheck.IsChecked = cfg.EnableGoogleFallback;

                MainWindow.SelectTag(view.ProxyModeCombo, cfg.Proxy.Mode.ToString());
                view.ProxyAddressBox.Text = cfg.Proxy.Address?.ToString() ?? "";
                view.ProxyAddressBox.IsEnabled = cfg.Proxy.Mode is ProxyMode.Http or ProxyMode.Socks5;
            }

            if (sections.HasFlag(Section.Appearance))
            {
                view.MaxLinesBox.Text = cfg.MaxVisibleLines.ToString(CultureInfo.InvariantCulture);
                view.OverlayGapBox.Text = cfg.OverlayGapDip.ToString("0.#", CultureInfo.InvariantCulture);
                view.WidthFitRadio.IsChecked = cfg.OverlayCompactWidth;
                view.WidthFixedRadio.IsChecked = !cfg.OverlayCompactWidth;
                view.OverlayWidthSlider.Value = Math.Clamp(cfg.OverlayMaxWidthDip, 180, 720);
                view.FontSizeSlider.Value = Math.Clamp(cfg.FontSizeDip, 12, 26);
                view.OpacitySlider.Value = Math.Clamp(cfg.OverlayOpacity, 0.3, 1.0);
                view.IdleFadeBox.Text = cfg.IdleFadeSeconds.ToString(CultureInfo.InvariantCulture);
                view.UpdateSliderLabels();

                view.HkReplyBox.Text = cfg.Hotkeys.Reply;
                view.HkCalibrateBox.Text = cfg.Hotkeys.Calibrate;
                view.HkPauseBox.Text = cfg.Hotkeys.Pause;
                view.HkOverlayBox.Text = cfg.Hotkeys.ToggleOverlay;

                view.FilterTeamCheck.IsChecked = cfg.Filters.EnableTeam;
                view.FilterAllCheck.IsChecked = cfg.Filters.EnableAll;
                view.FilterGroupCheck.IsChecked = cfg.Filters.EnableGroup;
                view.FilterWhisperCheck.IsChecked = cfg.Filters.EnableWhisper;
                view.FilterSystemCheck.IsChecked = cfg.Filters.EnableSystemFilter;
                view.FilterSelfEchoCheck.IsChecked = cfg.Filters.EnableSelfEchoFilter;
                view.DisplayNameBox.Text = cfg.Filters.DisplayName ?? "";
            }

            if (sections.HasFlag(Section.Ocr))
            {
                MainWindow.SelectTag(view.OcrModeCombo, cfg.OcrEngineMode.ToString());

                view.PriorityLangsList.Items.Clear();
                foreach (string lang in cfg.OcrLanguagePriority) view.PriorityLangsList.Items.Add(lang);
            }

            view.UpdateDemoWarningBanner(cfg);
            string? recovery = host.StartupRecoveryNotice;
            view.RecoveryNoticeText.Text = recovery ?? "";
            view.RecoveryNoticeBanner.Visibility = recovery != null ? Visibility.Visible : Visibility.Collapsed;
            view.UpdateCaptureTile(cfg, host.CurrentCaptureRect);
            view.overlayWindow.UpdateConfig(cfg);
        }
        finally
        {
            Loading = previous;
        }
    }

    internal bool TryApplyConfig(AppConfig next, string? successMsg, Section sections = 0)
    {
        try
        {
            host.UpdateConfig(next);
            LoadConfigIntoControls(host.Config, sections);
            if (!string.IsNullOrWhiteSpace(successMsg)) view.ShowFeedback(successMsg);
            return true;
        }
        catch (Exception ex)
        {
            view.ShowFeedback($"保存配置失败（{ex.GetType().Name}）。", isError: true);
            LoadConfigIntoControls(host.Config, sections & (Section.Theme | Section.Dashboard | Section.Ocr));
            return false;
        }
    }
}
