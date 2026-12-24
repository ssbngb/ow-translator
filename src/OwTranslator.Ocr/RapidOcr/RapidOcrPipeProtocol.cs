using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.Json;
using OwTranslator.Core.Models;
using OwTranslator.Core.Pipeline;
using OwTranslator.Ocr.Imaging;

namespace OwTranslator.Ocr.RapidOcr;

public static class RapidOcrPipeProtocol
{
    public const int MaxResponseBytes = 2 * 1024 * 1024;
    private const int RequestHeaderBytes = 56;

    public sealed record Request(uint Id, CaptureFrame Frame, float Scale);
    public sealed record ResponsePayload(OcrLine[] Lines, ExternalOcrScanStats? Stats);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal static float GetWireScale(int width, int height, double scaleOverride)
    {
        float scale = (float)scaleOverride;
        if (!float.IsFinite(scale) || scaleOverride < 0 || (scale == 0 && scaleOverride != 0))
            throw new ArgumentOutOfRangeException(nameof(scaleOverride));
        var size = OcrImagePreprocessor.GetScaledDimensions(width, height, scale == 0 ? 1.5 : scale);
        if ((long)size.Width * size.Height > Array.MaxLength / 4)
            throw new ArgumentOutOfRangeException(nameof(scaleOverride), "Scaled BGRA image exceeds array limit.");
        return scale;
    }

    public static async Task WriteRequestAsync(Stream pipe, uint id, CaptureFrame frame,
        float scale, CancellationToken ct)
    {
        GetWireScale(frame.Width, frame.Height, scale);
        byte[] header = ArrayPool<byte>.Shared.Rent(RequestHeaderBytes);
        try
        {
            "OWRP"u8.CopyTo(header);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(4), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), id);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), frame.Width);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(16), frame.Height);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(20), frame.Stride);
            BinaryPrimitives.WriteSingleLittleEndian(header.AsSpan(24), scale);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(28), frame.BgraData.Length);
            BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(32), frame.CapturedAtMs);
            BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(40), frame.CaptureGeneration);
            BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(48), frame.TimelineEpoch);
            await pipe.WriteAsync(header.AsMemory(0, RequestHeaderBytes), ct).ConfigureAwait(false);
            await pipe.WriteAsync(frame.BgraData, ct).ConfigureAwait(false);
        }
        finally { ArrayPool<byte>.Shared.Return(header); }
    }

    public static Task<Request> ReadRequestAsync(Stream pipe, CancellationToken ct) => ReadRequestAsync(pipe, ct, null);

    internal static async Task<Request> ReadRequestAsync(Stream pipe, CancellationToken ct, byte[]? reusable)
    {
        byte[] header = ArrayPool<byte>.Shared.Rent(RequestHeaderBytes);
        uint id;
        int width, height, stride, length;
        float scale;
        long capturedAtMs, captureGeneration, timelineEpoch;
        try
        {
            await pipe.ReadExactlyAsync(header.AsMemory(0, RequestHeaderBytes), ct).ConfigureAwait(false);
            if (!header.AsSpan(0, 4).SequenceEqual("OWRP"u8) ||
                BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(4)) != 1 ||
                BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(6)) != 0)
                throw new InvalidDataException("Unsupported RapidOCR worker request header.");
            id = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8));
            width = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(12));
            height = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(16));
            stride = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(20));
            scale = BinaryPrimitives.ReadSingleLittleEndian(header.AsSpan(24));
            length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(28));
            capturedAtMs = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(32));
            captureGeneration = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(40));
            timelineEpoch = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(48));
        }
        finally { ArrayPool<byte>.Shared.Return(header); }

        if (id == 0 || width < 1 || height < 1 || stride < (long)width * 4 ||
            length != (long)stride * height || length > 16 * 1024 * 1024 ||
            !float.IsFinite(scale) || scale < 0)
            throw new InvalidDataException("Invalid RapidOCR worker frame header.");
        try { GetWireScale(width, height, scale); }
        catch (ArgumentOutOfRangeException ex) { throw new InvalidDataException("Unsupported OCR frame scale.", ex); }

        byte[] pixels = reusable?.Length == length ? reusable : GC.AllocateUninitializedArray<byte>(length);
        await pipe.ReadExactlyAsync(pixels, ct).ConfigureAwait(false);
        return new(id, new CaptureFrame(width, height, stride, pixels, capturedAtMs, captureGeneration, timelineEpoch), scale);
    }

    public static async Task WriteResponseAsync(Stream pipe, uint id, int status,
        IReadOnlyList<OcrLine> lines, ExternalOcrScanStats? stats, CancellationToken ct)
    {
        var payload = new ResponsePayload(lines as OcrLine[] ?? lines.ToArray(), stats);
        var buffer = new ArrayBufferWriter<byte>(512);
        buffer.GetSpan(12);
        buffer.Advance(12);
        using (var writer = new Utf8JsonWriter(buffer))
            JsonSerializer.Serialize(writer, payload, JsonOptions);

        int jsonLen = buffer.WrittenCount - 12;
        if (jsonLen > MaxResponseBytes)
        {
            status = 1;
            buffer.Clear();
            var fallback = buffer.GetSpan(24);
            BinaryPrimitives.WriteUInt32LittleEndian(fallback, id);
            BinaryPrimitives.WriteInt32LittleEndian(fallback[4..], status);
            BinaryPrimitives.WriteInt32LittleEndian(fallback[8..], 12);
            "{\"lines\":[]}"u8.CopyTo(fallback[12..]);
            buffer.Advance(24);
            await pipe.WriteAsync(buffer.WrittenMemory, ct).ConfigureAwait(false);
            return;
        }

        var written = MemoryMarshal.AsMemory(buffer.WrittenMemory);
        var prefix = written.Span[..12];
        BinaryPrimitives.WriteUInt32LittleEndian(prefix, id);
        BinaryPrimitives.WriteInt32LittleEndian(prefix[4..], status);
        BinaryPrimitives.WriteInt32LittleEndian(prefix[8..], jsonLen);
        await pipe.WriteAsync(buffer.WrittenMemory, ct).ConfigureAwait(false);
    }

    public static async Task<ResponsePayload?> ReadResponseAsync(Stream pipe, uint id, CancellationToken ct)
    {
        byte[] header = ArrayPool<byte>.Shared.Rent(12);
        try
        {
            while (true)
            {
                await pipe.ReadExactlyAsync(header.AsMemory(0, 12), ct).ConfigureAwait(false);
                int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8));
                if (length < 0 || length > MaxResponseBytes)
                    throw new InvalidDataException("Invalid RapidOCR response length.");
                byte[] rented = length == 0 ? [] : ArrayPool<byte>.Shared.Rent(length);
                try
                {
                    if (length > 0)
                        await pipe.ReadExactlyAsync(rented.AsMemory(0, length), ct).ConfigureAwait(false);
                    if (BinaryPrimitives.ReadUInt32LittleEndian(header) != id) continue;
                    int status = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
                    var json = rented.AsSpan(0, length);
                    if (id != 0 && status == 1) return null;
                    if (status != 0)
                        throw new InvalidDataException("RapidOCR worker rejected the operation.");
                    return JsonSerializer.Deserialize<ResponsePayload>(json, JsonOptions)
                        ?? throw new InvalidDataException("Missing RapidOCR payload.");
                }
                finally
                {
                    if (rented.Length > 0) ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }
        finally { ArrayPool<byte>.Shared.Return(header); }
    }
}
