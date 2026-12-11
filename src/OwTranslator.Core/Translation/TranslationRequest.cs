using OwTranslator.Core.Models;

namespace OwTranslator.Core.Translation;

public enum ProviderId { LocalGlossary, EdgeFree, MyMemory, GoogleFree, OpenAiCompatible }
public enum TranslationDirection { Incoming, Outgoing }

/// <summary>Text is the parsed message body or the reply-bar input. Player metadata stays local.</summary>
public sealed record TranslationRequest(string Text, DetectedLanguage SourceLang, DetectedLanguage TargetLang,
    TranslationDirection Direction, long PolicyGeneration, long? TimelineEpoch = null, long CaptureGeneration = 0)
{
    public DetectedLanguage PrimarySourceLang { get; init; }
}
public sealed record TranslationResult(string Text, ProviderId Provider);

public interface ITranslator
{
    Task<TranslationResult?> TranslateAsync(TranslationRequest request, TimeSpan remaining, CancellationToken ct);
}
