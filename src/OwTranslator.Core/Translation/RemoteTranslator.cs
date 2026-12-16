using System.Net;
using System.Text.Json;
using OwTranslator.Core.Models;

namespace OwTranslator.Core.Translation;

internal abstract class RemoteTranslator(PolicyGate gate, ProviderId id, TimeSpan timeout)
{
    protected PolicyGate Gate => gate;
    public ProviderId Id => id;
    public TimeSpan Timeout => timeout;
    public virtual TimeSpan TimeoutFor(AppConfig config) => Timeout;
    public abstract string CacheIdentity(AppConfig config);
    public abstract Task<string?> TranslateAsync(TranslationRequest request, AppConfig config, TranslationBudget budget);

    protected async Task<string> SendAsync(HttpRequestMessage message, TranslationRequest request, TranslationBudget budget)
    {
        using (message)
        using (var response = await gate.SendAsync(id, message, request.PolicyGeneration, request.TimelineEpoch,
            budget.Token, budget).ConfigureAwait(false))
        {
            if (!response.IsSuccessStatusCode)
                throw StatusFailure(response);
            return await response.Content.ReadAsStringAsync(budget.Token).ConfigureAwait(false);
        }
    }

    protected TranslationHttpException StatusFailure(HttpResponseMessage response) =>
        new(response.StatusCode, gate.GetRetryAfter(response));

    protected static string? LanguageCode(DetectedLanguage language) => language switch
    {
        DetectedLanguage.Chinese => "zh-CN",
        DetectedLanguage.English => "en",
        DetectedLanguage.Japanese => "ja",
        DetectedLanguage.Korean => "ko",
        _ => null
    };

    protected static string? StringProperty(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    protected static JsonElement First(JsonElement element) =>
        element.ValueKind == JsonValueKind.Array && element.GetArrayLength() > 0 ? element[0] : default;

    protected static JsonElement Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;
}

internal sealed class TranslationHttpException(HttpStatusCode status, TimeSpan? retryAfter)
    : HttpRequestException("Translation service returned an unsuccessful response.", null, status)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

internal sealed class TranslationBudget : IDisposable
{
    private enum DispatchPhase { Waiting, SessionPage, Translation, Settled }
    private DispatchPhase phase;
    private readonly TimeProvider clock;
    private readonly long started;
    private readonly TimeSpan duration;
    private readonly TranslationBudget? parent;
    private readonly CancellationTokenSource timer;
    private readonly CancellationTokenSource cancellation;

    internal TranslationBudget(TimeProvider clock, long started, TimeSpan duration, CancellationToken ct,
        TranslationBudget? parent = null)
    {
        this.clock = clock;
        this.started = started;
        this.duration = duration;
        this.parent = parent;
        var due = Remaining;
        timer = new(due > TimeSpan.Zero ? due : TimeSpan.Zero, clock);
        cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
        Token = cancellation.Token;
    }

    public CancellationToken Token { get; }
    public TimeSpan Remaining
    {
        get
        {
            var time = duration - clock.GetElapsedTime(started);
            return parent?.Remaining is { } shared && shared < time ? shared : time;
        }
    }

    internal bool IsOpen => !Token.IsCancellationRequested && Remaining > TimeSpan.Zero;
    internal TranslationBudget ForProvider(TimeSpan limit) => new(clock, clock.GetTimestamp(), limit, Token, this);

    // A provider lane has one sender, but its outer WaitAsync can time out before
    // the sender resumes. Never let a late continuation reopen a settled lane.
    internal void WaitForSession() => SetPhase(DispatchPhase.Waiting);
    internal void BeginSend(HttpMethod method) =>
        SetPhase(method == HttpMethod.Get ? DispatchPhase.SessionPage : DispatchPhase.Translation);

    private void SetPhase(DispatchPhase next)
    {
        var previous = phase;
        if (previous == DispatchPhase.Settled || Interlocked.CompareExchange(ref phase, next, previous) != previous)
            throw new TimeoutException("Translation deadline reached.");
    }

    internal bool SettleTimeout() => Interlocked.Exchange(ref phase, DispatchPhase.Settled)
        is DispatchPhase.SessionPage or DispatchPhase.Translation;

    public void Dispose()
    {
        cancellation.Dispose();
        timer.Dispose();
    }
}

