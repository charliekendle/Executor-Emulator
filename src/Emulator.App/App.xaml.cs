using System.Windows;
using System.Windows.Threading;

namespace Emulator.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // A script bug must not take the window down silently. Anything that reaches here
        // is an emulator defect rather than a script error - script errors are reported
        // through the console - so show it rather than swallowing it.
        DispatcherUnhandledException += OnUnhandledException;
    }

    /// <summary>Where unhandled exceptions are written, alongside the emulator database.</summary>
    public static string CrashLogPath { get; } = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ExecutorEmulator",
        "crash.log");

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Write before showing the dialog: a crash during startup leaves no other trace,
        // and the dialog cannot be copied out of.
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(CrashLogPath)!);
            System.IO.File.AppendAllText(
                CrashLogPath,
                $"{DateTime.Now:o}\n{e.Exception}\n\n");
        }
        catch (System.IO.IOException)
        {
            // Logging must never be the thing that fails here.
        }

        MessageBox.Show(
            $"{e.Exception.GetType().Name}: {e.Exception.Message}\n\n{e.Exception.StackTrace}",
            "Unexpected error in the emulator",
            MessageBoxButton.OK,
            MessageBoxImage.Error);

        e.Handled = true;
    }
}
