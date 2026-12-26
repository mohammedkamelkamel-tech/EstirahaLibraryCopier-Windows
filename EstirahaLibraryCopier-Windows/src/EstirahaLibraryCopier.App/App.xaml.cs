using System.Windows;
using System.Windows.Threading;
using EstirahaLibraryCopier.Core.Storage;

namespace EstirahaLibraryCopier.App;

public partial class App : Application
{
    public static AppHealthGuard HealthGuard { get; } = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        HealthGuard.BeginSession();

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        HealthGuard.EndSessionCleanly();
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        HealthGuard.Log("ERROR", "UI-Unhandled", $"{e.Exception.GetType().Name}: {e.Exception.Message}\n{e.Exception.StackTrace}");
        e.Handled = true;
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var ex = e.ExceptionObject as Exception;
        HealthGuard.Log("ERROR", "Domain-Unhandled", ex?.ToString() ?? "Unknown fatal exception");
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        HealthGuard.Log("ERROR", "Task-Unobserved", e.Exception.Flatten().Message);
        e.SetObserved();
    }
}
