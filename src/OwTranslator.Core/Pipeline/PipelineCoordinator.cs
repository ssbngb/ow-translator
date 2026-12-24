using OwTranslator.Core.Models;
using OwTranslator.Core.Parsing;
using OwTranslator.Core.Translation;
using System.Collections.Immutable;

namespace OwTranslator.Core.Pipeline;

/// <summary>Stamp captured pixels with this permit's generations and the coordinator's NowMs.</summary>
public sealed record CapturePermit(object Engine, long CaptureGeneration, long TimelineEpoch, CancellationToken CancellationToken)
{
    internal bool DemoMode { get; init; }
}
public sealed record PipelineCommit(CommitResult Commit, Task<ChatMessage> Completion);

public sealed class PipelineCoordinator : IDisposable
{
    private const int MaxQueue = 16, MaxConcurrency = 3;
    private const long BaseMaxAgeMs = 4000, DispatchMarginMs = 300, ContextAgeMs = AiContextLine.LifetimeMs;
    private const int HistoryCapacity = 100, ContextCapacity = 3, ContextBodyLimit = 512;
    private readonly object sync = new();
    private readonly PolicyGate gate;
    private readonly ITranslator translator;
    private readonly TimeProvider clock;
    private readonly Action<CancellationTokenSource?> cancelAndDispose;
    private readonly MultiFrameConsensus consensus;
    private readonly AdaptivePatrolScheduler patrol = new();
    private readonly SessionHealthTracker health = new();
    private readonly OverlayLineBuffer overlay;
    private readonly SortedList<(decimal Position, long Seq), TranslationHistoryEntry> history = new(HistoryCapacity);
    private readonly Queue<(long Seq, AiContextLine Line)> aiContext = new(ContextCapacity);
    private long contextPolicyGeneration = -1;
    private readonly LinkedList<Job> waiting = new();
    private readonly HashSet<Job> unfinished = [];
    private CancellationTokenSource epochCts = new(), captureCts = new();
    private object? selectedEngine;
    private int running;
    private bool disposed;

    private sealed class Job : IDisposable
    {
        internal readonly ChatMessage Message;
        internal readonly TranslationRequest Request;
        internal readonly AiContextLine[] Context;
        internal readonly long MaxAgeMs;
        internal readonly TaskCompletionSource<ChatMessage> Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly CancellationTokenSource Deadline, Linked;
        internal CancellationTokenRegistration DeadlineRegistration;
        internal LinkedListNode<Job>? Node;
        internal bool Running;
        internal long EnqueuedAtMs;

        internal Job(ChatMessage message, TranslationRequest request, AiContextLine[] context, long maxAgeMs,
            TimeSpan due, TimeProvider clock, CancellationToken epochToken)
        {
            Message = message;
            Request = request;
            Context = context;
            MaxAgeMs = maxAgeMs;
            Deadline = new(due, clock);
            Linked = CancellationTokenSource.CreateLinkedTokenSource(epochToken, Deadline.Token);
        }

        public void Dispose()
        {
            DeadlineRegistration.Unregister();
            Linked.Dispose();
            Deadline.Dispose();
        }
    }

    public PipelineCoordinator(PolicyGate gate, ITranslator translator, TimeProvider? clock = null,
        Action<CancellationTokenSource?>? cancelAndDispose = null)
    {
        this.gate = gate;
        this.translator = translator;
        this.clock = clock ?? TimeProvider.System;
        this.cancelAndDispose = cancelAndDispose ?? CancelAndDispose;
        consensus = new MultiFrameConsensus(() => NowMs);
        overlay = new OverlayLineBuffer(gate.Snapshot.Config.MaxVisibleLines);
    }

