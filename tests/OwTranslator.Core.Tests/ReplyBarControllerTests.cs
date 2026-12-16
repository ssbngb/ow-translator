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

    [Fact]
    public async Task AutoLanguageStaysWithTheCurrentTranslationUntilReopened()
    {
        var submit = controller.SubmitAsync("请等一下", confirmBeforeCopy: true);
        controller.SetLastSpeakerLanguage(DetectedLanguage.Korean);
        translator.Calls[0].Result.SetResult(new("Wait", ProviderId.EdgeFree));
        await submit;
        Assert.Equal(DetectedLanguage.English, controller.Snapshot.AutoTarget);
        controller.Open(12);
        Assert.Equal(DetectedLanguage.Korean, controller.Snapshot.AutoTarget);
    }

    [Fact]
    public async Task OversizeLocalGlossaryResultRequiresEditingEvenWhenAutoCopyIsEnabled()
    {
        var glossary = new GlossaryStore();
        string oversized = new('a', 100);
        glossary.Upsert(new("集合", oversized, DetectedLanguage.Chinese, DetectedLanguage.English));
        using var policy = new PolicyGate(new AppConfig { TranslationMode = TranslationMode.LocalOnly });
        using var bar = new ReplyBarController(new HybridTranslator(policy, glossary, time), clipboard, foreground,
            () => policy.Snapshot.Generation, (text, at) => echoes.Add((text, at)), () => 1000, time);
        bar.Open(12);
        bar.SetDraft("保留一段很长的手打草稿，这不应该放宽短语长度上限");
        await bar.SubmitCalloutAsync("集合", null, confirmBeforeCopy: false);
        Assert.Equal(ReplyBarState.Preview, bar.Snapshot.State);
        Assert.Equal(oversized, bar.Snapshot.RetryText);
        await bar.ConfirmPreviewAsync();
        await bar.RetryCopy();
        Assert.Empty(clipboard.Attempts);
        Assert.Empty(echoes);

        var corrected = new string('b', 48);
        bar.SetPreviewText(corrected);
        clipboard.Results.Enqueue(ClipboardWriteResult.Failed);
        await bar.ConfirmPreviewAsync();
        Assert.Equal(ReplyBarState.ClipboardFailed, bar.Snapshot.State);
        Assert.Empty(echoes);
        bar.SetLastSpeakerLanguage(DetectedLanguage.Japanese);
        await bar.RetryCopy();
        await bar.RetryCopy();
        Assert.Equal([corrected, corrected], clipboard.Attempts);
        Assert.Equal(corrected, Assert.Single(echoes).Text);
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("a\tb")]
    [InlineData("a\u2028b")]
    [InlineData("a\u2029b")]
    public async Task InvalidAutomaticResultCanBeCorrectedBeforeCopying(string invalid)
    {
        var send = controller.SubmitAsync("集合");
        translator.Calls[0].Result.SetResult(new(invalid, ProviderId.LocalGlossary));
        await send;
        Assert.Equal(ReplyBarState.Preview, controller.Snapshot.State);
        Assert.Equal(invalid, controller.Snapshot.RetryText);
        await controller.ConfirmPreviewAsync();
        Assert.Empty(clipboard.Attempts);
        Assert.Empty(echoes);
        controller.SetPreviewText("group up");
        await controller.ConfirmPreviewAsync();
        Assert.Equal("group up", Assert.Single(clipboard.Attempts));
        Assert.Equal("group up", Assert.Single(echoes).Text);
    }

    [Fact]
    public async Task RetranslationRevalidatesTheSubmittedPhraseAndRejectsPreviousSessionCallbacks()
    {
        controller.SetDraft("保留的长草稿不决定短语的长度上限");
        var send = controller.SubmitCalloutAsync("集合", DetectedLanguage.English, true);
        var text = new string('x', 48);
        translator.Calls[0].Result.SetResult(new(text, ProviderId.LocalGlossary));
        await send;
        var previous = controller.Snapshot;
        Assert.True(previous.CanConfirm);
        Assert.Equal(48, previous.MaxLength);

        var change = controller.RetranslatePreviewAsync(DetectedLanguage.Chinese);
        translator.Calls[1].Result.SetResult(new(text, ProviderId.LocalGlossary));
        await change;
        controller.SetLastSpeakerLanguage(DetectedLanguage.Korean);
        var current = controller.Snapshot;
        Assert.Equal(32, current.MaxLength);
        Assert.False(current.CanConfirm);
        Assert.Contains("缩短 16", current.ValidationMessage);
        await controller.ConfirmPreviewAsync();
        controller.SetPreviewText(text[..32], current.SessionId);
        controller.SetPreviewText("obsolete", previous.SessionId);
        await controller.ConfirmPreviewAsync(previous.SessionId);
        Assert.Empty(clipboard.Attempts);
        Assert.True(controller.Snapshot.CanConfirm);
        Assert.Null(controller.Snapshot.ValidationMessage);
        clipboard.Results.Enqueue(ClipboardWriteResult.Failed);
        await controller.ConfirmPreviewAsync(current.SessionId);
        controller.OnExternalDeactivate();
        controller.Open(12);
        await controller.RetryCopy(current.SessionId);
        Assert.Single(clipboard.Attempts);
        Assert.Empty(echoes);
        await controller.RetryCopy(controller.Snapshot.SessionId);
        Assert.Equal(text[..32], Assert.Single(echoes).Text);
    }

    [Fact]
    public async Task PreviewEditsRequireExplicitConfirmationAndOnlyAcceptedTextIsRecorded()
    {
        var submit = controller.SubmitAsync("原始回话", DetectedLanguage.Korean, confirmBeforeCopy: true);
        translator.Calls[0].Result.SetResult(new("first draft", ProviderId.LocalGlossary));
        await submit;
        Assert.Equal(ReplyBarState.Preview, controller.Snapshot.State);
        Assert.Equal("first draft", controller.Snapshot.LastTranslation);
        Assert.Empty(clipboard.Attempts);
        Assert.Empty(echoes);
        controller.SetPreviewText(" ");
        await controller.ConfirmPreviewAsync();
        Assert.Empty(clipboard.Attempts);
        controller.SetPreviewText("player revised");
        await controller.ConfirmPreviewAsync();
        await controller.ConfirmPreviewAsync();
        Assert.Equal(ReplyBarState.CopiedToast, controller.Snapshot.State);
        Assert.Equal("player revised", controller.Snapshot.LastTranslation);
        Assert.Equal("player revised", Assert.Single(clipboard.Attempts));
        Assert.Equal(("player revised", 1000L), Assert.Single(echoes));
    }

    [Theory]
    [InlineData("copy")]
    [InlineData("external")]
    [InlineData("reopen")]
    [InlineData("escape")]
    public async Task CalloutPreviewAndLanguageSwitchKeepTheHandTypedDraftSeparate(string action)
    {
        controller.SetDraft("手打草稿");
        var callout = controller.SubmitCalloutAsync("需要治疗", DetectedLanguage.English, true);
        translator.Calls[0].Result.SetResult(new("need healing", ProviderId.LocalGlossary));
        await callout;
        Assert.Equal("手打草稿", controller.Snapshot.Draft);
        controller.SetPreviewText("first preview edit");
        var switched = controller.RetranslatePreviewAsync(DetectedLanguage.Japanese);
        Assert.Equal("需要治疗", translator.Calls[1].Request.Text);
        Assert.Equal(DetectedLanguage.Japanese, translator.Calls[1].Request.TargetLang);
        translator.Calls[1].Result.SetResult(new("回復が必要", ProviderId.LocalGlossary));
        await switched;
        Assert.Equal("回復が必要", controller.Snapshot.RetryText);
        Assert.Empty(echoes);
        controller.SetPreviewText("edited callout result");
        switch (action)
        {
            case "copy":
                await controller.ConfirmPreviewAsync();
                Assert.Equal("edited callout result", Assert.Single(clipboard.Attempts));
                Assert.Equal("edited callout result", Assert.Single(echoes).Text);
                time.Advance(TimeSpan.FromSeconds(1));
                break;
            case "external": controller.OnExternalDeactivate(); break;
            case "reopen": break;
            case "escape": controller.CancelByEsc(); break;
        }
        controller.Open(12);
        Assert.Equal(action == "escape" ? "" : "手打草稿", controller.Snapshot.Draft);
        Assert.Null(controller.Snapshot.RetryText);
        Assert.Equal(ReplyBarState.Editing, controller.Snapshot.State);
        if (action != "copy")
        {
            Assert.Empty(clipboard.Attempts);
            Assert.Empty(echoes);
        }
    }

    [Fact]
    public async Task CancellingOrLeavingPreviewNeverMakesAnUnapprovedTranslationRetryable()
    {
        var submit = controller.SubmitAsync("未确认内容", confirmBeforeCopy: true);
        translator.Calls[0].Result.SetResult(new("unaccepted preview", ProviderId.LocalGlossary));
        await submit;
        controller.OnExternalDeactivate();
        controller.Open(12);
        Assert.Equal(ReplyBarState.Editing, controller.Snapshot.State);
        Assert.Equal("未确认内容", controller.Snapshot.Draft);
        await controller.RetryCopy();
        Assert.Empty(clipboard.Attempts);
        Assert.Empty(echoes);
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

    [Fact]
    public async Task FailureKeepsTargetUntilExplicitRetranslation()
    {
        controller.SetLastSpeakerLanguage(DetectedLanguage.Korean);
        clipboard.Results.Enqueue(ClipboardWriteResult.Failed);
        var send = controller.SubmitAsync("草稿");
        translator.Calls[0].Result.SetResult(new("ko", ProviderId.LocalGlossary));
        await send;
        controller.OnExternalDeactivate();
        controller.SetLastSpeakerLanguage(DetectedLanguage.Japanese);
        controller.Open(12);
        Assert.Equal(DetectedLanguage.Korean, controller.Snapshot.AutoTarget);
        var change = controller.RetranslatePreviewAsync(DetectedLanguage.Japanese);
        Assert.Equal(2, translator.Calls.Count);
        translator.Calls[1].Result.SetResult(new("ja", ProviderId.LocalGlossary));
        await change;
        await controller.RetryCopy();
        Assert.Equal(["ko"], clipboard.Attempts);
        await controller.ConfirmPreviewAsync();
        Assert.Equal(["ko", "ja"], clipboard.Attempts);
    }

    [Fact]
    public async Task UnexpectedTranslatorErrorRestoresEditing()
    {
        var task = controller.SubmitAsync("草稿");
        translator.Calls.Single().Result.SetException(new InvalidOperationException());
        await task;
        Assert.Equal(ReplyBarState.TranslationFailed, controller.Snapshot.State);
        Assert.Equal("草稿", controller.Snapshot.Draft);
        Assert.Empty(clipboard.Attempts);
    }

    [Fact]
    public async Task ReservedCopyCannotBeAcceptedTwiceOrRetriedOnReopen()
    {
        var gate = new ReservationClipboard();
        using var bar = new ReplyBarController(translator, gate, foreground, () => 5,
            (text, at) => echoes.Add((text, at)), () => 100, time);
        bar.Open(1);
        var task = bar.SubmitAsync("草稿");
        translator.Calls.Single().Result.SetResult(new("yes", ProviderId.LocalGlossary));
        await gate.Reserved.Task.WaitAsync(TimeSpan.FromSeconds(3));
        bar.OnExternalDeactivate();
        bar.Open(1);
        gate.Accept.SetResult();
        await task;
        Assert.Single(echoes);
        Assert.Null(bar.Snapshot.RetryText);
    }

    private sealed class ReservationClipboard : IReplyClipboard
    {
        public TaskCompletionSource Reserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Accept = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ClipboardWriteResult TrySetText(nint owner, string text) => throw new NotSupportedException();
        public async Task<ClipboardWriteResult> TrySetTextAsync(nint owner, string text, Func<bool> reserve, Action? accepted = null)
        {
            if (!reserve()) return ClipboardWriteResult.Cancelled;
            Reserved.SetResult();
            await Accept.Task;
            accepted!();
            accepted();
            return ClipboardWriteResult.Success;
        }
    }
}
