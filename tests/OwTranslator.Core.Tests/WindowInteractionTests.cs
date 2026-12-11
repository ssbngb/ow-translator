using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using OwTranslator.App.Overlay;
using OwTranslator.App.Runtime;
using OwTranslator.App.UI;
using OwTranslator.Core.Models;
using OwTranslator.Ocr.Capture;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class WindowInteractionTests
{
    [Fact]
    public async Task DashboardEditsAndOverlayUpdatesUseTheWpfControls()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { ExerciseWindows(); completion.SetResult(); }
            catch (Exception error) { completion.SetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private static void ExerciseWindows()
    {
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        ThemeManager.Initialize(application, AppTheme.Dark);
        var directory = Directory.CreateTempSubdirectory("ow-ui-");
        try
        {
            string glossary = Path.Combine(directory.FullName, "glossary.json");
            File.WriteAllText(glossary, "{");
            using var host = new AppRuntimeHost(Path.Combine(directory.FullName, "config.json"), glossary);
            host.UpdateConfig(host.Config with
            {
                Filters = host.Config.Filters with { DisplayName = "MercyMain", EnableTeam = false },
                TranslationMode = TranslationMode.LocalOnly
            });
            var main = new MainWindow(host);
            try
            {
                Assert.Equal(Visibility.Visible, main.RecoveryNoticeBanner.Visibility);
                main.ResetOverlayFilterToDefaults();
                Assert.True(host.Config.Filters.EnableTeam);
                Assert.Equal("MercyMain", host.Config.Filters.DisplayName);
                Assert.Equal(TranslationMode.LocalOnly, host.Config.TranslationMode);
                CheckGlossaryEdits(main, host, glossary);
                CheckOverlayUpdates();
                var notice = new PrivacyNoticeWindow { Opacity = 0, ShowInTaskbar = false };
                notice.ContentRendered += (_, _) => notice.Close();
                bool? dismissed = notice.ShowDialog();
                Assert.False(dismissed);
                Assert.False(main.HandlePrivacyDecision(dismissed));
                Assert.False(host.Config.HasAcceptedPrivacyNotice);
            }
            finally { main.ExitApplication(); }
        }
        finally { directory.Delete(recursive: true); }
    }

    private static void CheckGlossaryEdits(MainWindow main, AppRuntimeHost host, string glossary)
    {
        main.GlossarySourceBox.Text = "ui-smoke-term";
        main.GlossaryTargetBox.Text = "译文";
        main.GlossarySrcLangCombo.SelectedIndex = 0; // English
        main.GlossaryDstLangCombo.SelectedIndex = 1; // English
        main.SaveGlossaryEntryButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Contains("不同", main.FeedbackBannerText.Text);
        Assert.False(File.Exists(glossary));

        main.GlossaryDstLangCombo.SelectedIndex = 0; // Chinese
        main.SaveGlossaryEntryButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var entry = Assert.Single(host.GetGlossaryEntries(), e => e.Source == "ui-smoke-term");
        using var locked = File.Open(glossary, FileMode.Open, FileAccess.Read, FileShare.None);
        main.GlossaryGrid.SelectedItem = entry;
        main.DeleteGlossaryEntryButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Contains("删除失败", main.FeedbackBannerText.Text);
        main.GlossaryTargetBox.Text = "另一个译文";
        main.SaveGlossaryEntryButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Contains("保存失败", main.FeedbackBannerText.Text);
        Assert.Contains(entry, host.GetGlossaryEntries());
    }

    private static void CheckOverlayUpdates()
    {
        var overlay = new TranslationOverlayWindow(_ => { }, _ => { }) { Opacity = 0 };
        try
        {
            overlay.SetUserVisible(false);
            overlay.UpdateConfig(new AppConfig { MaxVisibleLines = 2 });
            var longLine = new ChatMessage(2, "Kim", "msg", ChatChannel.Team, DetectedLanguage.Korean,
                0, 0, MessageStatus.Translated, new string('译', 300));
            overlay.UpdateMessages([longLine with { Seq = 1 }, longLine]);
            var retained = overlay.LinesList.Items[1];
            overlay.UpdateMessages([longLine, longLine with { Seq = 3 }]);
            Assert.Same(retained, overlay.LinesList.Items[0]);

            overlay.LinesList.Measure(new Size(400, double.PositiveInfinity));
            double wideHeight = overlay.LinesList.DesiredSize.Height;
            overlay.LinesList.Measure(new Size(88, double.PositiveInfinity));
            Assert.True(overlay.LinesList.DesiredSize.Height > wideHeight);

            var display = DisplayWorkAreaProvider.GetFor(new PhysicalRect(0, 0, 1, 1));
            var work = display.WorkArea;
            int sidePixels = (int)Math.Ceiling(88 * display.DpiScaleX);
            int gapPixels = (int)Math.Ceiling(8 * display.DpiScaleX);
            var capture = work with { Width = work.Width - sidePixels - gapPixels };
            overlay.UpdateCaptureRect(capture);
            var (layout, reply) = overlay.ComputeLayout();
            Assert.NotNull(layout);
            Assert.NotNull(reply);
            Assert.Equal(LayoutSide.Right, layout.ActualPosition);
            Assert.Equal(sidePixels, layout.PhysicalBounds.Width);
            overlay.LinesList.Measure(new Size(layout.WorkAreaBoundsDip.Width, double.PositiveInfinity));
            int expectedHeight = (int)Math.Ceiling(overlay.LinesList.DesiredSize.Height * display.DpiScaleY);
            Assert.Equal(Math.Min(work.Height, expectedHeight), layout.PhysicalBounds.Height);
            Assert.Equal(Math.Min(work.Width, (int)Math.Ceiling(504 * display.DpiScaleX)), reply.PhysicalBounds.Width);
            Assert.Equal(Math.Min(work.Height, (int)Math.Ceiling(104 * display.DpiScaleY)), reply.PhysicalBounds.Height);
            overlay.SetUserVisible(true);
            overlay.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.True(Win32WindowStyles.HasPhysicalBounds(overlay.WindowHandle, layout.PhysicalBounds));
            Assert.Equal(layout.WorkAreaBoundsDip.Width, overlay.Width, 6);
            Assert.True(overlay.LinesScroll.ScrollableHeight > 0);
            Assert.Equal(overlay.LinesScroll.ScrollableHeight, overlay.LinesScroll.VerticalOffset, 3);
        }
        finally { overlay.Close(); }
    }
}
