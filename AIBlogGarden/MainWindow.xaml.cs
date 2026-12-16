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
        _viewModel = new MainViewModel(paths, readOnlyProbe: App.IsProbe);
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
        if (!App.IsProbe && _viewModel.Settings.CheckUpdatesOnStartup)
        {
            _ = CheckForAppUpdateAsync(automatic: true);
        }
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (App.IsProbe)
        {
            _windowLifetime.Cancel();
            return;
        }

        try
        {
            _viewModel.SaveCurrentArticle(showStatus: false);
            _viewModel.Repository.SaveSettings(_viewModel.Settings);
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
