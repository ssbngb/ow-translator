using System.Windows;
using System.Windows.Interop;

namespace OwTranslator.App.UI;

public partial class PrivacyNoticeWindow : Window
{
    public bool ShouldLaunchCalibration { get; private set; }

    public PrivacyNoticeWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            Win32WindowStyles.ApplyTitleBarTheme(new WindowInteropHelper(this).Handle, ThemeManager.CurrentTheme == Core.Models.AppTheme.Dark);
        };
    }

    private void CalibrateNowButton_Click(object sender, RoutedEventArgs e)
    {
        ShouldLaunchCalibration = true;
        DialogResult = true;
        Close();
    }

    private void EnterMainButton_Click(object sender, RoutedEventArgs e)
    {
        ShouldLaunchCalibration = false;
        DialogResult = true;
        Close();
    }
}
