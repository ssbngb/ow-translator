using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using OwTranslator.Core.Models;
using OwTranslator.Core.Translation;

namespace OwTranslator.Ocr.Smoke;

internal static class FreeChainSmoke
{
    private sealed record Fixture(string Id, DetectedLanguage Source, string Body, string[][] Concepts,
        DetectedLanguage Target = DetectedLanguage.Chinese, TranslationDirection Direction = TranslationDirection.Incoming)
    {
        public bool Matches(string? translation) => !string.IsNullOrWhiteSpace(translation) &&
            !translation.Any(c => c is >= '\u3040' and <= '\u30ff' or >= '\uac00' and <= '\ud7a3') &&
            Concepts.All(group => group.Any(word => translation.Contains(word, StringComparison.OrdinalIgnoreCase)));
    }

    private static readonly Fixture[] Fixtures =
    [
        new("ko-bridge", DetectedLanguage.Korean, "다리 아래에서 기다려 주세요.", [["桥", "橋"], ["下", "底"], ["等", "候"]]),
        new("ja-left-entrance", DetectedLanguage.Japanese, "左の入口を守ってください。", [["左"], ["入口", "门", "門"], ["守", "护", "護", "防"]]),
        new("zh-support", DetectedLanguage.Chinese, "请保护一下辅助", [["protect", "guard", "defend", "cover"], ["support", "healer"]],
            DetectedLanguage.English, TranslationDirection.Outgoing)
    ];

    public static async Task<int> RunAsync()
    {
        try
        {
            var glossary = new GlossaryStore();
            var config = new AppConfig
            {
                TranslationMode = TranslationMode.Free, Proxy = new(ProxyMode.Direct), EnableGoogleFallback = false,
                ApiKey = Guid.NewGuid().ToString("N") // A local redaction marker. Free providers do not use this field.
            };
            bool chainPassed = true, diagnosticsPassed = true;
            foreach (var fixture in Fixtures)
            {
                if (glossary.Snapshot.TryTranslate(fixture.Body, fixture.Source, fixture.Target, out _))
                    throw new InvalidOperationException();

                var chain = await ProbeAsync(fixture, glossary, config, standalone: false);
                chainPassed &= chain.Translated;
                diagnosticsPassed &= chain.Safe;
                if (!chain.AttemptedMemory)
                {
                    var standalone = await ProbeAsync(fixture, glossary, config, standalone: true);
                    diagnosticsPassed &= standalone.Safe;
                }
            }
            Console.WriteLine($"free-chain fixtures={(chainPassed ? "PASS" : "FAIL")} diagnostics={(diagnosticsPassed ? "PASS" : "FAIL")}");
            return chainPassed && diagnosticsPassed ? 0 : 1;
        }
        catch (Exception)
        {
            Console.Error.WriteLine("Free-chain smoke could not validate the fixture or complete its checks.");
            return 1;
        }
    }

