using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;

namespace OwTranslator.Ocr.Imaging;

public static class TextPresenceHeuristic
{
    public static bool HasBrightTextBand(CaptureFrame frame) => AdaptivePatrolScheduler.HasBrightBand(frame);
}
