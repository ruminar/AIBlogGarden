using System.IO;
using System.Windows;
using System.Windows.Controls;
using AIBlogGarden.Infrastructure;
using AIBlogGarden.Models;
using AIBlogGarden.ViewModels;
using Microsoft.Web.WebView2.Core;

namespace AIBlogGarden.Views;

public partial class PreviewView : UserControl
{
    private const string PreviewVirtualHost = "aibloggarden.preview";

    private bool _webViewInitialized;
    private bool _initializing;
    private PreviewNavigationTarget? _pendingTarget;

    public PreviewView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        IsVisibleChanged += OnIsVisibleChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is MainViewModel oldVm)
        {
            oldVm.PreviewTargetUpdated -= OnPreviewTargetUpdated;
        }

        if (e.NewValue is MainViewModel newVm)
        {
            newVm.PreviewTargetUpdated += OnPreviewTargetUpdated;
            _pendingTarget = newVm.CurrentPreviewTarget;
            if (IsVisible)
            {
                _ = EnsureInitializedAndRenderAsync(newVm);
            }
        }
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible && DataContext is MainViewModel vm)
        {
            if (vm.CurrentPreviewTarget is null)
            {
                vm.RefreshPreview();
            }
            else
            {
                _pendingTarget = vm.CurrentPreviewTarget;
                _ = EnsureInitializedAndRenderAsync(vm);
            }
        }
    }

    private void OnPreviewTargetUpdated(object? sender, PreviewNavigationTarget target)
    {
        _pendingTarget = target;
        if (_webViewInitialized && PreviewWebView.CoreWebView2 is not null)
        {
            NavigateToTargetSafely(target);
        }
        else if (IsVisible && DataContext is MainViewModel vm)
        {
            _ = EnsureInitializedAndRenderAsync(vm);
        }
    }

    private async Task EnsureInitializedAndRenderAsync(MainViewModel vm)
    {
        if (_webViewInitialized && PreviewWebView.CoreWebView2 is not null)
        {
            var target = _pendingTarget ?? vm.CurrentPreviewTarget;
            if (target is not null)
            {
                NavigateToTargetSafely(target);
            }
            return;
        }

        if (_initializing) return;
        _initializing = true;

        try
        {
            var env = await WebView2EnvironmentProvider.GetOrCreateAsync(vm.Paths.WebView2UserDataDirectory);
            await PreviewWebView.EnsureCoreWebView2Async(env);

            if (PreviewWebView.CoreWebView2 is null)
            {
                ShowFallback("WebView2 コントロールの初期化が完了しませんでした。");
                return;
            }

            PreviewWebView.CoreWebView2.ProcessFailed += (_, args) =>
            {
                Dispatcher.Invoke(() =>
                {
                    FallbackNotice.Text = $"プレビュー表示プロセスが一時停止しました ({args.ProcessFailedKind})。「🔄 プレビュー更新」を押して再読み込みしてください。";
                    FallbackNotice.Visibility = Visibility.Visible;
                });
            };

            _webViewInitialized = true;
            FallbackNotice.Visibility = Visibility.Collapsed;

            var target = _pendingTarget ?? vm.CurrentPreviewTarget;
            if (target is not null)
            {
                NavigateToTargetSafely(target);
            }
        }
        catch (Exception ex)
        {
            ShowFallback($"WebView2 プレビューの初期化に失敗しました: {ex.Message}\n「記事フォルダを開く」から preview.html をブラウザで直接開けます。");
        }
        finally
        {
            _initializing = false;
        }
    }

    private void NavigateToTargetSafely(PreviewNavigationTarget target)
    {
        try
        {
            if (PreviewWebView.CoreWebView2 is null)
            {
                return;
            }

            if (!Directory.Exists(target.ArticleDirectory) || !File.Exists(target.PreviewHtmlPath))
            {
                ShowFallback("プレビューファイル (preview.html) が見つかりませんでした。「🔄 プレビュー更新」を押してください。");
                return;
            }

            FallbackNotice.Visibility = Visibility.Collapsed;

            // Map the article folder to a local virtual host so arbitrarily large/many images load
            // directly from disk with zero 2MB NavigateToString limit and clean Unicode path support.
            PreviewWebView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                PreviewVirtualHost,
                target.ArticleDirectory,
                CoreWebView2HostResourceAccessKind.Allow);

            var fileName = Uri.EscapeDataString(Path.GetFileName(target.PreviewHtmlPath));
            var url = $"https://{PreviewVirtualHost}/{fileName}?v={target.VersionTicks}";
            PreviewWebView.CoreWebView2.Navigate(url);
        }
        catch (Exception ex)
        {
            // Fallback to direct file:// URI if virtual host mapping fails
            try
            {
                var fileUri = new Uri(target.PreviewHtmlPath, UriKind.Absolute).AbsoluteUri;
                PreviewWebView.CoreWebView2?.Navigate(fileUri);
            }
            catch
            {
                ShowFallback($"プレビューの表示中にエラーが発生しました: {ex.Message}\n「記事フォルダを開く」から preview.html を外部ブラウザで開けます。");
            }
        }
    }

    private void ShowFallback(string message)
    {
        FallbackNotice.Text = message;
        FallbackNotice.Visibility = Visibility.Visible;
    }
}
