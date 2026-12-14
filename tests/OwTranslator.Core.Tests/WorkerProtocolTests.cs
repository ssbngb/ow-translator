using System.Buffers.Binary;
using System.IO.Pipes;
using OwTranslator.Core.Models;
using OwTranslator.Core.Parsing;
using OwTranslator.Ocr.OneOcr;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class WorkerProtocolTests
{
    [Fact]
    public async Task GeometryIsRequestedOnlyInDiagnosticFrames()
    {
        using var pipe = new MemoryStream();
        var pixel = new CaptureFrame(1, 1, 4, [0, 0, 0, 255], 0, 0, 0);
        await OneOcrPipeProtocol.WriteRequestAsync(pipe, 1, pixel, 1, default);
        await OneOcrPipeProtocol.WriteRequestAsync(pipe, 2, pixel, 2, default, includeGeometry: true);
        pipe.Position = 0;
        Assert.False((await OneOcrPipeProtocol.ReadRequestAsync(pipe, default)).IncludeGeometry);
        Assert.True((await OneOcrPipeProtocol.ReadRequestAsync(pipe, default)).IncludeGeometry);
    }
    private static readonly CaptureFrame Frame = new(1, 2, 8, new byte[16], 0, 0, 0);

    [Fact]
    public void NativeInitializationStatusIdentifiesTheRuntimeFailure()
    {
        Assert.Equal(70, OneOcrWorkerHost.InitializationExitCode(new OneOcrNativeStatusException(5)));
        Assert.Equal(72, OneOcrWorkerHost.InitializationExitCode(new InvalidOperationException()));
    }

    [Fact]
    public async Task RequestIncludesThePaddedPixelRowsAndLittleEndianHeader()
    {
        using var stream = new MemoryStream();
        await OneOcrPipeProtocol.WriteRequestAsync(stream, 0x12345678, Frame, 1.5f, default);
        byte[] bytes = stream.ToArray();
        Assert.Equal("OWOC"u8.ToArray(), bytes[..4]);
        Assert.Equal(new byte[] { 1, 0, 0, 0, 0x78, 0x56, 0x34, 0x12 }, bytes[4..12]);
        Assert.Equal(16, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(28)));
        Assert.Equal(Frame.BgraData, bytes[32..]);
        stream.Position = 0;
        var request = await OneOcrPipeProtocol.ReadRequestAsync(stream, default);
        Assert.Equal(1.5f, request.Scale);
        Assert.Equal(8, request.Frame.Stride);
        Assert.Equal(Frame.BgraData, request.Frame.BgraData);
    }

    [Fact]
    public async Task CompleteLateReplyIsDrainedBeforeDeliveringMatchingId()
    {
        using var stream = new MemoryStream();
        await OneOcrPipeProtocol.WriteResponseAsync(stream, 7, 1, [], default);
        var expected = new OcrLine("回復", new(1.1, 4.2, 10.3, 20.4));
        await OneOcrPipeProtocol.WriteResponseAsync(stream, 8, 0, [expected], default);
        stream.Position = 0;
        var lines = await OneOcrPipeProtocol.ReadMatchingAsync(stream, 8, default);
        Assert.Equal(expected, Assert.Single(lines));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(2_097_153)]
    public async Task InvalidResponseLengthsAreRejectedBeforeReadingTheBody(int length)
    {
        byte[] header = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(header, 3);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8), length);
        using var pipe = new MemoryStream(header);
        await Assert.ThrowsAsync<InvalidDataException>(() => OneOcrPipeProtocol.ReadMatchingAsync(pipe, 3, default));
    }

    [Fact]
    public async Task FrameSpecificNativeRejectionLeavesWorkerListening()
    {
        string name = Guid.NewGuid().ToString("N");
        using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        int calls = 0;
        var host = OneOcrWorkerHost.ListenAsync(name, (_, _, _) =>
        {
            if (++calls == 1) throw new OneOcrNativeStatusException(5);
            return [new("valid", new(0, 0, 1, 1))];
        }, shutdown.Token);
        try
        {
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, OneOcrWorkerHost.Options);
            await pipe.ConnectAsync(shutdown.Token);
            await OneOcrPipeProtocol.ReadMatchingAsync(pipe, 0, shutdown.Token);
            await OneOcrPipeProtocol.WriteRequestAsync(pipe, 1, Frame, 1, shutdown.Token);
            await Assert.ThrowsAsync<InvalidDataException>(() => OneOcrPipeProtocol.ReadMatchingAsync(pipe, 1, shutdown.Token));
            await OneOcrPipeProtocol.WriteRequestAsync(pipe, 2, Frame, 1, shutdown.Token);
            Assert.Equal("valid", Assert.Single(await OneOcrPipeProtocol.ReadMatchingAsync(pipe, 2, shutdown.Token)).Text);
        }
        finally
        {
            await shutdown.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host);
        }
    }

    [Fact]
    public async Task ResidentHostDiscardsTruncatedRequestAndDisconnectedInferenceResult()
    {
        string name = Guid.NewGuid().ToString("N");
        using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        using var finishFirst = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int inferences = 0;
        var host = OneOcrWorkerHost.ListenAsync(name, (_, _, _) =>
        {
            if (Interlocked.Increment(ref inferences) == 1)
            {
                entered.SetResult();
                finishFirst.Wait(shutdown.Token);
            }
            return [new($"result-{inferences}", new(0, 0, 1, 1))];
        }, shutdown.Token);

        async Task<NamedPipeClientStream> Connect()
        {
            var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, OneOcrWorkerHost.Options);
            await pipe.ConnectAsync(shutdown.Token);
            await OneOcrPipeProtocol.ReadMatchingAsync(pipe, 0, shutdown.Token);
            return pipe;
        }

        try
        {
            using var request = new MemoryStream();
            await OneOcrPipeProtocol.WriteRequestAsync(request, 1, Frame, 0, shutdown.Token);
            using (var partial = await Connect())
                await partial.WriteAsync(request.ToArray().AsMemory(0, 35), shutdown.Token);
            using (var late = await Connect())
            {
                Assert.Equal(0, inferences);
                await OneOcrPipeProtocol.WriteRequestAsync(late, 2, Frame, 0, shutdown.Token);
                await entered.Task.WaitAsync(shutdown.Token);
            }
            finishFirst.Set();
            using var fresh = await Connect();
            await OneOcrPipeProtocol.WriteRequestAsync(fresh, 3, Frame, 0, shutdown.Token);
            var lines = await OneOcrPipeProtocol.ReadMatchingAsync(fresh, 3, shutdown.Token);
            Assert.Equal("result-2", Assert.Single(lines).Text);
        }
        finally
        {
            finishFirst.Set();
            await shutdown.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(31)]
    [InlineData(47)]
    public async Task HalfRequestNeverReachesInference(int length)
    {
        using var whole = new MemoryStream();
        await OneOcrPipeProtocol.WriteRequestAsync(whole, 1, Frame, 0, default);
        using var broken = new MemoryStream(whole.ToArray()[..length]);
        await Assert.ThrowsAsync<EndOfStreamException>(() => OneOcrPipeProtocol.ReadRequestAsync(broken, default));
    }

    [Theory]
    [InlineData(16_777_217, 1, 4, 4)]
    [InlineData(4, 2, 4, 1)]
    [InlineData(4, 1, 4, 2)]
    public async Task InvalidDimensionsAreRejectedBeforeAllocating(int size, int width, int stride, int height)
    {
        using var stream = new MemoryStream();
        await OneOcrPipeProtocol.WriteRequestAsync(stream, 1, Frame, 0, default);
        byte[] header = stream.ToArray()[..32];
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), width);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(16), height);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(20), stride);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(28), size);
        using var broken = new MemoryStream(header);
        await Assert.ThrowsAsync<InvalidDataException>(() => OneOcrPipeProtocol.ReadRequestAsync(broken, default));
    }

    [Fact]
    public void PrefixRecoveryBuildsTightCropForLowConfidenceLatinBiasAndSkipsCleanSenders()
    {
        // Real Screenshot 2 word geometry: "[Tht]: lonely night" with conf=0.381 on "[Tht]:"
        OcrWordToken[] lowConfWords =
        [
            new("[Tht]:", new(80, 262, 221, 301), 0.381f),
            new("lonely", new(232, 261, 326, 301), 0.926f),
            new("night", new(337, 261, 417, 301), 0.993f)
        ];
        Assert.True(OneOcrSenderPrefixRecovery.TryBuildCropSpec("[Tht]: lonely night", lowConfWords, 744, 576, out var spec));
        Assert.Equal("Tht", spec.OldSender);
        Assert.Equal(0.381f, spec.MinConfidence, 3);
        // Right edge must clamp before the body word "lonely" (x=232) to prevent bleed
        Assert.True(spec.X + spec.Width <= 232, $"Crop right {spec.X + spec.Width} bled into body word at 232.");
        Assert.True(spec.X < 80 && spec.Y < 262 && spec.Y + spec.Height > 301);

        // Clean English sender (conf=0.991) must NOT trigger re-OCR
        OcrWordToken[] cleanWords =
        [
            new("[Tht]:", new(80, 262, 221, 301), 0.991f),
            new("lonely", new(232, 261, 326, 301), 0.985f)
        ];
        Assert.False(OneOcrSenderPrefixRecovery.TryBuildCropSpec("[Tht]: lonely night", cleanWords, 744, 576, out _));

        // Glued body token "]:67" after high-confidence Japanese words must NOT drag down sender confidence
        OcrWordToken[] gluedBodyWords =
        [
            new("[", new(83, 324, 97, 358), 0.961f),
            new("て", new(97, 324, 119, 358), 0.992f),
            new("ん", new(128, 324, 150, 358), 0.996f),
            new("い", new(163, 324, 185, 358), 0.994f),
            new("]:67", new(199, 324, 273, 357), 0.629f)
        ];
        Assert.False(OneOcrSenderPrefixRecovery.TryBuildCropSpec("[てんい]:67", gluedBodyWords, 744, 576, out _));
    }

    [Fact]
    public void PrefixRecoveryReplacesOnlySenderWhenIsolatedConfidenceIsSubstantiallyHigher()
    {
        OcrWordToken[] origWords =
        [
            new("[Thty]:", new(147, 360, 286, 399), 0.423f),
            new("lonely", new(294, 361, 392, 399), 0.951f),
            new("night", new(405, 361, 486, 399), 0.990f)
        ];
        Assert.True(OneOcrSenderPrefixRecovery.TryBuildCropSpec("[Thty]: lonely night", origWords, 1125, 606, out var spec));

        // Isolated crop recovers "[てんい]:!" with high confidence on て/ん/い (trailing ":!" is outside brackets)
        OcrWordToken[] cropWords =
        [
            new("[", new(10, 15, 24, 50), 0.97f),
            new("て", new(25, 15, 49, 50), 0.993f),
            new("ん", new(55, 15, 79, 50), 0.996f),
            new("い", new(88, 15, 112, 50), 0.995f),
            new("]:!", new(120, 15, 155, 50), 0.55f)
        ];
        Assert.True(OneOcrSenderPrefixRecovery.TryApplyRecoveredPrefix("[Thty]: lonely night", spec,
            "[てんい]:!", cropWords, out string recovered));
        Assert.Equal("[てんい]: lonely night", recovered);

        // Reject low-confidence or garbage-symbol isolated reads
        OcrWordToken[] weakCrop = [new("[あ]:", new(10, 15, 80, 50), 0.60f)];
        Assert.False(OneOcrSenderPrefixRecovery.TryApplyRecoveredPrefix("[Thty]: lonely night", spec,
            "[あ]:", weakCrop, out _));

        OcrWordToken[] garbageCrop = [new("[Th\\]:", new(10, 15, 80, 50), 0.99f)];
        Assert.False(OneOcrSenderPrefixRecovery.TryApplyRecoveredPrefix("[Thty]: lonely night", spec,
            "[Th\\]:", garbageCrop, out _));
    }

    [Fact]
    public void PrefixRecoveryHandlesCorruptedDelimitersBracketlessEastAsianCropAndTightRowClamping()
    {
        // Corrupted inner delimiters ("[(3]:", "[]1-]:") caused by Latin bias on Japanese/Chinese IDs
        OcrWordToken[] corruptedParen =
        [
            new("[(3]:", new(17, 20, 87, 50), 0.210f),
            new("nice", new(95, 20, 144, 49), 0.989f),
            new("shot", new(152, 20, 208, 48), 0.989f)
        ];
        Assert.True(OneOcrSenderPrefixRecovery.TryBuildCropSpec("[(3]: nice shot", corruptedParen, 780, 240, out var parenSpec,
            minTop: 15, maxBottom: 55));
        Assert.True(parenSpec.Y >= 15 && parenSpec.Y + parenSpec.Height <= 55,
            $"Tight row crop [{parenSpec.Y},{parenSpec.Y + parenSpec.Height}] crossed neighbor bounds [15,55].");
        OcrWordToken[] haruCrop =
        [
            new("[", new(12, 14, 22, 44), 0.986f),
            new("は", new(22, 14, 42, 44), 0.996f),
            new("る", new(42, 14, 62, 44), 0.997f),
            new("]:", new(62, 14, 78, 44), 0.982f)
        ];
        Assert.True(OneOcrSenderPrefixRecovery.TryApplyRecoveredPrefix("[(3]: nice shot", parenSpec,
            "[はる]:", haruCrop, out string haruRecovered));
        Assert.Equal("[はる]: nice shot", haruRecovered);

        OcrWordToken[] corruptedBracket =
        [
            new("[]1-]:", new(19, 128, 96, 157), 0.365f),
            new("nice", new(101, 128, 155, 157), 0.988f)
        ];
        Assert.True(OneOcrSenderPrefixRecovery.TryBuildCropSpec("[]1-]: nice shot", corruptedBracket, 780, 240, out var cjkSpec));
        OcrWordToken[] xiaoyiCrop =
        [
            new("[", new(12, 14, 22, 44), 0.97f),
            new("小", new(22, 14, 42, 44), 0.994f),
            new("一", new(42, 14, 62, 44), 0.992f),
            new("]:", new(62, 14, 78, 44), 0.96f)
        ];
        Assert.True(OneOcrSenderPrefixRecovery.TryApplyRecoveredPrefix("[]1-]: nice shot", cjkSpec,
            "[小一]:", xiaoyiCrop, out string xiaoyiRecovered));
        Assert.Equal("[小一]: nice shot", xiaoyiRecovered);

        // Parenthesis / lenticular bracket variants on full-line OCR
        OcrWordToken[] lenticularWords =
        [
            new("【Tht】:", new(20, 40, 120, 72), 0.35f),
            new("lonely", new(130, 40, 210, 72), 0.98f)
        ];
        Assert.True(OneOcrSenderPrefixRecovery.TryBuildCropSpec("【Tht】: lonely night", lenticularWords, 780, 240, out var lentSpec));
        Assert.True(OneOcrSenderPrefixRecovery.TryApplyRecoveredPrefix("【Tht】: lonely night", lentSpec,
            "(てんい]:", haruCrop.Select((w, i) => i switch { 1 => w with { Text = "て" }, 2 => w with { Text = "ん" }, _ => w }).Append(new("い", new(58, 14, 72, 44), 0.995f)).ToArray(),
            out string lentRecovered));
        Assert.Equal("【てんい】: lonely night", lentRecovered);

        // Low-contrast bright snow/sky: isolated crop drops thin '[' and ']' -> "あおい:" / "あおい!"
        OcrWordToken[] snowWords =
        [
            new("[sl]:", new(19, 55, 110, 86), 0.104f),
            new("group", new(116, 57, 189, 87), 0.991f),
            new("up", new(197, 58, 233, 87), 0.992f)
        ];
        Assert.True(OneOcrSenderPrefixRecovery.TryBuildCropSpec("[sl]: group up", snowWords, 780, 240, out var snowSpec));
        OcrWordToken[] bracketlessJa =
        [
            new("あ", new(20, 20, 40, 50), 0.991f),
            new("お", new(40, 20, 60, 50), 0.995f),
            new("い", new(60, 20, 80, 50), 0.997f),
            new(":", new(80, 20, 90, 50), 0.372f)
        ];
        Assert.True(OneOcrSenderPrefixRecovery.TryApplyRecoveredPrefix("[sl]: group up", snowSpec,
            "あおい:", bracketlessJa, out string snowRecovered));
        Assert.Equal("[あおい]: group up", snowRecovered);

        // Bracketless ASCII crop must remain rejected so random words never overwrite a sender
        OcrWordToken[] bracketlessAscii = [new("Group:", new(20, 20, 90, 50), 0.995f)];
        Assert.False(OneOcrSenderPrefixRecovery.TryApplyRecoveredPrefix("[sl]: group up", snowSpec,
            "Group:", bracketlessAscii, out _));

        // Leading Overwatch channel-badge glyph glued to '[' ("※[Tht]:") still triggers recovery,
        // while a low-confidence detached badge word before a clean sender ("※" + "[てんい]:") does not.
        OcrWordToken[] gluedIconLowConf =
        [
            new("※[Tht]:", new(29, 20, 140, 50), 0.35f),
            new("lonely", new(150, 20, 240, 50), 0.99f)
        ];
        Assert.True(OneOcrSenderPrefixRecovery.TryBuildCropSpec("※[Tht]: lonely night", gluedIconLowConf, 780, 240, out var iconSpec));
        Assert.True(OneOcrSenderPrefixRecovery.TryApplyRecoveredPrefix("※[Tht]: lonely night", iconSpec,
            "[あおい]:", bracketlessJa.Prepend(new("[", new(10, 20, 20, 50), 0.98f)).Append(new("]:", new(80, 20, 96, 50), 0.96f)).ToArray(),
            out string iconRecovered));
        Assert.Equal("あおい", ChatLinePrefixRecognizer.Recognize(iconRecovered).SenderName);

        OcrWordToken[] detachedIconCleanSender =
        [
            new("※", new(29, 20, 45, 50), 0.25f),
            new("[てんい]:", new(50, 20, 140, 50), 0.99f),
            new("caonima", new(150, 20, 240, 50), 0.99f)
        ];
        Assert.False(OneOcrSenderPrefixRecovery.TryBuildCropSpec("※ [てんい]: caonima", detachedIconCleanSender, 780, 240, out _));
    }
}
