using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using AIBlogGarden.Services;
using AIBlogGarden.Update;

namespace AIBlogGarden;

public partial class App : Application
{
    internal static UpdateLayout? Installation { get; private set; }
    internal static UpdateProfile? ReleaseProfile { get; private set; }
    internal static bool IsProbe { get; private set; }
    internal static bool ExitForUpdate { get; set; }
    internal static string Version { get; } = UpdatePackage.CurrentVersion(typeof(App).Assembly);
    internal static string PortableRootDirectory => Installation?.Root ?? AppContext.BaseDirectory;

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        base.OnStartup(e);

        try
        {
            if (e.Args is [var mode, var root] && mode is "--portable" or "--probe")
            {
                IsProbe = mode == "--probe";
                Installation = new UpdateLayout(root);
                if (!UpdateLayout.PathEquals(AppContext.BaseDirectory, Installation.VersionDirectory(Version)) ||
                    !UpdateLayout.PathEquals(Environment.ProcessPath!, Installation.ApplicationPath(Version)))
                {
                    throw new InvalidDataException("ポータブル版の配置場所を検証できませんでした。展開先直下の AIBlogGarden.exe から起動してください。");
                }

                UpdateLayout.RequireDirectory(Installation.Root);
                if (UpdateLayout.Exists(Installation.Data))
                {
                    UpdateLayout.RequireDirectory(Installation.Data);
                }
                else if (!IsProbe)
                {
                    UpdateLayout.EnsureDirectory(Installation.Data);
                }

                ReleaseProfile = UpdateProfile.Load(typeof(App).Assembly);
            }
            else if (e.Args.Length != 0)
            {
                throw new InvalidDataException("起動引数が不正です。");
            }
            else if (Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)) is { } parent &&
                     string.Equals(Path.GetFileName(parent), "versions", StringComparison.OrdinalIgnoreCase) &&
                     string.Equals(Path.GetFileName(Path.GetDirectoryName(parent)), "app", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("このフォルダ内の実行ファイルは直接起動できません。展開先トップフォルダの AIBlogGarden.exe から起動してください。");
            }
            else
            {
                ReleaseProfile = UpdateProfile.Load(typeof(App).Assembly);
            }

            var window = new MainWindow();
            MainWindow = window;
            window.Title += ReleaseProfile?.Test == true
                ? $"（更新試験用 {Version}）"
                : $" {Version}";

            if (IsProbe)
            {
                window.ShowInTaskbar = false;
                window.ShowActivated = false;
                window.Opacity = 0;
            }

            window.Show();

            if (IsProbe)
            {
                Dispatcher.BeginInvoke(() => Shutdown(window.ProbeSucceeded ? 0 : 1), DispatcherPriority.ApplicationIdle);
            }
        }
        catch (Exception error) when (IsStartupError(error))
        {
            if (!IsProbe)
            {
                WriteCrashLog("StartupError", error);
                MessageBox.Show(error.Message, "AIBlogGarden を起動できませんでした", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        base.OnExit(e);
        if (ExitForUpdate)
        {
            e.ApplicationExitCode = UpdateLayout.ApplyExitCode;
        }
    }

    internal static bool IsStartupError(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or JsonException or InvalidOperationException;

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        if (IsProbe)
        {
            e.Handled = true;
            Current.Shutdown(1);
            return;
        }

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
        if (!IsProbe && e.ExceptionObject is Exception ex)
        {
            WriteCrashLog("AppDomainUnhandledException", ex);
        }
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        if (!IsProbe)
        {
            WriteCrashLog("UnobservedTaskException", e.Exception);
        }
        e.SetObserved();
    }

    private static string WriteCrashLog(string source, Exception ex)
    {
        try
        {
            var paths = new PortablePathService(PortableRootDirectory, readOnly: false);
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
