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
    private string? _lastSyncedArticleId;

    public NotePublishView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        IsVisibleChanged += OnIsVisibleChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is MainViewModel oldVm)
        {
            oldVm.RequestFindMarkerInNote -= OnRequestFindMarkerInNote;
            oldVm.RequestSyncNoteBrowserForArticle -= OnRequestSyncNoteBrowserForArticle;
        }

        if (e.NewValue is MainViewModel newVm)
        {
            newVm.RequestFindMarkerInNote += OnRequestFindMarkerInNote;
            newVm.RequestSyncNoteBrowserForArticle += OnRequestSyncNoteBrowserForArticle;
        }
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible && DataContext is MainViewModel vm)
        {
            _ = EnsureBrowserInitializedAndSyncAsync(vm);
        }
    }

    private void OnRequestSyncNoteBrowserForArticle(object? sender, EventArgs e)
    {
        if (IsVisible && DataContext is MainViewModel vm)
        {
            _ = EnsureBrowserInitializedAndSyncAsync(vm);
        }
    }

    private async void OnRequestFindMarkerInNote(object? sender, string markerToken)
    {
        if (string.IsNullOrWhiteSpace(markerToken) || !_initialized || NoteWebView.CoreWebView2 is null)
        {
            return;
        }

        try
        {
            // Use WebView2 standard Find API to search & highlight the marker without relying on
            // ProseMirror/React internals, without moving the editor caret, deleting the marker,
            // or altering the clipboard.
            var find = NoteWebView.CoreWebView2.Find;
            find.Stop();

            var options = NoteWebView.CoreWebView2.Environment.CreateFindOptions();
            options.FindTerm = markerToken;
            options.IsCaseSensitive = true;
            options.ShouldMatchWord = false;
            options.ShouldHighlightAllMatches = true;
            options.SuppressDefaultFindDialog = false;

            await find.StartAsync(options);
        }
        catch (Exception ex)
        {
            if (DataContext is MainViewModel vm)
            {
                vm.StatusMessage = $"イラストはコピー済みです（画面内検索の実行に失敗しました: {ex.Message}）。";
            }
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
            SyncBrowserToCurrentArticle(vm);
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

    private async Task EnsureBrowserInitializedAndSyncAsync(MainViewModel vm)
    {
        if (!_initialized)
        {
            await EnsureBrowserInitializedAsync(vm);
            return;
        }

        SyncBrowserToCurrentArticle(vm);
    }

    private void SyncBrowserToCurrentArticle(MainViewModel vm)
    {
        if (!_initialized || NoteWebView.CoreWebView2 is null)
        {
            return;
        }

        var target = vm.ResolveCurrentArticleNoteTarget();
        var currentUrl = NoteWebView.Source?.ToString();

        if (MainViewModel.ShouldNavigateNoteBrowser(target, currentUrl, _lastSyncedArticleId))
        {
            _lastSyncedArticleId = target.ArticleId;
            NavigateTo(target.Url);
        }
        else
        {
            _lastSyncedArticleId = target.ArticleId;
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

    private async void PrePublishCheck_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (DataContext is not MainViewModel vm) return;

            if (!_initialized || NoteWebView.CoreWebView2 is null)
            {
                const string notReadyMsg = "内蔵ブラウザでnoteの記事編集画面が開かれていないため、本文を確認できませんでした。";
                vm.NoteReflectionLogs.Add($"[{DateTime.Now:HH:mm:ss}] ⚠ [投稿前確認] {notReadyMsg}");
                vm.StatusMessage = notReadyMsg;
                MessageBox.Show(notReadyMsg, "投稿前確認", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var result = await vm.CheckNotePrePublishAsync(NoteWebView.CoreWebView2);
            var icon = !result.BodyRetrieved
                ? MessageBoxImage.Warning
                : result.HasRemainingMarkers
                    ? MessageBoxImage.Warning
                    : MessageBoxImage.Information;

            MessageBox.Show(result.Summary, "投稿前確認", MessageBoxButton.OK, icon);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"投稿前確認でエラーが発生しました:\n{ex.Message}", "投稿前確認", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
