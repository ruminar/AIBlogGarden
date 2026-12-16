using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using AIBlogGarden.Services;

namespace AIBlogGarden;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        base.OnStartup(e);
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        var logPath = WriteCrashLog("DispatcherUnhandledException", e.Exception);
        MessageBox.Show(
            $"予期しないエラーが発生しました:\n{e.Exception.Message}\n\n詳細ログ: {logPath}",
            "AIBlogGarden エラー",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            WriteCrashLog("AppDomainUnhandledException", ex);
        }
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        WriteCrashLog("UnobservedTaskException", e.Exception);
        e.SetObserved();
    }

    private static string WriteCrashLog(string source, Exception ex)
    {
        try
        {
            var paths = new PortablePathService();
            var logFile = Path.Combine(paths.LogsDirectory, "crash.log");
            var sb = new StringBuilder();
            sb.AppendLine($"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}] {source}");
            sb.AppendLine(ex.ToString());
            sb.AppendLine(new string('-', 60));
            File.AppendAllText(logFile, sb.ToString(), Encoding.UTF8);
            return logFile;
        }
        catch
        {
            return "(ログ出力不可)";
        }
    }
}
