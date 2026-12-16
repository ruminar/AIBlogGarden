using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AIBlogGarden.Infrastructure;
using AIBlogGarden.ViewModels;

namespace AIBlogGarden.Views;

public partial class NotePublishView : UserControl
{
    private bool _initialized;
    private bool _initializing;

    public NotePublishView()
    {
        InitializeComponent();
        IsVisibleChanged += OnIsVisibleChanged;
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible && DataContext is MainViewModel vm)
        {
            _ = EnsureBrowserInitializedAsync(vm);
        }
    }

    private async Task EnsureBrowserInitializedAsync(MainViewModel vm)
    {
        if (_initialized || _initializing) return;
        _initializing = true;

        try
        {
            var env = await WebView2EnvironmentProvider.GetOrCreateAsync(vm.Paths.WebView2UserDataDirectory);
            await NoteWebView.EnsureCoreWebView2Async(env);
            NoteWebView.CoreWebView2.NavigationCompleted += (_, _) =>
            {
                if (DataContext is MainViewModel currentVm && NoteWebView.Source is not null)
                {
                    currentVm.NoteBrowserUrl = NoteWebView.Source.ToString();
                }
            };

            _initialized = true;
            BrowserErrorText.Visibility = Visibility.Collapsed;
            NavigateTo(vm.Settings.NoteNewArticleUrl);
        }
        catch (Exception ex)
        {
            BrowserErrorText.Text = $"内蔵ブラウザ (WebView2) の初期化に失敗しました: {ex.Message}\n右側の手動コピー補助をご利用ください。";
            BrowserErrorText.Visibility = Visibility.Visible;
        }
        finally
        {
            _initializing = false;
        }
    }

    private void NavigateTo(string url)
    {
        try
        {
            if (!_initialized || NoteWebView.CoreWebView2 is null || string.IsNullOrWhiteSpace(url)) return;
            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                url = "https://" + url;
            }
            NoteWebView.CoreWebView2.Navigate(url);
        }
        catch (Exception ex)
        {
            if (DataContext is MainViewModel vm)
            {
                vm.StatusMessage = $"URLの読み込みに失敗しました: {ex.Message}";
            }
        }
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (_initialized && NoteWebView.CanGoBack) NoteWebView.GoBack();
    }

    private void Forward_Click(object sender, RoutedEventArgs e)
    {
        if (_initialized && NoteWebView.CanGoForward) NoteWebView.GoForward();
    }

    private void Reload_Click(object sender, RoutedEventArgs e)
    {
        if (_initialized) NoteWebView.Reload();
    }

    private void OpenNoteNew_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm) NavigateTo(vm.Settings.NoteNewArticleUrl);
    }

    private void OpenNoteDrafts_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm) NavigateTo(vm.Settings.NoteDraftsUrl);
    }

    private void NavigateUrl_Click(object sender, RoutedEventArgs e) => NavigateTo(UrlTextBox.Text);

    private void UrlTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            NavigateTo(UrlTextBox.Text);
        }
    }

    private async void ReflectToNote_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (DataContext is not MainViewModel vm) return;
            await EnsureBrowserInitializedAsync(vm);
            if (!_initialized || NoteWebView.CoreWebView2 is null) return;
            await vm.ReflectToNoteAsync(NoteWebView.CoreWebView2);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"note反映処理でエラーが発生しました:\n{ex.Message}", "note反映エラー", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
