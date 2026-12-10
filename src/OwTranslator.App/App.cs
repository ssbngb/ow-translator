using System.Windows;
using OwTranslator.App.Runtime;
using OwTranslator.App.UI;

namespace OwTranslator.App;

internal sealed class App : Application
{
    internal static int RunMainWindow()
    {
        var app = new App
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown
        };

        var host = new AppRuntimeHost();
        ThemeManager.Initialize(app, host.Config.Theme);

        var mainWindow = new MainWindow(host);
        app.MainWindow = mainWindow;
        return app.Run(mainWindow);
    }
}
