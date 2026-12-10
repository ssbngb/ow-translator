using System.ComponentModel;
using System.IO;
using System.Threading.Channels;
using OwTranslator.App.Overlay;
using OwTranslator.App.Reply;
using OwTranslator.Core.Models;
using OwTranslator.Core.Parsing;
using OwTranslator.Core.Pipeline;
using OwTranslator.Core.Storage;
using OwTranslator.Core.Translation;
using OwTranslator.Ocr;
using OwTranslator.Ocr.Capture;
using OwTranslator.Ocr.OneOcr;
using OwTranslator.Ocr.WinOcr;

namespace OwTranslator.App.Runtime;

public sealed class AppRuntimeHost : IDisposable
{
    private readonly object sync = new();
    private readonly ConfigStore store;
    private readonly GlossaryStore glossary;
    private readonly PolicyGate policy;
    private readonly HybridTranslator translator;
    private readonly PipelineCoordinator pipeline;
    private readonly OcrRuntimeManager engines;
    private readonly OcrPatrol patrol;
    private readonly IScreenCapturer capturer;
    private readonly IGameWindowLocator games;
    private readonly WindowsMediaOcrEngine windows;
    private readonly OneOcrRuntimeLocator runtimeLocator = new();
    private readonly string appExe;
    private OneOcrWorkerClient worker;
    private readonly TimeProvider clock;
    private readonly Func<PhysicalRect> desktopBounds;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim redetection = new(1, 1);
    private readonly HashSet<IOcrEngine> activeTicks = new(ReferenceEqualityComparer.Instance);
    private readonly Channel<Action> notifications = Channel.CreateUnbounded<Action>(
        new UnboundedChannelOptions { SingleReader = true, AllowSynchronousContinuations = false });
    private CancellationTokenSource? monitoring;
    private AppConfig config;
    private ProviderHealth health = new();
    private RuntimeStatusSnapshot? publishedStatus;
    private IReadOnlyList<ChatMessage> visible = [];
    private bool disposed, paused, calibrating, replyVisible, replyOverlap, redetecting;
    private nint overlayHwnd, replyHwnd;
    private uint? lastGamePid;
    private CaptureStatus? pauseReason, transientBlock, captureBlock;
    private MonitoringState observationState = MonitoringState.Monitoring;
    private ForegroundState foreground = ForegroundState.ExternalForeground;
    private string? suggestedName;
    private DetectedLanguage lastLanguage = DetectedLanguage.English;
    private PhysicalRect? observedRect;

