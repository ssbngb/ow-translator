using System.ComponentModel;
using System.IO;
using System.Windows.Media.Imaging;
using static OwTranslator.App.Runtime.SettingsCommit;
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
using OwTranslator.Ocr.RapidOcr;
using OwTranslator.Ocr.WinOcr;

namespace OwTranslator.App.Runtime;

public sealed class AppRuntimeHost : IDisposable
{
    private readonly object sync = new();
    private readonly ShutdownBarrier shutdown = new();
    internal Task<bool> ShutdownCompletion => shutdown.Completion;
    private readonly object settingsWrites = new();
    private readonly ConfigStore store;
    private readonly GlossaryStore glossary;
    private readonly string ocrCacheDirectory;
    private readonly string diagnosticsDirectory;
    private readonly PolicyGate policy;
    private readonly HybridTranslator translator;
    private readonly PipelineCoordinator pipeline;
    private readonly OcrRuntimeManager engines;
    private readonly OcrPatrol patrol;
    private readonly IScreenCapturer capturer;
    private readonly IDisposable? ownedCapturer;
    private readonly IGameWindowLocator games;
    private readonly WindowsMediaOcrEngine windows;
    private readonly string appExePath;
    private readonly string rapidOcrPackDirectory;
    private readonly SemaphoreSlim packOperations = new(1, 1);
    private IOcrEngine? rapidOcr;
    private RapidOcrWorkerClient? ownedRapidWorker;
    private RapidOcrPackStatus rapidPackStatus;
    private readonly Win32ReplyClipboard? ownedClipboard;
    private readonly IReplyClipboard replyClipboard;
    private readonly Func<bool, OneOcrWorkerClient> createWorker;
    private OneOcrWorkerClient worker;
    private readonly TimeProvider clock;
    private readonly Func<PhysicalRect> desktopBounds;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim redetection = new(1, 1);
    private readonly UiPublisher projections = new();
    private readonly MonitoringSession monitoring, autoMonitor;
    private AppConfig config;
    private bool autoMonitoringConfigured;
    private ProviderHealth health = new();
    private int? lastObservedWorkerPid;
    private RuntimeStatusSnapshot? publishedStatus;
    private IReadOnlyList<ChatMessage> visible = [];
    private bool disposed, manuallyPaused, calibrating, replyVisible, replyOverlap, redetecting;
    private nint overlayHwnd, replyHwnd;
    private (uint Pid, long StartTime)? lastGame;
    private (uint Pid, long StartTime)? monitoredGame;
    private readonly HashSet<(uint Pid, long StartTime)> manuallyStoppedGames = [];
    private readonly record struct CaptureGeometry(bool Demo, CaptureAnchor Anchor, PhysicalRect Region,
        long DisplayGeneration, int MaxDimension);
    private CaptureGeometry? checkedGeometry;
    private CaptureStatus? recalibrationReason, transientBlock, captureBlock;
    private string? captureBlockProcess;
    private MonitoringState observationState = MonitoringState.Monitoring;
    private ForegroundState foreground = ForegroundState.ExternalForeground;
    private string? suggestedName;
    private long viewRevision;
    internal sealed record ViewSnapshot(long Epoch, long Revision, IReadOnlyList<ChatMessage> Lines, string? SuggestedName);
    internal void RecordOverlayUpdate(ViewSnapshot view) => pipeline.Trace?.Write("overlay", new { view.Epoch,
        seqs = view.Lines.Select(m => m.Seq).ToArray() });
    internal void RecordOverlayVisibility(bool visible, bool fading) =>
        pipeline.Trace?.Write("overlay", new { visible, fading });
    internal ViewSnapshot View
    {
        get { lock (sync) return new(pipeline.TimelineEpoch, viewRevision, visible, suggestedName); }
    }
    internal event Action? SuggestionInvalidated;
    private void ClearSuggestion()
    {
        suggestedName = null;
        viewRevision++;
        projections.Post("suggestion", () => SuggestionInvalidated?.Invoke());
    }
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
            TimeProvider.System, new GameWindowLocator(), null, null, null, DisplayWorkAreaProvider.GetVirtualDesktopBounds,
            monitorBounds: Win32WindowMonitor.ReadMonitors,
            recording: FieldRecording.FromSetting(Environment.GetEnvironmentVariable("OWTRANSLATOR_RECORD"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "OWTranslator", "Diagnostics", $"{DateTimeOffset.Now:yyyyMMdd-HHmmss-fff}-{Environment.ProcessId}"),
                TimeProvider.System, EncodePng)) { }

    internal AppRuntimeHost(ConfigStore store, GlossaryStore glossary, TimeProvider clock, IGameWindowLocator games,
        IScreenCapturer? capturer, WindowsMediaOcrEngine? windows, IOcrEngine? oneOcr, Func<PhysicalRect> desktopBounds,
        IReplyClipboard? clipboard = null, IForegroundWindowService? foregroundService = null,
        ITranslator? replyTranslator = null, Func<bool, OneOcrWorkerClient>? createWorker = null,
        Func<IReadOnlyList<PhysicalRect>>? monitorBounds = null, FieldRecording? recording = null,
        string? diagnosticsDirectory = null, IOcrEngine? rapidOcr = null)
    {
        this.store = store;
        this.glossary = glossary;
        this.clock = clock;
        this.games = games;
        this.desktopBounds = desktopBounds;
        this.monitorBounds = monitorBounds;
        this.diagnosticsDirectory = diagnosticsDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OWTranslator", "Diagnostics");
        DiskFeedbackStore.CleanupOrphanedSessions(this.diagnosticsDirectory);
        config = store.Load();
        ValidateConfig(config);
        monitoring = new(sync, clock, TimeSpan.FromMilliseconds(50));
        autoMonitor = new(sync, clock, TimeSpan.FromMilliseconds(2500));
        policy = new(config, diagnostics: new Diagnostics(this), timeProvider: clock);
        translator = new(policy, glossary, clock);
        translator.ProviderObserved += OnProviderObserved;
        pipeline = new(policy, translator, clock, source =>
        {
            if (source != null) shutdown.Track(CancelCaptureAsync(source));
        }) { Recording = recording };
        detailedLog = recording;
        if (capturer == null)
        {
            var created = new BitBltScreenCapturer(new Win32WindowMonitor(), clock);
            this.capturer = created;
            ownedCapturer = created;
        }
        else this.capturer = capturer;
        this.windows = windows ?? new WindowsMediaOcrEngine(config.OcrLanguagePriority);
        appExePath = Path.Combine(AppContext.BaseDirectory, "OwTranslator.App.exe");
        rapidOcrPackDirectory = RapidOcrPackManifest.DefaultPackDirectory;
        rapidPackStatus = RapidOcrPackValidator.ValidateInstalledPack(rapidOcrPackDirectory);
        if (rapidOcr is null)
        {
            ownedRapidWorker = new RapidOcrWorkerClient(appExePath, rapidOcrPackDirectory);
            this.rapidOcr = ownedRapidWorker;
        }
        else this.rapidOcr = rapidOcr;
        var runtimeLocator = new OneOcrRuntimeLocator();
        ocrCacheDirectory = runtimeLocator.CacheDirectory;
        this.createWorker = createWorker ?? (recheck => new(appExePath, runtimeLocator, recheck));
        worker = this.createWorker(false);
        engines = new(oneOcr ?? worker, this.windows, config.OcrEngineMode, this.rapidOcr);
        patrol = new(pipeline, this.capturer, engines);
        if (clipboard == null) ownedClipboard = new();
        replyClipboard = clipboard ?? ownedClipboard!;
        ReplyBar = new(replyTranslator ?? translator, replyClipboard, foregroundService ?? new Win32ForegroundWindowService(),
            () => policy.Snapshot.Generation, pipeline.RecordCopiedReply, () => pipeline.NowMs, clock,
            projections.Enqueue, () => HybridTranslator.RequestBudget(policy.Snapshot.Config))
        { CurrentEpoch = () => pipeline.TimelineEpoch, RecordInEpoch = pipeline.RecordCopiedReply };
        shutdown.Track(projections.DeliverNotificationsAsync());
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
    internal string DiagnosticsDirectory => diagnosticsDirectory;
    private FieldRecording? basicLog, detailedLog;
    private bool basicEnabled = true;
    private long detailedCapacityBytes = DiskFeedbackStore.DefaultCapacityBytes;
    private ScreenshotCaptureMode detailedScreenshotMode = ScreenshotCaptureMode.SmartKeyframe;
    private string? lastExportedFeedbackPath;
    private (string Kind, string Key, long Timestamp)? lastPollTrace;
    private long? lastSample;
    internal bool BasicEnabled { get { lock (sync) return basicEnabled; } }
    internal bool ScreenshotsEnabled { get { lock (sync) return detailedLog?.Screenshots == true; } }
    internal bool LegacyRecording { get { lock (sync) return detailedLog?.Legacy == true; } }
    internal long DetailedCapacityBytes { get { lock (sync) return detailedCapacityBytes; } }
    internal ScreenshotCaptureMode DetailedScreenshotMode { get { lock (sync) return detailedScreenshotMode; } }
    internal string? LastExportedFeedbackPath { get { lock (sync) return lastExportedFeedbackPath; } }
    private FieldRecording.Snapshot EmptyLog => new(diagnosticsDirectory,
        false, false, false, false, 0, 0, 0, false, 0, 0, 0, null, detailedCapacityBytes);
    internal FieldRecording.Snapshot DebugRecording { get { lock (sync) return detailedLog?.Status ?? EmptyLog; } }
    internal FieldRecording.Snapshot FeedbackStatus { get { lock (sync) return basicLog?.Status ?? EmptyLog; } }

    internal void SetDetailedOptions(long capacityBytes, ScreenshotCaptureMode mode)
    {
        lock (sync)
        {
            EnsureOpen();
            detailedCapacityBytes = Math.Clamp(capacityBytes, 16L * 1024 * 1024, 1024L * 1024 * 1024);
            detailedScreenshotMode = mode;
            if (detailedLog is { Legacy: false } current)
                current.ScreenshotMode = mode;
        }
    }

    private FieldRecording CreateLog(bool detailed, bool screenshots = false)
    {
        var previous = pipeline.Recording;
        string id = $"{clock.GetLocalNow():yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}";
        string dir = detailed
            ? Path.Combine(diagnosticsDirectory, DiskFeedbackStore.SessionsFolderName, id)
            : Path.Combine(diagnosticsDirectory, id);
        IFeedbackStore storeImpl = detailed
            ? new DiskFeedbackStore(dir, screenshots, Updates.AppRelease.CurrentVersion, detailedCapacityBytes)
            : new FeedbackLog(false, false, Updates.AppRelease.CurrentVersion);
        var log = new FieldRecording(dir, clock, EncodePng, durationSeconds: null,
            feedback: storeImpl, screenshotMode: detailedScreenshotMode);
        pipeline.Recording = log;
        lastSample = null;
        lastPollTrace = null;
        if (previous != null) shutdown.Track(previous.Completion);
        return log;
    }

    private void TrackRecordingDisposal(FieldRecording? recording)
    {
        if (recording == null) return;
        recording.Stop();
        shutdown.Track(DisposeRecordingAfterDrainAsync(recording));
    }

    private static async Task DisposeRecordingAfterDrainAsync(FieldRecording recording)
    {
        try { await recording.Completion.ConfigureAwait(false); }
        catch { /* Best-effort drain before cleanup. */ }
        finally { recording.Dispose(); }
    }

    private void StartBasicLog()
    {
        if (!basicEnabled || config.DemoMode || pipeline.Recording is { Active: true } or { Waiting: true }) return;
        var oldBasic = basicLog;
        basicLog = CreateLog(false);
        if (oldBasic != null && !ReferenceEquals(oldBasic, basicLog)) TrackRecordingDisposal(oldBasic);
        basicLog.Checkpoint(pipeline.CaptureGeneration, pipeline.TimelineEpoch, config);
    }

    internal void SetBasicLogging(bool enabled)
    {
        lock (sync)
        {
            EnsureOpen();
            basicEnabled = enabled;
            if (!enabled && pipeline.Recording == basicLog) StopDebugRecording();
            if (enabled && monitoring.Running) StartBasicLog();
        }
    }

    internal void SetDebugRecording(bool enabled, bool screenshots = false)
    {
        lock (sync)
        {
            EnsureOpen();
            if (!enabled)
            {
                if (pipeline.Recording == detailedLog) StopDebugRecording();
                if (monitoring.Running) StartBasicLog();
                return;
            }
            if (detailedLog is { } current && current.Status.Enabled)
            {
                current.SetScreenshots(screenshots);
                current.ScreenshotMode = detailedScreenshotMode;
            }
            else
            {
                var oldDetailed = detailedLog;
                detailedLog = CreateLog(true, screenshots);
                if (oldDetailed != null && !ReferenceEquals(oldDetailed, detailedLog))
                    TrackRecordingDisposal(oldDetailed);
            }
        }
    }

    internal void SetFeedbackScreenshots(bool enabled)
    {
        lock (sync)
        {
            EnsureOpen();
            if (!enabled || detailedLog?.Status.Enabled == true) detailedLog?.SetScreenshots(enabled);
        }
    }

    internal bool MarkDiagnosticMoment(string? note = null)
    {
        FieldRecording? active;
        CaptureSelection? selection = null;
        long gen = 0, epoch = 0;
        lock (sync)
        {
            EnsureOpen();
            active = detailedLog;
            if (active == null || !active.Active) return false;
            if (monitoring.Running && !calibrating && !manuallyPaused && !redetecting &&
                checkedGeometry is { } geometry && transientBlock == null &&
                (config.DemoMode || foreground == ForegroundState.GameForeground))
            {
                uint pid = monitoredGame?.Pid ?? 0;
                nint hwnd = config.DemoMode ? 0 : (games.Find(c => !IsManuallyStopped(c))?.Handle ?? 0);
                selection = new CaptureSelection(geometry.Anchor, hwnd, pid, geometry.MaxDimension,
                    geometry.DisplayGeneration, geometry.Demo, replyVisible ? replyHwnd : 0, overlayHwnd);
                gen = pipeline.CaptureGeneration;
                epoch = pipeline.TimelineEpoch;
            }
        }

        CaptureFrame? liveFrame = null;
        if (selection != null)
        {
            try
            {
                var cap = capturer.Capture(selection, gen, epoch);
                if (cap.Status == CaptureStatus.Captured && cap.Frame is { } captured)
                {
                    liveFrame = new CaptureFrame(captured.Width, captured.Height, captured.Stride,
                        (byte[])captured.BgraData.Clone(), captured.CapturedAtMs,
                        captured.CaptureGeneration, captured.TimelineEpoch);
                }
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException) { }
        }
        return active.MarkMoment(liveFrame, note);
    }

    internal async Task<string> ExportFeedbackAsync(bool? detailed = null)
    {
        Task<string> export;
        lock (sync)
        {
            EnsureOpen();
            var log = (detailed ?? detailedLog?.Status.Started == true) ? detailedLog : basicLog;
            if (log == null) throw new InvalidOperationException();
            export = log.ExportAsync(diagnosticsDirectory);
            shutdown.Track(export);
        }
        string path = await export.ConfigureAwait(false);
        lock (sync) { if (!disposed) lastExportedFeedbackPath = path; }
        return path;
    }

    internal void ClearFeedback()
    {
        lock (sync)
        {
            EnsureOpen();
            var oldBasic = basicLog;
            var oldDetailed = detailedLog;
            StopDebugRecording();
            pipeline.Recording = basicLog = detailedLog = null;
            TrackRecordingDisposal(oldBasic);
            if (!ReferenceEquals(oldDetailed, oldBasic)) TrackRecordingDisposal(oldDetailed);
            if (monitoring.Running) StartBasicLog();
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    private void SampleDiagnostics(GameWindowInfo? game)
    {
        if (pipeline.Trace is not { Legacy: false } log) return;
        if (config.DemoMode && !log.AllowDemoMode) return;
        if (log.NeedsCheckpoint) pipeline.CheckpointRecording();
        if (lastSample.HasValue && clock.GetElapsedTime(lastSample.Value) < TimeSpan.FromSeconds(10)) return;
        lastSample = clock.GetTimestamp();
        try
        {
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            log.Write("performance", new { width = game?.ClientRect.Width, height = game?.ClientRect.Height,
                dpi = game == null ? 0 : GetDpiForWindow(game.Handle), workingSet = Environment.WorkingSet,
                cpuMs = (long)process.TotalProcessorTime.TotalMilliseconds, cores = Environment.ProcessorCount,
                heap = GC.GetTotalMemory(false), gen2 = GC.CollectionCount(2) });
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or EntryPointNotFoundException)
        {
            log.Write("performance", new { code = error.GetType().Name });
        }
    }

    private void WriteDedupedPollTrace(string kind, string stateKey, object payload)
    {
        if (pipeline.Trace is not { } trace) return;
        long nowTs = clock.GetTimestamp();
        if (lastPollTrace is { } prev && prev.Kind == kind && prev.Key == stateKey &&
            clock.GetElapsedTime(prev.Timestamp, nowTs) < TimeSpan.FromSeconds(10))
            return;
        lastPollTrace = (kind, stateKey, nowTs);
        trace.Write(kind, payload);
    }

    private void StopDebugRecording() => shutdown.Track(pipeline.StopRecording());
    public IReadOnlyList<ChatMessage> VisibleLines { get { lock (sync) return visible; } }
    public IReadOnlyList<TranslationHistoryEntry> History => pipeline.History;
    public SessionHealthSnapshot ReadHealthSnapshot()
    {
        var (workingSetMiB, gdi, user) = ProcessResourceProbe.ReadCurrent();
        return pipeline.Health.Snapshot(workingSetMiB, gdi, user);
    }
    public PhysicalRect? CurrentCaptureRect { get { lock (sync) return observedRect; } }
    public string? SuggestedDisplayName { get { lock (sync) return suggestedName; } }
    public DetectedLanguage LastSpeakerLanguage { get { lock (sync) return lastLanguage; } }
    public event Action<IReadOnlyList<ChatMessage>>? VisibleLinesChanged;
    public event Action? HistoryChanged;
    public event Action<RuntimeStatusSnapshot>? StatusSnapshotChanged;
    internal event Action<long>? IncomingAiTimedOut;
    public event Action<string>? SuggestedDisplayNameChanged;
    public event Action<DetectedLanguage>? LastSpeakerLanguageChanged;

    // CancelAsync marks the token immediately. Pipe disposal and other callbacks run off the host lock.
    private static async Task CancelCaptureAsync(CancellationTokenSource source)
    {
        try { await source.CancelAsync().ConfigureAwait(false); }
        catch (AggregateException error) { System.Diagnostics.Trace.TraceError("Capture cancellation failed ({0}).", error.GetType().Name); }
        finally { source.Dispose(); }
    }

    internal sealed class Diagnostics(AppRuntimeHost host) : ITranslatorDiagnostics
    {
        public void Record(ProviderId provider, TransportErrorKind outcome, TranslatorDiagnostic diagnostic)
            => Record(host.policy.Snapshot.Generation, provider, outcome, diagnostic);

        public void Record(long generation, ProviderId provider, TransportErrorKind outcome, TranslatorDiagnostic diagnostic)
        {
            if (outcome == TransportErrorKind.Cancelled) return;
            lock (host.sync)
            {
                if (host.disposed || generation != host.policy.Snapshot.Generation) return;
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
            if (observation.Provider == ProviderId.OpenAiCompatible && !config.AllowAiFallback &&
                observation.IncomingTimeoutEpoch is long epoch && epoch == pipeline.TimelineEpoch)
                projections.Post("aiTimeout", () => IncomingAiTimedOut?.Invoke(epoch));
        }
    }

    public void StartMonitoring()
    {
        lock (sync)
        {
            EnsureOpen();
            if (monitoring.Running) return;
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
        StartBasicLog();
        monitoredGame = game?.ProcessIdentity;
        desktopFailureAt = null;
        if (captureBlock == CaptureStatus.DesktopUnavailable) captureBlock = null;
        shutdown.Track(monitoring.Start(() =>
        {
            Poll(out var lost);
            return lost.HasValue ? () => ReplyBar.OnExternalDeactivate(lost.Value) : null;
        }, () => { if (!disposed) PublishStatus(); }));
        PublishStatus();
    }

    public void StopMonitoring()
    {
        lock (sync)
        {
            EnsureOpen();
            // Interactive detailed diagnostics stays alive across monitoring pauses/restarts
            // until the user explicitly stops it, clears cache, or exits.
            if (pipeline.Recording is { Legacy: true } or { Detailed: false })
                StopDebugRecording();
            if (!monitoring.Running) return;
            if (!config.DemoMode && monitoredGame is { Pid: > 0 } stopped)
                manuallyStoppedGames.Add(stopped);
            monitoring.Stop();
            pipeline.InvalidateCaptureGeneration();
            PublishStatus();
        }
    }

    internal void ConfigureAutoMonitoring()
    {
        lock (sync)
        {
            EnsureOpen();
            autoMonitoringConfigured = true;
            bool enabled = config.HasAcceptedPrivacyNotice && config.AutoMonitorOnGameLaunch && !config.DemoMode;
            if (enabled == (autoMonitor.Running)) return;
            if (enabled)
            {
                shutdown.Track(autoMonitor.Start(() => { TryAutoStart(); return null; }));
            }
            else
            {
                autoMonitor.Stop();
            }
        }
    }

    internal bool TryAutoStart()
    {
        lock (sync)
        {
            if (disposed || monitoring.Running || calibrating || manuallyPaused || config.DemoMode ||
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

    private void Poll(out long? lostReplySession)
    {
        lostReplySession = null;
        try
        {
            if (!config.DemoMode) PruneStoppedGames();
            var game = config.DemoMode ? games.Find() : games.Find(candidate => !IsManuallyStopped(candidate));
            SampleDiagnostics(game);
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
                checkedGeometry = null;
                recalibrationReason = null;
            }
            if (!config.DemoMode && game != null && (!lastGame.HasValue || game.ProcessStartedAtUtcTicks != 0))
                lastGame = game.ProcessIdentity;
            bool windowDisappeared = game == null && lastGame.HasValue && observationState != MonitoringState.WaitingForGame;
            var anchor = config.DemoMode && config.DemoCaptureRect is { } demo
                ? new CaptureAnchor(demo.X, demo.Y, demo.Width, demo.Height, 0, 0)
                : !config.DemoMode && game is { IsMinimized: false }
                    ? config.FindCaptureAnchor(game.ClientRect.Width, game.ClientRect.Height) :
                    !config.DemoMode && game?.IsMinimized == true ? checkedGeometry?.Anchor ?? config.CaptureAnchor : null;
            observedRect = GetObservedRect(anchor, game);
            if (anchor != null && observedRect is { } region)
            {
                var geometry = new CaptureGeometry(config.DemoMode, anchor, region, capturer.DisplayGeneration, CaptureDimension);
                if (geometry != checkedGeometry)
                {
                    bool valid = (config.DemoMode || game!.ClientRect.Contains(region)) && ValidateSelectionRect(region);
                    if (valid)
                    {
                        if (checkedGeometry.HasValue || recalibrationReason.HasValue) pipeline.InvalidateCaptureGeneration();
                        recalibrationReason = null;
                    }
                    else PauseFor(CaptureStatus.InvalidSelection);
                    checkedGeometry = geometry;
                }
                if (recalibrationReason.HasValue) observedRect = null;
            }
            else if (!config.DemoMode && game is { IsMinimized: false } &&
                (config.CaptureAnchor != null || config.CaptureAnchors.Count != 0))
            {
                checkedGeometry = null;
                PauseFor(CaptureStatus.ClientSizeChanged);
            }
            var (state, block) = MonitoringSession.Decide(config.DemoMode, game, anchor,
                replyVisible && replyOverlap, foreground);
            observationState = state;
            if (windowDisappeared || block != transientBlock && block.HasValue) pipeline.InvalidateCaptureGeneration();
            transientBlock = block;
            if (manuallyPaused || recalibrationReason.HasValue || calibrating || redetecting ||
                observationState != MonitoringState.Monitoring || block.HasValue ||
                desktopFailureAt is long failedAt && clock.GetElapsedTime(failedAt) < DesktopRetryInterval)
            {
                if (!manuallyPaused)
                    WriteDedupedPollTrace("blocked",
                        $"{observationState}|{block}|{calibrating}|{redetecting}|{recalibrationReason}",
                        new { observationState, block, calibrating, redetecting, recalibrationReason });
                PublishStatus();
                return;
            }
            var engine = engines.ActiveEngine;
            if (ReferenceEquals(engine, worker) && worker.NeedsStartup && monitoring.TryAcquire(worker))
            {
                lastPollTrace = null;
                pipeline.Trace?.Write("warmup", new { engine.State });
                shutdown.Track(WarmUpAsync(worker, lifetime.Token));
            }
            else if (engine is RapidOcrWorkerClient rapidClient && rapidClient.NeedsStartup && monitoring.TryAcquire(rapidClient))
            {
                lastPollTrace = null;
                pipeline.Trace?.Write("warmup", new { engine.State });
                shutdown.Track(WarmUpRapidAsync(rapidClient, lifetime.Token));
            }
            else if (engine != null && engine.State == OcrEngineState.Ready && !monitoring.IsBusy(engine))
            {
                lastPollTrace = null;
                var geometry = checkedGeometry!.Value;
                var selection = new CaptureSelection(geometry.Anchor, game?.Handle ?? 0, pid, geometry.MaxDimension,
                    geometry.DisplayGeneration, geometry.Demo, replyVisible ? replyHwnd : 0, overlayHwnd);
                var permit = pipeline.CheckCapture(new(DemoMode: selection.DemoMode, ForegroundState: foreground),
                    engine, engine.State);
                long epoch = pipeline.TimelineEpoch;
                monitoring.TryAcquire(engine);
                try { shutdown.Track(Task.Run(() => ObserveAsync(engine, selection, permit, epoch, geometry))); }
                catch { monitoring.Release(engine); throw; }
            }
            else if (engine == null || engine.State != OcrEngineState.Ready)
            {
                WriteDedupedPollTrace("unavailable", $"{engine?.State}", new { engine?.State });
                foreach (var commit in pipeline.CheckConsensusDeadline()) AcceptCommit(commit);
            }
            else WriteDedupedPollTrace("busy", $"{engine.State}", new { engine.State });
            PublishStatus();
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or OverflowException or IOException)
        {
            DeferDesktopCapture();
            PublishStatus();
        }
    }

    internal static byte[] EncodePng(CaptureFrame frame)
    {
        var bitmap = BitmapSource.Create(frame.Width, frame.Height, 96, 96, System.Windows.Media.PixelFormats.Bgra32,
            null, frame.BgraData, frame.Stride);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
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
        finally { lock (sync) { monitoring.Release(candidate); if (!disposed) PublishStatus(); } }
    }

    private async Task WarmUpRapidAsync(RapidOcrWorkerClient candidate, CancellationToken token)
    {
        try { await candidate.StartAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        finally { lock (sync) { monitoring.Release(candidate); if (!disposed) PublishStatus(); } }
    }

    private async Task ObserveAsync(IOcrEngine engine, CaptureSelection selection, CapturePermit? permit, long epoch,
        CaptureGeometry geometry)
    {
        try
        {
            var result = await patrol.TickAsync(selection, engine, permit)
                .ConfigureAwait(false);
            lock (sync)
            {
                if (disposed || epoch != pipeline.TimelineEpoch) return;
                foreach (var commit in result.Commits) AcceptCommit(commit);
                if (geometry != checkedGeometry || geometry.Region != observedRect) return;
                if (result.Failure != null)
                {
                    if (permit?.CaptureGeneration == pipeline.CaptureGeneration) DeferDesktopCapture();
                    return;
                }
                var status = result.CaptureStatus;
                if (permit != null && status.HasValue && pipeline.CaptureGeneration !=
                    permit.CaptureGeneration + (status == CaptureStatus.Captured ? 0 : 1)) status = null;
                if (status is CaptureStatus.InvalidSelection or CaptureStatus.ClientSizeChanged or CaptureStatus.DisplayChanged)
                    PauseFor(status.Value);
                else if (status == CaptureStatus.DesktopUnavailable) DeferDesktopCapture();
                else if (status is CaptureStatus.Occluded or CaptureStatus.ReplyBarIntersects or
                    CaptureStatus.ChangedDuringCapture or CaptureStatus.GameHidden or CaptureStatus.GameMinimized or CaptureStatus.ExternalForeground)
                {
                    captureBlock = status;
                    captureBlockProcess = status == CaptureStatus.Occluded ? result.OccludingProcess : null;
                }
                else if (status == CaptureStatus.Captured)
                {
                    captureBlock = null;
                    captureBlockProcess = null;
                    desktopFailureAt = null;
                }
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
                monitoring.Release(engine);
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
            viewRevision++;
            string name = suggestedName;
            long epoch = pipeline.TimelineEpoch;
            projections.Post("suggestion", () =>
            {
                var view = View;
                if (view.Epoch == epoch && name == view.SuggestedName) SuggestedDisplayNameChanged?.Invoke(name);
            });
        }
        var language = commit.Message.SourceLang == DetectedLanguage.Mixed
            ? commit.Message.PrimaryLanguage : commit.Message.SourceLang;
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
                    projections.Post("history", () => HistoryChanged?.Invoke());
            }
    }

    private void SetSpeaker(DetectedLanguage language)
    {
        lastLanguage = language;
        ReplyBar.SetLastSpeakerLanguage(language);
        projections.Enqueue(() => LastSpeakerLanguageChanged?.Invoke(language));
    }

    public void TogglePause()
    {
        lock (sync)
        {
            EnsureOpen();
            if (calibrating || recalibrationReason.HasValue) return;
            manuallyPaused = !manuallyPaused;
            pipeline.Trace?.Write("pause", new { manuallyPaused });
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
        captureBlockProcess = null;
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
            observedRect = null;
            checkedGeometry = null;
            pipeline.InvalidateCaptureGeneration();
            PublishStatus();
        }
    }

    public void NotifySystemResumed()
    {
        lock (sync)
        {
            if (disposed) return;
            capturer.NotifyDisplayChanged();
            desktopFailureAt = null;
            if (captureBlock == CaptureStatus.DesktopUnavailable) captureBlock = null;
            pipeline.InvalidateCaptureGeneration();
            PublishStatus();
        }
    }

    // Independent application cap. The byte limit also applies to narrow/strided frames.
    private int CaptureDimension => ReferenceEquals(engines.ActiveEngine, windows) ? windows.MaxImageDimension : 4096;

    private readonly Func<IReadOnlyList<PhysicalRect>>? monitorBounds;

    public bool ValidateSelectionRect(PhysicalRect rect) =>
        ValidateSelectionRect(rect, monitorBounds?.Invoke());

    internal bool ValidateSelectionRect(PhysicalRect rect, IReadOnlyList<PhysicalRect>? monitors) =>
        CaptureSelection.IsSizeAllowed(rect.Width, rect.Height, CaptureDimension) && desktopBounds().Contains(rect) &&
        WindowOcclusionChecker.OnMonitors(rect, monitors);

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

    private void UpdateConfig(Func<AppConfig, AppConfig> change, bool? calibratedDemoMode = null) =>
        TryUpdateConfig(change, calibratedDemoMode);

    private bool TryUpdateConfig(Func<AppConfig, AppConfig?> change, bool? calibratedDemoMode = null, bool ignoreDisposed = false)
    {
        Action? retire = null;
        try
        {
            lock (settingsWrites)
            {
                AppConfig? next;
                lock (sync)
                {
                    if (ignoreDisposed && disposed) return false;
                    EnsureOpen();
                    next = change(config);
                    if (next is null) return false;
                }
                next = SettingsCommit.Save(store, next);
                lock (sync)
                {
                    if (ignoreDisposed && disposed) return false;
                    bool newEpoch = config.DemoMode != next.DemoMode ||
                        (next.DemoMode ? config.DemoCaptureRect != next.DemoCaptureRect :
                            config.CaptureAnchor != next.CaptureAnchor || config.CaptureAnchors != next.CaptureAnchors);
                    bool languagesChanged = !config.OcrLanguagePriority.SequenceEqual(next.OcrLanguagePriority);
                    long generation = policy.Snapshot.Generation;
                    retire = pipeline.ApplyConfiguration(next);
                    if (generation != policy.Snapshot.Generation) health = new();
                    if (newEpoch) ResetHistory();
                    else if (languagesChanged || config.OcrEngineMode != next.OcrEngineMode) pipeline.InvalidateCaptureGeneration();
                    if (newEpoch || calibratedDemoMode == next.DemoMode)
                    {
                        checkedGeometry = null;
                        recalibrationReason = null;
                    }
                    if (config.DemoMode != next.DemoMode) lastGame = monitoredGame = null;
                    if (languagesChanged) windows.SetLanguagePriority(next.OcrLanguagePriority);
                    engines.Mode = next.OcrEngineMode;
                    pipeline.SetMaxVisibleLines(next.MaxVisibleLines);
                    bool demoChanged = config.DemoMode != next.DemoMode;
                    config = next;
                    if (demoChanged && next.DemoMode) StopDebugRecording();
                    else if (demoChanged && monitoring.Running) StartBasicLog();
                    pipeline.Trace?.Settings(next);
                    if (autoMonitoringConfigured) ConfigureAutoMonitoring();
                    if (!string.IsNullOrWhiteSpace(next.Filters.DisplayName) && suggestedName != null) ClearSuggestion();
                    PublishVisible();
                    PublishStatus();
                    return true;
                }
            }
        }
        finally { retire?.Invoke(); }
    }

    public void ClearHistory()
    {
        lock (sync) { EnsureOpen(); ResetHistory(); PublishStatus(); }
    }

    private void ResetHistory()
    {
        pipeline.ResetEpoch();
        ClearSuggestion();
        observedRect = null;
        captureBlock = null;
        captureBlockProcess = null;
        if (lastLanguage != DetectedLanguage.English) SetSpeaker(DetectedLanguage.English);
        PublishVisible();
        projections.Post("history", () => HistoryChanged?.Invoke());
    }

    public async Task<bool> CopyHistoryAsync(TranslationHistoryEntry entry, bool translation)
    {
        bool CanCommit() => !disposed && entry.Message.TimelineEpoch == pipeline.TimelineEpoch;
        string? text = translation ? entry.Message.TranslatedText : entry.Message.Body;
        if (string.IsNullOrWhiteSpace(text)) return false;
        lock (sync) if (!CanCommit()) return false;
        // Reserve under the epoch lock, then let the clipboard STA own the accepted operation.
        bool Reserve() { lock (sync) return CanCommit(); }
        return await replyClipboard.TrySetTextAsync(0, text, Reserve).ConfigureAwait(false) ==
            ClipboardWriteResult.Success;
    }

    internal bool TryBind(ViewSnapshot expected)
    {
        if (string.IsNullOrWhiteSpace(expected.SuggestedName)) return false;
        string name = expected.SuggestedName.Trim();
        return TryUpdateConfig(current =>
            expected.Epoch != pipeline.TimelineEpoch || !string.Equals(expected.SuggestedName, suggestedName, StringComparison.Ordinal)
                ? null
                : current with { Filters = current.Filters with { DisplayName = name } }, ignoreDisposed: true);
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
                lastObservedWorkerPid = worker.WorkerProcessId;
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
    public int ImportGlossary(string path) => ImportGlossary(path, false);
    internal int ImportGlossary(string path, bool applyRemovals)
    { lock (settingsWrites) { lock (sync) EnsureOpen(); return glossary.Import(path, applyRemovals); } }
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
    public int ExportQuickCallouts(string path)
    {
        lock (settingsWrites)
        {
            AppConfig current;
            lock (sync) { EnsureOpen(); current = config; }
            return QuickCalloutStore.Export(path, current.QuickCallouts, [store.FilePath, glossary.FilePath], ocrCacheDirectory);
        }
    }
    public System.Collections.Immutable.ImmutableArray<string> ImportQuickCallouts(string path)
    {
        var imported = QuickCalloutStore.Import(path);
        UpdateConfig(current => current with { QuickCallouts = imported });
        return imported;
    }
    public void RestoreDefaultQuickCallouts() =>
        UpdateConfig(current => current with { QuickCallouts = AppConfig.DefaultQuickCallouts });
    public IReadOnlyList<string> GetInstalledWindowsOcrLanguages() => windows.AvailableLanguages;
    public WindowsOcrLanguageCoverage GetWindowsOcrLanguageCoverage() =>
        WindowsOcrLanguageDiagnostics.Inspect(windows.AvailableLanguages, windows.Languages);
    public void RefreshWindowsOcrLanguages()
    {
        windows.RefreshAvailableLanguages();
        lock (sync) { EnsureOpen(); pipeline.InvalidateCaptureGeneration(); PublishStatus(); }
    }

    public RapidOcrPackStatus GetRapidOcrPackStatus() { lock (sync) return rapidPackStatus; }

    public Task<RapidOcrPackStatus> RefreshRapidOcrPackAsync(CancellationToken cancellationToken = default) =>
        MutateRapidOcrPackAsync(_ => Task.FromResult(RapidOcrPackValidator.ValidateInstalledPack(rapidOcrPackDirectory)), cancellationToken);

    public Task<RapidOcrPackStatus> InstallRapidOcrPackFromZipAsync(string zipPath,
        IProgress<PackInstallProgress>? progress = null, CancellationToken cancellationToken = default) =>
        MutateRapidOcrPackAsync(ct => RapidOcrPackInstaller.InstallFromZipAsync(zipPath, rapidOcrPackDirectory, progress, ct), cancellationToken);

    public Task<RapidOcrPackStatus> DownloadAndInstallRapidOcrPackAsync(
        IProgress<PackInstallProgress>? progress = null, CancellationToken cancellationToken = default) =>
        MutateRapidOcrPackAsync(async ct =>
        {
            ProxyConfig proxy;
            lock (sync) { EnsureOpen(); proxy = config.Proxy; }
            var urls = RapidOcrPackManifest.DefaultDownloadUrls;
            using var http = new System.Net.Http.HttpClient(ProxyHttpClientFactory.CreateHandler(urls[0], proxy))
            {
                Timeout = TimeSpan.FromMinutes(10)
            };
            return await RapidOcrPackInstaller.DownloadAndInstallAsync(http, urls, rapidOcrPackDirectory, progress, ct)
                .ConfigureAwait(false);
        }, cancellationToken);

    public Task<RapidOcrPackStatus> UninstallRapidOcrPackAsync(CancellationToken cancellationToken = default) =>
        MutateRapidOcrPackAsync(ct =>
        {
            ct.ThrowIfCancellationRequested();
            RapidOcrPackInstaller.Uninstall(rapidOcrPackDirectory);
            return Task.FromResult(RapidOcrPackValidator.ValidateInstalledPack(rapidOcrPackDirectory));
        }, cancellationToken);

    private async Task<RapidOcrPackStatus> MutateRapidOcrPackAsync(
        Func<CancellationToken, Task<RapidOcrPackStatus>> operation, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        await packOperations.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            RapidOcrWorkerClient? previousWorker;
            lock (sync)
            {
                EnsureOpen();
                previousWorker = ownedRapidWorker;
                ownedRapidWorker = null;
                if (ReferenceEquals(rapidOcr, previousWorker))
                {
                    rapidOcr = null;
                    engines.ReplaceRapidOcr(null);
                }
                pipeline.InvalidateCaptureGeneration();
                PublishStatus();
            }

            if (previousWorker != null)
            {
                try { await previousWorker.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) { System.Diagnostics.Trace.TraceInformation("RapidOCR worker stop settled ({0}).", ex.GetType().Name); }
            }

            RapidOcrPackStatus nextStatus;
            try
            {
                nextStatus = await operation(linked.Token).ConfigureAwait(false);
            }
            finally
            {
                var currentStatus = RapidOcrPackValidator.ValidateInstalledPack(rapidOcrPackDirectory);
                lock (sync)
                {
                    if (!disposed)
                    {
                        rapidPackStatus = currentStatus;
                        ownedRapidWorker = new RapidOcrWorkerClient(appExePath, rapidOcrPackDirectory);
                        rapidOcr = ownedRapidWorker;
                        engines.ReplaceRapidOcr(rapidOcr);
                        pipeline.InvalidateCaptureGeneration();
                        PublishStatus();
                    }
                }
            }
            return nextStatus;
        }
        finally
        {
            packOperations.Release();
        }
    }

    private RuntimeStatusSnapshot BuildStatus()
    {
        if (worker.WorkerProcessId is int pid)
        {
            if (lastObservedWorkerPid is int prev && prev != pid)
                pipeline.Health.RecordWorkerRestart();
            lastObservedWorkerPid = pid;
        }
        var active = engines.ActiveEngine;
        var block = transientBlock ?? captureBlock;
        bool paused = manuallyPaused || recalibrationReason.HasValue;
        var state = !monitoring.Running ? MonitoringState.Stopped : calibrating ? MonitoringState.Calibrating :
            paused ? MonitoringState.Paused : block.HasValue && observationState == MonitoringState.Monitoring ?
                MonitoringState.Blocked : observationState;
        OcrEngineMode? mode = active == null ? null : ReferenceEquals(active, windows) ? OcrEngineMode.WindowsOcr :
            ReferenceEquals(active, rapidOcr) ? OcrEngineMode.RapidOcr : OcrEngineMode.OneOcr;
        string? ocrFailure = ReferenceEquals(active, rapidOcr) ? (rapidOcr as RapidOcrWorkerClient)?.LastFailure : worker.LastFailure;
        var winOcrCoverage = mode == OcrEngineMode.WindowsOcr && engines.State == OcrEngineState.Ready
            ? GetWindowsOcrLanguageCoverage() : null;
        return new(state, paused ? recalibrationReason : block, foreground, mode, engines.State, config.TranslationMode,
            health, pipeline.CaptureGeneration, pipeline.TimelineEpoch, ocrFailure, observedRect)
        {
            WindowsOcrWarningBadge = winOcrCoverage?.DashboardBadge,
            WindowsOcrWarning = winOcrCoverage?.DashboardSummary,
            OccludingProcess = !paused && transientBlock == null && captureBlock == CaptureStatus.Occluded ? captureBlockProcess : null,
            RapidOcrPackInstalled = rapidPackStatus.IsInstalled
        };
    }

    private void PublishStatus()
    {
        var snapshot = BuildStatus();
        if (publishedStatus == snapshot) return;
        publishedStatus = snapshot;
        projections.Post("status", () => StatusSnapshotChanged?.Invoke(snapshot));
    }

    private void PublishVisible()
    {
        var next = pipeline.Visible;
        if (visible.SequenceEqual(next)) return;
        visible = Array.AsReadOnly(next.ToArray());
        viewRevision++;
        var view = View;
        projections.Post("visible", () =>
        {
            var current = View;
            if (current.Epoch == view.Epoch && current.Lines == view.Lines)
                VisibleLinesChanged?.Invoke(current.Lines);
        });
    }

    private void EnsureOpen() => ObjectDisposedException.ThrowIf(disposed, this);

    public void Dispose()
    {
        OneOcrWorkerClient ownedWorker;
        RapidOcrWorkerClient? rapidToDispose;
        FieldRecording? recBasic, recDetailed;
        lock (settingsWrites)
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            ownedWorker = worker;
            rapidToDispose = ownedRapidWorker;
            ownedRapidWorker = null;
            recBasic = basicLog;
            recDetailed = detailedLog;
            basicLog = detailedLog = null;
            monitoring.Stop();
            autoMonitor.Stop();
            visible = [];
            projections.Stop();
        }
        Task cancellation = lifetime.CancelAsync();
        translator.ProviderObserved -= OnProviderObserved;
        ReplyBar.Dispose();
        ownedClipboard?.Dispose();
        ownedCapturer?.Dispose();
        var activeRec = pipeline.Recording;
        pipeline.Dispose();
        TrackRecordingDisposal(activeRec);
        if (!ReferenceEquals(recBasic, activeRec)) TrackRecordingDisposal(recBasic);
        if (!ReferenceEquals(recDetailed, activeRec) && !ReferenceEquals(recDetailed, recBasic)) TrackRecordingDisposal(recDetailed);
        OcrShutdown = FinishOcrShutdownAsync(ownedWorker, rapidToDispose, cancellation);
        policy.Dispose();
        shutdown.Track(OcrShutdown);
        shutdown.Track(ClipboardShutdown);
        _ = shutdown.DrainAsync();
    }

    private async Task FinishOcrShutdownAsync(OneOcrWorkerClient ownedWorker, RapidOcrWorkerClient? rapidToDispose, Task cancellation)
    {
        try
        {
            Task rapidDispose = rapidToDispose != null ? rapidToDispose.DisposeAsync().AsTask() : Task.CompletedTask;
            await Task.WhenAll(cancellation, ownedWorker.DisposeAsync().AsTask(), rapidDispose).ConfigureAwait(false);
            await redetection.WaitAsync().ConfigureAwait(false);
            redetection.Release();
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceInformation("OCR shutdown settled ({0}).", error.GetType().Name);
        }
        finally
        {
            lifetime.Dispose();
        }
    }
}
