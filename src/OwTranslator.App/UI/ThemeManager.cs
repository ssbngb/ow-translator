using System.Windows;
using System.Windows.Interop;
using OwTranslator.Core.Models;

namespace OwTranslator.App.UI;

internal static class ThemeManager
{
    private static readonly Uri DarkColorsUri = new("pack://application:,,,/OwTranslator.App;component/Themes/DarkColors.xaml", UriKind.Absolute);
    private static readonly Uri LightColorsUri = new("pack://application:,,,/OwTranslator.App;component/Themes/LightColors.xaml", UriKind.Absolute);
    private static ResourceDictionary? activeColors;
    private static AppTheme currentTheme = AppTheme.Dark;

    public static AppTheme CurrentTheme => currentTheme;

    public static void Initialize(Application app, AppTheme initialTheme)
    {
        currentTheme = initialTheme;
        activeColors = new ResourceDictionary { Source = initialTheme == AppTheme.Light ? LightColorsUri : DarkColorsUri };
        app.Resources.MergedDictionaries.Add(activeColors);
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/OwTranslator.App;component/Themes/DarkTheme.xaml", UriKind.Absolute)
        });
    }

    public static void Apply(AppTheme theme)
    {
        currentTheme = theme;
        var app = Application.Current;
        if (app == null) return;

        var nextColors = new ResourceDictionary { Source = theme == AppTheme.Light ? LightColorsUri : DarkColorsUri };
        if (activeColors != null)
        {
            int idx = app.Resources.MergedDictionaries.IndexOf(activeColors);
            if (idx >= 0) app.Resources.MergedDictionaries[idx] = nextColors;
            else app.Resources.MergedDictionaries.Insert(0, nextColors);
        }
        else
        {
            app.Resources.MergedDictionaries.Insert(0, nextColors);
        }
        activeColors = nextColors;

        bool isDark = theme == AppTheme.Dark;
        foreach (Window win in app.Windows)
        {
            nint hwnd = new WindowInteropHelper(win).Handle;
            if (hwnd != 0) Win32WindowStyles.ApplyTitleBarTheme(hwnd, isDark);
        }
    }
}
