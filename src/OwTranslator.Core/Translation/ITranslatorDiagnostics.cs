namespace OwTranslator.Core.Translation;

public enum TransportErrorKind { None, HttpStatus, Cancelled, Network }

public sealed record TranslatorDiagnostic(string Host, string Path, int? StatusCode, long LatencyMs);

/// <summary>The transport supplies route metadata only. No body, query, headers or exception text.</summary>
public interface ITranslatorDiagnostics
{
    void Record(long generation, ProviderId provider, TransportErrorKind outcome, TranslatorDiagnostic diagnostic)
        => Record(provider, outcome, diagnostic);
    void Record(ProviderId provider, TransportErrorKind outcome, TranslatorDiagnostic diagnostic);
}
