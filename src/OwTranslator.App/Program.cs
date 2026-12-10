namespace OwTranslator.App;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Contains("--oneocr-worker", StringComparer.Ordinal))
        {
            if (args.Length == 1) return 0;
            return OwTranslator.Ocr.OneOcr.OneOcrWorkerHost.RunAsync(args).GetAwaiter().GetResult();
        }

        using var instance = new Runtime.SingleInstanceGuard();
        if (!instance.IsFirstInstance) return 0;
        return App.RunMainWindow();
    }
}
