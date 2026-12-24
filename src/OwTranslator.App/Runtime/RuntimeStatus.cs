using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using OwTranslator.Core.Translation;
using OwTranslator.Ocr.Capture;

namespace OwTranslator.App.Runtime;

public enum MonitoringState { Stopped, Monitoring, Paused, Calibrating, WaitingForGame, WaitingForSelection, Blocked }

public sealed record ProviderStatus(TranslatorDiagnostic? LastTransport = null, ProviderOutcome? LastOutcome = null);
public sealed record ProviderHealth(ProviderStatus Edge, ProviderStatus MyMemory, ProviderStatus Google, ProviderStatus Ai)
{
    public ProviderHealth() : this(new(), new(), new(), new()) { }

    internal ProviderHealth Update(ProviderId id, Func<ProviderStatus, ProviderStatus> update) => id switch
    {
        ProviderId.EdgeFree => this with { Edge = update(Edge) },
        ProviderId.MyMemory => this with { MyMemory = update(MyMemory) },
        ProviderId.GoogleFree => this with { Google = update(Google) },
        ProviderId.OpenAiCompatible => this with { Ai = update(Ai) },
        _ => this
    };
}

public sealed record RuntimeStatusSnapshot(MonitoringState MonitoringState, CaptureStatus? PauseReason,
    ForegroundState Foreground, OcrEngineMode? ActiveOcr, OcrEngineState OcrState, TranslationMode TranslationMode,
    ProviderHealth Providers, long CaptureGeneration, long TimelineEpoch, string? OcrFailure, PhysicalRect? CaptureRect)
{
    public string? WindowsOcrWarningBadge { get; init; }
    public string? WindowsOcrWarning { get; init; }
    public string? OccludingProcess { get; init; }
    public bool RapidOcrPackInstalled { get; init; }
}

public sealed record SandboxTranslation(ParsedMessage? Parsed, TranslationResult? Translation);
