using System.Windows;
using System.Windows.Threading;

namespace EstirahaLibraryCopier.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(
            $"حدث خطأ غير متوقع:\n{e.Exception.Message}",
            "EstirahaLibraryCopier-Windows",
            MessageBoxButton.OK,
            MessageBoxImage.Error,
            MessageBoxResult.OK,
            MessageBoxOptions.RtlReading | MessageBoxOptions.RightAlign);

        e.Handled = true;
    }
}
