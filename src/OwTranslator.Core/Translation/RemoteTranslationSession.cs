using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OwTranslator.Core.Models;

namespace OwTranslator.Core.Translation;

public enum ProviderOutcome { Succeeded, Failed, CoolingDown }
public sealed record ProviderObservation(ProviderId Provider, long PolicyGeneration, ProviderOutcome Outcome);

internal sealed partial class RemoteTranslationSession(PolicyGate gate, TimeProvider clock)
{
    internal event Action<ProviderObservation>? Observed;
    private sealed record CacheKey(TranslationDirection Direction, DetectedLanguage Source, DetectedLanguage Target,
        ProviderId Provider, string ModelOrEndpoint, string GlossaryVersion, string Text);
    private readonly LruCache<CacheKey, string> cache = new(256);
    private readonly object breakerLock = new();
    private readonly LruCache<(ProviderId, string), CircuitBreaker> breakers = new(64);

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"⟪\s*OW(?:\s*\d+)?\s*⟫?|(?<![A-Za-z0-9])OW\s*\d+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MarkerArtifact();

    private static CacheKey Key(RemoteTranslator service, TranslationRequest original, AppConfig config, GlossaryEngine glossary)
        => new(original.Direction, original.SourceLang, original.TargetLang, service.Id, service.CacheIdentity(config),
            glossary.GlossaryVersionHash, Spaces().Replace(original.Text.Normalize(NormalizationForm.FormKC).Trim(), " "));

    internal TranslationResult? FindCached(RemoteTranslator service, TranslationRequest request, AppConfig config,
        GlossaryEngine glossary, TranslationBudget budget, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = Key(service, request, config, glossary);
        TranslationResult? result = null;
        if (!gate.TryAccept(request.PolicyGeneration, request.TimelineEpoch, () =>
            {
                if (budget.IsOpen && cache.TryGet(key, out var hit)) result = new(hit, service.Id);
            }))
            throw new OperationCanceledException("Translation policy or timeline changed.");
        return result;
    }

    private CircuitBreaker GetBreaker(RemoteTranslator service, AppConfig config)
    {
        lock (breakerLock)
        {
            var key = (service.Id, service.CacheIdentity(config));
            if (!breakers.TryGet(key, out var breaker))
            {
                breaker = new CircuitBreaker(clock);
                breakers.Set(key, breaker);
            }
            return breaker;
        }
    }

    internal async Task<TranslationResult?> AttemptAsync(RemoteTranslator service, TranslationRequest original,
        AppConfig config, GlossaryEngine glossary, ProtectedPhrase? protectedPhrase, TranslationBudget budget,
        CancellationToken ct, bool probe = false)
    {
        ct.ThrowIfCancellationRequested();
        if (!gate.IsCurrent(original.PolicyGeneration, original.TimelineEpoch))
            throw new OperationCanceledException("Translation policy or timeline changed.");
        if (!budget.IsOpen) return null;
        using var lane = budget.ForProvider(service.Timeout);
        var request = protectedPhrase is null ? original : original with { Text = protectedPhrase.Text };
        if (service.Id == ProviderId.MyMemory &&
            (!MyMemoryTranslator.CanSend(original) || !MyMemoryTranslator.CanSend(request))) return null;
        var breaker = GetBreaker(service, config);
        long ticket = 0;
        if (!probe && !breaker.TryEnter(out ticket))
        {
            Observed?.Invoke(new(service.Id, original.PolicyGeneration, ProviderOutcome.CoolingDown));
            return null;
        }

        if (!lane.IsOpen) return null;
        bool countFailure = true;
        try
        {
            string? text = await service.TranslateAsync(request, config, lane)
                .WaitAsync(lane.Token).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(text) && protectedPhrase != null && !protectedPhrase.TryRestore(text, out text))
            {
                // One original-text retry shares the current provider lane as well as the outer deadline.
                // Never publish artifacts from the failed substitution as translated chat.
                text = null;
                if (request.Text != original.Text && lane.IsOpen)
                {
                    text = await service.TranslateAsync(original, config, lane).WaitAsync(lane.Token).ConfigureAwait(false);
                    if (text != null && MarkerArtifact().Matches(text).Any(m =>
                        !original.Text.Contains(m.Value, StringComparison.OrdinalIgnoreCase))) text = null;
                }
            }
            if (!string.IsNullOrWhiteSpace(text))
            {
                var key = Key(service, original, config, glossary);
                string translated = text!.Trim();
                bool timely = false;
                if (!gate.TryAccept(original.PolicyGeneration, original.TimelineEpoch, () =>
                    {
                        timely = lane.IsOpen;
                        if (!timely || probe) return;
                        cache.Set(key, translated);
                        breaker.Record(ticket, true);
                    }))
                    throw new OperationCanceledException("Translation policy or timeline changed.");
                if (timely)
                {
                    Observed?.Invoke(new(service.Id, original.PolicyGeneration, ProviderOutcome.Succeeded));
                    return new(translated, service.Id);
                }
            }
        }
        catch (HttpRequestException ex)
        {
            countFailure = ex.StatusCode is null or HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout ||
                (int)ex.StatusCode >= 500;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or TimeoutException) { }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && gate.IsCurrent(original.PolicyGeneration, original.TimelineEpoch))
        {
            // A provider timeout is a failure. A user's cancellation never increments the circuit.
        }

        ct.ThrowIfCancellationRequested();
        if (!gate.TryAccept(original.PolicyGeneration, original.TimelineEpoch, () =>
            {
                if (!probe && countFailure && !ct.IsCancellationRequested) breaker.Record(ticket, false);
            }))
            throw new OperationCanceledException("Translation policy or timeline changed.");
        Observed?.Invoke(new(service.Id, original.PolicyGeneration,
            breaker.IsCoolingDown ? ProviderOutcome.CoolingDown : ProviderOutcome.Failed));
        return null;
    }
}
