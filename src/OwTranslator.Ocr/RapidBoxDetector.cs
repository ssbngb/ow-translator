using Microsoft.ML.OnnxRuntime;
using OwTranslator.Core.Models;

namespace OwTranslator.Ocr;

// Pure ONNX Runtime DBNet horizontal text detector for Overwatch chat.
// Removes RapidOcrNet, Clipper2Lib, SkiaSharp, and UnsafeAccessor bindings.
internal sealed class RapidBoxDetector : IDisposable
{
    private static readonly float[] MeanValues = [123.675f, 116.28f, 103.53f];
    private static readonly float[] NormValues = [0.01712475f, 0.017507f, 0.0174292f];

    private readonly InferenceSession session;
    private float[]? inputBuffer;
    private byte[]? visited;
    private int[]? queue;

    internal RapidBoxDetector(string modelPath, SessionOptions options)
    {
        session = new InferenceSession(modelPath, options);
    }

    public IReadOnlyList<RectD> Detect(CaptureFrame frame, int maxSide = 640,
        float boxThresh = 0.28f, float boxScoreThresh = 0.45f, float unclipRatio = 1.40f,
        bool extendChatRows = true)
    {
        var (dstW, dstH) = RapidImageOps.ComputeDetDimensions(frame.Width, frame.Height, maxSide);
        int required = checked(dstW * dstH * 3);
        if (inputBuffer == null || inputBuffer.Length < required)
            inputBuffer = new float[required];

        RapidImageOps.CropResizeToNchw(frame.BgraData, frame.Width, frame.Height, frame.Stride,
            0, 0, frame.Width, frame.Height, dstW, dstH, inputBuffer.AsSpan(0, required),
            MeanValues, NormValues);

        using var input = OrtValue.CreateTensorValueFromMemory(inputBuffer, [1, 3, dstH, dstW]);
        using var run = new RunOptions();
        using var outputs = session.Run(run, session.InputNames, [input], session.OutputNames);
        var output = outputs[0];
        var shape = output.GetTensorTypeAndShape().Shape;
        int mapH = checked((int)shape[^2]);
        int mapW = checked((int)shape[^1]);
        var probMap = output.GetTensorDataAsSpan<float>();

        int mapSize = checked(mapW * mapH);
        if (visited == null || visited.Length < mapSize) visited = new byte[mapSize];
        if (queue == null || queue.Length < mapSize) queue = new int[mapSize];

        var raw = ExtractBoxesCore(probMap, mapW, mapH, frame.Width, frame.Height,
            boxThresh, boxScoreThresh, unclipRatio, visited.AsSpan(0, mapSize), queue);
        return extendChatRows ? MergeAndExtendChatBoxes(raw, frame) : raw;
    }

    internal static IReadOnlyList<RectD> ExtractBoxes(
        ReadOnlySpan<float> probMap, int mapW, int mapH, int origW, int origH,
        float boxThresh = 0.28f, float boxScoreThresh = 0.45f, float unclipRatio = 1.40f)
    {
        int mapSize = checked(mapW * mapH);
        return ExtractBoxesCore(probMap, mapW, mapH, origW, origH, boxThresh, boxScoreThresh, unclipRatio,
            new byte[mapSize], new int[mapSize]);
    }

    private static List<RectD> ExtractBoxesCore(
        ReadOnlySpan<float> probMap, int mapW, int mapH, int origW, int origH,
        float boxThresh, float boxScoreThresh, float unclipRatio,
        Span<byte> visited, int[] queue)
    {
        visited.Clear();
        var boxes = new List<RectD>(16);
        double scaleX = origW / (double)mapW;
        double scaleY = origH / (double)mapH;

        for (int y = 0; y < mapH; y++)
        {
            int rowStart = y * mapW;
            for (int x = 0; x < mapW; x++)
            {
                int seed = rowStart + x;
                if (visited[seed] != 0 || probMap[seed] < boxThresh) continue;

                visited[seed] = 1;
                int head = 0, tail = 0;
                queue[tail++] = seed;
                int minX = x, maxX = x, minY = y, maxY = y;

                while (head < tail)
                {
                    int idx = queue[head++];
                    int cy = idx / mapW;
                    int cx = idx - cy * mapW;
                    if (cx < minX) minX = cx;
                    if (cx > maxX) maxX = cx;
                    if (cy < minY) minY = cy;
                    if (cy > maxY) maxY = cy;

                    if (cx > 0)
                    {
                        int n = idx - 1;
                        if (visited[n] == 0 && probMap[n] >= boxThresh) { visited[n] = 1; queue[tail++] = n; }
                    }
                    if (cx + 1 < mapW)
                    {
                        int n = idx + 1;
                        if (visited[n] == 0 && probMap[n] >= boxThresh) { visited[n] = 1; queue[tail++] = n; }
                    }
                    if (cy > 0)
                    {
                        int n = idx - mapW;
                        if (visited[n] == 0 && probMap[n] >= boxThresh) { visited[n] = 1; queue[tail++] = n; }
                    }
                    if (cy + 1 < mapH)
                    {
                        int n = idx + mapW;
                        if (visited[n] == 0 && probMap[n] >= boxThresh) { visited[n] = 1; queue[tail++] = n; }
                    }
                }

                int compW = maxX - minX + 1;
                int compH = maxY - minY + 1;
                if (compW < 2 || compH < 2 || tail < 4) continue;

                // Match PaddleOCR BoxScoreFast: mean probability over the component bounding box.
                double sum = 0;
                for (int by = minY; by <= maxY; by++)
                {
                    int bRow = by * mapW;
                    for (int bx = minX; bx <= maxX; bx++) sum += probMap[bRow + bx];
                }
                double meanScore = sum / (compW * compH);
                if (meanScore < boxScoreThresh) continue;

                double area = compW * (double)compH;
                double perimeter = 2.0 * (compW + compH);
                double distance = area * unclipRatio / perimeter;
                double expandX = distance + 1.0;
                double expandY = distance;

                double left = Math.Max(0, minX - expandX) * scaleX;
                double top = Math.Max(0, minY - expandY) * scaleY;
                double right = Math.Min(mapW, maxX + 1 + expandX) * scaleX;
                double bottom = Math.Min(mapH, maxY + 1 + expandY) * scaleY;
                if (right - left >= 3 && bottom - top >= 5)
                    boxes.Add(new RectD(left, top, right, bottom));
            }
        }

        boxes.Sort(static (a, b) =>
        {
            int cmp = a.Top.CompareTo(b.Top);
            return cmp != 0 ? cmp : a.Left.CompareTo(b.Left);
        });
        return boxes;
    }

