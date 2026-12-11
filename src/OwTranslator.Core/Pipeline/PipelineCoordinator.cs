using OwTranslator.Core.Models;
using OwTranslator.Core.Parsing;
using OwTranslator.Core.Translation;

namespace OwTranslator.Core.Pipeline;

/// <summary>Stamp captured pixels with this permit's generations and the coordinator's NowMs.</summary>
public sealed record CapturePermit(object Engine, long CaptureGeneration, long TimelineEpoch, CancellationToken CancellationToken);
public sealed record PipelineCommit(CommitResult Commit, Task<ChatMessage> Completion);

public sealed class PipelineCoordinator : IDisposable
{
    private const int MaxQueue = 16, MaxConcurrency = 3;
    private const long MaxAgeMs = 4000, DispatchMarginMs = 300;
    private readonly object sync = new();
    private readonly PolicyGate gate;
    private readonly ITranslator translator;
    private readonly TimeProvider clock;
    private readonly Action<CancellationTokenSource?> cancelAndDispose;
    private readonly MultiFrameConsensus consensus;
    private readonly AdaptivePatrolScheduler patrol = new();
    private readonly OverlayLineBuffer overlay;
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
        internal readonly TaskCompletionSource<ChatMessage> Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly CancellationTokenSource Deadline, Linked;
        internal CancellationTokenRegistration DeadlineRegistration;
        internal LinkedListNode<Job>? Node;
        internal bool Running;

        internal Job(ChatMessage message, TranslationRequest request, TimeSpan due, TimeProvider clock, CancellationToken epochToken)
        {
            Message = message;
            Request = request;
            Deadline = new(due, clock);
            Linked = CancellationTokenSource.CreateLinkedTokenSource(epochToken, Deadline.Token);
        }

