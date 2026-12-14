using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using OwTranslator.Ocr.Capture;
using OwTranslator.Ocr.Imaging;

namespace OwTranslator.Ocr;

public sealed record OcrPatrolResult(CaptureStatus? CaptureStatus, IReadOnlyList<PipelineCommit> Commits);

/// <summary>Runs one patrol tick. The caller can surface geometry/foreground failures during calibration.</summary>
public sealed class OcrPatrol(PipelineCoordinator pipeline, IScreenCapturer capturer, OcrRuntimeManager engines)
{
    public async Task<OcrPatrolResult> TickAsync(CaptureSelection selection, PatrolConditions conditions,
        double scaleOverride = 0, DetectedLanguage target = DetectedLanguage.Chinese)
    {
        var engine = engines.ActiveEngine;
        var permit = pipeline.CheckCapture(conditions with { DemoMode = selection.DemoMode },
            (object?)engine ?? engines, engine?.State ?? OcrEngineState.OcrUnavailable);
        return await TickAsync(selection, engine, permit, scaleOverride, target).ConfigureAwait(false);
    }

    public async Task<OcrPatrolResult> TickAsync(CaptureSelection selection, IOcrEngine? engine, CapturePermit? permit,
        double scaleOverride = 0, DetectedLanguage target = DetectedLanguage.Chinese)
    {
        if (permit == null || engine == null) return new(null, pipeline.CheckConsensusDeadline(target));
        if (permit.CancellationToken.IsCancellationRequested) return new(null, []);

        var capture = capturer.Capture(selection, permit.CaptureGeneration, permit.TimelineEpoch);
        if (capture.Status != CaptureStatus.Captured || capture.Frame == null)
        {
            return new(pipeline.TryInvalidateCaptureGeneration(permit) ? capture.Status : null, []);
        }
        var frame = capture.Frame;
        if (!pipeline.TryBeginOcr(permit, frame, TextPresenceHeuristic.HasBrightTextBand, engine.State))
        {
            // Never recycle a submitted frame. It may back a native operation or a diff baseline.
            if (capturer is BitBltScreenCapturer bitBlt) bitBlt.ReturnUnsubmitted(frame);
            return new(capture.Status, pipeline.CheckConsensusDeadline(target));
        }
        try
        {
            long ocrStart = System.Diagnostics.Stopwatch.GetTimestamp();
            var lines = await engines.RecognizeSelectedAsync(engine, frame, scaleOverride, permit.CancellationToken)
                .ConfigureAwait(false);
            pipeline.Health.RecordOcrFrame((long)System.Diagnostics.Stopwatch.GetElapsedTime(ocrStart).TotalMilliseconds);
            var commits = pipeline.CompleteOcr(permit, frame, lines.Select(line => ChannelColorSampler.Apply(frame, line)), target);
            return new(capture.Status, commits);
        }
        catch (OcrFrameDroppedException)
        {
            pipeline.Health.RecordOcrDrop();
            return new(capture.Status, pipeline.CancelOcr(permit, frame, target));
        }
        catch (OperationCanceledException) when (permit.CancellationToken.IsCancellationRequested)
        {
            return new(capture.Status, pipeline.CancelOcr(permit, frame, target));
        }
        catch
        {
            pipeline.CancelOcr(permit, frame, target);
            throw;
        }
    }
}
