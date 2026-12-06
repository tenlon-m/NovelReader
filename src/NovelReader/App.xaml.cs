using System.Windows;
using System.Windows.Threading;
using NovelReader.Models;
using NovelReader.Services;
using NovelReader.Services.Source;

namespace NovelReader;

public partial class App : Application
{
    public static AppSettings Settings { get; private set; } = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        AppPaths.EnsureCreated();
        Settings = SettingsStore.Load();
        BookSourceStore.Current.Load();
        ThemeManager.Apply(Settings.Theme);

        DispatcherUnhandledException += OnUnhandled;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex) LogCrash(ex);
        };

        var window = new Views.MainWindow();
        MainWindow = window;
        window.Show();

        // 命令行：直接打开书籍文件
        if (e.Args.Length > 0 && File.Exists(e.Args[0]))
        {
            window.OpenLocalFile(e.Args[0]);
        }
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogCrash(e.Exception);
        MessageBox.Show("程序遇到一个问题：\n\n" + e.Exception.Message + "\n\n已记录到日志，程序会尝试继续运行。",
            "墨阅", MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }

    private static void LogCrash(Exception ex)
    {
        try
        {
            File.AppendAllText(Path.Combine(AppPaths.DataRoot, "error.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\r\n\r\n");
        }
        catch { /* ignore */ }
    }

    public static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.LogsDir);
            File.AppendAllText(Path.Combine(AppPaths.LogsDir, "error.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}\r\n");
        }
        catch { /* ignore */ }
    }
}
