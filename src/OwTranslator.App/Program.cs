namespace OwTranslator.App;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Contains("--oneocr-worker", StringComparer.Ordinal))
        {
            if (args is ["--oneocr-worker"] or ["--oneocr-worker", "--self-test"])
                return CheckWorkerDependencies().GetAwaiter().GetResult();
            return OwTranslator.Ocr.OneOcr.OneOcrWorkerHost.RunAsync(args).GetAwaiter().GetResult();
        }
        if (args.Contains("--rapidocr-worker", StringComparer.Ordinal))
        {
            if (args is ["--rapidocr-worker"] or ["--rapidocr-worker", "--self-test"])
                return CheckRapidWorkerDependencies().GetAwaiter().GetResult();
            return OwTranslator.Ocr.RapidOcr.RapidOcrWorkerHost.RunAsync(args).GetAwaiter().GetResult();
        }

        try
        {
            using var instance = new Runtime.SingleInstanceGuard();
            if (!instance.IsFirstInstance) return 0;
            return App.RunMainWindow(args.Contains("--minimized", StringComparer.Ordinal));
        }
        catch (Exception error)
        {
            App.ReportFailure(error);
            return 1;
        }
    }

    private static async Task<int> CheckWorkerDependencies()
    {
        using var buffer = new System.IO.MemoryStream();
        OwTranslator.Core.Models.CaptureFrame frame = new(1, 1, 4, [0, 0, 0, 255], 0, 0, 0);
        await OwTranslator.Ocr.OneOcr.OneOcrPipeProtocol.WriteRequestAsync(buffer, 1, frame, 1, default);
        buffer.Position = 0;
        var decoded = await OwTranslator.Ocr.OneOcr.OneOcrPipeProtocol.ReadRequestAsync(buffer, default);
        return decoded.Id == 1 && decoded.Frame.Width == 1 ? 0 : 1;
    }

    private static async Task<int> CheckRapidWorkerDependencies()
    {
        using var buffer = new System.IO.MemoryStream();
        OwTranslator.Core.Models.CaptureFrame frame = new(1, 1, 4, [0, 0, 0, 255], 123, 2, 1);
        await OwTranslator.Ocr.RapidOcr.RapidOcrPipeProtocol.WriteRequestAsync(buffer, 1, frame, 1.5f, default);
        buffer.Position = 0;
        var decoded = await OwTranslator.Ocr.RapidOcr.RapidOcrPipeProtocol.ReadRequestAsync(buffer, default);
        return decoded.Id == 1 && decoded.Frame.CapturedAtMs == 123 && decoded.Frame.CaptureGeneration == 2 ? 0 : 1;
    }
}
