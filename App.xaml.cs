using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using Velopack;

namespace PulsePlayer;

public partial class App : Application
{
    public App()
    {
        // Handle Velopack install/update/uninstall hooks before normal app startup.
        VelopackApp.Build().Run();

        DispatcherUnhandledException += (_, e) =>
        {
            Report(e.Exception);
            e.Handled = true;
            if (MainWindow == null || !MainWindow.IsVisible) Shutdown(); // failed while starting
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Report(e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => e.SetObserved();
    }

    static void Report(Exception? ex)
    {
        string path = "";
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PulsePlayer");
            Directory.CreateDirectory(dir);
            path = Path.Combine(dir, "crash.log");
            File.AppendAllText(path, $"{DateTime.Now}\n{ex}\n\n");
        }
        catch { }
        MessageBox.Show("PulsePlayer ran into a problem:\n\n" + ex?.Message + (path.Length > 0 ? "\n\nDetails saved to:\n" + path : ""), "PulsePlayer");
    }
}
