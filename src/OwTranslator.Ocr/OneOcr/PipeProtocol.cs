using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text.Json;
using OwTranslator.Core.Models;
using OwTranslator.Ocr.Imaging;

[assembly: InternalsVisibleTo("OwTranslator.Core.Tests")]

namespace OwTranslator.Ocr.OneOcr;

public static class OneOcrPipeProtocol
{
    public const int MaxResponseBytes = 2 * 1024 * 1024;
    public sealed record Request(uint Id, CaptureFrame Frame, float Scale, bool IncludeGeometry);

    internal static float GetWireScale(int width, int height, double scaleOverride)
    {
        float scale = (float)scaleOverride;
        if (!float.IsFinite(scale) || scaleOverride < 0 || (scale == 0 && scaleOverride != 0))
            throw new ArgumentOutOfRangeException(nameof(scaleOverride));
        var size = OcrImagePreprocessor.GetScaledDimensions(width, height, scale == 0 ? 1.5 : scale);
        if ((long)size.Width * size.Height > Array.MaxLength / 4)
            throw new ArgumentOutOfRangeException(nameof(scaleOverride), "Scaled BGRA image exceeds the array limit.");
        return scale;
    }

    public static async Task WriteRequestAsync(Stream pipe, uint id, CaptureFrame frame,
        float scale, CancellationToken ct, bool includeGeometry = false)
    {
        GetWireScale(frame.Width, frame.Height, scale);
        byte[] header = ArrayPool<byte>.Shared.Rent(32);
        try
        {
            "OWOC"u8.CopyTo(header);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(4), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6), includeGeometry ? (ushort)1 : (ushort)0);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), id);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), frame.Width);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(16), frame.Height);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(20), frame.Stride);
            BinaryPrimitives.WriteSingleLittleEndian(header.AsSpan(24), scale);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(28), frame.BgraData.Length);
            await pipe.WriteAsync(header.AsMemory(0, 32), ct).ConfigureAwait(false);
            await pipe.WriteAsync(frame.BgraData, ct).ConfigureAwait(false);
        }
        finally { ArrayPool<byte>.Shared.Return(header); }
    }

    public static Task<Request> ReadRequestAsync(Stream pipe, CancellationToken ct) => ReadRequestAsync(pipe, ct, null);

    internal static async Task<Request> ReadRequestAsync(Stream pipe, CancellationToken ct, byte[]? reusable)
    {
        byte[] header = ArrayPool<byte>.Shared.Rent(32);
        uint id;
        int width, height, stride, length;
        float scale;
        ushort flags;
        try
        {
            await pipe.ReadExactlyAsync(header.AsMemory(0, 32), ct).ConfigureAwait(false);
            flags = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(6));
            if (!header.AsSpan(0, 4).SequenceEqual("OWOC"u8) ||
                BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(4)) != 1 || flags > 1)
                throw new InvalidDataException("Unsupported worker request header.");
            id = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8));
            width = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(12));
            height = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(16));
            stride = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(20));
            scale = BinaryPrimitives.ReadSingleLittleEndian(header.AsSpan(24));
            length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(28));
        }
        finally { ArrayPool<byte>.Shared.Return(header); }

        if (id == 0 || width < 1 || height < 1 || stride < (long)width * 4 ||
            length != (long)stride * height || length > 16 * 1024 * 1024 ||
            !float.IsFinite(scale) || scale < 0)
            throw new InvalidDataException("Invalid worker frame dimensions, scale, or ID.");
        try { GetWireScale(width, height, scale); }
        catch (ArgumentOutOfRangeException ex) { throw new InvalidDataException("Unsupported OCR frame scale.", ex); }
        byte[] pixels = reusable?.Length == length ? reusable : GC.AllocateUninitializedArray<byte>(length);
        await pipe.ReadExactlyAsync(pixels, ct).ConfigureAwait(false);
        return new(id, new CaptureFrame(width, height, stride, pixels, 0, 0, 0), scale, flags == 1);
    }

    public static async Task WriteResponseAsync(Stream pipe, uint id, int status,
        IReadOnlyList<OcrLine> lines, CancellationToken ct)
    {
        var buffer = new ArrayBufferWriter<byte>(512);
        buffer.GetSpan(12);
        buffer.Advance(12);
        using (var writer = new Utf8JsonWriter(buffer))
            JsonSerializer.Serialize(writer, lines);

        int jsonLen = buffer.WrittenCount - 12;
        if (jsonLen > MaxResponseBytes)
        {
            status = 1;
            buffer.Clear();
            var fallback = buffer.GetSpan(14);
            BinaryPrimitives.WriteUInt32LittleEndian(fallback, id);
            BinaryPrimitives.WriteInt32LittleEndian(fallback[4..], status);
            BinaryPrimitives.WriteInt32LittleEndian(fallback[8..], 2);
            "[]"u8.CopyTo(fallback[12..]);
            buffer.Advance(14);
            await pipe.WriteAsync(buffer.WrittenMemory, ct).ConfigureAwait(false);
            return;
        }

        // Write header into the reserved 12-byte prefix before sending in one pipe write.
        var written = System.Runtime.InteropServices.MemoryMarshal.AsMemory(buffer.WrittenMemory);
        var prefix = written.Span[..12];
        BinaryPrimitives.WriteUInt32LittleEndian(prefix, id);
        BinaryPrimitives.WriteInt32LittleEndian(prefix[4..], status);
        BinaryPrimitives.WriteInt32LittleEndian(prefix[8..], jsonLen);
        await pipe.WriteAsync(buffer.WrittenMemory, ct).ConfigureAwait(false);
    }

    // Zero is reserved for the readiness handshake on every new connection.
    public static async Task<IReadOnlyList<OcrLine>> ReadMatchingAsync(Stream pipe, uint id, CancellationToken ct) =>
        await ReadFrameAsync(pipe, id, ct).ConfigureAwait(false) ??
        throw new InvalidDataException("Worker rejected the OCR operation.");

    internal static async Task<IReadOnlyList<OcrLine>?> ReadFrameAsync(Stream pipe, uint id, CancellationToken ct)
    {
        byte[] header = ArrayPool<byte>.Shared.Rent(12);
        try
        {
            while (true)
            {
                await pipe.ReadExactlyAsync(header.AsMemory(0, 12), ct).ConfigureAwait(false);
                int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8));
                if (length < 0 || length > MaxResponseBytes)
                    throw new InvalidDataException("Invalid OCR response length.");
                byte[] rented = length == 0 ? [] : ArrayPool<byte>.Shared.Rent(length);
                try
                {
                    if (length > 0)
                        await pipe.ReadExactlyAsync(rented.AsMemory(0, length), ct).ConfigureAwait(false);
                    if (BinaryPrimitives.ReadUInt32LittleEndian(header) != id) continue;
                    int status = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
                    var json = rented.AsSpan(0, length);
                    if (id != 0 && status == 1 && json.SequenceEqual("[]"u8)) return null;
                    if (status != 0)
                        throw new InvalidDataException("Worker rejected the OCR operation.");
                    return JsonSerializer.Deserialize<OcrLine[]>(json) ??
                        throw new InvalidDataException("Missing OCR results.");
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
