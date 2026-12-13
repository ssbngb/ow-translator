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
    private readonly object settingsWrites = new();
    private readonly ConfigStore store;
    private readonly GlossaryStore glossary;
    private readonly string ocrCacheDirectory;
    private readonly PolicyGate policy;
    private readonly HybridTranslator translator;
    private readonly PipelineCoordinator pipeline;
    private readonly OcrRuntimeManager engines;
    private readonly OcrPatrol patrol;
    private readonly IScreenCapturer capturer;
    private readonly IGameWindowLocator games;
    private readonly WindowsMediaOcrEngine windows;
    private readonly Win32ReplyClipboard? ownedClipboard;
    private readonly IReplyClipboard replyClipboard;
    private readonly Func<bool, OneOcrWorkerClient> createWorker;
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
    private bool disposed, manuallyPaused, calibrating, replyVisible, replyOverlap, redetecting;
    private nint overlayHwnd, replyHwnd;
    private (uint Pid, long StartTime)? lastGame;
    private (uint Pid, long StartTime)? monitoredGame;
    private readonly HashSet<(uint Pid, long StartTime)> manuallyStoppedGames = [];
    private CaptureAnchor? activeAnchor;
    private CancellationTokenSource? autoMonitor;
    private bool gameAnchorSeen;
    private CaptureStatus? recalibrationReason, transientBlock, captureBlock;
    private MonitoringState observationState = MonitoringState.Monitoring;
    private ForegroundState foreground = ForegroundState.ExternalForeground;
    private string? suggestedName;
    private DetectedLanguage lastLanguage = DetectedLanguage.English;
    private PhysicalRect? observedRect;
    private long? desktopFailureAt;
    private long? observedReplySession;
    private static readonly TimeSpan DesktopRetryInterval = TimeSpan.FromMilliseconds(500);
    internal Task OcrShutdown { get; private set; } = Task.CompletedTask;
    internal Task ClipboardShutdown => ownedClipboard?.ShutdownCompletion ?? Task.CompletedTask;

    public AppRuntimeHost(string? configPath = null, string? glossaryPath = null)
        : this(new ConfigStore(configPath), new GlossaryStore(glossaryPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OWTranslator", "glossary.json")),
            TimeProvider.System, new GameWindowLocator(), null, null, null, DisplayWorkAreaProvider.GetVirtualDesktopBounds) { }

    internal AppRuntimeHost(ConfigStore store, GlossaryStore glossary, TimeProvider clock, IGameWindowLocator games,
        IScreenCapturer? capturer, WindowsMediaOcrEngine? windows, IOcrEngine? oneOcr, Func<PhysicalRect> desktopBounds,
        IReplyClipboard? clipboard = null, IForegroundWindowService? foregroundService = null,
        ITranslator? replyTranslator = null, Func<bool, OneOcrWorkerClient>? createWorker = null)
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
        pipeline = new(policy, translator, clock, source =>
        {
            if (source != null) _ = CancelCaptureAsync(source);
        });
        this.capturer = capturer ?? new BitBltScreenCapturer(new Win32WindowMonitor(), clock);
        this.windows = windows ?? new WindowsMediaOcrEngine(config.OcrLanguagePriority);
        string appExe = Path.Combine(AppContext.BaseDirectory, "OwTranslator.App.exe");
        var runtimeLocator = new OneOcrRuntimeLocator();
        ocrCacheDirectory = runtimeLocator.CacheDirectory;
        this.createWorker = createWorker ?? (recheck => new(appExe, runtimeLocator, recheck));
        worker = this.createWorker(false);
        engines = new(oneOcr ?? worker, this.windows, config.OcrEngineMode);
        patrol = new(pipeline, this.capturer, engines);
        if (clipboard == null) ownedClipboard = new();
        replyClipboard = clipboard ?? ownedClipboard!;
        ReplyBar = new(replyTranslator ?? translator, replyClipboard, foregroundService ?? new Win32ForegroundWindowService(),
            () => policy.Snapshot.Generation, pipeline.RecordCopiedReply, () => pipeline.NowMs, clock,
            notify => notifications.Writer.TryWrite(notify), () => HybridTranslator.RequestBudget(policy.Snapshot.Config));
        _ = DeliverNotificationsAsync();
    }

    public ReplyBarController ReplyBar { get; }
    public string? StartupRecoveryNotice => (store.RecoveryNotice, glossary.RecoveryNotice) switch
    {
        (null, var notice) => notice,
        (var notice, null) => notice,
        (var first, var second) => first + Environment.NewLine + second
    };
    public AppConfig Config { get { lock (sync) return config; } }
    public RuntimeStatusSnapshot Status { get { lock (sync) return BuildStatus(); } }
    public IReadOnlyList<ChatMessage> VisibleLines { get { lock (sync) return visible; } }
    public IReadOnlyList<TranslationHistoryEntry> History => pipeline.History;
    public PhysicalRect? CurrentCaptureRect { get { lock (sync) return observedRect; } }
    public string? SuggestedDisplayName { get { lock (sync) return suggestedName; } }
    public DetectedLanguage LastSpeakerLanguage { get { lock (sync) return lastLanguage; } }
    public event Action<IReadOnlyList<ChatMessage>>? VisibleLinesChanged;
    public event Action? HistoryChanged;
    public event Action<RuntimeStatusSnapshot>? StatusSnapshotChanged;
    public event Action<string>? SuggestedDisplayNameChanged;
    public event Action<DetectedLanguage>? LastSpeakerLanguageChanged;

    // CancelAsync marks the token immediately. Pipe disposal and other callbacks run off the host lock.
    private static async Task CancelCaptureAsync(CancellationTokenSource source)
    {
        try { await source.CancelAsync().ConfigureAwait(false); }
        catch (AggregateException error) { System.Diagnostics.Trace.TraceError("Capture cancellation failed ({0}).", error.GetType().Name); }
        finally { source.Dispose(); }
    }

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
            GameWindowInfo? game = null;
            if (!config.DemoMode)
            {
                try { game = games.Find(); }
                catch (Exception error) when (error is Win32Exception or InvalidOperationException or IOException) { }
                if (game != null) manuallyStoppedGames.RemoveWhere(stopped => Matches(stopped, game));
            }
            StartMonitoringLocked(game);
        }
    }

    private void StartMonitoringLocked(GameWindowInfo? game)
    {
        monitoredGame = game?.ProcessIdentity;
        desktopFailureAt = null;
        if (captureBlock == CaptureStatus.DesktopUnavailable) captureBlock = null;
        var run = monitoring = new();
        _ = Task.Run(() => MonitorAsync(run));
        PublishStatus();
    }

    public void StopMonitoring()
    {
        lock (sync)
        {
            EnsureOpen();
            if (monitoring == null) return;
            if (!config.DemoMode && monitoredGame is { Pid: > 0 } stopped)
                manuallyStoppedGames.Add(stopped);
            monitoring.Cancel();
            monitoring = null;
            pipeline.InvalidateCaptureGeneration();
            PublishStatus();
        }
    }

    internal void ConfigureAutoMonitoring()
    {
        lock (sync)
        {
            EnsureOpen();
            bool enabled = config.HasAcceptedPrivacyNotice && config.AutoMonitorOnGameLaunch && !config.DemoMode;
            if (enabled == (autoMonitor != null)) return;
            if (enabled)
            {
                var run = autoMonitor = new();
                _ = Task.Run(() => WatchForGameAsync(run));
            }
            else
            {
                autoMonitor?.Cancel();
                autoMonitor = null;
            }
        }
    }

    private async Task WatchForGameAsync(CancellationTokenSource run)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2.5), clock);
            do
            {
                lock (sync)
                {
                    if (autoMonitor != run || run.IsCancellationRequested) return;
                    TryAutoStart();
                }
            }
            while (await timer.WaitForNextTickAsync(run.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested) { }
        finally
        {
            lock (sync)
            {
                if (autoMonitor == run) autoMonitor = null;
                run.Dispose();
            }
        }
    }

    internal bool TryAutoStart()
    {
        lock (sync)
        {
            if (disposed || monitoring != null || calibrating || manuallyPaused || config.DemoMode ||
                !config.AutoMonitorOnGameLaunch || !config.HasAcceptedPrivacyNotice) return false;
            try
            {
                PruneStoppedGames();
                if (games.Find(candidate => !candidate.IsMinimized && !IsManuallyStopped(candidate) &&
                    IsUsableGameAnchor(config.FindCaptureAnchor(candidate.ClientRect.Width, candidate.ClientRect.Height),
                        candidate)) is not { } game) return false;
                StartMonitoringLocked(game);
                return true;
            }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException or OverflowException or IOException)
            {
                return false;
            }
        }
    }

    private void PruneStoppedGames() =>
        manuallyStoppedGames.RemoveWhere(stopped => games.HasExited(stopped.Pid, stopped.StartTime));

    private bool IsManuallyStopped(GameWindowInfo game) => manuallyStoppedGames.Any(stopped => Matches(stopped, game));

    private static bool Matches((uint Pid, long StartTime) stopped, GameWindowInfo game) =>
        game.ProcessId == stopped.Pid && (stopped.StartTime == 0 || game.ProcessStartedAtUtcTicks == 0 ||
            game.ProcessStartedAtUtcTicks == stopped.StartTime);

    private async Task MonitorAsync(CancellationTokenSource run)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50), clock);
            do
            {
                long? lostReplySession;
                lock (sync)
                {
                    if (disposed || monitoring != run) return;
                    Poll(out lostReplySession);
                }
                if (lostReplySession.HasValue) ReplyBar.OnExternalDeactivate(lostReplySession.Value);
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

    private void Poll(out long? lostReplySession)
    {
        lostReplySession = null;
        try
        {
            if (!config.DemoMode) PruneStoppedGames();
            var game = config.DemoMode ? games.Find() : games.Find(candidate => !IsManuallyStopped(candidate));
            if (!config.DemoMode && game != null) monitoredGame = game.ProcessIdentity;
            var currentForeground = games.GetForegroundState(game?.Handle ?? 0, replyVisible ? replyHwnd : 0);
            if (currentForeground == ForegroundState.ReplyBarForeground)
                observedReplySession = ReplyBar.Snapshot.SessionId;
            else
            {
                if (currentForeground == ForegroundState.ExternalForeground) lostReplySession = observedReplySession;
                observedReplySession = null;
            }
            if (currentForeground != foreground)
            {
                foreground = currentForeground;
                ReplyBar.SetForegroundState(foreground);
            }
            uint pid = game?.ProcessId ?? 0;
            if (!config.DemoMode && lastGame is { } previous &&
                (game != null ? !Matches(previous, game) : games.HasExited(previous.Pid, previous.StartTime)))
            {
                ResetHistory();
                lastGame = null;
                activeAnchor = null;
                gameAnchorSeen = false;
            }
            if (!config.DemoMode && game != null && (!lastGame.HasValue || game.ProcessStartedAtUtcTicks != 0))
                lastGame = game.ProcessIdentity;
            bool windowDisappeared = game == null && lastGame.HasValue && observationState != MonitoringState.WaitingForGame;
            var anchor = config.DemoMode && config.DemoCaptureRect is { } demo
                ? new CaptureAnchor(demo.X, demo.Y, demo.Width, demo.Height, 0, 0)
                : !config.DemoMode && game is { IsMinimized: false }
                    ? config.FindCaptureAnchor(game.ClientRect.Width, game.ClientRect.Height) :
                    !config.DemoMode && game?.IsMinimized == true ? activeAnchor ?? config.CaptureAnchor : null;
            if (!config.DemoMode && game is { IsMinimized: false })
            {
                if (IsUsableGameAnchor(anchor, game))
                {
                    bool switchedAnchor = activeAnchor != anchor;
                    if (switchedAnchor && (gameAnchorSeen || recalibrationReason.HasValue))
                        pipeline.InvalidateCaptureGeneration();
                    if (recalibrationReason is CaptureStatus.ClientSizeChanged or CaptureStatus.DisplayChanged ||
                        switchedAnchor && recalibrationReason == CaptureStatus.InvalidSelection)
                        recalibrationReason = null;
                    activeAnchor = anchor;
                }
                else if (config.CaptureAnchor != null || config.CaptureAnchors.Count != 0)
                {
                    if (anchor != null) activeAnchor = null;
                    PauseFor(anchor == null ? CaptureStatus.ClientSizeChanged : CaptureStatus.InvalidSelection);
                    anchor = null;
                }
                gameAnchorSeen = true;
            }
            observedRect = GetObservedRect(anchor, game);
            observationState = !config.DemoMode && game == null ? MonitoringState.WaitingForGame :
                anchor == null ? MonitoringState.WaitingForSelection : MonitoringState.Monitoring;
            CaptureStatus? block = !config.DemoMode && game?.IsMinimized == true ? CaptureStatus.GameMinimized :
                replyVisible && replyOverlap ? CaptureStatus.ReplyBarIntersects :
                !config.DemoMode && foreground == ForegroundState.ExternalForeground ? CaptureStatus.ExternalForeground : null;
            if (windowDisappeared || block != transientBlock && block.HasValue) pipeline.InvalidateCaptureGeneration();
            transientBlock = block;
            if (manuallyPaused || recalibrationReason.HasValue || calibrating || redetecting ||
                observationState != MonitoringState.Monitoring || block.HasValue ||
                desktopFailureAt is long failedAt && clock.GetElapsedTime(failedAt) < DesktopRetryInterval)
            {
                PublishStatus();
                return;
            }
            var engine = engines.ActiveEngine;
            if (ReferenceEquals(engine, worker) && worker.NeedsStartup && activeTicks.Add(worker))
                _ = WarmUpAsync(worker, lifetime.Token);
            else if (engine != null && engine.State == OcrEngineState.Ready && activeTicks.Add(engine))
            {
                var selection = new CaptureSelection(anchor!, game?.Handle ?? 0, pid, windows.MaxImageDimension,
                    capturer.DisplayGeneration, config.DemoMode, replyVisible ? replyHwnd : 0, overlayHwnd);
                var permit = pipeline.CheckCapture(new(DemoMode: selection.DemoMode, ForegroundState: foreground),
                    engine, engine.State);
                long epoch = pipeline.TimelineEpoch;
                _ = Task.Run(() => ObserveAsync(engine, selection, permit, epoch));
            }
            PublishStatus();
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or OverflowException or IOException)
        {
            DeferDesktopCapture();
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

    private bool IsUsableGameAnchor(CaptureAnchor? anchor, GameWindowInfo game) =>
        anchor != null && GetObservedRect(anchor, game) is { } rect && game.ClientRect.Contains(rect) &&
        ValidateSelectionRect(rect);

    private async Task WarmUpAsync(OneOcrWorkerClient candidate, CancellationToken token)
    {
        try { await candidate.StartAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) { /* Shutdown or replacement of the worker. */ }
        catch (ObjectDisposedException) { }
        finally { lock (sync) { activeTicks.Remove(candidate); if (!disposed) PublishStatus(); } }
    }

    private async Task ObserveAsync(IOcrEngine engine, CaptureSelection selection, CapturePermit? permit, long epoch)
    {
        try
        {
            var result = await patrol.TickAsync(selection, engine, permit)
                .ConfigureAwait(false);
            lock (sync)
            {
                if (disposed || epoch != pipeline.TimelineEpoch) return;
                var status = result.CaptureStatus;
                if (permit != null && status.HasValue && pipeline.CaptureGeneration !=
                    permit.CaptureGeneration + (status == CaptureStatus.Captured ? 0 : 1)) status = null;
                if (status is CaptureStatus.InvalidSelection or CaptureStatus.ClientSizeChanged or CaptureStatus.DisplayChanged)
                    PauseFor(status.Value);
                else if (status == CaptureStatus.DesktopUnavailable) DeferDesktopCapture();
                else if (status is CaptureStatus.Occluded or CaptureStatus.ReplyBarIntersects or
                    CaptureStatus.ChangedDuringCapture or CaptureStatus.GameHidden or CaptureStatus.GameMinimized or CaptureStatus.ExternalForeground)
                    captureBlock = status;
                else if (status == CaptureStatus.Captured)
                {
                    captureBlock = null;
                    desktopFailureAt = null;
                }
                foreach (var commit in result.Commits) AcceptCommit(commit);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { }
        catch (Exception)
        {
            lock (sync)
                if (!disposed && epoch == pipeline.TimelineEpoch && permit?.CaptureGeneration == pipeline.CaptureGeneration)
                    DeferDesktopCapture();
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
        if (!commit.SuppressAutoTargetLangUpdate &&
            commit.Message.Status is not (MessageStatus.SuppressedSelfEcho or MessageStatus.SkippedLocal) &&
            !string.IsNullOrWhiteSpace(commit.Message.SenderName) &&
            language is DetectedLanguage.English or DetectedLanguage.Korean or DetectedLanguage.Japanese && language != lastLanguage)
            SetSpeaker(language);
        _ = OnCompletionAsync(item);
    }

    private async Task OnCompletionAsync(PipelineCommit item)
    {
        var message = await item.Completion.ConfigureAwait(false);
        lock (sync)
            if (!disposed && message.TimelineEpoch == pipeline.TimelineEpoch)
            {
                PublishVisible();
                if (message.Status == MessageStatus.Translated)
                    notifications.Writer.TryWrite(() => HistoryChanged?.Invoke());
            }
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
            if (calibrating || recalibrationReason.HasValue) return;
            manuallyPaused = !manuallyPaused;
            pipeline.InvalidateCaptureGeneration();
            PublishStatus();
        }
    }

    private void PauseFor(CaptureStatus reason)
    {
        if (!recalibrationReason.HasValue) pipeline.InvalidateCaptureGeneration();
        recalibrationReason = reason;
    }

    private void DeferDesktopCapture()
    {
        if (captureBlock != CaptureStatus.DesktopUnavailable) pipeline.InvalidateCaptureGeneration();
        captureBlock = CaptureStatus.DesktopUnavailable;
        desktopFailureAt = clock.GetTimestamp();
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
            if (config.DemoMode) PauseFor(CaptureStatus.DisplayChanged);
            else
            {
                observedRect = null;
                if (recalibrationReason == CaptureStatus.InvalidSelection) recalibrationReason = null;
                pipeline.InvalidateCaptureGeneration();
            }
            PublishStatus();
        }
    }

    public bool ValidateSelectionRect(PhysicalRect rect) =>
        CaptureSelection.IsSizeAllowed(rect.Width, rect.Height, windows.MaxImageDimension) && desktopBounds().Contains(rect);

    public void SaveGameCaptureAnchor(PhysicalRect selectedPhysicalRect)
    {
        UpdateConfig(current =>
        {
            var game = games.Find();
            if (!ValidateSelectionRect(selectedPhysicalRect) || game == null || game.IsMinimized ||
                !game.ClientRect.Contains(selectedPhysicalRect))
                throw new ArgumentException("Select a rectangle inside the visible game client.", nameof(selectedPhysicalRect));
            var anchor = new CaptureAnchor(checked(selectedPhysicalRect.X - game.ClientRect.X),
                checked(selectedPhysicalRect.Y - game.ClientRect.Y), selectedPhysicalRect.Width, selectedPhysicalRect.Height,
                game.ClientRect.Width, game.ClientRect.Height);
            return current.WithCaptureAnchor(anchor);
        }, calibratedDemoMode: false);
    }

    public void SaveDemoCaptureRect(PhysicalRect selectedPhysicalRect)
    {
        UpdateConfig(current =>
        {
            if (!ValidateSelectionRect(selectedPhysicalRect)) throw new ArgumentOutOfRangeException(nameof(selectedPhysicalRect));
            var r = selectedPhysicalRect;
            return current with { DemoCaptureRect = new(r.X, r.Y, r.Width, r.Height) };
        }, calibratedDemoMode: true);
    }

    public void UpdateConfig(AppConfig next) => UpdateConfig(_ => next);

    private void UpdateConfig(Func<AppConfig, AppConfig> change, bool? calibratedDemoMode = null)
    {
        Action? retire = null;
        try
        {
            lock (settingsWrites)
            {
                AppConfig next;
                lock (sync) { EnsureOpen(); next = change(config); }
                next = ConfigStore.NormalizeAnchors(next);
                ValidateConfig(next);
                store.Save(next);
                lock (sync)
                {
                    bool newEpoch = config.DemoMode != next.DemoMode ||
                        (next.DemoMode ? config.DemoCaptureRect != next.DemoCaptureRect :
                            config.CaptureAnchor != next.CaptureAnchor || config.CaptureAnchors != next.CaptureAnchors);
                    bool languagesChanged = !config.OcrLanguagePriority.SequenceEqual(next.OcrLanguagePriority);
                    retire = pipeline.ApplyConfiguration(next);
                    if (newEpoch) ResetHistory();
                    else if (languagesChanged || config.OcrEngineMode != next.OcrEngineMode) pipeline.InvalidateCaptureGeneration();
                    if (newEpoch) { activeAnchor = null; gameAnchorSeen = false; }
                    if (config.DemoMode != next.DemoMode) lastGame = monitoredGame = null;
                    if (languagesChanged) windows.SetLanguagePriority(next.OcrLanguagePriority);
                    engines.Mode = next.OcrEngineMode;
                    pipeline.SetMaxVisibleLines(next.MaxVisibleLines);
                    config = next;
                    if (!string.IsNullOrWhiteSpace(next.Filters.DisplayName)) suggestedName = null;
                    if (calibratedDemoMode == next.DemoMode) recalibrationReason = null;
                    PublishVisible();
                    PublishStatus();
                }
            }
        }
        finally { retire?.Invoke(); }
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
        notifications.Writer.TryWrite(() => HistoryChanged?.Invoke());
    }

    public async Task<bool> CopyHistoryAsync(TranslationHistoryEntry entry, bool translation)
    {
        bool CanCommit() => !disposed && entry.Message.TimelineEpoch == pipeline.TimelineEpoch;
        string? text = translation ? entry.Message.TranslatedText : entry.Message.Body;
        if (string.IsNullOrWhiteSpace(text)) return false;
        lock (sync) if (!CanCommit()) return false;
        return await replyClipboard.TrySetTextOrderedAsync(0, text, sync, CanCommit).ConfigureAwait(false) ==
            ClipboardWriteResult.Success;
    }

    public void BindSuggestedDisplayName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        UpdateConfig(current => current with { Filters = current.Filters with { DisplayName = name.Trim() } });
    }

    public async Task<SandboxTranslation> SandboxTranslateAsync(string inputLine, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        PolicySnapshot snapshot;
        CancellationToken token;
        lock (sync) { EnsureOpen(); snapshot = policy.Snapshot; token = lifetime.Token; }
        inputLine = inputLine.Trim();
        if (inputLine.IndexOfAny(['\r', '\n', '\v', '\f', '\u0085', '\u2028', '\u2029', '\0']) >= 0)
            return new(null, null);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, token);
        // Manual text can be tried without a player prefix. Recognized events and damaged prefixes remain local.
        var line = new OcrLine(inputLine, new RectD(0, 0, 1, 1), ChatChannel.Team, 1);
        var parsed = OwChatParser.Parse(LineMerger.Merge([line])[0], snapshot.Config.Filters, ChatParseMode.Sandbox);
        if (parsed == null || parsed.Status != MessageStatus.Pending) return new(parsed, null);
        var request = new TranslationRequest(parsed.Body, parsed.SourceLang, DetectedLanguage.Chinese,
            TranslationDirection.Incoming, snapshot.Generation);
        return new(parsed, await translator.TranslateAsync(request, HybridTranslator.RequestBudget(snapshot.Config), linked.Token)
            .ConfigureAwait(false));
    }

    public async Task<bool> TestConnectivityAsync(CancellationToken ct = default)
    {
        CancellationToken token;
        lock (sync) { EnsureOpen(); token = lifetime.Token; }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, token);
        return await translator.TestConnectivityAsync(linked.Token).ConfigureAwait(false);
    }

    internal async Task<bool> TestDraftConnectivityAsync(AppConfig draft)
    {
        CancellationToken token;
        lock (sync) { EnsureOpen(); token = lifetime.Token; }
        ValidateConfig(draft);
        using var probePolicy = new PolicyGate(draft, timeProvider: clock);
        var probe = new HybridTranslator(probePolicy, glossary, clock);
        return await probe.TestConnectivityAsync(token).ConfigureAwait(false);
    }

    public async Task<OcrEngineState> RedetectOneOcrAsync(CancellationToken ct = default)
    {
        CancellationToken token;
        lock (sync) { EnsureOpen(); token = lifetime.Token; }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, token);
        await redetection.WaitAsync(linked.Token).ConfigureAwait(false);
        OneOcrWorkerClient? candidate = null;
        try
        {
            Task pendingFingerprint;
            lock (sync)
            {
                EnsureOpen();
                redetecting = true;
                pipeline.InvalidateCaptureGeneration();
                pendingFingerprint = worker.WaitForFaultRegistrationAsync(linked.Token);
            }
            await pendingFingerprint.ConfigureAwait(false);
            candidate = createWorker(true);
            await candidate.StartAsync(linked.Token).ConfigureAwait(false);
            OneOcrWorkerClient previous;
            OcrEngineState state;
            lock (sync)
            {
                linked.Token.ThrowIfCancellationRequested();
                EnsureOpen();
                previous = worker;
                worker = candidate;
                engines.ReplaceOneOcr(worker);
                state = worker.State;
                candidate = null;
            }
            await previous.DisposeAsync().ConfigureAwait(false);
            return state;
        }
        finally
        {
            try { if (candidate != null) await candidate.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                lock (sync) { redetecting = false; if (!disposed) PublishStatus(); }
                redetection.Release();
            }
        }
    }

    public IReadOnlyList<GlossaryEntry> GetGlossaryEntries() => glossary.Snapshot.Entries;
    public void UpsertGlossaryEntry(GlossaryEntry entry)
    { lock (settingsWrites) { lock (sync) EnsureOpen(); glossary.Upsert(entry); } }
    public bool RemoveGlossaryEntry(string text, DetectedLanguage source, DetectedLanguage target)
    { lock (settingsWrites) { lock (sync) EnsureOpen(); return glossary.Remove(text, source, target); } }
    public int ImportGlossary(string path)
    { lock (settingsWrites) { lock (sync) EnsureOpen(); return glossary.Import(path); } }
    public int ExportGlossary(string path, bool changesOnly)
    {
        lock (settingsWrites)
        {
            lock (sync) EnsureOpen();
            var target = AtomicJsonFile.ValidateExportPath(path, [store.FilePath, glossary.FilePath], ocrCacheDirectory);
            return glossary.Export(target, changesOnly);
        }
    }
    public void RestoreGlossary()
    { lock (settingsWrites) { lock (sync) EnsureOpen(); glossary.RestoreDefaults(); } }
    public bool RestoreGlossaryEntry(GlossaryEntry entry)
    { lock (settingsWrites) { lock (sync) EnsureOpen(); return glossary.RestoreDefaultEntry(entry.Source, entry.SourceLang, entry.TargetLang); } }
    public IReadOnlyList<string> GetInstalledWindowsOcrLanguages() => windows.AvailableLanguages;
    public void RefreshWindowsOcrLanguages()
    {
        windows.RefreshAvailableLanguages();
        lock (sync) { EnsureOpen(); pipeline.InvalidateCaptureGeneration(); PublishStatus(); }
    }

    private RuntimeStatusSnapshot BuildStatus()
    {
        var active = engines.ActiveEngine;
        var block = transientBlock ?? captureBlock;
        bool paused = manuallyPaused || recalibrationReason.HasValue;
        var state = monitoring == null ? MonitoringState.Stopped : calibrating ? MonitoringState.Calibrating :
            paused ? MonitoringState.Paused : block.HasValue && observationState == MonitoringState.Monitoring ?
                MonitoringState.Blocked : observationState;
        OcrEngineMode? mode = active == null ? null : ReferenceEquals(active, windows) ? OcrEngineMode.WindowsOcr : OcrEngineMode.OneOcr;
        return new(state, paused ? recalibrationReason : block, foreground, mode, engines.State, config.TranslationMode,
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
        OneOcrWorkerClient ownedWorker;
        lock (settingsWrites)
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            ownedWorker = worker;
            monitoring?.Cancel();
            monitoring = null;
            autoMonitor?.Cancel();
            autoMonitor = null;
            visible = [];
            notifications.Writer.TryComplete();
        }
        Task cancellation = lifetime.CancelAsync();
        translator.ProviderObserved -= OnProviderObserved;
        ReplyBar.Dispose();
        ownedClipboard?.Dispose();
        pipeline.Dispose();
        OcrShutdown = FinishOcrShutdownAsync(ownedWorker, cancellation);
        policy.Dispose();
    }

    private async Task FinishOcrShutdownAsync(OneOcrWorkerClient ownedWorker, Task cancellation)
    {
        try
        {
            await Task.WhenAll(cancellation, ownedWorker.DisposeAsync().AsTask()).ConfigureAwait(false);
            await redetection.WaitAsync().ConfigureAwait(false);
            redetection.Release();
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceInformation("OCR shutdown settled ({0}).", error.GetType().Name);
        }
        finally { lifetime.Dispose(); }
    }
}