    internal FieldRecording? Recording
    {
        get { lock (sync) return patrol.Recording; }
        set
        {
            lock (sync)
            {
                if (ReferenceEquals(patrol.Recording, value)) return;
                patrol.Recording?.Stop();
                patrol.Recording = consensus.Recording = value;
            }
        }
    }
    internal FieldRecording? Trace => Recording is { Active: true } trace ? trace : null;
    internal void CheckpointRecording()
    {
        lock (sync)
        {
            if (Trace is not { NeedsCheckpoint: true } log || log.Detailed && consensus.HasFrameInFlight) return;
            log.Checkpoint(CaptureGeneration, TimelineEpoch, gate.Snapshot.Config,
                log.Detailed ? consensus.ExportRecordingState() : null);
        }
    }
    internal Task StopRecording()
    {
        lock (sync)
        {
            Recording?.Stop();
            return Recording?.Completion ?? Task.CompletedTask;
        }
    }
    public long NowMs => AiContextLine.NowMs(clock);
    public long CaptureGeneration { get { lock (sync) return consensus.CaptureGeneration; } }
    public long TimelineEpoch { get { lock (sync) return consensus.Timeline.TimelineEpoch; } }
    public IReadOnlyList<ChatMessage> Messages { get { lock (sync) return consensus.Timeline.Messages; } }
    public IReadOnlyList<ChatMessage> Visible { get { lock (sync) return overlay.Visible; } }
    public IReadOnlyList<TranslationHistoryEntry> History { get { lock (sync) return history.Values.ToArray(); } }
    public SessionHealthTracker Health => health;
    public CancellationToken ActiveEpochToken { get { lock (sync) return epochCts.Token; } }
    public void SetMaxVisibleLines(int count) => overlay.SetCapacity(count);
    public void RecordCopiedReply(string text, long copiedAtMs) => RecordCopiedReply(TimelineEpoch, text, copiedAtMs);
    public void RecordCopiedReply(long epoch, string text, long copiedAtMs)
    {
        lock (sync)
            if (!disposed && epoch == TimelineEpoch)
                consensus.SelfEchoFilter.RecordCopiedReply(text, copiedAtMs);
    }

    public Action? ApplyConfiguration(AppConfig config)
    {
        CancellationTokenSource? invalidated = null;
        Action? retire;
        lock (sync)
        {
            var previous = gate.Snapshot.Config;
            retire = gate.ApplyConfiguration(config);
            if (retire != null) aiContext.Clear();
            if (previous.Filters != config.Filters) invalidated = InvalidateCapture();
        }
        cancelAndDispose(invalidated);
        return retire;
    }

