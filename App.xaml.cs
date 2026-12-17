using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MilkillaDropVJ.Services;
using System.Windows;
using System.Windows.Threading;

namespace MilkillaDropVJ;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    private static Mutex? _singleInstance;

    protected override void OnStartup(StartupEventArgs e)
    {
        _singleInstance = new Mutex(true, @"Local\MilkillaDropVJ.Panel", out var first);
        if (!first)
        {
            MessageBox.Show(
                "Ya hay un panel Milkilla VJ abierto.\nCierra el otro antes de abrir uno nuevo (así no se pisan midi-map.json ni las hojas).",
                "Milkilla VJ",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            Shutdown();
            return;
        }

        // t95: registro (logs\panel.log) de arranque y de cualquier error que no se haya capturado.
        MilkillaLog.Write("inicio del panel");
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            MilkillaLog.Write("CAIDA del panel (hilo de fondo): " + args.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            MilkillaLog.Write("ERROR en tarea de fondo (ignorado): " + args.Exception);
            args.SetObserved();
        };

        DispatcherUnhandledException += (_, args) =>
        {
            MilkillaLog.Write("ERROR no capturado en la interfaz (el panel sigue): " + args.Exception);
            try
            {
                var dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                    "milkilla", "_tmp");
                Directory.CreateDirectory(dir);
                var line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " +
                           args.Exception + Environment.NewLine;
                File.AppendAllText(Path.Combine(dir, "panel-errors.log"), line);
            }
            catch { /* ignore */ }

            args.Handled = true;
            try
            {
                if (MainWindow is MainWindow mw)
                    mw.ReportUnhandledException(args.Exception);
                else
                    MessageBox.Show("Error: " + args.Exception.Message, "Milkilla VJ");
            }
            catch { /* ignore */ }
        };

        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        MilkillaLog.Write("cierre del panel (código " + e.ApplicationExitCode + ")");
        try { _singleInstance?.ReleaseMutex(); } catch { }
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
