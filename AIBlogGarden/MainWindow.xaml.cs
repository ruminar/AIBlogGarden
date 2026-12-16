using System.ComponentModel;
using System.Windows;
using AIBlogGarden.ViewModels;

namespace AIBlogGarden;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;

    public MainWindow()
    {
        InitializeComponent();
        _viewModel = new MainViewModel();
        DataContext = _viewModel;
        Closing += OnWindowClosing;
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        try
        {
            _viewModel.SaveCurrentArticle(showStatus: false);
        }
        catch
        {
            // Ignore save errors on exit
        }
    }
}