    public CapturePermit? CheckCapture(PatrolConditions conditions, object engine, OcrEngineState state = OcrEngineState.Ready)
    {
        CancellationTokenSource? invalidated = null;
        CapturePermit? permit = null;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (conditions.BlocksCapture)
                invalidated = InvalidateCapture();
            else if (patrol.CanCapture(engine, state))
            {
                if (selectedEngine != null && !ReferenceEquals(selectedEngine, engine))
                    invalidated = InvalidateCapture();
                selectedEngine = engine;
                permit = new(engine, CaptureGeneration, TimelineEpoch, captureCts.Token) { DemoMode = conditions.DemoMode };
            }
        }
        cancelAndDispose(invalidated);
        return permit;
    }

    public bool TryBeginOcr(CapturePermit permit, CaptureFrame frame, Func<CaptureFrame, bool>? hasBrightTextBand = null,
        OcrEngineState state = OcrEngineState.Ready)
    {
        lock (sync)
        {
            if (disposed || !ReferenceEquals(selectedEngine, permit.Engine) || permit.CancellationToken.IsCancellationRequested ||
                permit.CaptureGeneration != CaptureGeneration || permit.TimelineEpoch != TimelineEpoch ||
                frame.CaptureGeneration != CaptureGeneration || frame.TimelineEpoch != TimelineEpoch ||
                !patrol.CanCapture(permit.Engine, state)) return false;
            if (permit.DemoMode && Trace is { AllowDemoMode: false }) Trace.Stop();
            else if (Recording is { Detailed: true, NeedsCheckpoint: true } recording && (!permit.DemoMode || recording.AllowDemoMode) && !consensus.HasFrameInFlight)
                recording.Start(frame, gate.Snapshot.Config, consensus.ExportRecordingState());
            if (!patrol.TryBegin(permit.Engine, frame, consensus.HasPendingCandidates, hasBrightTextBand,
                    consensus.ConfirmationExpired))
            {
                if (Trace is { Legacy: true } legacySkip) legacySkip.Sample(frame, false);
                return false;
            }
            if (consensus.BeginFrame(frame))
            {
                Trace?.Write("begin", new { frame.CapturedAtMs, frame.CaptureGeneration, frame.TimelineEpoch,
                    frame.Width, frame.Height, engine = permit.Engine.GetType().Name });
                Trace?.RememberFrame(frame);
                if (Trace is { Legacy: true } legacyBegin) legacyBegin.Sample(frame, true);
                return true;
            }
            patrol.Finish(permit.Engine, frame, cancelled: true);
            return false;
        }
    }

    /// <summary>Call only when OCR actually returns, including after a generation change.</summary>
    public IReadOnlyList<PipelineCommit> CompleteOcr(CapturePermit permit, CaptureFrame frame, IEnumerable<OcrLine> lines,
        DetectedLanguage target = DetectedLanguage.Chinese)
    {
        var commits = CompleteOcr(permit, frame, lines, target, out var failure);
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        return commits;
    }

    internal IReadOnlyList<PipelineCommit> CompleteOcr(CapturePermit permit, CaptureFrame frame, IEnumerable<OcrLine> lines,
        DetectedLanguage target, out Exception? failure)
    {
        failure = null;
        FilterSettings filters;
        lock (sync)
        {
            if (disposed || permit.CaptureGeneration != CaptureGeneration || permit.TimelineEpoch != TimelineEpoch)
            {
                patrol.Finish(permit.Engine, frame);
                return [];
            }
            filters = gate.Snapshot.Config.Filters;
            if (!patrol.TryReadResult(permit.Engine, frame)) return [];
        }
        ParsedMessage[] visible;
        OcrLine[]? recorded = null;
        try
        {
            var mode = permit.DemoMode ? ChatParseMode.Demo : ChatParseMode.Game;
            if (Trace is { Detailed: true })
            {
                recorded = lines.ToArray();
                lines = recorded;
            }
            visible = LineMerger.Merge(lines).Select(line => OwChatParser.Parse(line, filters, mode)).OfType<ParsedMessage>().ToArray();
        }
        catch (Exception error)
        {
            // A broken result ends this confirmation. Previously confirmed rows
            // behind it must still reach the timeline and translation queue.
            failure = error;
            Trace?.Write("ocrError", new { frame.CapturedAtMs, code = "parse" });
            return CancelOcr(permit, frame, target);
        }
        lock (sync)
        {
            if (disposed || permit.CancellationToken.IsCancellationRequested)
            {
                patrol.Finish(permit.Engine, frame);
                return [];
            }
            if (filters != gate.Snapshot.Config.Filters)
            {
                if (!patrol.Finish(permit.Engine, frame, cancelled: true)) return [];
                return Schedule(consensus.CancelFrame(frame, gate.Snapshot.Config.Filters), target);
            }
            bool empty = visible.Length == 0;
            if (!patrol.Finish(permit.Engine, frame, out var previous, empty: empty)) return [];
            if (recorded != null && Trace is { Detailed: true } details)
                details.Write("ocr", new { frame.CapturedAtMs, filters = filters with { DisplayName = null },
                lines = recorded.Select(l => new FieldRecording.Line(l.Text, l.BBox, l.Channel, l.ChannelConfidence,
                    l.InkBox, l.InconclusiveColorSample, l.NativeGeometry)).ToArray() });
            var commits = consensus.CompleteFrame(frame, visible, filters, out var activity);
            Trace?.SampleOcrOutcome(frame, recorded, hasNewCommit: commits.Count > 0, isError: false);
            if (!empty) patrol.ReportConsensus(permit.Engine, frame, previous, activity);
            return Schedule(commits, target);
        }
    }

    public IReadOnlyList<PipelineCommit> CancelOcr(CapturePermit permit, CaptureFrame frame,
        DetectedLanguage target = DetectedLanguage.Chinese)
    {
        lock (sync)
        {
            if (!patrol.Finish(permit.Engine, frame, cancelled: true) || disposed || permit.CancellationToken.IsCancellationRequested)
                return [];
            Trace?.SampleOcrOutcome(frame, null, hasNewCommit: false, isError: true);
            return Schedule(consensus.CancelFrame(frame, gate.Snapshot.Config.Filters), target);
        }
    }

    public IReadOnlyList<PipelineCommit> CheckConsensusDeadline(DetectedLanguage target = DetectedLanguage.Chinese)
    {
        lock (sync)
        {
            if (disposed) return [];
            Trace?.Write("deadline", new { });
            return Schedule(consensus.CheckDeadline(gate.Snapshot.Config.Filters), target);
        }
    }

    public void InvalidateCaptureGeneration(CapturePermit? expected = null) => TryInvalidateCaptureGeneration(expected);

    public bool TryInvalidateCaptureGeneration(CapturePermit? expected)
    {
        CancellationTokenSource old;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (expected != null && (expected.CaptureGeneration != CaptureGeneration ||
                expected.TimelineEpoch != TimelineEpoch)) return false;
            old = InvalidateCapture();
        }
        cancelAndDispose(old);
        return true;
    }

    private CancellationTokenSource InvalidateCapture()
    {
        consensus.OnCaptureGenerationChanged();
        Trace?.Write("invalidate", new { CaptureGeneration });
        var old = captureCts;
        captureCts = new();
        return old;
    }

    public void ResetEpoch()
    {
        CancellationTokenSource oldEpoch, oldCapture;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            long next = TimelineEpoch + 1;
            gate.SetTimelineEpoch(next);
            oldEpoch = epochCts;
            oldCapture = captureCts;
            epochCts = new();
            captureCts = new();
            foreach (var job in unfinished.ToArray()) Finish(job, MessageStatus.Cancelled);
            consensus.Reset(next);
            Trace?.Write("reset", new { TimelineEpoch, CaptureGeneration });
            overlay.Clear();
            history.Clear();
            aiContext.Clear();
            recentServiceMs = 0;
            overloaded = preferNewest = false;
        }
        try { cancelAndDispose(oldEpoch); }
        finally { cancelAndDispose(oldCapture); }
    }

    private IReadOnlyList<PipelineCommit> Schedule(IReadOnlyList<CommitResult> commits, DetectedLanguage target)
    {
        var scheduled = new List<PipelineCommit>(commits.Count);
        var policy = gate.Snapshot;
        if (contextPolicyGeneration != policy.Generation)
        {
            aiContext.Clear();
            contextPolicyGeneration = policy.Generation;
            recentServiceMs = 0;
            overloaded = preferNewest = false;
        }
        bool useContext = policy.Config.TranslationMode == TranslationMode.Ai &&
            policy.Config.EnableAiContext && !policy.Config.HasUnreadableApiBaseUrl;
        long maxAgeMs = Math.Max(BaseMaxAgeMs, (long)HybridTranslator.RequestBudget(policy.Config).TotalMilliseconds + 1000);
        foreach (var commit in commits)
        {
            var message = commit.Message;
            if (Trace is { Detailed: true } details)
                details.Write("commit", new { message.TimelineEpoch, message.Seq, message.SenderName, message.Body,
                    message.Channel, message.FirstObservedAtMs, message.SourceLang, message.Status, message.MayTranslateRemotely,
                    confirmationMs = NowMs - message.FirstObservedAtMs, policy.Config.TranslationMode });
            else Trace?.Write("message", new { message.TimelineEpoch, message.Seq, player = message.SenderName != null,
                length = message.Body.Length, message.Channel, message.SourceLang, message.Status, message.MayTranslateRemotely,
                confirmationMs = NowMs - message.FirstObservedAtMs, policy.Config.TranslationMode });
            long remaining = RemainingMs(message, maxAgeMs);
            if (message.Status == MessageStatus.Pending && message.MayTranslateRemotely && remaining <= 0)
            {
                var expired = message with { Status = MessageStatus.Expired };
                consensus.Timeline.SetTerminalMessage(expired);
                RecordOutcome(expired);
                health.RecordQueueDropOrExpire();
                scheduled.Add(new(commit with { Message = expired, SuppressAutoTargetLangUpdate = true }, Task.FromResult(expired)));
                continue;
            }
            AiContextLine[] context = [];
            if (useContext)
            {
                while (aiContext.TryPeek(out var old) && NowMs - old.Line.ObservedAtMs >= ContextAgeMs)
                    aiContext.Dequeue();
                // A restored message can predate other rows captured at exactly the same time.
                context = [.. aiContext.Where(c => c.Seq < message.DisplayOrder.Position).Select(c => c.Line)];
                if (message.MayUseAsContext && !message.RecoveredPosition.HasValue &&
                    policy.Config.Filters.IsChannelEnabled(message.Channel) &&
                    (message.Status is MessageStatus.Pending or MessageStatus.SkippedLocal) &&
                    message.Body.Length <= ContextBodyLimit && NowMs - message.FirstObservedAtMs < ContextAgeMs)
                {
                    if (aiContext.Count == ContextCapacity) aiContext.Dequeue();
                    aiContext.Enqueue((message.Seq, new(message.Body, message.FirstObservedAtMs)));
                }
            }
            if (message.Status == MessageStatus.Pending && !message.MayTranslateRemotely)
            {
                // Missing sender: a dictionary hit can be displayed, but no cache,
                // remote queue or AI context is allowed even if lookup fails.
                ChatMessage? resolved = null;
                if (remaining > 0 && translator is HybridTranslator dictionary)
                    gate.TryAccept(policy.Generation, message.TimelineEpoch, () =>
                    {
                        if (!dictionary.TryGlossary(message.Body, message.SourceLang, target, out var text)) return;
                        health.RecordLocalFastHit();
                        Trace?.Write("provider", new { message.TimelineEpoch, message.Seq, provider = ProviderId.LocalGlossary, code = "glossary", elapsedMs = 0 });
                        resolved = RecordTerminal(message, MessageStatus.Translated, text);
                    });
                var terminal = resolved ?? RecordTerminal(message, MessageStatus.SkippedLocal, null);
                scheduled.Add(new(commit with { Message = terminal, SuppressAutoTargetLangUpdate = true }, Task.FromResult(terminal)));
                continue;
            }
            if (message.Status != MessageStatus.Pending)
            {
                RecordOutcome(message);
                scheduled.Add(new(commit with { Message = message }, Task.FromResult(message)));
                continue;
            }
            var request = new TranslationRequest(message.Body, message.SourceLang, target, TranslationDirection.Incoming,
                policy.Generation, message.TimelineEpoch, CaptureGeneration) { PrimarySourceLang = message.PrimaryLanguage };
            if (Trace is { } trace)
                request = request with { RecordAttempt = (provider, code, elapsedMs) => trace.Write("provider",
                    new { message.TimelineEpoch, message.Seq, provider, code, elapsedMs }) };
            long fastContextCutoff = NowMs - ContextAgeMs;
            ImmutableArray<AiContextLine> fastContext = context.Length == 0 ? [] :
                [.. context.Where(row => row.ObservedAtMs > fastContextCutoff)];
            if (translator is HybridTranslator hybrid)
            {
                bool resolvedLocally = false;
                ChatMessage resolved = message with { Status = MessageStatus.Cancelled };
                bool accepted = gate.TryAccept(request.PolicyGeneration, request.TimelineEpoch, () =>
                {
                    if (!hybrid.TryResolveLocalWithConfig(request with { AiContext = fastContext }, policy.Config, out string direct, out var provider))
                        return;
                    request.RecordAttempt?.Invoke(provider, provider == ProviderId.LocalGlossary ? "glossary" : "cache", 0);
                    resolvedLocally = true;
                    var fastStatus = RemainingMs(message, maxAgeMs) > 0 ? MessageStatus.Translated : MessageStatus.Expired;
                    if (fastStatus == MessageStatus.Translated) health.RecordLocalFastHit();
                    else health.RecordQueueDropOrExpire();
                    resolved = RecordTerminal(message, fastStatus, fastStatus == MessageStatus.Translated ? direct : null);
                });
                if (!accepted)
                {
                    resolved = RecordTerminal(message, MessageStatus.Cancelled, null);
                    scheduled.Add(new(commit, Task.FromResult(resolved)));
                    continue;
                }
                if (resolvedLocally)
                {
                    scheduled.Add(new(commit, Task.FromResult(resolved)));
                    continue;
                }
            }
            var job = new Job(message, request, context, maxAgeMs, TimeSpan.FromMilliseconds(remaining), clock, epochCts.Token);
            if (waiting.Count == MaxQueue)
            {
                preferNewest = true;
                Finish(waiting.First!.Value, MessageStatus.DroppedBackpressure);
            }
            else if (waiting.Count == MaxQueue - 1) overloaded = preferNewest = true;
            unfinished.Add(job);
            job.Node = waiting.AddLast(job);
            if (Trace is { } queueTrace)
            {
                job.EnqueuedAtMs = NowMs;
                queueTrace.Write("enqueue", new { message.TimelineEpoch, message.Seq, waiting.Count, running, remaining });
            }
            job.DeadlineRegistration = job.Deadline.Token.Register(() => Expire(job));
            scheduled.Add(new(commit, job.Finished.Task));
            Dispatch();
        }
        return scheduled;
    }

    private long RemainingMs(ChatMessage message, long maxAgeMs) => maxAgeMs - (NowMs - message.FirstObservedAtMs);

    private void Expire(Job job)
    {
        lock (sync)
        {
            Finish(job, MessageStatus.Expired);
        }
    }

    private long recentServiceMs;
    private bool preferNewest, overloaded;

    private void Dispatch()
    {
        while (!disposed && running < MaxConcurrency && waiting.First is { } head)
        {
            var job = preferNewest ? waiting.Last!.Value : head.Value;
            preferNewest = overloaded && !preferNewest;
            waiting.Remove(job.Node!);
            job.Node = null;
            if (!gate.IsCurrent(job.Request.PolicyGeneration, job.Request.TimelineEpoch))
            {
                Finish(job, MessageStatus.Cancelled);
                continue;
            }
            long overloadMargin = overloaded ? Math.Min(recentServiceMs, job.MaxAgeMs * 3 / 4) : 0;
            if (RemainingMs(job.Message, job.MaxAgeMs) <= Math.Max(DispatchMarginMs, overloadMargin))
            {
                Finish(job, MessageStatus.Expired);
                continue;
            }
            running++;
            job.Running = true;
            _ = Task.Run(() => RunAsync(job));
        }
        if (waiting.Count == 0) overloaded = preferNewest = false;
    }

    private async Task RunAsync(Job job)
    {
        long start = NowMs;
        TranslationResult? translated = null;
        MessageStatus status = MessageStatus.Failed;
        try
        {
            long remaining;
            lock (sync)
            {
                if (job.Finished.Task.IsCompleted) return;
                remaining = RemainingMs(job.Message, job.MaxAgeMs);
                if (remaining <= DispatchMarginMs) { Finish(job, MessageStatus.Expired); return; }
                if (!gate.IsCurrent(job.Request.PolicyGeneration, job.Request.TimelineEpoch))
                { Finish(job, MessageStatus.Cancelled); return; }
            }
            long contextCutoff = NowMs - ContextAgeMs;
            ImmutableArray<AiContextLine> context = [.. job.Context.Where(row => row.ObservedAtMs > contextCutoff)];
            Trace?.Write("dispatch", new { job.Message.TimelineEpoch, job.Message.Seq, queueMs = start - job.EnqueuedAtMs, remaining });
            translated = await translator.TranslateAsync(job.Request with { AiContext = context }, TimeSpan.FromMilliseconds(remaining),
                job.Linked.Token).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(translated?.Text)) status = MessageStatus.Translated;
        }
        catch (OperationCanceledException) { status = MessageStatus.Cancelled; }
        catch (Exception error)
        {
            Trace?.Write("translationError", new { job.Message.TimelineEpoch, job.Message.Seq, code = error.GetType().Name });
            status = MessageStatus.Failed;
        }
        finally
        {
            Trace?.Write("returned", new { job.Message.TimelineEpoch, job.Message.Seq, status, translated?.Provider, elapsedMs = NowMs - start });
            lock (sync)
            {
                if (!job.Finished.Task.IsCompleted)
                {
                    bool current = gate.TryAccept(job.Request.PolicyGeneration, job.Request.TimelineEpoch, () =>
                    {
                        if (RemainingMs(job.Message, job.MaxAgeMs) <= 0) Finish(job, MessageStatus.Expired);
                        else
                        {
                            if (status == MessageStatus.Translated && translated?.Provider != ProviderId.LocalGlossary)
                            {
                                long elapsed = Math.Max(0, NowMs - start);
                                recentServiceMs = recentServiceMs == 0 ? elapsed : (recentServiceMs * 3 + elapsed) / 4;
                                health.RecordRemoteTranslated();
                            }
                            else if (status == MessageStatus.Translated)
                            {
                                health.RecordLocalFastHit();
                            }
                            Finish(job, status, translated?.Text);
                        }
                    });
                    if (!current) Finish(job, MessageStatus.Cancelled);
                }
                running--;
                Dispatch();
            }
            job.Dispose();
        }
    }

    // Called under sync. A running operation retains its physical slot until its task returns.
    private void Finish(Job job, MessageStatus status, string? text = null)
    {
        if (!unfinished.Remove(job)) return;
        if (job.Node != null)
        {
            waiting.Remove(job.Node);
            job.Node = null;
            if (waiting.Count == 0) overloaded = preferNewest = false;
        }
        if (status is MessageStatus.Expired or MessageStatus.DroppedBackpressure)
            health.RecordQueueDropOrExpire();
        var terminal = RecordTerminal(job.Message, status, text);
        job.Finished.TrySetResult(terminal);
        if (!job.Running) job.Dispose();
    }

    private ChatMessage RecordTerminal(ChatMessage message, MessageStatus status, string? text)
    {
        var terminal = message with { Status = status, TranslatedText = status == MessageStatus.Translated ? text : null };
        consensus.Timeline.SetTerminalMessage(terminal);
        if (status == MessageStatus.Translated)
        {
            overlay.Add(terminal);
            if (history.Count < HistoryCapacity || terminal.DisplayOrder.CompareTo(history.Keys[0]) > 0)
            {
                if (history.Count == HistoryCapacity) history.RemoveAt(0);
                history.Add(terminal.DisplayOrder, new(terminal, clock.GetLocalNow().AddMilliseconds(terminal.FirstObservedAtMs - NowMs)));
            }
        }
        RecordOutcome(terminal);
        return terminal;
    }

    private void RecordOutcome(ChatMessage message) => Trace?.Write("terminal", new { message.TimelineEpoch,
        message.Seq, message.Status, totalMs = NowMs - message.FirstObservedAtMs });

    private static void CancelAndDispose(CancellationTokenSource? source)
    {
        if (source == null) return;
        try { source.Cancel(); }
        finally { source.Dispose(); }
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            Recording?.Stop();
            foreach (var job in unfinished.ToArray()) Finish(job, MessageStatus.Cancelled);
            history.Clear();
            aiContext.Clear();
            overlay.Clear();
            consensus.Reset(TimelineEpoch + 1);
        }
        try { CancelAndDispose(epochCts); }
        finally { CancelAndDispose(captureCts); }
    }
}
