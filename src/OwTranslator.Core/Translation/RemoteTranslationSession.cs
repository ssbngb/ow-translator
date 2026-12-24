using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OwTranslator.Core.Models;
using OwTranslator.Core.Parsing;

namespace OwTranslator.Core.Translation;

public enum ProviderOutcome { Succeeded, Failed, CoolingDown, TimedOut }
public sealed record ProviderObservation(ProviderId Provider, long PolicyGeneration, ProviderOutcome Outcome)
{
    public long? IncomingTimeoutEpoch { get; init; }
}

internal sealed partial class RemoteTranslationSession(PolicyGate gate, TimeProvider clock)
{
    internal event Action<ProviderObservation>? Observed;
    private sealed record CacheKey(TranslationDirection Direction, DetectedLanguage Source, DetectedLanguage PrimarySource, DetectedLanguage Target,
        ProviderId Provider, string ModelOrEndpoint, string GlossaryVersion, string Text);
    private readonly LruCache<CacheKey, string> cache = new(256);
    private ProxyConfig? lastProxy;
    private readonly object breakerLock = new();
    private readonly LruCache<(ProviderId, string), CircuitBreaker> breakers = new(64);

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    private static CacheKey Key(RemoteTranslator service, TranslationRequest original, AppConfig config, GlossaryEngine glossary)
        => new(original.Direction, original.SourceLang, original.PrimarySourceLang, original.TargetLang, service.Id, service.CacheIdentity(config),
            glossary.GlossaryVersionHash, Spaces().Replace(original.Text.Normalize(NormalizationForm.FormKC).Trim(), " "));

    private static string LetterDigitIdentity(string text)
    {
        var identity = new StringBuilder(text.Length);
        foreach (Rune rune in text.Normalize(NormalizationForm.FormKC).EnumerateRunes())
            if (Rune.IsLetterOrDigit(rune)) identity.Append(rune.ToString());
        return identity.ToString();
    }

    private static bool IsIncomingForeignEcho(TranslationRequest request, string response, bool protectedText = false)
    {
        if (request.Direction != TranslationDirection.Incoming || request.TargetLang != DetectedLanguage.Chinese)
            return false;
        if (response.EnumerateRunes().Any(r => LanguageDetector.IsHan(r.Value))) return false;
        string source = LetterDigitIdentity(request.Text);
        if (source.Length == 0 || !string.Equals(source, LetterDigitIdentity(response), StringComparison.OrdinalIgnoreCase))
            return false;
        if (response.EnumerateRunes().Any(r => LanguageDetector.IsHangul(r.Value) || LanguageDetector.IsKana(r.Value)))
            return true;
        // Count only the untranslated words outside glossary slots, never the random marker text.
        return LanguageDetector.HasEnglishPhrase(protectedText
            ? ProtectedPhrase.InputMarker().Replace(request.Text, " ") : request.Text);
    }

    private static bool IsOutgoingSourceEcho(TranslationRequest request, string response)
    {
        if (request.Direction != TranslationDirection.Outgoing || request.SourceLang == request.TargetLang)
            return false;

        string source = LetterDigitIdentity(request.Text);
        if (source.Length == 0) return false;
        string result = LetterDigitIdentity(response);
        if (string.Equals(source, result, StringComparison.OrdinalIgnoreCase)) return true;
        if (request.SourceLang is not (DetectedLanguage.Chinese or DetectedLanguage.Mixed)) return false;
        if (request.TargetLang == DetectedLanguage.Japanese &&
            result.EnumerateRunes().Any(r => LanguageDetector.IsKana(r.Value))) return false;
        if (source.Length >= 2 && source.EnumerateRunes().Any(r => LanguageDetector.IsHan(r.Value)) &&
            result.Contains(source, StringComparison.OrdinalIgnoreCase)) return true;
        if (request.TargetLang is not (DetectedLanguage.English or DetectedLanguage.Korean)) return false;

        // Providers sometimes add a label or translate just one term. Require
        // substantial unchanged Chinese on both sides to allow names in real translations.
        int copied = 0;
        var remaining = result.AsSpan();
        foreach (Rune rune in source.EnumerateRunes())
        {
            if (!LanguageDetector.IsHan(rune.Value)) continue;
            int index = remaining.IndexOf(rune.ToString().AsSpan(), StringComparison.Ordinal);
            if (index < 0) continue;
            copied += rune.Utf16SequenceLength;
            remaining = remaining[(index + rune.Utf16SequenceLength)..];
        }
        if (copied == 0) return false;
        bool hasTargetLetters = result.EnumerateRunes().Any(r => request.TargetLang == DetectedLanguage.English
            ? LanguageDetector.IsLatin(r.Value) : LanguageDetector.IsHangul(r.Value));
        if (!hasTargetLetters) return true;
        return copied >= 2 && copied * 3 >= 2 * source.Length && copied * 2 >= result.Length;
    }

