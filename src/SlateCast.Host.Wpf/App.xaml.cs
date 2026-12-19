using System.IO;
using System.Windows;
using System.Windows.Threading;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;

namespace SlateCast.Host.Wpf;

public partial class App : Application
{
    private static readonly string CrashLogPath = Path.Combine(AppContext.BaseDirectory, "slatecast-crash.log");

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        base.OnStartup(e);
    }

    private static void WriteCrashLog(string source, Exception? ex)
    {
        try
        {
            var entry = $"[{DateTimeOffset.Now:O}] [{source}]\n{ex}\n{new string('-', 60)}\n";
            File.AppendAllText(CrashLogPath, entry);
        }
        catch
        {
            // never crash while writing crash log
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        WriteCrashLog("DispatcherUnhandledException", e.Exception);
        MessageBox.Show(
            $"SlateCast encountered an unexpected error:\n\n{e.Exception.Message}\n\nDetails written to:\n{CrashLogPath}",
            "SlateCast Error",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var ex = e.ExceptionObject as Exception;
        WriteCrashLog("AppDomain.UnhandledException", ex);
        MessageBox.Show(
            $"SlateCast fatal error:\n\n{ex?.Message ?? e.ExceptionObject}\n\nDetails written to:\n{CrashLogPath}",
            "SlateCast Fatal Error",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        e.SetObserved();

        var innerList = e.Exception.Flatten().InnerExceptions;
        var allBenignTeardown = innerList.Count > 0 && innerList.All(ex =>
            ex is OperationCanceledException ||
            ex is System.Net.Sockets.SocketException sock && sock.SocketErrorCode == System.Net.Sockets.SocketError.OperationAborted);

        if (!allBenignTeardown)
        {
            WriteCrashLog("TaskScheduler.UnobservedTaskException", e.Exception);
        }
    }
}
