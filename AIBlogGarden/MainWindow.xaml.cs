using System.ComponentModel;
using System.Windows;
using AIBlogGarden.Services;
using AIBlogGarden.ViewModels;

namespace AIBlogGarden;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly CancellationTokenSource _windowLifetime = new();

    internal bool ProbeSucceeded { get; private set; }

    public MainWindow()
    {
        InitializeComponent();
        var paths = new PortablePathService(App.PortableRootDirectory, readOnly: App.IsProbe);
        _viewModel = new MainViewModel(
            paths,
            readOnlyProbe: App.IsProbe,
            autoPublishWebViewProvider: () => AutoPublishWebView);
        _viewModel.CheckForUpdatesHandlerAsync = () => CheckForAppUpdateAsync(automatic: false);
        DataContext = _viewModel;

        if (App.IsProbe)
        {
            IsEnabled = false;
            ProbeSucceeded = true;
        }

        Loaded += OnWindowLoaded;
        Closing += OnWindowClosing;
    }

    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (!App.IsProbe)
        {
            _viewModel.StartPublishingAutomation();
            if (_viewModel.Settings.CheckUpdatesOnStartup)
            {
                _ = CheckForAppUpdateAsync(automatic: true);
            }
        }
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (App.IsProbe)
        {
            _windowLifetime.Cancel();
            return;
        }

        if (_viewModel.IsAutoPublishOrScheduleRunning && !App.ExitForUpdate)
        {
            var res = MessageBox.Show(
                this,
                "現在 note.com への自動投稿を実行中です。今アプリを終了すると投稿結果が不明になり、次回起動時に確認ロックがかかります。\n本当に終了しますか？",
                "自動投稿の実行中",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (res != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
        }

        try
        {
            _viewModel.SaveCurrentArticle(showStatus: false);
            _viewModel.Repository.SaveSettings(_viewModel.Settings);
            _viewModel.DisposePublishingAutomation();
        }
        catch
        {
            if (App.ExitForUpdate)
            {
                e.Cancel = true;
                return;
            }
        }

        _windowLifetime.Cancel();
    }
}
