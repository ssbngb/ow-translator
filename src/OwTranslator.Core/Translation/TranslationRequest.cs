using OwTranslator.Core.Models;

namespace OwTranslator.Core.Translation;

public enum DisplayTextError { None, Blank, TooLong, ControlCharacter }

public readonly record struct DisplayTextValidation(int MaxLength, DisplayTextError Error)
{
    public bool IsValid => Error == DisplayTextError.None;
}

public static class DisplayText
{
    public static int MaxLength(string original, DetectedLanguage target) => target == DetectedLanguage.Chinese
        ? (int)Math.Clamp((long)original.Length * 3 + 24, 32, 2048)
        : (int)Math.Clamp((long)original.Length * 6 + 32, 48, 2048);

    public static DisplayTextValidation Validate(string original, string value, DetectedLanguage target)
    {
        int max = MaxLength(original, target);
        if (string.IsNullOrWhiteSpace(value)) return new(max, DisplayTextError.Blank);
        if (value.Length > max) return new(max, DisplayTextError.TooLong);
        if (value.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029')) return new(max, DisplayTextError.ControlCharacter);
        return new(max, DisplayTextError.None);
    }

    public static bool IsValid(string original, string value, DetectedLanguage target) =>
        Validate(original, value, target).IsValid;
}

public enum ProviderId { LocalGlossary, EdgeFree, MyMemory, GoogleFree, OpenAiCompatible }
public enum TranslationDirection { Incoming, Outgoing }

/// <summary>Text is the parsed message body or the reply-bar input. Player metadata stays local.</summary>
public sealed record TranslationRequest(string Text, DetectedLanguage SourceLang, DetectedLanguage TargetLang,
    TranslationDirection Direction, long PolicyGeneration, long? TimelineEpoch = null, long CaptureGeneration = 0)
{
    public DetectedLanguage PrimarySourceLang { get; init; }
    internal System.Collections.Immutable.ImmutableArray<AiContextLine> AiContext { get; init; } = [];
    internal Action<ProviderId, string, long>? RecordAttempt { get; init; }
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