        public void Dispose()
        {
            DeadlineRegistration.Unregister();
            Deadline.Dispose();
            Linked.Dispose();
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

    public long NowMs => clock.GetElapsedTime(0, clock.GetTimestamp()).Ticks / TimeSpan.TicksPerMillisecond;
    public long CaptureGeneration { get { lock (sync) return consensus.CaptureGeneration; } }
    public long TimelineEpoch { get { lock (sync) return consensus.Timeline.TimelineEpoch; } }
    public IReadOnlyList<ChatMessage> Messages { get { lock (sync) return consensus.Timeline.Messages; } }
    public IReadOnlyList<ChatMessage> Visible { get { lock (sync) return overlay.Visible; } }
    public CancellationToken ActiveEpochToken { get { lock (sync) return epochCts.Token; } }
    public void SetMaxVisibleLines(int count) => overlay.SetCapacity(count);
    public void RecordCopiedReply(string text, long copiedAtMs) => consensus.SelfEchoFilter.RecordCopiedReply(text, copiedAtMs);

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
                permit = new(engine, CaptureGeneration, TimelineEpoch, captureCts.Token);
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
                !patrol.CanCapture(permit.Engine, state) ||
                !patrol.TryBegin(permit.Engine, frame, consensus.HasPendingCandidates, hasBrightTextBand)) return false;
            if (consensus.BeginFrame(frame)) return true;
            patrol.Finish(permit.Engine, frame);
            return false;
        }
    }

    /// <summary>Call only when OCR actually returns, including after a generation change.</summary>
    public IReadOnlyList<PipelineCommit> CompleteOcr(CapturePermit permit, CaptureFrame frame, IEnumerable<OcrLine> lines,
        DetectedLanguage target = DetectedLanguage.Chinese)
    {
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
        try
        {
            visible = LineMerger.Merge(lines).Select(line => OwChatParser.Parse(line, filters)).OfType<ParsedMessage>().ToArray();
        }
        catch
        {
            // A broken result ends this confirmation. Previously confirmed rows
            // behind it must still reach the timeline and translation queue.
            CancelOcr(permit, frame, target);
            throw;
        }
        lock (sync)
        {
            if (!patrol.Finish(permit.Engine, frame) || disposed || permit.CancellationToken.IsCancellationRequested)
                return [];
            return Schedule(consensus.CompleteFrame(frame, visible, filters), target);
        }
    }

    public IReadOnlyList<PipelineCommit> CancelOcr(CapturePermit permit, CaptureFrame frame,
        DetectedLanguage target = DetectedLanguage.Chinese)
    {
        lock (sync)
        {
            if (!patrol.Finish(permit.Engine, frame, cancelled: true) || disposed || permit.CancellationToken.IsCancellationRequested)
                return [];
            return Schedule(consensus.CancelFrame(frame, gate.Snapshot.Config.Filters), target);
        }
    }

    public IReadOnlyList<PipelineCommit> CheckConsensusDeadline(DetectedLanguage target = DetectedLanguage.Chinese)
    {
        lock (sync)
        {
            if (disposed) return [];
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
            overlay.Clear();
        }
        try { cancelAndDispose(oldEpoch); }
        finally { cancelAndDispose(oldCapture); }
    }

    private IReadOnlyList<PipelineCommit> Schedule(IReadOnlyList<CommitResult> commits, DetectedLanguage target)
    {
        var scheduled = new List<PipelineCommit>(commits.Count);
        long policyGeneration = gate.Snapshot.Generation;
        foreach (var commit in commits)
        {
            var message = commit.Message;
            if (message.Status != MessageStatus.Pending)
            {
                scheduled.Add(new(commit, Task.FromResult(message)));
                continue;
            }
            long remaining = RemainingMs(message);
            if (remaining <= 0)
            {
                var expired = message with { Status = MessageStatus.Expired };
                consensus.Timeline.SetTerminalMessage(expired);
                scheduled.Add(new(commit, Task.FromResult(expired)));
                continue;
            }
            var request = new TranslationRequest(message.Body, message.SourceLang, target, TranslationDirection.Incoming,
                policyGeneration, message.TimelineEpoch, CaptureGeneration);
            var job = new Job(message, request, TimeSpan.FromMilliseconds(remaining), clock, epochCts.Token);
            if (waiting.Count == MaxQueue) Finish(waiting.First!.Value, MessageStatus.DroppedBackpressure);
            unfinished.Add(job);
            job.Node = waiting.AddLast(job);
            job.DeadlineRegistration = job.Deadline.Token.Register(() => Expire(job));
            scheduled.Add(new(commit, job.Finished.Task));
            Dispatch();
        }
        return scheduled;
    }

    private long RemainingMs(ChatMessage message) => MaxAgeMs - (NowMs - message.FirstObservedAtMs);

    private void Expire(Job job)
    {
        lock (sync)
        {
            Finish(job, MessageStatus.Expired);
        }
    }

    private void Dispatch()
    {
        while (!disposed && running < MaxConcurrency && waiting.First is { } head)
        {
            var job = head.Value;
            waiting.RemoveFirst();
            job.Node = null;
            if (!gate.IsCurrent(job.Request.PolicyGeneration, job.Request.TimelineEpoch))
            {
                Finish(job, MessageStatus.Cancelled);
                continue;
            }
            if (RemainingMs(job.Message) <= DispatchMarginMs)
            {
                Finish(job, MessageStatus.Expired);
                continue;
            }
            running++;
            job.Running = true;
            _ = Task.Run(() => RunAsync(job));
        }
    }

    private async Task RunAsync(Job job)
    {
        TranslationResult? translated = null;
        MessageStatus status = MessageStatus.Failed;
        try
        {
            long remaining;
            lock (sync)
            {
                if (job.Finished.Task.IsCompleted) return;
                remaining = RemainingMs(job.Message);
                if (remaining <= DispatchMarginMs) { Finish(job, MessageStatus.Expired); return; }
                if (!gate.IsCurrent(job.Request.PolicyGeneration, job.Request.TimelineEpoch))
                { Finish(job, MessageStatus.Cancelled); return; }
            }
            translated = await translator.TranslateAsync(job.Request, TimeSpan.FromMilliseconds(remaining),
                job.Linked.Token).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(translated?.Text)) status = MessageStatus.Translated;
        }
        catch (OperationCanceledException) { status = MessageStatus.Cancelled; }
        catch (Exception) { status = MessageStatus.Failed; }
        finally
        {
            lock (sync)
            {
                if (!job.Finished.Task.IsCompleted)
                {
                    bool current = gate.TryAccept(job.Request.PolicyGeneration, job.Request.TimelineEpoch, () =>
                    {
                        if (RemainingMs(job.Message) <= 0) Finish(job, MessageStatus.Expired);
                        else Finish(job, status, translated?.Text);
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
        if (job.Node != null) { waiting.Remove(job.Node); job.Node = null; }
        var terminal = job.Message with { Status = status, TranslatedText = status == MessageStatus.Translated ? text : null };
        consensus.Timeline.SetTerminalMessage(terminal);
        if (status == MessageStatus.Translated) overlay.Add(terminal);
        job.Finished.TrySetResult(terminal);
        if (!job.Running) job.Dispose();
    }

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
            foreach (var job in unfinished.ToArray()) Finish(job, MessageStatus.Cancelled);
        }
        try { CancelAndDispose(epochCts); }
        finally { CancelAndDispose(captureCts); }
    }
}
