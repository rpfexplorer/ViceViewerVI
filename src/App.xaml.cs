using System.Runtime.InteropServices;
using System.Windows;

namespace ViceViewerVI;

public partial class App : Application
{
    [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // every window (main, Properties, extract, viewers) shows the app icon in its title bar
        var icon = System.Windows.Media.Imaging.BitmapFrame.Create(new Uri("pack://application:,,,/app.ico"));
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) => { if (s is Window w && w.Icon == null) w.Icon = icon; }));
        // an error in the UI is logged and shown instead of closing the app; one on another thread, which does close it,
        // is logged first
        static void Log(object e) { try { File.AppendAllText(Path.Combine(Settings.Folder, "errors.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {e}\n\n"); } catch { } }
        AppDomain.CurrentDomain.UnhandledException += (_, x) => Log(x.ExceptionObject);
        DispatcherUnhandledException += (_, x) =>
        {
            Log(x.Exception);
            MessageBox.Show(x.Exception.Message, "Vice Viewer VI", MessageBoxButton.OK, MessageBoxImage.Error);
            x.Handled = true;
        };
        if (e.Args.Length > 0 && e.Args[0].StartsWith("--"))
        {
            AttachConsole(-1);   // print into the console we were started from (stdout redirection works without it)
            int rc;
            try { rc = Task.Run(() => Cli.Run(e.Args)).GetAwaiter().GetResult(); }   // off the UI thread: no dispatcher context
            catch (Exception ex) { Console.Error.WriteLine("error: " + ex.Message); rc = 2; }
            Console.Out.Flush();
            Shutdown(rc);
            return;
        }
        // ViceViewerVI.exe <game folder>: open that folder straight away, without the start screen
        new MainWindow(e.Args.Length > 0 ? e.Args[0] : null).Show();
    }
}
