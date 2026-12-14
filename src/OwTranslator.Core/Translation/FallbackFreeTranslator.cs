using OwTranslator.Core.Models;

namespace OwTranslator.Core.Translation;

internal sealed class FallbackFreeTranslator(PolicyGate gate, TimeProvider clock, RemoteTranslationSession session)
{
    internal EdgeFreeTranslator Primary { get; } = new(gate, clock);
    private readonly MyMemoryTranslator memory = new(gate);
    private readonly GoogleFreeTranslator google = new(gate);

    private RemoteTranslator[] Services(AppConfig config) =>
        config.EnableGoogleFallback || config.Proxy.Mode != ProxyMode.Direct
            ? [Primary, memory, google] : [Primary, memory];

    internal bool TryFindCachedFast(TranslationRequest request, AppConfig config, GlossaryEngine glossary,
        out string text, out ProviderId provider)
    {
        foreach (var service in Services(config))
            if (session.TryFindCachedFast(service, request, config, glossary, out text))
            {
                provider = service.Id;
                return true;
            }
        text = "";
        provider = default;
        return false;
    }

    internal TranslationResult? FindCached(TranslationRequest request, AppConfig config,
        GlossaryEngine glossary, TranslationBudget budget, CancellationToken ct)
    {
        foreach (var service in Services(config))
        {
            if (budget.Remaining <= TimeSpan.Zero) return null;
            var cached = session.FindCached(service, request, config, glossary, budget, ct);
            if (cached != null) return cached;
        }
        return null;
    }

    internal async Task<TranslationResult?> TranslateAsync(TranslationRequest request, AppConfig config,
        GlossaryEngine glossary, TranslationBudget budget, CancellationToken ct)
    {
        var phrase = glossary.Protect(request.Text, request.SourceLang, request.TargetLang);
        foreach (var service in Services(config))
        {
            if (budget.Remaining <= TimeSpan.Zero) return null;
            bool three = config.EnableGoogleFallback || config.Proxy.Mode != ProxyMode.Direct;
            int reserveMs = !three || service == google ? 0 :
                service == Primary && MyMemoryTranslator.CanSend(request) ? 1400 : 650;
            var remaining = budget.Remaining;
            var available = remaining - TimeSpan.FromMilliseconds(reserveMs);
            using var lane = budget.ForProvider(available > TimeSpan.Zero ? available : remaining);
            var result = await session.AttemptAsync(service, request, config, glossary, phrase, lane, ct).ConfigureAwait(false);
            if (result != null) return result;
        }
        return null;
    }
}
