using System.Windows;
using OwTranslator.App.Runtime;
using OwTranslator.App.UI;

namespace OwTranslator.App;

internal sealed class App : Application
{
    internal static int RunMainWindow(bool startMinimized)
    {
        var app = new App
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown
        };

        app.DispatcherUnhandledException += (_, e) =>
        {
            e.Handled = true;
            ReportFailure(e.Exception);
            app.Shutdown(1);
        };
        using var host = new AppRuntimeHost();
        ThemeManager.Initialize(app, host.Config.Theme);

        var mainWindow = new MainWindow(host, startMinimized);
        app.MainWindow = mainWindow;
        int result = app.Run(mainWindow);
        host.Dispose();
        // The STA and native calls retain ownership until they settle, even on timeout.
        _ = host.ShutdownCompletion.GetAwaiter().GetResult();
        return result;
    }

    internal static void ReportFailure(Exception error) =>
        MessageBox.Show($"OW Translator 无法继续运行（{error.GetType().Name}）。请检查配置目录是否可读写，然后重新启动。",
            "OW Translator", MessageBoxButton.OK, MessageBoxImage.Error);
}
