using System.Runtime.InteropServices;
using OwTranslator.Core.Models;
using OwTranslator.Ocr.Imaging;

namespace OwTranslator.Ocr.OneOcr;

internal sealed class OneOcrNativeStatusException(long status)
    : Exception($"ScreenSketch OCR returned native status {status}.");

/// <summary>The native runtime is owned by the single-threaded worker request loop.</summary>
public sealed class OneOcrNativeEngine : IDisposable
{
    // The fixed initialization argument for the ScreenSketch model format.
    private const string ModelArgument = "kj)TGtrK>f]b[Piow.gU+nC@s\"\"\"\"\"\"4";

    [StructLayout(LayoutKind.Sequential)]
    private struct Image
    {
        public int Type, Width, Height, Reserved;
        public long Step;
        public nint Pixels;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Quad
    {
        public float X1, Y1, X2, Y2, X3, Y3, X4, Y4;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long Create(out long handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long SetByte(long handle, byte value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long SetCount(long handle, long value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long CreatePipeline([MarshalAs(UnmanagedType.LPUTF8Str)] string model,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string argument, long options, out long pipeline);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long Run(long pipeline, in Image image, long options, out long result);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long Count(long result, out long count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long LineAt(long result, long index, out long line);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long LineValue(long line, out nint pointer);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void Release(long handle);

    private nint library;
    private long init, pipeline, processOptions;
    private readonly Run recognize;
    private readonly Count lineCount;
    private readonly LineAt lineAt;
    private readonly LineValue content, boundingBox;
    private readonly Release releaseResult, releaseInit, releasePipeline, releaseOptions;

    public OneOcrNativeEngine(OneOcrRuntime runtime)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("The ScreenSketch OCR binding requires x64.");
        library = NativeLibrary.Load(Path.Combine(runtime.DirectoryPath, "oneocr.dll"),
            typeof(OneOcrNativeEngine).Assembly, DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32);
        try
        {
            releaseResult = Bind<Release>("ReleaseOcrResult");
            releaseInit = Bind<Release>("ReleaseOcrInitOptions");
            releasePipeline = Bind<Release>("ReleaseOcrPipeline");
            releaseOptions = Bind<Release>("ReleaseOcrProcessOptions");
            recognize = Bind<Run>("RunOcrPipeline");
            lineCount = Bind<Count>("GetOcrLineCount");
            lineAt = Bind<LineAt>("GetOcrLine");
            content = Bind<LineValue>("GetOcrLineContent");
            boundingBox = Bind<LineValue>("GetOcrLineBoundingBox");
            Check(Bind<Create>("CreateOcrInitOptions")(out init));
            Check(Bind<SetByte>("OcrInitOptionsSetUseModelDelayLoad")(init, 0));
            Check(Bind<CreatePipeline>("CreateOcrPipeline")(Path.Combine(runtime.DirectoryPath, "oneocr.onemodel"),
                ModelArgument, init, out pipeline));
            Check(Bind<Create>("CreateOcrProcessOptions")(out processOptions));
            Check(Bind<SetCount>("OcrProcessOptionsSetMaxRecognitionLineCount")(processOptions, 1000));
        }
        catch { Dispose(); throw; }
    }

    private T Bind<T>(string name) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, name));

    private static void Check(long status)
    {
        if (status != 0) throw new OneOcrNativeStatusException(status);
    }

    // ListenAsync processes one request at a time and waits for native result cleanup.
    private byte[]? scaledPixels;
    public IReadOnlyList<OcrLine> Recognize(CaptureFrame frame, double scaleOverride, bool includeGeometry)
    {
        ObjectDisposedException.ThrowIf(library == 0, this);
        var input = OcrImagePreprocessor.ResizeInto(frame, scaleOverride == 0 ? 1.5 : scaleOverride, scaledPixels);
        scaledPixels = input.BgraData;
        var pinned = GCHandle.Alloc(input.BgraData, GCHandleType.Pinned);
        long result = 0;
        try
        {
            var image = new Image { Type = 3, Width = input.Width, Height = input.Height,
                Step = input.Stride, Pixels = pinned.AddrOfPinnedObject() };
            Check(recognize(pipeline, image, processOptions, out result));
            Check(lineCount(result, out long count));
            if (count is < 0 or > 1000) throw new InvalidDataException("Invalid native line count.");
            var lines = new List<OcrLine>((int)count);
            for (long i = 0; i < count; i++)
            {
                Check(lineAt(result, i, out long line));
                Check(content(line, out nint textPointer));
                Check(boundingBox(line, out nint boxPointer));
                if (boxPointer == 0 || Marshal.PtrToStringUTF8(textPointer) is not { Length: > 0 } text) continue;
                var box = Marshal.PtrToStructure<Quad>(boxPointer);
                var scaled = BBoxNormalizer.FromPolygon((box.X1, box.Y1), (box.X2, box.Y2),
                    (box.X3, box.Y3), (box.X4, box.Y4));
                var original = BBoxNormalizer.ToOriginal(scaled, frame.Width, frame.Height, input.Width, input.Height);
                if (!original.IsEmpty) lines.Add(new OcrLine(text, original)
                {
                    NativeGeometry = includeGeometry ? new(box.X1, box.Y1, box.X2, box.Y2, box.X3, box.Y3,
                        box.X4, box.Y4, input.Width, input.Height) : null
                });
            }
            return lines.OrderBy(l => l.BBox.Top).ThenBy(l => l.BBox.Left).ToArray();
        }
        finally
        {
            if (result != 0) releaseResult(result);
            pinned.Free();
        }
    }

    public void Dispose()
    {
        if (library == 0) return;
        if (processOptions != 0) releaseOptions(processOptions);
        if (pipeline != 0) releasePipeline(pipeline);
        if (init != 0) releaseInit(init);
        NativeLibrary.Free(library);
        library = 0;
    }
}
