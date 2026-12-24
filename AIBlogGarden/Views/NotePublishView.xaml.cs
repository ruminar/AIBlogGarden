using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AIBlogGarden.Infrastructure;
using AIBlogGarden.Models;
using AIBlogGarden.ViewModels;

namespace AIBlogGarden.Views;

public partial class NotePublishView : UserControl
{
    private bool _initialized;
    private bool _initializing;
    private string? _lastSyncedArticleId;

    // Tracks an automatic draft-page navigation so we can detect when note.com redirects
    // a deleted draft back to https://note.com/notes and recover cleanly to /new.
    private string? _pendingDraftCheckArticleId;
    private string? _pendingDraftCheckUrl;
    private DateTimeOffset _pendingDraftCheckStartedAt;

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
            NoteWebView.CoreWebView2.SourceChanged += (_, _) => HandleBrowserUrlObserved();
            NoteWebView.CoreWebView2.NavigationCompleted += (_, _) => HandleBrowserUrlObserved();

            _initialized = true;
            BrowserErrorText.Visibility = Visibility.Collapsed;
            SyncBrowserToCurrentArticle(vm);
        }
        catch (Exception ex)
        {
            BrowserErrorText.Text = $"内蔵ブラウザ (WebView2) の初期化に失敗しました: {ex.Message}\n右側の折りたたみ内にある手動コピー補助をご利用ください。";
            BrowserErrorText.Visibility = Visibility.Visible;
        }
        finally
        {
            _initializing = false;
        }
    }

    private void HandleBrowserUrlObserved()
    {
        if (DataContext is not MainViewModel currentVm || NoteWebView.Source is null)
        {
            return;
        }

        var actualUrl = NoteWebView.Source.ToString();
        currentVm.NoteBrowserUrl = actualUrl;

        // Detect when opening a saved draft URL caused note.com to redirect to /notes (deleted draft!)
        if (!string.IsNullOrWhiteSpace(_pendingDraftCheckUrl) &&
            !string.IsNullOrWhiteSpace(_pendingDraftCheckArticleId))
        {
            var elapsed = DateTimeOffset.UtcNow - _pendingDraftCheckStartedAt;
            if (elapsed > TimeSpan.FromSeconds(10))
            {
                ClearPendingDraftCheck();
                return;
            }

            if (MainViewModel.IsDeletedDraftRedirectUrl(_pendingDraftCheckUrl, actualUrl))
            {
                var deletedArticleId = _pendingDraftCheckArticleId;
                var deletedUrl = _pendingDraftCheckUrl;
                ClearPendingDraftCheck();

                if (currentVm.HandleDeletedNoteDraftDetected(deletedArticleId, deletedUrl))
                {
                    _lastSyncedArticleId = deletedArticleId;
                    NavigateTo(currentVm.Settings.NoteNewArticleUrl);
                }
            }
        }
    }

    private void ClearPendingDraftCheck()
    {
        _pendingDraftCheckArticleId = null;
        _pendingDraftCheckUrl = null;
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
            if (target.TargetKind == NoteViewTargetKind.DraftPage && !string.IsNullOrWhiteSpace(target.ArticleId))
            {
                _pendingDraftCheckArticleId = target.ArticleId;
                _pendingDraftCheckUrl = target.Url;
                _pendingDraftCheckStartedAt = DateTimeOffset.UtcNow;
            }
            else
            {
                ClearPendingDraftCheck();
            }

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
        ClearPendingDraftCheck();
        if (_initialized && NoteWebView.CanGoBack) NoteWebView.GoBack();
    }

    private void Forward_Click(object sender, RoutedEventArgs e)
    {
        ClearPendingDraftCheck();
        if (_initialized && NoteWebView.CanGoForward) NoteWebView.GoForward();
    }

    private void Reload_Click(object sender, RoutedEventArgs e)
    {
        if (_initialized) NoteWebView.Reload();
    }

    private void OpenNoteNew_Click(object sender, RoutedEventArgs e)
    {
        ClearPendingDraftCheck();
        if (DataContext is MainViewModel vm) NavigateTo(vm.Settings.NoteNewArticleUrl);
    }

    private void OpenNoteDrafts_Click(object sender, RoutedEventArgs e)
    {
        ClearPendingDraftCheck();
        if (DataContext is MainViewModel vm) NavigateTo(vm.Settings.NoteDraftsUrl);
    }

    private void NavigateUrl_Click(object sender, RoutedEventArgs e)
    {
        ClearPendingDraftCheck();
        NavigateTo(UrlTextBox.Text);
    }

    private void UrlTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ClearPendingDraftCheck();
            NavigateTo(UrlTextBox.Text);
        }
    }

    private void NewTagTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainViewModel vm && vm.AddArticleTagCommand.CanExecute(null))
        {
            vm.AddArticleTagCommand.Execute(null);
            e.Handled = true;
        }
    }

    private async void ReflectToNote_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            ClearPendingDraftCheck();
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
