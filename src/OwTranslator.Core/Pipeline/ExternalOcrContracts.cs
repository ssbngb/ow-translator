using OwTranslator.Core.Models;

namespace OwTranslator.Core.Pipeline;

public readonly record struct ExternalOcrScanStats(string Path, int Boxes, int Reused, int Korean);

public interface IExternalOcrSession : IDisposable
{
    IReadOnlyList<OcrLine> Recognize(CaptureFrame frame, double scaleOverride,
        out ExternalOcrScanStats? stats, CancellationToken cancellationToken = default);
}

public interface IPatrolCadenceProvider
{
    int BurstIntervalMs { get; }
    int SteadyIntervalMs { get; }
}

public interface IScanStatsProvider
{
    ExternalOcrScanStats? LastScan { get; }
}
