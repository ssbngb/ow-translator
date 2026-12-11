using OwTranslator.App.Reply;
using OwTranslator.Core.Models;
using OwTranslator.Core.Translation;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class ReplyBarControllerTests : IDisposable
{
    private sealed record Call(TranslationRequest Request, CancellationToken Token,
        TaskCompletionSource<TranslationResult?> Result);

    private sealed class Translator : ITranslator
    {
        public List<Call> Calls { get; } = [];
        public Task<TranslationResult?> TranslateAsync(TranslationRequest request, TimeSpan remaining, CancellationToken ct)
        {
            var result = new TaskCompletionSource<TranslationResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Calls.Add(new(request, ct, result));
            return result.Task;
        }
    }

    private sealed class Clipboard : IReplyClipboard
    {
        public Queue<ClipboardWriteResult> Results { get; } = [];
        public List<string> Attempts { get; } = [];
        public System.Threading.Channels.Channel<int> Attempted { get; } = System.Threading.Channels.Channel.CreateUnbounded<int>();
        public ClipboardWriteResult TrySetText(nint owner, string text)
        {
            Attempts.Add(text);
            Attempted.Writer.TryWrite(Attempts.Count);
            return Results.Count > 0 ? Results.Dequeue() : ClipboardWriteResult.Success;
        }
    }

    private sealed class Foreground : IForegroundWindowService
    {
        public nint Current = 23;
        public List<nint> Restores { get; } = [];
        public nint GetForegroundWindow() => Current;
        public bool TrySetForegroundWindow(nint handle) { Restores.Add(handle); Current = handle; return true; }
    }

    private readonly ManualTimeProvider time = new();
    private readonly Translator translator = new();
    private readonly Clipboard clipboard = new();
    private readonly Foreground foreground = new();
    private readonly List<(string Text, long CopiedAt)> echoes = [];
    private readonly ReplyBarController controller;

    public ReplyBarControllerTests()
    {
        controller = new(translator, clipboard, foreground, () => 5,
            (text, at) => echoes.Add((text, at)), () => 1000 + time.GetTimestamp() / TimeSpan.TicksPerMillisecond, time);
        controller.SetWindowHandle(23);
        controller.Open(12);
    }

    [Theory]
    [InlineData("esc")]
    [InlineData("external")]
    [InlineData("resubmit")]
    [InlineData("reopen")]
    public async Task InvalidatedTranslationCannotCopyOrAffectNextSession(string action)
    {
        var old = controller.SubmitAsync("快来");
        var oldCall = translator.Calls[0];
        Task? latest = null;
        switch (action)
        {
            case "esc": controller.CancelByEsc(); break;
            case "external": controller.OnExternalDeactivate(); break;
            case "reopen": controller.Open(12); break;
            default: latest = controller.SubmitAsync("新的"); break;
        }
        Assert.True(oldCall.Token.IsCancellationRequested);
        oldCall.Result.SetResult(new("obsolete", ProviderId.LocalGlossary));
        await old;
        Assert.Empty(clipboard.Attempts);
        Assert.Empty(echoes);
        if (latest != null)
        {
            translator.Calls[1].Result.SetResult(new("latest", ProviderId.LocalGlossary));
            await latest;
            Assert.Equal(["latest"], clipboard.Attempts);
        }
    }

    [Fact]
    public void ReopeningFromTheFocusedReplyBarRestoresTheOriginalWindowOnEscape()
    {
        foreground.Current = 12;
        controller.SetForegroundState(ForegroundState.GameForeground);
        controller.Open(foreground.Current);
        foreground.Current = 23;
        controller.SetForegroundState(ForegroundState.ReplyBarForeground);
        controller.Open(foreground.Current);
        controller.CancelByEsc();
        Assert.Equal([(nint)12], foreground.Restores);
        Assert.Equal(ForegroundState.GameForeground, controller.Snapshot.ForegroundState);
    }

    [Fact]
    public async Task DraftAndFailedTranslationSurviveExternalSwitchAndRetryRecordsOnlyAtSuccess()
    {
        controller.SetDraft("草稿");
        controller.OnExternalDeactivate();
        Assert.Equal(ReplyBarState.Hidden, controller.Snapshot.State);
        Assert.Equal(ForegroundState.ExternalForeground, controller.Snapshot.ForegroundState);
        controller.Open(12);
        Assert.Equal("草稿", controller.Snapshot.Draft);
        clipboard.Results.Enqueue(ClipboardWriteResult.Failed);
        var send = controller.SubmitAsync("快来");
        translator.Calls[0].Result.SetResult(new("come here", ProviderId.LocalGlossary));
        await send;
        Assert.Equal(ReplyBarState.ClipboardFailed, controller.Snapshot.State);
        Assert.Empty(echoes);
        controller.OnExternalDeactivate();
        time.Advance(TimeSpan.FromSeconds(3));
        controller.Open(12);
        Assert.Equal("come here", controller.Snapshot.RetryText);
        await controller.RetryCopy();
        Assert.Equal(("come here", 4000L), Assert.Single(echoes));
        Assert.Equal(ReplyBarState.CopiedToast, controller.Snapshot.State);
        time.Advance(TimeSpan.FromMilliseconds(999));
        Assert.True(controller.Snapshot.IsVisible);
        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.False(controller.Snapshot.IsVisible);
        Assert.Equal([(nint)12], foreground.Restores);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoFocusRestoreAfterFocusLossOrWithoutPreviousHandle(bool focusLost)
    {
        controller.Open(focusLost ? 12 : 0);
        var send = controller.SubmitAsync("急救");
        translator.Calls[0].Result.SetResult(new("help", ProviderId.LocalGlossary));
        await send;
        if (focusLost) foreground.Current = 72;
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Empty(foreground.Restores);
    }

    [Fact]
    public async Task ExternalDeactivateStopsToastBeforeFollowingSession()
    {
        var send = controller.SubmitAsync("急救");
        translator.Calls[0].Result.SetResult(new("help", ProviderId.LocalGlossary));
        await send;
        controller.OnExternalDeactivate();
        controller.Open(72);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(ReplyBarState.Editing, controller.Snapshot.State);
        Assert.Empty(foreground.Restores);
    }

    [Fact]
    public async Task CancellationDuringClipboardContentionForbidsDelayedWrite()
    {
        clipboard.Results.Enqueue(ClipboardWriteResult.Busy);
        var send = controller.SubmitAsync("草稿");
        translator.Calls[0].Result.SetResult(new("obsolete", ProviderId.LocalGlossary));
        await NextAttempt();
        controller.OnExternalDeactivate();
        await send.WaitAsync(TimeSpan.FromSeconds(2));
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(["obsolete"], clipboard.Attempts);
        Assert.Empty(echoes);
        controller.Open(12);
        Assert.Equal("obsolete", controller.Snapshot.RetryText);
    }

    [Fact]
    public async Task TargetsDefaultToEnglishFollowEligiblePlayersAndAllowExplicitOverride()
    {
        foreach (var (speaker, target, expected) in new (DetectedLanguage?, DetectedLanguage?, DetectedLanguage)[] {
            (null, null, DetectedLanguage.English), (DetectedLanguage.Korean, null, DetectedLanguage.Korean),
            (DetectedLanguage.Chinese, null, DetectedLanguage.Korean), (DetectedLanguage.Mixed, null, DetectedLanguage.Korean),
            (null, DetectedLanguage.Japanese, DetectedLanguage.Japanese) })
        {
            controller.Open(12);
            if (speaker is {} language) controller.SetLastSpeakerLanguage(language);
            var send = controller.SubmitAsync("回话", target);
            var call = translator.Calls[^1];
            Assert.Equal((TranslationDirection.Outgoing, DetectedLanguage.Chinese, expected, 5L),
                (call.Request.Direction, call.Request.SourceLang, call.Request.TargetLang, call.Request.PolicyGeneration));
            call.Result.SetResult(null);
            await send;
            Assert.Equal(ReplyBarState.TranslationFailed, controller.Snapshot.State);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClipboardLockGetsThreeShortRetriesAndRecordsOnlySuccessfulFourthAttempt(bool succeeds)
    {
        for (int i = 0; i < 3; i++) clipboard.Results.Enqueue(ClipboardWriteResult.Busy);
        clipboard.Results.Enqueue(succeeds ? ClipboardWriteResult.Success : ClipboardWriteResult.Busy);
        var task = controller.SubmitAsync("回话");
        translator.Calls[0].Result.SetResult(new("hello", ProviderId.LocalGlossary));
        for (int i = 1; i <= 3; i++)
        {
            Assert.Equal(i, await NextAttempt());
            // Reading the snapshot waits for this attempt to finish scheduling its retry.
            Assert.Equal(ReplyBarState.Copying, controller.Snapshot.State);
            time.Advance(TimeSpan.FromMilliseconds(20));
        }
        await task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(4, clipboard.Attempts.Count);
        Assert.Equal(succeeds ? ReplyBarState.CopiedToast : ReplyBarState.ClipboardFailed, controller.Snapshot.State);
        Assert.Equal(succeeds ? 1 : 0, echoes.Count);
    }

    private Task<int> NextAttempt() => clipboard.Attempted.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));

    public void Dispose() => controller.Dispose();
}