    internal static IReadOnlyList<RectD> MergeAndExtendChatBoxes(IReadOnlyList<RectD> rawBoxes, CaptureFrame frame)
    {
        if (rawBoxes.Count == 0) return rawBoxes;
        var sorted = rawBoxes.OrderBy(b => b.Top).ThenBy(b => b.Left).ToList();
        var merged = new List<RectD>(sorted.Count);

        foreach (var candidate in sorted)
        {
            int target = -1;
            for (int i = merged.Count - 1; i >= 0; i--)
            {
                var existing = merged[i];
                double yIoU = existing.ComputeYIoU(candidate);
                double candCenterY = (candidate.Top + candidate.Bottom) * 0.5;
                double existCenterY = (existing.Top + existing.Bottom) * 0.5;
                bool verticallyAligned = yIoU >= 0.35 ||
                    (candCenterY >= existing.Top && candCenterY <= existing.Bottom &&
                     candidate.Height >= existing.Height * 0.35) ||
                    (existCenterY >= candidate.Top && existCenterY <= candidate.Bottom &&
                     existing.Height >= candidate.Height * 0.35);
                if (!verticallyAligned) continue;

                double maxH = Math.Max(existing.Height, candidate.Height);
                double gap = Math.Max(candidate.Left - existing.Right, existing.Left - candidate.Right);
                if (gap <= maxH * 2.0)
                {
                    target = i;
                    break;
                }
            }
            if (target >= 0)
            {
                var prev = merged[target];
                merged[target] = new RectD(
                    Math.Min(prev.Left, candidate.Left),
                    Math.Min(prev.Top, candidate.Top),
                    Math.Max(prev.Right, candidate.Right),
                    Math.Max(prev.Bottom, candidate.Bottom));
            }
            else
            {
                merged.Add(candidate);
            }
        }

        // Extend each chat row rightwards if trailing same-channel-color foreground ink
        // (such as short 2-3 char Korean jamo after `]: `) was dropped by DBNet.
        for (int i = 0; i < merged.Count; i++)
            merged[i] = ExtendTrailingChannelInk(merged[i], frame);

        merged.Sort(static (a, b) =>
        {
            int cmp = a.Top.CompareTo(b.Top);
            return cmp != 0 ? cmp : a.Left.CompareTo(b.Left);
        });
        return merged;
    }

    private static RectD ExtendTrailingChannelInk(RectD box, CaptureFrame frame)
    {
        var channel = RapidImageOps.DominantChatChannel(frame, box, out int inkPixels);
        if (channel == ChatChannel.Unknown || inkPixels < 12) return box;

        double h = box.Height;
        int y0 = Math.Clamp((int)Math.Floor(box.Top + h * 0.10), 0, frame.Height - 1);
        int y1 = Math.Clamp((int)Math.Ceiling(box.Bottom - h * 0.10), y0 + 1, frame.Height);
        int startX = Math.Clamp((int)Math.Floor(box.Right), 0, frame.Width);
        int maxScanX = Math.Min(frame.Width, (int)Math.Ceiling(box.Right + h * 4.2));
        if (startX >= maxScanX) return box;

        int maxGap = Math.Max(6, (int)Math.Round(h * 1.15));
        int gap = 0, lastInkX = -1, trailingInkPixels = 0;
        var data = frame.BgraData;

        for (int x = startX; x < maxScanX; x++)
        {
            int colHits = 0;
            for (int y = y0; y < y1; y++)
            {
                int p = y * frame.Stride + x * 4;
                if (RapidImageOps.ClassifyChatInk(data[p + 2], data[p + 1], data[p]) == channel)
                    colHits++;
            }
            if (colHits > 0)
            {
                lastInkX = x;
                trailingInkPixels += colHits;
                gap = 0;
            }
            else if (++gap > maxGap)
            {
                break;
            }
        }

        if (lastInkX < 0 || trailingInkPixels < 4) return box;
        double newRight = Math.Min(frame.Width, lastInkX + Math.Max(4.0, h * 0.25));
        return newRight > box.Right ? box with { Right = newRight } : box;
    }

    public void Dispose() => session.Dispose();
}
