using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace MultiBoot.App;

public partial class App : Application
{
    private void App_Startup(object sender, StartupEventArgs e)
    {
        DispatcherUnhandledException += OnUnhandledException;

        // "MultiBoot.exe --about" shows only the About dialog (version / component info), then exits.
        if (e.Args.Any(a => a is "--about" or "/about"))
        {
            new AboutDialog().ShowDialog();
            Shutdown();
            return;
        }
        new MainWindow().Show();
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try
        {
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "multiboot-error.log"),
                $"{DateTime.Now:O}\n{e.Exception}\n");
        }
        catch { /* best effort */ }
        MessageBox.Show(e.Exception.Message, "MultiBoot USB — error", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
