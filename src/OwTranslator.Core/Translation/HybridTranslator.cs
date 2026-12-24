using OwTranslator.Core.Models;
using OwTranslator.Core.Parsing;

namespace OwTranslator.Core.Translation;

public sealed class HybridTranslator : ITranslator
{
    private static readonly TimeSpan MaxRemoteBudget = TimeSpan.FromSeconds(3);
    public static TimeSpan RequestBudget(AppConfig config) => config.TranslationMode == TranslationMode.Ai
        ? TimeSpan.FromMilliseconds(config.AiTimeoutMs) + (config.AllowAiFallback ? MaxRemoteBudget : TimeSpan.Zero)
        : MaxRemoteBudget;
    private readonly PolicyGate gate;
    private readonly GlossaryStore glossary;
    private readonly TimeProvider clock;
    private readonly RemoteTranslationSession session;
    private readonly OpenAiCompatibleTranslator ai;
    private readonly FallbackFreeTranslator free;

    public event Action<ProviderObservation>? ProviderObserved
    {
        add => session.Observed += value;
        remove => session.Observed -= value;
    }

    public HybridTranslator(PolicyGate gate, GlossaryStore glossary, TimeProvider? timeProvider = null)
    {
        this.gate = gate;
        this.glossary = glossary;
        clock = timeProvider ?? TimeProvider.System;
        session = new(gate, clock);
        ai = new(gate, clock);
        free = new(gate, clock, session);
    }

    internal bool TryGlossary(string body, DetectedLanguage source, DetectedLanguage target, out string text) =>
        glossary.Snapshot.TryTranslate(body, source, target, out text);

    internal bool TryResolveLocal(TranslationRequest request, out string text) =>
        TryResolveLocal(request, out text, out _);

    internal bool TryResolveLocal(TranslationRequest request, out string text, out ProviderId provider)
    {
        var snapshot = gate.Snapshot;
        if (snapshot.Generation != request.PolicyGeneration || !gate.IsCurrent(request.PolicyGeneration, request.TimelineEpoch))
        {
            provider = default;
            text = "";
            return false;
        }
        return TryResolveLocalWithConfig(request, snapshot.Config, out text, out provider);
    }

    // Must be called when the caller has already verified (or holds a PolicyGate read lock on)
    // request.PolicyGeneration and request.TimelineEpoch; does not re-enter PolicyGate.
    internal bool TryResolveLocalWithConfig(TranslationRequest request, AppConfig config, out string text, out ProviderId provider)
    {
        if (request.SourceLang == DetectedLanguage.Mixed && request.PrimarySourceLang == DetectedLanguage.Unknown)
            request = request with { PrimarySourceLang = LanguageDetector.Analyze(request.Text).PrimaryLanguage };
        var terms = glossary.Snapshot;
        if (terms.TryTranslate(request.Text, request.SourceLang, request.TargetLang, out text))
        {
            provider = ProviderId.LocalGlossary;
            return true;
        }
        if (config.TranslationMode == TranslationMode.LocalOnly)
        {
            provider = default;
            text = "";
            return false;
        }
        if (config.TranslationMode == TranslationMode.Ai && !config.HasUnreadableApiBaseUrl)
        {
            if (session.TryFindCachedFast(ai, request, config, terms, out text))
            {
                provider = ProviderId.OpenAiCompatible;
                return true;
            }
            provider = default;
            return false;
        }
        if (config.TranslationMode == TranslationMode.Free &&
            free.TryFindCachedFast(request, config, terms, out text, out provider))
        {
            return true;
        }
        provider = default;
        text = "";
        return false;
    }

    public async Task<TranslationResult?> TranslateAsync(TranslationRequest request, TimeSpan remaining, CancellationToken ct)
    {
        long started = clock.GetTimestamp();
        ct.ThrowIfCancellationRequested();
        var snapshot = gate.Snapshot;
        if (snapshot.Generation != request.PolicyGeneration || !gate.IsCurrent(request.PolicyGeneration, request.TimelineEpoch))
            throw new OperationCanceledException("Translation policy or timeline changed.");
        if (remaining <= TimeSpan.Zero || string.IsNullOrWhiteSpace(request.Text) ||
            request.TargetLang is DetectedLanguage.Unknown or DetectedLanguage.Mixed) return null;

        if (request.SourceLang == DetectedLanguage.Mixed && request.PrimarySourceLang == DetectedLanguage.Unknown)
            request = request with { PrimarySourceLang = LanguageDetector.Analyze(request.Text).PrimaryLanguage };
        var terms = glossary.Snapshot;
        if (terms.TryTranslate(request.Text, request.SourceLang, request.TargetLang, out var direct))
        {
            if (!gate.IsCurrent(request.PolicyGeneration, request.TimelineEpoch)) throw new OperationCanceledException();
            return new(direct, ProviderId.LocalGlossary);
        }
        var config = snapshot.Config;
        if (config.TranslationMode == TranslationMode.LocalOnly) return null;
        var limit = RequestBudget(config);
        using var budget = new TranslationBudget(clock, started, remaining < limit ? remaining : limit, ct);
        if (config.TranslationMode == TranslationMode.Ai && !config.HasUnreadableApiBaseUrl)
        {
            var cached = session.FindCached(ai, request, config, terms, budget, ct);
            if (cached != null) return cached;
            var result = await session.AttemptAsync(ai, request, config, terms, null, budget, ct).ConfigureAwait(false);
            if (result != null) return result;
        }
        if (config.TranslationMode == TranslationMode.Ai && !config.AllowAiFallback) return null;
        request = request with { AiContext = [] };
        using var freeBudget = budget.ForProvider(MaxRemoteBudget);
        var freeCached = free.FindCached(request, config, terms, freeBudget, ct);
        if (freeCached != null) return freeCached;
        return await free.TranslateAsync(request, config, terms, freeBudget, ct).ConfigureAwait(false);
    }

    public async Task<bool> TestConnectivityAsync(CancellationToken ct = default)
    {
        long started = clock.GetTimestamp();
        var snapshot = gate.Snapshot;
        var config = snapshot.Config;
        if (config.TranslationMode == TranslationMode.LocalOnly)
            throw new InvalidOperationException("Connectivity testing is disabled in local-only mode.");
        if (config.TranslationMode == TranslationMode.Ai && config.HasUnreadableApiBaseUrl) return false;
        RemoteTranslator primary = config.TranslationMode == TranslationMode.Ai ? ai : free.Primary;
        var probe = new TranslationRequest("Hello", DetectedLanguage.English, DetectedLanguage.Chinese,
            TranslationDirection.Incoming, snapshot.Generation);
        using var budget = new TranslationBudget(clock, started, primary.TimeoutFor(config), ct);
        return await session.AttemptAsync(primary, probe, config, glossary.Snapshot, null,
            budget, ct, probe: true).ConfigureAwait(false) != null;
    }
}
