using OwTranslator.Core.Models;
using OwTranslator.Core.Parsing;
using OwTranslator.Core.Translation;

namespace OwTranslator.App.Reply;

public enum ReplyBarState { Hidden, Editing, Translating, TranslationFailed, Preview, Copying, ClipboardFailed, CopiedToast }

public sealed record ReplyBarSnapshot(long SessionId, ReplyBarState State, ForegroundState ForegroundState,
    string Draft, string? RetryText, DetectedLanguage AutoTarget)
{
    public bool IsVisible => State != ReplyBarState.Hidden;
    public DetectedLanguage? PendingTarget { get; init; }
    public string? LastTranslation { get; init; }
    internal string? SubmittedText { get; init; }
    internal DisplayTextValidation? Validation { get; init; }
    public bool CanConfirm => Validation is { IsValid: true };
    public int? MaxLength => Validation?.MaxLength;
    public string? ValidationMessage => Validation?.Error switch
    {
        DisplayTextError.Blank => "译文不能是空白，请输入内容",
        DisplayTextError.TooLong => $"当前 {RetryText!.Length} / 上限 {MaxLength}，请缩短 {RetryText.Length - MaxLength} 个字符",
        DisplayTextError.ControlCharacter => "请删除换行或控制字符",
        _ => null
    };
}