    internal bool TryFindCachedFast(RemoteTranslator service, TranslationRequest request, AppConfig config,
        GlossaryEngine glossary, out string text)
    {
        if (service.Id == ProviderId.OpenAiCompatible && !request.AiContext.IsDefaultOrEmpty)
        {
            text = "";
            return false;
        }
        return cache.TryGet(Key(service, request, config, glossary), out text!);
    }

    internal TranslationResult? FindCached(RemoteTranslator service, TranslationRequest request, AppConfig config,
        GlossaryEngine glossary, TranslationBudget budget, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (service.Id == ProviderId.OpenAiCompatible && !request.AiContext.IsDefaultOrEmpty) return null;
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
            if (lastProxy != config.Proxy)
            {
                foreach (var item in breakers.Values) item.ResetNetworkFailures();
                lastProxy = config.Proxy;
            }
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
        if (!budget.IsOpen)
        {
            original.RecordAttempt?.Invoke(service.Id, "budget", 0);
            return null;
        }
        using var lane = budget.ForProvider(service.TimeoutFor(config));
        var request = protectedPhrase is null ? original : original with { Text = protectedPhrase.Text };
        if (service.Id == ProviderId.MyMemory)
        {
            if (!MyMemoryTranslator.CanSend(original))
            {
                original.RecordAttempt?.Invoke(service.Id, "unsupported", 0);
                return null;
            }
            if (!MyMemoryTranslator.CanSend(request))
            {
                request = original;
                protectedPhrase = null;
            }
        }
        var breaker = GetBreaker(service, config);
        long ticket = 0;
        if (!probe && !breaker.TryEnter(out ticket))
        {
            original.RecordAttempt?.Invoke(service.Id, "cooldown", 0);
            Observed?.Invoke(new(service.Id, original.PolicyGeneration, ProviderOutcome.CoolingDown));
            return null;
        }

        long started = original.RecordAttempt == null ? 0 : clock.GetTimestamp();
        original.RecordAttempt?.Invoke(service.Id, "start", 0);
        string code = "empty";
        try
        {
            if (!lane.IsOpen)
            {
                code = "timeout";
                ObserveFailure(ProviderOutcome.TimedOut);
                return null;
            }
            bool countFailure = true;
            bool rejectedContent = false, networkFailure = false;
            TimeSpan? retryAfter = null;
            try
            {
                string? text = await service.TranslateAsync(request, config, lane)
                    .WaitAsync(lane.Token).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                // Restoring glossary terms can disguise a verbatim echo of the protected request.
                bool protectedEcho = protectedPhrase != null && request.Text != original.Text &&
                    !string.IsNullOrWhiteSpace(text) && (IsOutgoingSourceEcho(request, text) ||
                        IsIncomingForeignEcho(request, text, protectedText: true));
                if (!protectedEcho && !string.IsNullOrWhiteSpace(text) && protectedPhrase != null && !protectedPhrase.TryRestore(text, out text))
                {
                    // One original-text retry shares the current provider lane as well as the outer deadline.
                    // Never publish artifacts from the failed substitution as translated chat.
                    code = "glossary_mismatch";
                    text = null;
                    if (request.Text != original.Text && lane.IsOpen)
                    {
                        text = await service.TranslateAsync(original, config, lane).WaitAsync(lane.Token).ConfigureAwait(false);
                        ct.ThrowIfCancellationRequested();
                        // Reuse the same matcher for retry output, including
                        // case-folded and split copies of this request's marker.
                        if (text != null && protectedPhrase.HasArtifact(text)) text = null;
                    }
                }
                if (protectedEcho || !string.IsNullOrWhiteSpace(text) &&
                    (!DisplayText.IsValid(original.Text, text, original.TargetLang) ||
                        IsOutgoingSourceEcho(original, text) || IsIncomingForeignEcho(original, text)))
                {
                    text = null;
                    countFailure = false;
                    rejectedContent = true;
                    code = "rejected_display_or_echo";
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
                            if (service.Id != ProviderId.OpenAiCompatible || original.AiContext.IsDefaultOrEmpty)
                                cache.Set(key, translated);
                            breaker.Record(ticket, true);
                        }))
                        throw new OperationCanceledException("Translation policy or timeline changed.");
                    if (timely)
                    {
                        code = "success";
                        Observed?.Invoke(new(service.Id, original.PolicyGeneration, ProviderOutcome.Succeeded));
                        return new(translated, service.Id);
                    }
                    code = "timeout";
                }
            }
            catch (EdgeFreeTranslator.SharedPageFailure) { countFailure = false; code = "shared_page"; }
            catch (OpenAiCompatibleTranslator.RejectedContentException)
            {
                code = "rejected";
                countFailure = false;
                rejectedContent = true;
            }
            catch (HttpRequestException ex)
            {
                networkFailure = ex.StatusCode == null;
                if (original.RecordAttempt != null) code = ex.StatusCode is { } status ? $"http_{(int)status}" : "network";
                retryAfter = (ex as TranslationHttpException)?.RetryAfter;
                countFailure = ex.StatusCode is null or HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout ||
                    (int)ex.StatusCode >= 500;
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException) { code = "invalid_response"; }
            catch (IOException)
            {
                code = "io";
                networkFailure = true;
            }
            catch (Exception ex) when (ex is TimeoutException || ex is OperationCanceledException &&
                !ct.IsCancellationRequested && gate.IsCurrent(original.PolicyGeneration, original.TimelineEpoch))
            {
                // Only the owner of a page GET or an independent POST can incur a Bing timeout.
                code = "timeout";
                networkFailure = countFailure = service.Id != ProviderId.EdgeFree || lane.SettleTimeout();
            }

            ct.ThrowIfCancellationRequested();
            if (!gate.TryAccept(original.PolicyGeneration, original.TimelineEpoch, () =>
                {
                    if (!probe && countFailure && !ct.IsCancellationRequested) breaker.Record(ticket, false, retryAfter, networkFailure);
                }))
                throw new OperationCanceledException("Translation policy or timeline changed.");
            ObserveFailure(!rejectedContent && breaker.IsCoolingDown ? ProviderOutcome.CoolingDown :
                code == "timeout" ? ProviderOutcome.TimedOut : ProviderOutcome.Failed);
            return null;
        }
        catch (OperationCanceledException) { code = "cancelled"; throw; }
        catch (Exception) { code = "error"; throw; }
        finally
        {
            if (!probe) breaker.Abandon(ticket);
            original.RecordAttempt?.Invoke(service.Id, code, (long)clock.GetElapsedTime(started).TotalMilliseconds);
        }

        void ObserveFailure(ProviderOutcome outcome) =>
            Observed?.Invoke(new(service.Id, original.PolicyGeneration, outcome)
            {
                IncomingTimeoutEpoch = outcome == ProviderOutcome.TimedOut && original.Direction == TranslationDirection.Incoming
                    ? original.TimelineEpoch : null
            });
    }
}
