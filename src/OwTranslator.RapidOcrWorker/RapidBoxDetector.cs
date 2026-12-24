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
                if (gap <= maxH * 2.0 && AreChannelsCompatibleForHorizontalMerge(frame, existing, candidate))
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

        // Trim isolated OW2 leading channel icons (👥/🎧/♦) and extend trailing same-channel ink
        // (such as short 2-3 char Korean jamo after `]: `) dropped by DBNet.
        for (int i = 0; i < merged.Count; i++)
            merged[i] = ExtendTrailingChannelInk(TrimLeadingChannelIcon(merged[i], frame), frame);

        merged.Sort(static (a, b) =>
        {
            int cmp = a.Top.CompareTo(b.Top);
            return cmp != 0 ? cmp : a.Left.CompareTo(b.Left);
        });
        return merged;
    }

    private static bool AreChannelsCompatibleForHorizontalMerge(CaptureFrame frame, RectD a, RectD b)
    {
        var chA = RapidImageOps.DominantChatChannel(frame, a, out _);
        var chB = RapidImageOps.DominantChatChannel(frame, b, out _);
        if (chA == ChatChannel.Unknown && chB == ChatChannel.Unknown) return true;
        if (chA != ChatChannel.Unknown && chB != ChatChannel.Unknown) return chA == chB;

        var known = chA != ChatChannel.Unknown ? chA : chB;
        var other = chA != ChatChannel.Unknown ? b : a;
        var (left, top, right, bottom) = other.ToDiscretePixelBounds(frame.Width, frame.Height);
        if (right <= left || bottom <= top) return false;

        int sameChannel = 0, otherBright = 0;
        var data = frame.BgraData;
        for (int y = top; y < bottom; y++)
        {
            int row = y * frame.Stride;
            for (int x = left; x < right; x++)
            {
                int p = row + x * 4;
                int bVal = data[p], gVal = data[p + 1], rVal = data[p + 2];
                if (RapidImageOps.ClassifyChatInk(rVal, gVal, bVal, minHigh: 105, minChroma: 30) == known)
                    sameChannel++;
                else if (Math.Max(rVal, Math.Max(gVal, bVal)) >= 150)
                    otherBright++;
            }
        }
        return sameChannel >= 4 && otherBright < sameChannel * 3;
    }

    private static RectD TrimLeadingChannelIcon(RectD box, CaptureFrame frame)
    {
        double h = box.Height;
        if (h < 10 || box.Width < h * 2.5) return box;

        var channel = RapidImageOps.DominantChatChannel(frame, box, out int inkPixels);
        if (channel == ChatChannel.Unknown || inkPixels < 12) return box;

        int y0 = Math.Clamp((int)Math.Floor(box.Top + h * 0.08), 0, frame.Height - 1);
        int y1 = Math.Clamp((int)Math.Ceiling(box.Bottom - h * 0.08), y0 + 1, frame.Height);
        int startX = Math.Clamp((int)Math.Floor(box.Left), 0, frame.Width - 1);
        int boxRight = Math.Clamp((int)Math.Ceiling(box.Right), startX + 1, frame.Width);
        int scanEnd = Math.Min(boxRight, startX + (int)Math.Ceiling(h * 3.2));
        int minColHits = h >= 16 ? 2 : 1;
        var data = frame.BgraData;

        bool HasChannelInk(int x)
        {
            int hits = 0;
            for (int y = y0; y < y1; y++)
            {
                int p = y * frame.Stride + x * 4;
                if (RapidImageOps.ClassifyChatInk(data[p + 2], data[p + 1], data[p], minHigh: 135, minChroma: 45) == channel &&
                    ++hits >= minColHits)
                    return true;
            }
            return false;
        }

        int iconStart = -1;
        for (int x = startX; x < scanEnd; x++)
        {
            if (HasChannelInk(x)) { iconStart = x; break; }
        }
        if (iconStart < 0) return box;

        // Walk the leading icon cluster (allowing at most 2px internal hollow gap inside headset/badge icons).
        int iconEnd = iconStart;
        int internalGap = 0;
        int maxIconWidth = (int)Math.Ceiling(h * 1.25);
        for (int x = iconStart + 1; x < scanEnd; x++)
        {
            if (HasChannelInk(x))
            {
                if (x - iconStart + 1 > maxIconWidth) return box;
                iconEnd = x;
                internalGap = 0;
            }
            else if (++internalGap > 2)
            {
                break;
            }
        }

        int iconWidth = iconEnd - iconStart + 1;
        if (iconWidth < Math.Max(4, h * 0.22) || iconWidth > h * 1.25) return box;

        // Measure the clean gap after the icon before the actual chat text begins.
        int textStart = -1;
        for (int x = iconEnd + 1; x < scanEnd; x++)
        {
            if (HasChannelInk(x)) { textStart = x; break; }
        }
        if (textStart < 0) return box;

        int gapWidth = textStart - iconEnd - 1;
        if (gapWidth < Math.Max(6, h * 0.40) || box.Right - textStart < h * 1.3)
            return box;

        double newLeft = Math.Max(box.Left, textStart - Math.Max(2.5, h * 0.12));
        return newLeft > box.Left ? box with { Left = newLeft } : box;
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
