using System.Buffers.Binary;
using System.IO.Pipes;
using OwTranslator.Core.Models;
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
}
