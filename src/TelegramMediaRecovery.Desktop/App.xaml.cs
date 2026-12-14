using System.Windows;
using System.Windows.Threading;
using TelegramMediaRecovery.Core.Browsing;
using TelegramMediaRecovery.Core.Localization;
using TelegramMediaRecovery.Desktop.ViewModels;

namespace TelegramMediaRecovery.Desktop;

/// <summary>
/// Application entry point.
/// </summary>
public partial class App : Application
{
    /// <inheritdoc />
    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        _ = Task.Run(RecoverySession.CleanupAbandonedPreviews);
        base.OnStartup(e);
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        var text = (Current.MainWindow?.DataContext as MainViewModel)?.Text ?? UiText.English;
        MessageBox.Show(
            text.Describe(e.Exception),
            text["AppTitle"],
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }
}