    public AppRuntimeHost(string? configPath = null, string? glossaryPath = null)
        : this(new ConfigStore(configPath), new GlossaryStore(glossaryPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OWTranslator", "glossary.json")),
            TimeProvider.System, new GameWindowLocator(), null, null, null, DisplayWorkAreaProvider.GetVirtualDesktopBounds) { }

    internal AppRuntimeHost(ConfigStore store, GlossaryStore glossary, TimeProvider clock, IGameWindowLocator games,
        IScreenCapturer? capturer, WindowsMediaOcrEngine? windows, IOcrEngine? oneOcr, Func<PhysicalRect> desktopBounds,
        IReplyClipboard? clipboard = null, IForegroundWindowService? foregroundService = null)
    {
        this.store = store;
        this.glossary = glossary;
        this.clock = clock;
        this.games = games;
        this.desktopBounds = desktopBounds;
        config = store.Load();
        ValidateConfig(config);
        policy = new(config, diagnostics: new Diagnostics(this), timeProvider: clock);
        translator = new(policy, glossary, clock);
        translator.ProviderObserved += OnProviderObserved;
        pipeline = new(policy, translator, clock);
        this.capturer = capturer ?? new BitBltScreenCapturer(new Win32WindowMonitor(), clock);
        this.windows = windows ?? new WindowsMediaOcrEngine(config.OcrLanguagePriority);
        appExe = Path.Combine(AppContext.BaseDirectory, "OwTranslator.App.exe");
        worker = new(appExe, runtimeLocator);
        engines = new(oneOcr ?? worker, this.windows, config.OcrEngineMode);
        patrol = new(pipeline, this.capturer, engines);
        ReplyBar = new(translator, clipboard ?? new Win32ReplyClipboard(), foregroundService ?? new Win32ForegroundWindowService(),
            () => policy.Snapshot.Generation, pipeline.RecordCopiedReply, () => pipeline.NowMs, clock);
        _ = DeliverNotificationsAsync();
    }

    public ReplyBarController ReplyBar { get; }
    public AppConfig Config { get { lock (sync) return config; } }
    public RuntimeStatusSnapshot Status { get { lock (sync) return BuildStatus(); } }
    public IReadOnlyList<ChatMessage> VisibleLines { get { lock (sync) return visible; } }
    public PhysicalRect? CurrentCaptureRect { get { lock (sync) return observedRect; } }
    public string? SuggestedDisplayName { get { lock (sync) return suggestedName; } }
    public DetectedLanguage LastSpeakerLanguage { get { lock (sync) return lastLanguage; } }
    public event Action<IReadOnlyList<ChatMessage>>? VisibleLinesChanged;
    public event Action<RuntimeStatusSnapshot>? StatusSnapshotChanged;
    public event Action<string>? SuggestedDisplayNameChanged;
    public event Action<DetectedLanguage>? LastSpeakerLanguageChanged;

    // Subscribers receive ordered notifications off the WPF thread. Never execute them under a host/pipeline lock.
    private async Task DeliverNotificationsAsync()
    {
        await foreach (var notify in notifications.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            lock (sync) if (disposed) return;
            try { notify(); }
            catch (Exception error) { System.Diagnostics.Trace.TraceError("Runtime subscriber failed ({0}).", error.GetType().Name); }
        }
    }

    private sealed class Diagnostics(AppRuntimeHost host) : ITranslatorDiagnostics
    {
        public void Record(ProviderId provider, TransportErrorKind outcome, TranslatorDiagnostic diagnostic)
        {
            if (outcome == TransportErrorKind.Cancelled) return;
            lock (host.sync)
            {
                if (host.disposed) return;
                host.health = host.health.Update(provider, status => status with { LastTransport = diagnostic });
                host.PublishStatus();
            }
        }
    }

    private void OnProviderObserved(ProviderObservation observation)
    {
        lock (sync)
        {
            if (disposed || observation.PolicyGeneration != policy.Snapshot.Generation) return;
            health = health.Update(observation.Provider, status => status with { LastOutcome = observation.Outcome });
            PublishStatus();
        }
    }

    public void StartMonitoring()
    {
        lock (sync)
        {
            EnsureOpen();
            if (monitoring != null) return;
            monitoring = new();
            var run = monitoring;
            _ = Task.Run(() => MonitorAsync(run));
            PublishStatus();
        }
    }

    public void StopMonitoring()
    {
        lock (sync)
        {
            EnsureOpen();
            if (monitoring == null) return;
            monitoring.Cancel();
            monitoring = null;
            pipeline.InvalidateCaptureGeneration();
            PublishStatus();
        }
    }

    private async Task MonitorAsync(CancellationTokenSource run)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50), clock);
            do
            {
                lock (sync)
                {
                    if (disposed || monitoring != run) return;
                    Poll();
                }
            } while (await timer.WaitForNextTickAsync(run.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested) { }
        finally
        {
            lock (sync)
            {
                if (monitoring == run) { monitoring = null; if (!disposed) PublishStatus(); }
                run.Dispose();
            }
        }
    }

    private void Poll()
    {
        try
        {
            var game = games.Find();
            var currentForeground = games.GetForegroundState(game?.Handle ?? 0, replyVisible ? replyHwnd : 0);
            if (currentForeground != foreground)
            {
                if (foreground == ForegroundState.ReplyBarForeground && currentForeground == ForegroundState.ExternalForeground)
                    ReplyBar.OnExternalDeactivate();
                foreground = currentForeground;
                ReplyBar.SetForegroundState(foreground);
            }
            uint pid = game?.ProcessId ?? 0;
            if (!config.DemoMode && lastGamePid.HasValue && lastGamePid != pid) ResetHistory();
            lastGamePid = config.DemoMode ? null : pid;
            var anchor = config.DemoMode && config.DemoCaptureRect is { } demo
                ? new CaptureAnchor(demo.X, demo.Y, demo.Width, demo.Height, 0, 0)
                : config.DemoMode ? null : config.CaptureAnchor;
            observedRect = GetObservedRect(anchor, game);
            observationState = !config.DemoMode && game == null ? MonitoringState.WaitingForGame :
                anchor == null ? MonitoringState.WaitingForSelection : MonitoringState.Monitoring;
            if (!config.DemoMode && game?.IsMinimized == true) PauseFor(CaptureStatus.GameMinimized);
            if (!config.DemoMode && anchor != null && game is { IsMinimized: false } &&
                (game.ClientRect.Width != anchor.ClientWidth || game.ClientRect.Height != anchor.ClientHeight))
                PauseFor(CaptureStatus.ClientSizeChanged);
            CaptureStatus? block = replyVisible && replyOverlap ? CaptureStatus.ReplyBarIntersects :
                !config.DemoMode && foreground == ForegroundState.ExternalForeground ? CaptureStatus.ExternalForeground : null;
            if (block != transientBlock && block.HasValue) pipeline.InvalidateCaptureGeneration();
            transientBlock = block;
            if (paused || calibrating || redetecting || observationState != MonitoringState.Monitoring || block.HasValue)
            {
                PublishStatus();
                return;
            }
            var engine = engines.ActiveEngine;
            if (engine != null && engine.State == OcrEngineState.Ready && activeTicks.Add(engine))
            {
                var selection = new CaptureSelection(anchor!, game?.Handle ?? 0, pid, windows.MaxImageDimension,
                    capturer.DisplayGeneration, config.DemoMode, replyVisible ? replyHwnd : 0, overlayHwnd);
                _ = ObserveAsync(engine, selection, pipeline.TimelineEpoch);
            }
            PublishStatus();
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or OverflowException or IOException)
        {
            PauseFor(CaptureStatus.DesktopUnavailable);
            PublishStatus();
        }
    }

    private PhysicalRect? GetObservedRect(CaptureAnchor? anchor, GameWindowInfo? game)
    {
        if (anchor == null) return null;
        if (config.DemoMode) return new(anchor.X, anchor.Y, anchor.Width, anchor.Height);
        if (game == null || game.IsMinimized) return null;
        return new(checked(game.ClientRect.X + anchor.X), checked(game.ClientRect.Y + anchor.Y), anchor.Width, anchor.Height);
    }

    private async Task ObserveAsync(IOcrEngine engine, CaptureSelection selection, long epoch)
    {
        try
        {
            var result = await patrol.TickAsync(selection, new(DemoMode: selection.DemoMode, ForegroundState: foreground))
                .ConfigureAwait(false);
            lock (sync)
            {
                if (disposed || epoch != pipeline.TimelineEpoch) return;
                if (result.CaptureStatus is CaptureStatus.InvalidSelection or CaptureStatus.ClientSizeChanged or
                    CaptureStatus.GameMinimized or CaptureStatus.DisplayChanged or CaptureStatus.DesktopUnavailable)
                    PauseFor(result.CaptureStatus.Value);
                else if (result.CaptureStatus is CaptureStatus.Occluded or CaptureStatus.ReplyBarIntersects or
                    CaptureStatus.ChangedDuringCapture or CaptureStatus.GameHidden or CaptureStatus.ExternalForeground)
                    captureBlock = result.CaptureStatus;
                else if (result.CaptureStatus == CaptureStatus.Captured) captureBlock = null;
                foreach (var commit in result.Commits) AcceptCommit(commit);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { }
        catch (Exception)
        {
            lock (sync) if (!disposed && epoch == pipeline.TimelineEpoch) PauseFor(CaptureStatus.DesktopUnavailable);
        }
        finally
        {
            lock (sync)
            {
                activeTicks.Remove(engine);
                if (!disposed) PublishStatus();
            }
        }
    }

    private void AcceptCommit(PipelineCommit item)
    {
        var commit = item.Commit;
        if (commit.Message.TimelineEpoch != pipeline.TimelineEpoch) return;
        if (!string.IsNullOrWhiteSpace(commit.SuggestedDisplayName) && suggestedName != commit.SuggestedDisplayName)
        {
            suggestedName = commit.SuggestedDisplayName;
            string name = suggestedName;
            notifications.Writer.TryWrite(() => SuggestedDisplayNameChanged?.Invoke(name));
        }
        var language = commit.Message.SourceLang;
        if (!commit.SuppressAutoTargetLangUpdate && commit.Message.Status != MessageStatus.SuppressedSelfEcho &&
            !string.IsNullOrWhiteSpace(commit.Message.SenderName) &&
            language is DetectedLanguage.English or DetectedLanguage.Korean or DetectedLanguage.Japanese && language != lastLanguage)
            SetSpeaker(language);
        _ = OnCompletionAsync(item);
    }

    private async Task OnCompletionAsync(PipelineCommit item)
    {
        var message = await item.Completion.ConfigureAwait(false);
        lock (sync)
            if (!disposed && message.TimelineEpoch == pipeline.TimelineEpoch) PublishVisible();
    }

    private void SetSpeaker(DetectedLanguage language)
    {
        lastLanguage = language;
        ReplyBar.SetLastSpeakerLanguage(language);
        notifications.Writer.TryWrite(() => LastSpeakerLanguageChanged?.Invoke(language));
    }

    public void TogglePause()
    {
        lock (sync)
        {
            EnsureOpen();
            paused = !paused;
            pauseReason = null;
            pipeline.InvalidateCaptureGeneration();
            PublishStatus();
        }
    }

    private void PauseFor(CaptureStatus reason)
    {
        if (!paused) pipeline.InvalidateCaptureGeneration();
        paused = true;
        pauseReason = reason;
    }

    public void SetCalibrating(bool value)
    {
        lock (sync)
        {
            EnsureOpen();
            if (calibrating == value) return;
            calibrating = value;
            pipeline.InvalidateCaptureGeneration();
            PublishStatus();
        }
    }

    public void SetOverlayHwnd(nint hwnd)
    {
        lock (sync)
        {
            EnsureOpen();
            if (overlayHwnd == hwnd) return;
            overlayHwnd = hwnd;
            pipeline.InvalidateCaptureGeneration();
            PublishStatus();
        }
    }

    public void SetReplyBarState(nint hwnd, bool visible, bool intersectsCapture)
    {
        lock (sync)
        {
            EnsureOpen();
            replyHwnd = hwnd;
            if (visible && intersectsCapture && !(replyVisible && replyOverlap))
                pipeline.InvalidateCaptureGeneration();
            replyVisible = visible;
            replyOverlap = intersectsCapture;
            ReplyBar.SetWindowHandle(hwnd);
            if (visible && intersectsCapture) transientBlock = CaptureStatus.ReplyBarIntersects;
            else if (transientBlock == CaptureStatus.ReplyBarIntersects) transientBlock = null;
            PublishStatus();
        }
    }

    public void NotifyDisplayChanged()
    {
        lock (sync)
        {
            EnsureOpen();
            capturer.NotifyDisplayChanged();
            PauseFor(CaptureStatus.DisplayChanged);
            PublishStatus();
        }
    }

    public bool ValidateSelectionRect(PhysicalRect rect) =>
        CaptureSelection.IsSizeAllowed(rect.Width, rect.Height, windows.MaxImageDimension) && desktopBounds().Contains(rect);

    public void SaveGameCaptureAnchor(PhysicalRect selectedPhysicalRect)
    {
        lock (sync)
        {
            EnsureOpen();
            var game = games.Find();
            if (!ValidateSelectionRect(selectedPhysicalRect) || game == null || game.IsMinimized ||
                !game.ClientRect.Contains(selectedPhysicalRect))
                throw new ArgumentException("Select a rectangle inside the visible game client.", nameof(selectedPhysicalRect));
            var anchor = new CaptureAnchor(checked(selectedPhysicalRect.X - game.ClientRect.X),
                checked(selectedPhysicalRect.Y - game.ClientRect.Y), selectedPhysicalRect.Width, selectedPhysicalRect.Height,
                game.ClientRect.Width, game.ClientRect.Height);
            UpdateConfig(config with { CaptureAnchor = anchor });
            ResumeAfterCalibration(config.DemoMode == false);
        }
    }

    public void SaveDemoCaptureRect(PhysicalRect selectedPhysicalRect)
    {
        lock (sync)
        {
            EnsureOpen();
            if (!ValidateSelectionRect(selectedPhysicalRect)) throw new ArgumentOutOfRangeException(nameof(selectedPhysicalRect));
            var r = selectedPhysicalRect;
            UpdateConfig(config with { DemoCaptureRect = new(r.X, r.Y, r.Width, r.Height) });
            ResumeAfterCalibration(config.DemoMode);
        }
    }

    private void ResumeAfterCalibration(bool active)
    {
        if (active && pauseReason != null) { paused = false; pauseReason = null; }
        PublishStatus();
    }

    public void UpdateConfig(AppConfig next)
    {
        lock (sync)
        {
            EnsureOpen();
            ValidateConfig(next);
            bool newEpoch = config.DemoMode != next.DemoMode ||
                (next.DemoMode ? config.DemoCaptureRect != next.DemoCaptureRect : config.CaptureAnchor != next.CaptureAnchor);
            bool languagesChanged = !config.OcrLanguagePriority.SequenceEqual(next.OcrLanguagePriority);
            store.Save(next);
            policy.UpdatePolicy(next);
            if (newEpoch) ResetHistory();
            else if (languagesChanged || config.OcrEngineMode != next.OcrEngineMode) pipeline.InvalidateCaptureGeneration();
            if (config.DemoMode != next.DemoMode) lastGamePid = null;
            if (languagesChanged) windows.SetLanguagePriority(next.OcrLanguagePriority);
            engines.Mode = next.OcrEngineMode;
            pipeline.SetMaxVisibleLines(next.MaxVisibleLines);
            config = next;
            if (!string.IsNullOrWhiteSpace(next.Filters.DisplayName)) suggestedName = null;
            PublishVisible();
            PublishStatus();
        }
    }

    private static void ValidateConfig(AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(config.Filters);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(config.MaxVisibleLines);
        if (config.OcrLanguagePriority.IsDefault) throw new ArgumentException("Missing OCR language priority.");
        PolicyGate.ValidateConfiguration(config);
    }

    public void ClearHistory()
    {
        lock (sync) { EnsureOpen(); ResetHistory(); PublishStatus(); }
    }

    private void ResetHistory()
    {
        pipeline.ResetEpoch();
        suggestedName = null;
        observedRect = null;
        captureBlock = null;
        if (lastLanguage != DetectedLanguage.English) SetSpeaker(DetectedLanguage.English);
        PublishVisible();
    }

    public void BindSuggestedDisplayName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lock (sync) UpdateConfig(config with { Filters = config.Filters with { DisplayName = name.Trim() } });
    }

    public async Task<SandboxTranslation> SandboxTranslateAsync(string inputLine, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        PolicySnapshot snapshot;
        CancellationToken token;
        lock (sync) { EnsureOpen(); snapshot = policy.Snapshot; token = lifetime.Token; }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, token);
        // The typed sandbox simulates an enabled team-color row and uses the real filtering rules.
        var line = new OcrLine(inputLine, new RectD(0, 0, 1, 1), ChatChannel.Team, 1);
        var parsed = OwChatParser.Parse(LineMerger.Merge([line])[0], snapshot.Config.Filters);
        if (parsed == null || parsed.Status != MessageStatus.Pending) return new(parsed, null);
        var request = new TranslationRequest(parsed.Body, parsed.SourceLang, DetectedLanguage.Chinese,
            TranslationDirection.Incoming, snapshot.Generation);
        return new(parsed, await translator.TranslateAsync(request, TimeSpan.FromSeconds(3), linked.Token).ConfigureAwait(false));
    }

    public async Task<bool> TestConnectivityAsync(CancellationToken ct = default)
    {
        CancellationToken token;
        lock (sync) { EnsureOpen(); token = lifetime.Token; }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, token);
        return await translator.TestConnectivityAsync(linked.Token).ConfigureAwait(false);
    }

    public async Task<OcrEngineState> RedetectOneOcrAsync(CancellationToken ct = default)
    {
        CancellationToken token;
        lock (sync) { EnsureOpen(); token = lifetime.Token; }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, token);
        await redetection.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            OneOcrWorkerClient old, fresh;
            lock (sync)
            {
                EnsureOpen();
                redetecting = true;
                pipeline.InvalidateCaptureGeneration();
                old = worker;
                fresh = worker = new(appExe, runtimeLocator);
                engines.ReplaceOneOcr(fresh);
            }
            await Task.Run(old.Dispose).ConfigureAwait(false);
            // Source may have changed since the previous attempt. Only clear the selected fingerprint.
            try
            {
                await Task.Run(() => runtimeLocator.ClearIncompatible(runtimeLocator.Locate().Fingerprint), linked.Token)
                    .ConfigureAwait(false);
            }
            catch (FileNotFoundException) { /* StartAsync exposes the missing-runtime diagnosis. */ }
            await fresh.StartAsync(linked.Token).ConfigureAwait(false);
            return fresh.State;
        }
        finally
        {
            lock (sync) { redetecting = false; if (!disposed) PublishStatus(); }
            redetection.Release();
        }
    }

    public IReadOnlyList<GlossaryEntry> GetGlossaryEntries() => glossary.Snapshot.Entries;
    public void UpsertGlossaryEntry(GlossaryEntry entry) { lock (sync) { EnsureOpen(); glossary.Upsert(entry); } }
    public bool RemoveGlossaryEntry(string text, DetectedLanguage source, DetectedLanguage target)
    { lock (sync) { EnsureOpen(); return glossary.Remove(text, source, target); } }
    public IReadOnlyList<string> GetInstalledWindowsOcrLanguages() => windows.AvailableLanguages;

    private RuntimeStatusSnapshot BuildStatus()
    {
        var active = engines.ActiveEngine;
        var block = transientBlock ?? captureBlock;
        var state = monitoring == null ? MonitoringState.Stopped : calibrating ? MonitoringState.Calibrating :
            paused ? MonitoringState.Paused : block.HasValue && observationState == MonitoringState.Monitoring ?
                MonitoringState.Blocked : observationState;
        OcrEngineMode? mode = active == null ? null : ReferenceEquals(active, windows) ? OcrEngineMode.WindowsOcr : OcrEngineMode.OneOcr;
        return new(state, paused ? pauseReason : block, foreground, mode, engines.State, config.TranslationMode,
            health, pipeline.CaptureGeneration, pipeline.TimelineEpoch, worker.LastFailure, observedRect);
    }

    private void PublishStatus()
    {
        var snapshot = BuildStatus();
        if (publishedStatus == snapshot) return;
        publishedStatus = snapshot;
        notifications.Writer.TryWrite(() => StatusSnapshotChanged?.Invoke(snapshot));
    }

    private void PublishVisible()
    {
        var next = pipeline.Visible;
        if (visible.SequenceEqual(next)) return;
        visible = next;
        notifications.Writer.TryWrite(() => VisibleLinesChanged?.Invoke(next));
    }

    private void EnsureOpen() => ObjectDisposedException.ThrowIf(disposed, this);

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            monitoring?.Cancel();
            monitoring = null;
            notifications.Writer.TryComplete();
        }
        lifetime.Cancel();
        translator.ProviderObserved -= OnProviderObserved;
        ReplyBar.Dispose();
        pipeline.Dispose();
        worker.Dispose();
        policy.Dispose();
        lifetime.Dispose();
    }
}
