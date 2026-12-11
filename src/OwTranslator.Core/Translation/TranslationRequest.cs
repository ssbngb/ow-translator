using OwTranslator.Core.Models;

namespace OwTranslator.Core.Translation;

public enum ProviderId { LocalGlossary, EdgeFree, MyMemory, GoogleFree, OpenAiCompatible }
public enum TranslationDirection { Incoming, Outgoing }

/// <summary>Text is the parsed message body or the reply-bar input. Player metadata stays local.</summary>
public sealed record TranslationRequest(string Text, DetectedLanguage SourceLang, DetectedLanguage TargetLang,
    TranslationDirection Direction, long PolicyGeneration, long? TimelineEpoch = null, long CaptureGeneration = 0)
{
    public DetectedLanguage PrimarySourceLang { get; init; }
    internal System.Collections.Immutable.ImmutableArray<AiContextLine> AiContext { get; init; } = [];
}
internal sealed record AiContextLine(string Body, long ObservedAtMs)
{
    internal const long LifetimeMs = 60_000;

    internal static long NowMs(TimeProvider clock) =>
        clock.GetElapsedTime(0, clock.GetTimestamp()).Ticks / TimeSpan.TicksPerMillisecond;
}

public sealed record TranslationResult(string Text, ProviderId Provider);

public interface ITranslator
{
    Task<TranslationResult?> TranslateAsync(TranslationRequest request, TimeSpan remaining, CancellationToken ct);
}
