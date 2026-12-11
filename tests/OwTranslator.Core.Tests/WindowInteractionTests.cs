using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Input;
using System.Windows.Interop;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Security.Cryptography;
using OwTranslator.App.Overlay;
using OwTranslator.App.Runtime;
using OwTranslator.App.Reply;
using OwTranslator.App.UI;
using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using OwTranslator.Core.Storage;
using OwTranslator.Core.Translation;
using OwTranslator.Ocr.Capture;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class WindowInteractionTests
{
    [Fact]
    public async Task NativeClipboardAcceptanceAndRecoveryUseAnIsolatedWindowStation()
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        start.ArgumentList.Add(typeof(WindowInteractionTests).Assembly.Location);
        start.ArgumentList.Add("--isolated-clipboard-fixture");
        using var child = Process.Start(start)!;
        var stdout = child.StandardOutput.ReadToEndAsync();
        var stderr = child.StandardError.ReadToEndAsync();
        try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)); }
        finally { if (!child.HasExited) child.Kill(); }
        Assert.True(child.ExitCode == 0, (await stdout) + (await stderr));
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args is not ["--isolated-clipboard-fixture"]) return 2;
        try
        {
            // Only the child switches window stations. Windows releases its private desktop and clipboard on exit.
            const uint maximumAllowed = 0x02000000;
            nint station = CreateWindowStation("OWTranslator.Tests." + Guid.NewGuid().ToString("N"), 0, maximumAllowed, 0);
            Assert.NotEqual(0, station);
            Assert.True(SetProcessWindowStation(station), $"SetProcessWindowStation: {Marshal.GetLastWin32Error()}");
            Assert.NotEqual(0, CreateDesktop("Default", 0, 0, 0, maximumAllowed, 0));
            CheckNativeClipboard();
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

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
            string configPath = Path.Combine(directory.FullName, "config.json");
            var stagedTranslation = new StagedTranslation();
            var clipboard = new WindowClipboard();
            using var host = new AppRuntimeHost(new ConfigStore(configPath), new GlossaryStore(glossary),
                TimeProvider.System, new GameWindowLocator(), null, null, null,
                DisplayWorkAreaProvider.GetVirtualDesktopBounds, clipboard, replyTranslator: stagedTranslation);
            host.UpdateConfig(host.Config with
            {
                Filters = host.Config.Filters with { DisplayName = "MercyMain", EnableTeam = false },
                TranslationMode = TranslationMode.LocalOnly,
                Hotkeys = new("Ctrl+Alt+Shift+F6", "Ctrl+Alt+Shift+F7", "Ctrl+Alt+Shift+F8", "Ctrl+Alt+Shift+F9")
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
                CheckDefaultEndpointConfirmation(main, host, configPath);
                var notice = new PrivacyNoticeWindow { Opacity = 0, ShowInTaskbar = false };
                notice.ContentRendered += (_, _) => notice.Close();
                bool? dismissed = notice.ShowDialog();
                Assert.False(dismissed);
                Assert.False(host.Config.HasAcceptedPrivacyNotice);
                host.UpdateConfig(host.Config with
                {
                    HasAcceptedPrivacyNotice = true, DemoMode = true,
                    Hotkeys = new("Ctrl+Alt+Shift+F6", "Ctrl+Alt+Shift+F7", "Ctrl+Alt+Shift+F8", "Ctrl+Alt+Shift+F9")
                });
                main.Show();
                CheckHotkeyRollback(main, host, configPath);
                CheckCalibration(main, host, application);
                host.StopMonitoring();
                CheckReplyWindow(host, stagedTranslation, clipboard, main);
                Assert.False(main.HandlePrivacyDecision(dismissed));
            }
            finally { main.ExitApplication(); }
        }
        finally { directory.Delete(recursive: true); }
    }

    private static void CheckHotkeyRollback(MainWindow main, AppRuntimeHost host, string path)
    {
        var old = host.Config.Hotkeys;
        var next = old with { Reply = "Ctrl+Alt+Shift+F10" };
        Assert.False(RegisterHotKey(0, 901, 7, 0x75));
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            main.SaveWithHotkeys(host.Config with { Hotkeys = next }, "Saved");
        Assert.Contains($"当前生效：{old.Reply}", main.HotkeyStatusText.Text);
        Assert.Equal(old, new ConfigStore(path).Load().Hotkeys);
        Assert.False(RegisterHotKey(0, 902, 7, 0x75));
        Assert.True(RegisterHotKey(0, 903, 7, 0x79));
        Assert.True(UnregisterHotKey(0, 903));
    }

    private static void CheckCalibration(MainWindow main, AppRuntimeHost host, Application application)
    {
        host.StartMonitoring();
        var hwnd = new WindowInteropHelper(main).Handle;
        GlobalHotkeyManager.TryParse(host.Config.Hotkeys.Calibrate, out var chord, out _);
        nint id = 0x2000 + (int)((chord.Modifiers << 8) | chord.VirtualKey);
        var verify = main.Dispatcher.InvokeAsync(() =>
        {
            var first = Assert.Single(application.Windows.OfType<CalibrationOverlayWindow>());
            try
            {
                Assert.Equal(MonitoringState.Calibrating, host.Status.MonitoringState);
                SendMessage(hwnd, GlobalHotkeyManager.WmHotkey, id, 0);
                Assert.Same(first, Assert.Single(application.Windows.OfType<CalibrationOverlayWindow>()));
                Assert.Equal(MonitoringState.Calibrating, host.Status.MonitoringState);
            }
            finally { first.Close(); }
        }, DispatcherPriority.Background);
        SendMessage(hwnd, GlobalHotkeyManager.WmHotkey, id, 0);
        verify.Task.GetAwaiter().GetResult();
        Assert.NotEqual(MonitoringState.Calibrating, host.Status.MonitoringState);
    }

    private static void CheckDefaultEndpointConfirmation(MainWindow main, AppRuntimeHost host, string configPath)
    {
        var original = host.Config;
        string encrypted = Convert.ToBase64String(ProtectedData.Protect(
            "https://former.example/v1"u8.ToArray(), "different context"u8.ToArray(), DataProtectionScope.CurrentUser));
        var blocked = original.WithApiKey("synthetic-old-gateway-key") with
            { TranslationMode = TranslationMode.Ai, UnreadableApiBaseUrl = encrypted };
        foreach (string endpoint in new[] { "https://api.deepseek.com", "https://api.deepseek.com/v1",
            "https://api.deepseek.com/v1/chat/completions", "HTTPS://API.DEEPSEEK.COM/V1/",
            "https://api.deepseek.com/V1/CHAT/COMPLETIONS/" })
        foreach (var decision in new[] { MessageBoxResult.Yes, MessageBoxResult.No, MessageBoxResult.Cancel })
        {
            host.UpdateConfig(blocked);
            int prompts = 0;
            main.ModeAiRadio.IsChecked = true;
            main.AiBaseUrlBox.Text = endpoint;
            bool saved = main.SaveTranslationSettings(() => { prompts++; return decision; });
            Assert.Equal(1, prompts);
            Assert.Equal(decision != MessageBoxResult.Cancel, saved);
            var persisted = new ConfigStore(configPath).Load();
            Assert.Equal(decision == MessageBoxResult.Cancel, persisted.HasUnreadableApiBaseUrl);
            Assert.Equal(decision == MessageBoxResult.No ? "" : blocked.ApiKey, persisted.ApiKey);
            Assert.Equal(decision == MessageBoxResult.Cancel ? blocked.ApiBaseUrl : endpoint, persisted.ApiBaseUrl);
            Assert.Equal(persisted.HasUnreadableApiBaseUrl, host.Config.HasUnreadableApiBaseUrl);
            Assert.Equal(persisted.ApiKey, host.Config.ApiKey);
        }
        Assert.True(main.SaveTranslationSettings(() => MessageBoxResult.No));
        Assert.DoesNotContain("无法解密 API 端点", main.RecoveryNoticeText.Text);
        host.UpdateConfig(original);
    }

    private static void CheckReplyWindow(AppRuntimeHost host, StagedTranslation translation, WindowClipboard writer, Window main)
    {
        var reply = new ReplyBarWindow(host, () => null);
        try
        {
            reply.OpenBar();
            var send = host.ReplyBar.SubmitAsync("fixture draft");
            PumpUntil(reply.Dispatcher, () => !reply.InputBox.IsEnabled);
            RaiseEscape(reply);
            translation.Complete("cancelled fixture");
            PumpUntil(reply.Dispatcher, () => send.IsCompleted && !reply.IsVisible);
            Assert.Equal("previous fixture", writer.Text);

            reply.OpenBar();
            writer.PauseNextCommit();
            send = host.ReplyBar.SubmitAsync("cancel queued copy");
            translation.Complete("must never replace clipboard");
            try
            {
                PumpUntil(reply.Dispatcher, () => writer.Waiting && !reply.InputBox.IsEnabled);
                Assert.Equal(ReplyBarState.Copying, host.ReplyBar.Snapshot.State);
                RaiseEscape(reply);
            }
            finally { writer.ResumeCommit(); }
            PumpUntil(reply.Dispatcher, () => send.IsCompleted && !reply.IsVisible);
            Assert.Equal("previous fixture", writer.Text);

            reply.OpenBar();
            send = host.ReplyBar.SubmitAsync("retained draft");
            main.Activate();
            Win32WindowStyles.TryActivateWindow(new WindowInteropHelper(main).Handle);
            PumpUntil(reply.Dispatcher, () => !host.ReplyBar.Snapshot.IsVisible);
            translation.Complete("external fixture");
            PumpUntil(reply.Dispatcher, () => send.IsCompleted && !reply.IsVisible);
            Assert.Equal("retained draft", host.ReplyBar.Snapshot.Draft);
            Assert.Equal("previous fixture", writer.Text);

            reply.OpenBar();
            writer.Busy = true;
            send = host.ReplyBar.SubmitAsync("try copying");
            translation.Complete("busy result");
            PumpUntil(reply.Dispatcher, () => send.IsCompleted);
            Assert.Equal(ReplyBarState.ClipboardFailed, host.ReplyBar.Snapshot.State);
            Assert.Equal("try copying", host.ReplyBar.Snapshot.Draft);
            Assert.Equal("previous fixture", writer.Text);
        }
        finally { reply.Close(); }
    }

    private sealed class WindowClipboard : IReplyClipboard
    {
        private TaskCompletionSource? pause;
        internal volatile string Text = "previous fixture";
        internal volatile bool Waiting, Busy;
        internal void PauseNextCommit() => pause = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void ResumeCommit() => pause!.SetResult();
        public ClipboardWriteResult TrySetText(nint owner, string text)
        {
            if (Busy) return ClipboardWriteResult.Busy;
            Text = text;
            return ClipboardWriteResult.Success;
        }

        public async Task<ClipboardWriteResult> TrySetTextAsync(nint owner, string text, Func<bool> canCommit,
            Action? onAccepted = null)
        {
            if (pause is { } waiting)
            {
                Waiting = true;
                await waiting.Task.ConfigureAwait(false);
                pause = null;
            }
            if (!canCommit()) return ClipboardWriteResult.Cancelled;
            var result = TrySetText(owner, text);
            if (result == ClipboardWriteResult.Success) onAccepted?.Invoke();
            return result;
        }
    }

    private static void CheckNativeClipboard()
    {
        using var owner = new HwndSource(new HwndSourceParameters("OW Translator clipboard fixture"));
        using var writer = new StagedClipboard();
        var translation = new StagedTranslation();
        var clock = new ManualTimeProvider();
        int dispatches = 0;
        using var policy = new PolicyGate(new AppConfig { Filters = new() { DisplayName = "MyName" } },
            (_, _) => { Interlocked.Increment(ref dispatches); throw new InvalidOperationException("Unexpected dispatch."); },
            timeProvider: clock);
        using var pipeline = new PipelineCoordinator(policy, new HybridTranslator(policy, new GlossaryStore(), clock), clock);
        var records = new List<(string Text, long AcceptedAt)>();
        using var controller = new ReplyBarController(translation, writer, new Win32ForegroundWindowService(),
            () => policy.Snapshot.Generation, (text, at) => { records.Add((text, at)); pipeline.RecordCopiedReply(text, at); },
            () => pipeline.NowMs, clock);
        controller.SetWindowHandle(owner.Handle);

        var initial = writer.TrySetTextAsync(owner.Handle, "previous fixture", () => true);
        PumpUntil(owner.Dispatcher, () => initial.IsCompleted);
        Assert.Equal(ClipboardWriteResult.Success, initial.GetAwaiter().GetResult());
        Assert.Equal("previous fixture", Clipboard.GetText());
        uint initialSequence = GetClipboardSequenceNumber();
        Assert.True(OpenClipboard(owner.Handle));
        try
        {
            foreach (string format in new[] { Win32ReplyClipboard.ExcludeFromMonitoring, Win32ReplyClipboard.IncludeInHistory,
                Win32ReplyClipboard.UploadToCloud, Win32ReplyClipboard.AlternateCloudFormat })
            {
                nint handle = GetClipboardData(RegisterClipboardFormat(format));
                Assert.NotEqual(0, handle);
                Assert.Equal((nuint)4, GlobalSize(handle));
                nint data = GlobalLock(handle);
                Assert.NotEqual(0, data);
                try { Assert.Equal(0, Marshal.ReadInt32(data)); }
                finally { GlobalUnlock(handle); }
            }
            var busy = writer.TrySetTextAsync(owner.Handle, "busy fixture", () => true);
            PumpUntil(owner.Dispatcher, () => busy.IsCompleted);
            Assert.Equal(ClipboardWriteResult.Busy, busy.GetAwaiter().GetResult());
        }
        finally { Assert.True(CloseClipboard()); }
        Assert.Equal(initialSequence, GetClipboardSequenceNumber());

        writer.PauseNextCommit();
        controller.Open(0);
        var cancelled = controller.SubmitAsync("cancel before acceptance");
        translation.Complete("must not replace clipboard");
        try
        {
            PumpUntil(owner.Dispatcher, () => writer.Waiting);
            controller.CancelByEsc();
        }
        finally { writer.ResumeCommit(); }
        PumpUntil(owner.Dispatcher, () => cancelled.IsCompleted);
        cancelled.GetAwaiter().GetResult();
        Assert.Empty(records);
        Assert.Equal(initialSequence, GetClipboardSequenceNumber());
        Assert.Equal("previous fixture", Clipboard.GetText());

        var engine = new object();
        foreach (bool escape in new[] { true, false })
        {
            records.Clear();
            writer.HoldAfterAcceptance();
            controller.Open(0);
            string text = escape ? "accepted before Escape" : "accepted before persistence retry";
            long acceptedAt = pipeline.NowMs;
            var send = controller.SubmitAsync("fixture reply");
            translation.Complete(text);
            try
            {
                PumpUntil(owner.Dispatcher, () => writer.Accepted);
                Assert.Equal((text, acceptedAt), Assert.Single(records));
                Assert.Equal(0, writer.FlushAttempts);
                if (escape) controller.CancelByEsc();
            }
            finally { writer.ResumeInitialFlush(); }

            PumpUntil(owner.Dispatcher, () => send.IsCompleted);
            send.GetAwaiter().GetResult();
            Assert.Equal(escape ? ReplyBarState.Hidden : ReplyBarState.ClipboardFailed, controller.Snapshot.State);
            if (!escape) Assert.Equal("fixture reply", controller.Snapshot.Draft);
            Assert.True(writer.FlushAttempts >= 4);
            Assert.Equal(text, Clipboard.GetText());
            pipeline.InvalidateCaptureGeneration();
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.Empty(ObserveEchoFrame(pipeline, engine, text));
            clock.Advance(TimeSpan.FromMilliseconds(250));
            var echo = Assert.Single(ObserveEchoFrame(pipeline, engine, text));
            Assert.Equal(MessageStatus.SuppressedSelfEcho, echo.Commit.Message.Status);
            Assert.Equal(MessageStatus.SuppressedSelfEcho, echo.Completion.GetAwaiter().GetResult().Status);
            Assert.Equal(0, Volatile.Read(ref dispatches));
            writer.AllowFlush();
            PumpUntil(owner.Dispatcher, () => writer.Flushed);
            Assert.Equal(text, Clipboard.GetText());
            Assert.Equal((text, acceptedAt), Assert.Single(records));
        }

        writer.HoldAfterAcceptance();
        var replaced = writer.TrySetTextAsync(owner.Handle, "pending fixture", () => true);
        uint replacementSequence;
        try
        {
            PumpUntil(owner.Dispatcher, () => writer.Accepted);
            Clipboard.SetText("replacement from a different STA");
            replacementSequence = GetClipboardSequenceNumber();
        }
        finally { writer.ResumeInitialFlush(); }
        PumpUntil(owner.Dispatcher, () => replaced.IsCompleted);
        Assert.Equal(ClipboardWriteResult.Failed, replaced.GetAwaiter().GetResult());
        writer.AllowFlush();
        Assert.Equal(replacementSequence, GetClipboardSequenceNumber());
        Assert.Equal("replacement from a different STA", Clipboard.GetText());
    }

    private static IReadOnlyList<PipelineCommit> ObserveEchoFrame(PipelineCoordinator pipeline, object engine, string reply)
    {
        var permit = Assert.IsType<CapturePermit>(pipeline.CheckCapture(new(), engine));
        var frame = new CaptureFrame(2, 1, 8, new byte[8], pipeline.NowMs, permit.CaptureGeneration, permit.TimelineEpoch);
        Assert.True(pipeline.TryBeginOcr(permit, frame));
        return pipeline.CompleteOcr(permit, frame, [new($"[MyName]: {reply}", new(0, 0, 100, 20), ChatChannel.Team, 1)]);
    }

    private static void RaiseEscape(ReplyBarWindow reply)
    {
        Assert.True(reply.IsKeyboardFocusWithin);
        var focused = Assert.IsAssignableFrom<UIElement>(Keyboard.FocusedElement);
        var esc = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(reply), 0, Key.Escape)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        focused.RaiseEvent(esc);
        Assert.True(esc.Handled);
    }

    private static void PumpUntil(Dispatcher dispatcher, Func<bool> condition)
    {
        var frame = new DispatcherFrame();
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        var timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += (_, _) => { if (condition() || deadline.Elapsed >= TimeSpan.FromSeconds(4)) frame.Continue = false; };
        timer.Start();
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
        Assert.True(condition());
    }

    private sealed class StagedTranslation : ITranslator
    {
        private TaskCompletionSource<TranslationResult?>? response;
        public Task<TranslationResult?> TranslateAsync(TranslationRequest request, TimeSpan remaining, CancellationToken ct)
        {
            response = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return response.Task;
        }
        internal void Complete(string text) => response!.SetResult(new(text, ProviderId.LocalGlossary));
    }

    private sealed class StagedClipboard : IReplyClipboard, IDisposable
    {
        private readonly Win32ReplyClipboard inner;
        private volatile TaskCompletionSource? paused;
        private volatile TaskCompletionSource? flushBarrier;
        private volatile bool holdFlush;
        internal volatile bool Accepted, Flushed;
        internal int FlushAttempts;
        internal volatile bool Waiting;

        internal StagedClipboard()
        {
            inner = new Win32ReplyClipboard(() =>
            {
                if (flushBarrier is not { } barrier) return Task.CompletedTask;
                Accepted = true;
                return barrier.Task;
            }, () =>
            {
                Interlocked.Increment(ref FlushAttempts);
                if (holdFlush) return unchecked((int)0x800401D0);
                int hr = OleFlushClipboard();
                if (hr == 0) Flushed = true;
                return hr;
            });
        }

        internal void PauseNextCommit() => paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void ResumeCommit() => paused?.TrySetResult();
        internal void HoldAfterAcceptance()
        {
            FlushAttempts = 0;
            Accepted = false;
            Flushed = false;
            holdFlush = true;
            flushBarrier = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        internal void ResumeInitialFlush() => flushBarrier?.TrySetResult();
        internal void AllowFlush() => holdFlush = false;
        public ClipboardWriteResult TrySetText(nint owner, string text) => inner.TrySetText(owner, text);
        public void Dispose()
        {
            AllowFlush();
            ResumeInitialFlush();
            inner.Dispose();
        }

        public async Task<ClipboardWriteResult> TrySetTextAsync(nint owner, string text, Func<bool> canCommit,
            Action? onAccepted = null)
        {
            if (paused is { } pause)
            {
                Waiting = true;
                await pause.Task.ConfigureAwait(false);
                paused = null;
            }
            return await inner.TrySetTextAsync(owner, text, canCommit, onAccepted).ConfigureAwait(false);
        }
    }

    [DllImport("user32.dll")] private static extern bool OpenClipboard(nint hwnd);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowStation(string name, uint flags, uint access, nint attributes);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetProcessWindowStation(nint station);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateDesktop(string name, nint device, nint devmode, uint flags, uint access, nint attributes);
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string name);
    [DllImport("user32.dll")] private static extern nint GetClipboardData(uint format);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint handle);
    [DllImport("kernel32.dll")] private static extern nuint GlobalSize(nint handle);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint handle);
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(nint hwnd, int id);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint hwnd, int message, nint wParam, nint lParam);
    [DllImport("ole32.dll")] private static extern int OleFlushClipboard();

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
