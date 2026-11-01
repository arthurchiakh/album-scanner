using System.IO;
using System.Windows;
using AlbumScanner.Core;

namespace AlbumScanner.Desktop;
public partial class App : System.Windows.Application
{
    private Mutex? singleInstance;
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var smoke = e.Args.FirstOrDefault(a => a.StartsWith("--smoke="))?[8..];
        singleInstance = new Mutex(true, smoke == null ? "Local\\AlbumScannerDesktop-v1" : "Local\\AlbumScannerDesktop-Smoke-v1", out var first);
        if (!first) { MessageBox.Show("Album Scanner is already open.", "Album Scanner"); Shutdown(); return; }
        var folder = e.Args.FirstOrDefault(a => a.StartsWith("--data="))?[7..]
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AlbumScanner");
        DispatcherUnhandledException += (_, args) =>
        {
            Directory.CreateDirectory(folder); File.AppendAllText(Path.Combine(folder, "errors.log"), $"{DateTimeOffset.Now}: {args.Exception}\n");
            MessageBox.Show(args.Exception.Message + "\nPending scans remain in local storage.", "Album Scanner", MessageBoxButton.OK, MessageBoxImage.Error); args.Handled = true;
        };
        var window = new MainWindow(folder, smoke); MainWindow = window; window.Show();
    }
    protected override void OnExit(ExitEventArgs e) { singleInstance?.Dispose(); base.OnExit(e); }
}
