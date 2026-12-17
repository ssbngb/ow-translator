using System.IO;
using System.Text.Json;
using OwTranslator.Core.Models;
using OwTranslator.Core.Parsing;
using OwTranslator.Core.Pipeline;

namespace OwTranslator.Ocr.Smoke;

// Re-run text processing on the recorded clock. No config, image loader, HTTP client or OCR engine.
internal static class RecordingReplay
{
    private sealed record Row(long TimelineEpoch, long Seq, string? SenderName, string Body, ChatChannel Channel, long FirstObservedAtMs);

    internal static int Run(string path, TextWriter output)
    {
        long now = 0, start = 0;
        int lineNumber = 0, scans = 0, ticks = 0, lost = 0, expired = 0, gaps = 0, diffs = 0;
        bool ended = false;
        MultiFrameConsensus? consensus = null;
        CaptureFrame? frame = null;
        FilterSettings filters = new();
        List<Row> expected = [], replayed = [];
        List<long> ocrMs = [], confirmationMs = [], queueMs = [], totalMs = [];
        Dictionary<string, int> counts = [];
        void Count(string key) => counts[key] = counts.GetValueOrDefault(key) + 1;
        void Collect(IReadOnlyList<CommitResult> commits)
        {
            foreach (var c in commits)
            {
                var m = c.Message;
                replayed.Add(new(m.TimelineEpoch, m.Seq, m.SenderName, m.Body, m.Channel, m.FirstObservedAtMs));
                output.WriteLine($"replayed +{now - start}ms observed+{m.FirstObservedAtMs - start}ms seq={m.Seq} {(m.SenderName == null ? "local" : "player")} {JsonSerializer.Serialize(m.Body)}");
            }
        }
        try
        {
            foreach (string line in File.ReadLines(path))
            {
                lineNumber++;
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                now = root.GetProperty("ms").GetInt64();
                var kind = root.GetProperty("kind").GetString();
                var data = root.GetProperty("data");
                long Number(string key) => data.GetProperty(key).GetInt64();
                if (ended) throw new InvalidDataException();
                if (consensus == null)
                {
                    if (kind != "start" || Number("version") != 1) throw new InvalidDataException();
                    start = now;
                    consensus = new(() => now, Number("timelineEpoch"), Number("captureGeneration"));
                    if (data.TryGetProperty("state", out var state) && state.ValueKind != JsonValueKind.Null)
                        consensus.ImportRecordingState(state.Deserialize<MultiFrameConsensus.RecordingState>(FieldRecording.Json)
                            ?? throw new InvalidDataException());
                    continue;
                }
                switch (kind)
                {
                    case "start": throw new InvalidDataException();
                    case "invalidate": consensus.OnCaptureGenerationChanged(); frame = null; break;
                    case "reset": consensus.Reset(Number("timelineEpoch")); frame = null; break;
                    case "patrol":
                        ticks++;
                        _ = consensus.HasPendingCandidates; // expires unreserved candidates just as the live poll does
                        if (data.GetProperty("due").GetBoolean() && !data.GetProperty("first").GetBoolean())
                            Count(Number("sinceOcr") >= 750 ? "scanGap>=750ms" : "scanGap<750ms");
                        break;
                    case "begin":
                        frame = new(1, 1, 4, new byte[4], Number("capturedAtMs"), Number("captureGeneration"), Number("timelineEpoch"));
                        if (!consensus.BeginFrame(frame)) throw new InvalidDataException();
                        break;
                    case "cancel":
                        if (frame?.CapturedAtMs != Number("capturedAtMs")) throw new InvalidDataException();
                        Collect(consensus.CancelFrame(frame, filters));
                        frame = null;
                        break;
                    case "deadline": Collect(consensus.CheckDeadline(filters)); break;
                    case "recognized": ocrMs.Add(Number("elapsedMs")); break;
                    case "ocr":
                        if (frame?.CapturedAtMs != Number("capturedAtMs")) throw new InvalidDataException();
                        filters = data.GetProperty("filters").Deserialize<FilterSettings>(FieldRecording.Json) ?? throw new InvalidDataException();
                        var lines = data.GetProperty("lines").Deserialize<FieldRecording.Line[]>(FieldRecording.Json) ?? throw new InvalidDataException();
                        var raw = lines.Select(l => new OcrLine(l.Text, l.BBox, l.Channel, l.ChannelConfidence)
                            { InkBox = l.InkBox, InconclusiveColorSample = l.InconclusiveColorSample, NativeGeometry = l.NativeGeometry });
                        var visible = LineMerger.Merge(raw).Select(l => OwChatParser.Parse(l, filters, ChatParseMode.Game)).OfType<ParsedMessage>().ToArray();
                        Collect(consensus.CompleteFrame(frame, visible, filters));
                        scans++;
                        frame = null;
                        break;
                    case "alignment":
                        if (data.GetProperty("lost").GetBoolean()) lost++;
                        gaps += data.GetProperty("rows").EnumerateArray().Count(r => r.GetProperty("decision").GetString() == "gap");
                        break;
                    case "expired": expired += checked((int)Number("count")); break;
                    case "commit":
                        expected.Add(data.Deserialize<Row>(FieldRecording.Json) ?? throw new InvalidDataException());
                        confirmationMs.Add(Number("confirmationMs"));
                        break;
                    case "dispatch": queueMs.Add(Number("queueMs")); break;
                    case "provider":
                        if (data.GetProperty("code").GetString() is not ("start" or "http_start"))
                            output.WriteLine($"recorded-provider +{now - start}ms seq={Number("seq")} {data.GetProperty("provider")} {data.GetProperty("code")} {Number("elapsedMs")}ms");
                        break;
                    case "terminal":
                        Count(data.GetProperty("status").GetString()!);
                        if (data.GetProperty("status").GetString() == "Translated") totalMs.Add(Number("totalMs"));
                        break;
                    case "captureError" or "ocrError" or "translationError": Count($"{kind}/{data.GetProperty("code")}"); break;
                    case "end":
                        ended = true;
                        if (frame != null) output.WriteLine("OCR still in flight at end of recording.");
                        output.WriteLine($"duration={now - start}ms images={Number("images")} skipped={Number("skippedImages")} capped={Number("capped")} imageErrors={Number("imageErrors")} dropped={Number("dropped")}");
                        if (Number("dropped") != 0) throw new InvalidDataException();
                        break;
                }
            }
            if (!ended) throw new InvalidDataException();
        }
        catch (Exception error)
        {
            output.WriteLine($"Incomplete or unreadable recording (line {lineNumber}, {error.GetType().Name}).");
            return 1;
        }
        for (int i = 0; i < Math.Max(expected.Count, replayed.Count); i++)
            if (expected.ElementAtOrDefault(i) != replayed.ElementAtOrDefault(i))
            {
                diffs++;
                output.WriteLine($"commit #{i + 1} differs, recordedAt={expected.ElementAtOrDefault(i)?.FirstObservedAtMs}, replayedAt={replayed.ElementAtOrDefault(i)?.FirstObservedAtMs}");
            }
        // Sequence IDs shift after a removed duplicate. Also compare ordered occurrences without IDs.
        // Timestamps remain part of identity so a later genuine repeat is still a separate occurrence.
        var common = new int[expected.Count + 1, replayed.Count + 1];
        for (int i = 1; i <= expected.Count; i++)
            for (int j = 1; j <= replayed.Count; j++)
                common[i, j] = SameOccurrence(expected[i - 1], replayed[j - 1]) ? common[i - 1, j - 1] + 1
                    : Math.Max(common[i - 1, j], common[i, j - 1]);
        int retained = common[expected.Count, replayed.Count];
        output.WriteLine($"replayedPlayers={replayed.Count(r => r.SenderName != null)} recordedOnly={expected.Count - retained} replayOnly={replayed.Count - retained}");
        output.WriteLine($"recorded patrol={ticks} ocr={scans} lostFrames={lost} expired={expired} gapRows={gaps}");
        output.WriteLine($"recorded={expected.Count} commits={replayed.Count} diffs={diffs}");
        output.WriteLine(string.Join(" ", counts.Select(pair => $"{pair.Key}={pair.Value}")));
        Summary("recorded-ocr", ocrMs);
        Summary("recorded-confirmation", confirmationMs);
        Summary("recorded-queue", queueMs);
        Summary("recorded-firstOCR-to-translated", totalMs);
        return diffs == 0 ? 0 : 2;

        static bool SameOccurrence(Row a, Row b) =>
            a.TimelineEpoch == b.TimelineEpoch && a.SenderName == b.SenderName && a.Body == b.Body &&
            a.Channel == b.Channel && a.FirstObservedAtMs == b.FirstObservedAtMs;

        void Summary(string name, List<long> ms)
        {
            if (ms.Count == 0) return;
            ms.Sort();
            output.WriteLine($"{name} (ms) n={ms.Count} p50={ms[(ms.Count - 1) / 2]} p95={ms[(ms.Count * 95 - 1) / 100]} max={ms[^1]}");
        }
    }
}