public sealed class ReplyBarController(ITranslator translator, IReplyClipboard clipboard, IForegroundWindowService foreground,
    Func<long> policyGeneration, Action<string, long> recordCopiedReply, Func<long> nowMs, TimeProvider clock,
    Action<Action>? dispatchNotification = null, Func<TimeSpan>? translationBudget = null) : IDisposable
{
    private readonly object sync = new();
    private readonly SemaphoreSlim clipboardSlot = new(1);
    private ReplyBarState state;
    private ForegroundState foregroundState = ForegroundState.ExternalForeground;
    private ForegroundState previousForeground = ForegroundState.ExternalForeground;
    private DetectedLanguage autoTarget = DetectedLanguage.English;
    private DetectedLanguage? submittedAutoTarget, pendingTarget;
    private nint previousHwnd, window;
    private string draft = "";
    private string? submittedText;
    private bool submittingCallout;
    private long reservedSession = -1;
    private long submissionEpoch;
    internal Func<long>? CurrentEpoch { get; init; }
    internal Action<long, string, long>? RecordInEpoch { get; init; }
    private string? retryText;
    private string? lastTranslation;
    private long session;
    private CancellationTokenSource? sessionCts;
    private ITimer? toast;
    private bool disposed;

    public event Action<ReplyBarSnapshot>? StateChanged;
    public ReplyBarSnapshot Snapshot
    {
        get
        {
            lock (sync) return new(session, state, foregroundState, draft, retryText, submittedAutoTarget ?? autoTarget)
            {
                PendingTarget = retryText == null ? null : pendingTarget,
                LastTranslation = lastTranslation,
                SubmittedText = submittedText,
                Validation = state is ReplyBarState.Preview or ReplyBarState.ClipboardFailed ? ValidatePending() : null
            };
        }
    }

    private DisplayTextValidation? ValidatePending() =>
        submittedText != null && pendingTarget is { } target && retryText != null
            ? DisplayText.Validate(submittedText, retryText, target) : null;

    public void SetWindowHandle(nint hwnd) { lock (sync) window = hwnd; }

    public void SetForegroundState(ForegroundState value)
    {
        lock (sync)
        {
            if (disposed || foregroundState == value) return;
            foregroundState = value;
        }
        Publish();
    }

    public void SetLastSpeakerLanguage(DetectedLanguage language)
    {
        if (language is not (DetectedLanguage.English or DetectedLanguage.Korean or DetectedLanguage.Japanese)) return;
        lock (sync)
        {
            if (disposed || autoTarget == language) return;
            autoTarget = language;
        }
        Publish();
    }

    public void Open(nint previousHwnd)
    {
        CancellationTokenSource? old;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (state == ReplyBarState.Preview || reservedSession == session) retryText = null;
            if (retryText == null) submittedText = null;
            old = RenewSession(open: true);
            if (previousHwnd != window || this.previousHwnd == 0)
            {
                this.previousHwnd = previousHwnd;
                previousForeground = foregroundState;
            }
            if (window != 0 && foreground.GetForegroundWindow() == window)
                foregroundState = ForegroundState.ReplyBarForeground;
            state = retryText == null ? ReplyBarState.Editing : ReplyBarState.ClipboardFailed;
        }
        Cancel(old);
        Publish();
    }

    public void SetDraft(string text)
    {
        lock (sync)
        {
            if (state is not (ReplyBarState.Editing or ReplyBarState.TranslationFailed or ReplyBarState.ClipboardFailed)
                || draft == text) return;
            draft = text;
            submittedAutoTarget = null;
            submittedText = null;
            retryText = null;
            state = ReplyBarState.Editing;
        }
        Publish();
    }

    public Task SubmitAsync(string inputText, DetectedLanguage? explicitTarget = null, bool confirmBeforeCopy = false) =>
        TranslateAsync(inputText, explicitTarget, confirmBeforeCopy, callout: false);

    internal Task SubmitCalloutAsync(string text, DetectedLanguage? target, bool confirmBeforeCopy) =>
        TranslateAsync(text, target, confirmBeforeCopy, callout: true);

    internal Task RetranslatePreviewAsync(DetectedLanguage? target) =>
        TranslateAsync(null, target, confirmBeforeCopy: true, callout: false);

    private async Task TranslateAsync(string? inputText, DetectedLanguage? explicitTarget, bool confirmBeforeCopy, bool callout)
    {
        if (explicitTarget is DetectedLanguage.Mixed or DetectedLanguage.Unknown)
            throw new ArgumentOutOfRangeException(nameof(explicitTarget));
        CancellationTokenSource? old;
        CancellationToken token;
        long id;
        DetectedLanguage target;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            bool retranslating = inputText == null;
            if (retranslating)
            {
                if (state is not (ReplyBarState.Preview or ReplyBarState.ClipboardFailed) || submittedText == null) return;
                inputText = submittedText;
                callout = submittingCallout;
            }
            if (state == ReplyBarState.Hidden) throw new InvalidOperationException("Open the reply bar before submitting.");
            if (state is ReplyBarState.Copying or ReplyBarState.CopiedToast || callout && state == ReplyBarState.Preview && !retranslating)
                return;
            ArgumentException.ThrowIfNullOrWhiteSpace(inputText);
            old = RenewSession(open: true);
            token = sessionCts!.Token;
            id = session;
            state = ReplyBarState.Translating;
            submittingCallout = callout;
            submittedText = inputText;
            if (!callout) draft = inputText;
            retryText = null;
            target = explicitTarget ?? autoTarget;
            pendingTarget = target;
            submittedAutoTarget = explicitTarget == null ? target : null;
            submissionEpoch = CurrentEpoch?.Invoke() ?? 0;
        }
        Cancel(old);
        Publish();
        try
        {
            token.ThrowIfCancellationRequested();
            var request = new TranslationRequest(inputText, LanguageDetector.Analyze(inputText).Language, target,
                TranslationDirection.Outgoing, policyGeneration());
            var result = await translator.TranslateAsync(request, translationBudget?.Invoke() ?? TimeSpan.FromSeconds(3), token)
                .ConfigureAwait(false);
            bool autoCopy;
            lock (sync)
            {
                if (!IsCurrent(id)) return;
                retryText = result?.Text;
                if (retryText == null) submittedAutoTarget = null;
                else lastTranslation = retryText;
                autoCopy = !confirmBeforeCopy && ValidatePending() is { IsValid: true };
                state = retryText == null ? ReplyBarState.TranslationFailed :
                    autoCopy ? ReplyBarState.Copying : ReplyBarState.Preview;
            }
            Publish();
            if (autoCopy) await CopyAsync(id, result!.Text, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            lock (sync)
            {
                if (!IsCurrent(id)) return;
                submittedAutoTarget = null;
                state = ReplyBarState.TranslationFailed;
            }
            Publish();
        }
    }

    public void SetPreviewText(string text, long? expectedSession = null)
    {
        lock (sync)
        {
            if (state != ReplyBarState.Preview || expectedSession.HasValue && session != expectedSession || retryText == text) return;
            retryText = text;
        }
        Publish();
    }

    public Task ConfirmPreviewAsync(long? expectedSession = null) => CopyPendingText(ReplyBarState.Preview, expectedSession);

    public Task RetryCopy(long? expectedSession = null) => CopyPendingText(ReplyBarState.ClipboardFailed, expectedSession);

    private Task CopyPendingText(ReplyBarState expectedState, long? expectedSession)
    {
        string text;
        long id;
        CancellationToken token;
        lock (sync)
        {
            if (state != expectedState || expectedSession.HasValue && session != expectedSession ||
                ValidatePending() is not { IsValid: true }) return Task.CompletedTask;
            state = ReplyBarState.Copying;
            text = retryText!;
            id = session;
            token = sessionCts!.Token;
        }
        Publish();
        return CopyAsync(id, text, token);
    }

    private async Task CopyAsync(long id, string text, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            ClipboardWriteResult write;
            try
            {
                await clipboardSlot.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    nint owner;
                    long epoch;
                    lock (sync) { owner = window; epoch = submissionEpoch; }
                    int accepted = 0;
                    write = await clipboard.TrySetTextAsync(owner, text, () =>
                    {
                        lock (sync)
                        {
                            if (!IsCurrent(id) || state != ReplyBarState.Copying || ct.IsCancellationRequested ||
                                reservedSession == id || ValidatePending() is not { IsValid: true }) return false;
                            // Reservation wins against a later close. No COM call holds this lock.
                            reservedSession = id;
                            return true;
                        }
                    }, () =>
                    {
                        if (Interlocked.Exchange(ref accepted, 1) != 0) return;
                        if (RecordInEpoch != null) RecordInEpoch(epoch, text, nowMs());
                        else recordCopiedReply(text, nowMs());
                    }).ConfigureAwait(false);
                }
                finally { clipboardSlot.Release(); }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                System.Diagnostics.Trace.TraceInformation("Reply clipboard write failed ({0}).", error.GetType().Name);
                write = ClipboardWriteResult.Failed;
            }

            Task? wait = null;
            lock (sync)
            {
                if (reservedSession == id) reservedSession = -1;
                if (!IsCurrent(id) || state != ReplyBarState.Copying) return;
                if (write == ClipboardWriteResult.Success)
                {
                    if (!submittingCallout) draft = "";
                    submittedText = null;
                    retryText = null;
                    lastTranslation = text;
                    state = ReplyBarState.CopiedToast;
                    toast = clock.CreateTimer(_ => Close(id, external: false), null,
                        TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
                }
                else if (write == ClipboardWriteResult.Busy && attempt < 3)
                    wait = Task.Delay(TimeSpan.FromMilliseconds(20), clock, ct);
                else state = ReplyBarState.ClipboardFailed;
            }
            if (wait == null) { Publish(); return; }
            try { await wait.ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        }
    }

    public void CancelByEsc() => Close(null, external: false);
    public void OnExternalDeactivate() => Close(null, external: true);
    internal void OnExternalDeactivate(long expectedSession) => Close(null, external: true, expectedSession);

    private void Close(long? toastSession, bool external, long? expectedSession = null)
    {
        CancellationTokenSource? old;
        lock (sync)
        {
            if (disposed || expectedSession.HasValue && session != expectedSession || state == ReplyBarState.Hidden ||
                (toastSession.HasValue && (session != toastSession || state != ReplyBarState.CopiedToast))) return;
            if (state == ReplyBarState.Preview || reservedSession == session)
            {
                retryText = null;
                submittedText = null;
            }
            old = RenewSession(open: false);
            state = ReplyBarState.Hidden;
            if (external) foregroundState = ForegroundState.ExternalForeground;
            else
            {
                if (!toastSession.HasValue) draft = "";
                submittedText = null;
                retryText = null;
                if (window != 0 && previousHwnd != 0 && foreground.GetForegroundWindow() == window)
                    foreground.TrySetForegroundWindow(previousHwnd);
                var active = foreground.GetForegroundWindow();
                foregroundState = active != 0 && active == previousHwnd ? previousForeground :
                    active != 0 && active == window ? ForegroundState.ReplyBarForeground : ForegroundState.ExternalForeground;
            }
            previousHwnd = 0;
        }
        Cancel(old);
        Publish();
    }

    private bool IsCurrent(long id) => !disposed && session == id && state != ReplyBarState.Hidden;

    private CancellationTokenSource? RenewSession(bool open)
    {
        if (retryText == null) submittedAutoTarget = null;
        session++;
        toast?.Dispose();
        toast = null;
        var old = sessionCts;
        sessionCts = open ? new() : null;
        return old;
    }

    private static void Cancel(CancellationTokenSource? source)
    {
        if (source == null) return;
        try { source.Cancel(); }
        finally { source.Dispose(); }
    }

    private void Publish()
    {
        var snapshot = Snapshot;
        if (dispatchNotification == null) StateChanged?.Invoke(snapshot);
        else dispatchNotification(() => StateChanged?.Invoke(snapshot));
    }

    public void Dispose()
    {
        CancellationTokenSource? old;
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            old = RenewSession(open: false);
            state = ReplyBarState.Hidden;
            draft = "";
            retryText = null;
            lastTranslation = null;
            submittedText = null;
        }
        Cancel(old);
    }
}