    private static async Task<(bool AttemptedMemory, bool Translated, bool Safe)> ProbeAsync(
        Fixture fixture, GlossaryStore glossary, AppConfig config, bool standalone)
    {
        string mode = standalone ? "standalone-MyMemory" : "free-chain";
        var log = new Diagnostics();
        using var gate = new PolicyGate(config, log.CreateDirectHandler, log);
        var request = new TranslationRequest(fixture.Body, fixture.Source, fixture.Target,
            fixture.Direction, gate.Snapshot.Generation);
        List<ProviderObservation> attempts = [];
        TranslationResult? result;
        var timer = Stopwatch.StartNew();
        if (standalone)
        {
            var clock = TimeProvider.System;
            var service = new MyMemoryTranslator(gate);
            var session = new RemoteTranslationSession(gate, clock);
            using var budget = new TranslationBudget(clock, clock.GetTimestamp(), service.Timeout, default);
            session.Observed += attempts.Add;
            var protectedBody = glossary.Snapshot.Protect(request.Text, request.SourceLang, request.TargetLang);
            result = await session.AttemptAsync(service, request, config, glossary.Snapshot, protectedBody, budget, default);
        }
        else
        {
            var hybrid = new HybridTranslator(gate, glossary);
            hybrid.ProviderObserved += attempts.Add;
            result = await hybrid.TranslateAsync(request, TimeSpan.FromSeconds(3), default);
        }
        timer.Stop();
        var attempted = attempts.Select(x => x.Provider).ToArray();
        bool expectedRoute = standalone ? attempted.SequenceEqual([ProviderId.MyMemory]) :
            attempted.SequenceEqual([ProviderId.EdgeFree]) || attempted.SequenceEqual([ProviderId.EdgeFree, ProviderId.MyMemory]);
        bool translated = expectedRoute && fixture.Matches(result?.Text) && result?.Provider == attempted.LastOrDefault() &&
            attempts.LastOrDefault()?.Outcome == ProviderOutcome.Succeeded;

        // The deadline can end the caller's wait just before the transport's finally records cancellation.
        var drain = Stopwatch.StartNew();
        while (log.Entries.Count < log.DispatchCount && drain.Elapsed < TimeSpan.FromSeconds(1))
            await Task.Delay(10);
        var entries = log.Entries.ToArray();
        bool safe = expectedRoute && entries.Length == log.DispatchCount &&
                    attempted.All(provider => entries.Any(x => ProviderFor(x) == provider)) &&
                    entries.All(x => ProviderFor(x) is { } id && attempted.Contains(id) && IsSafe(x, config.ApiKey, fixture.Body));
        if (safe)
        {
            foreach (var entry in entries)
                Console.WriteLine($"{entry.Host} {entry.Path} status={entry.StatusCode?.ToString() ?? "-"} latency_ms={entry.LatencyMs}");
        }
        Console.WriteLine($"{mode} {fixture.Id} provider={result?.Provider.ToString() ?? "-"} elapsed_ms={timer.ElapsedMilliseconds} semantic_check={(translated ? "PASS" : "FAIL")} diagnostics={(safe ? "PASS" : "FAIL")}");
        if (result != null)
        {
            string sample = translated && SafeFixtureOutput(result.Text, config.ApiKey, fixture.Target) ? result.Text : "[withheld]";
            Console.WriteLine($"fixture-result {mode} {fixture.Id} {fixture.Target}={sample}");
        }
        return (attempted.Contains(ProviderId.MyMemory), translated, safe);
    }

    // Keep URLs, control characters, credentials and unexpected response formats out of sample output.
    private static bool SafeFixtureOutput(string text, string marker, DetectedLanguage target) => text.Length is > 0 and <= 120 &&
        !text.Contains(marker, StringComparison.OrdinalIgnoreCase) &&
        text.All(c => target == DetectedLanguage.English && (char.IsAsciiLetter(c) || c == '\'') || c is >= '\u3400' and <= '\u4dbf' or >= '\u4e00' and <= '\u9fff'
            or ' ' or '，' or '。' or '！' or '？' or '、' or ',' or '.' or '!' or '?');

    private static ProviderId? ProviderFor(TranslatorDiagnostic entry) => (entry.Host, entry.Path) switch
    {
        ("cn.bing.com", "/translator" or "/ttranslatev3") => ProviderId.EdgeFree,
        ("api.mymemory.translated.net", "/get") => ProviderId.MyMemory,
        _ => null
    };

    private static bool IsSafe(TranslatorDiagnostic entry, string marker, string body)
    {
        var payload = JsonSerializer.SerializeToElement(entry);
        string[] permitted = ["Host", "Path", "StatusCode", "LatencyMs"];
        string serialized = payload.GetRawText();
        return ProviderFor(entry) != null && entry.LatencyMs >= 0 &&
               (entry.StatusCode == null || entry.StatusCode is >= 100 and <= 599) &&
               payload.EnumerateObject().Select(property => property.Name).Order().SequenceEqual(permitted.Order()) &&
               new[] { "?", "q=", "IG=", "IID=", "token", "cookie", body }.All(value => !serialized.Contains(value, StringComparison.OrdinalIgnoreCase)) &&
               !serialized.Contains(marker, StringComparison.OrdinalIgnoreCase) &&
               !serialized.Contains(Uri.EscapeDataString(body), StringComparison.OrdinalIgnoreCase);
    }

    private sealed class Diagnostics : ITranslatorDiagnostics
    {
        private int dispatchCount;
        public int DispatchCount => Volatile.Read(ref dispatchCount);
        public ConcurrentQueue<TranslatorDiagnostic> Entries { get; } = new();
        public void Record(ProviderId provider, TransportErrorKind outcome, TranslatorDiagnostic diagnostic) => Entries.Enqueue(diagnostic);

        public HttpMessageHandler CreateDirectHandler(Uri destination, ProxyConfig proxy)
        {
            if (proxy.Mode != ProxyMode.Direct) throw new InvalidOperationException();
            return new CountingHandler(ProxyHttpClientFactory.CreateHandler(destination, proxy), this);
        }

        private sealed class CountingHandler(HttpMessageHandler inner, Diagnostics log) : DelegatingHandler(inner)
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                Interlocked.Increment(ref log.dispatchCount);
                return base.SendAsync(request, token);
            }
        }
    }
}
