using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using AIBlogGarden.Infrastructure;
using AIBlogGarden.Models;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace AIBlogGarden.Services;

/// <summary>
/// Dedicated WebView2 implementation of INoteBrowserAutomation sharing the portable data/webview2/
/// environment (login cookies) without disturbing the user's semi-automatic NotePublishView tab.
/// Uses standard DOM interactions and WebView2 CDP (Page.setInterceptFileChooserDialog /
/// DOM.setFileInputFiles / Input.dispatchKeyEvent) for reliable non-interactive uploads and edits.
/// </summary>
public sealed class WebView2NoteBrowserAutomation : INoteBrowserAutomation, IDisposable
{
    private readonly PortablePathService _paths;
    private readonly Func<WebView2?>? _externalWebViewProvider;
    private Window? _offscreenWindow;
    private WebView2? _ownedWebView;
    private bool _initialized;
    private bool _disposed;

    public WebView2NoteBrowserAutomation(PortablePathService paths, Func<WebView2?>? webViewProvider = null)
    {
        _paths = paths;
        _externalWebViewProvider = webViewProvider;
    }

    private async Task<CoreWebView2> EnsureCoreAsync(CancellationToken ct)
    {
        var dispatcher = Application.Current?.Dispatcher
            ?? throw new InvalidOperationException("UIディスパッチャが利用できません。");

        return await dispatcher.InvokeAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);

            var wv = _externalWebViewProvider?.Invoke();
            if (wv is null)
            {
                if (_ownedWebView is null)
                {
                    _ownedWebView = new WebView2
                    {
                        Width = 1280,
                        Height = 860,
                        Visibility = Visibility.Visible
                    };
                    _offscreenWindow = new Window
                    {
                        Title = "AIBlogGarden AutoPublish Host",
                        Width = 1280,
                        Height = 860,
                        WindowStyle = WindowStyle.None,
                        ResizeMode = ResizeMode.NoResize,
                        ShowInTaskbar = false,
                        ShowActivated = false,
                        WindowStartupLocation = WindowStartupLocation.Manual,
                        Left = -32000,
                        Top = -32000,
                        Content = _ownedWebView
                    };
                    _offscreenWindow.Show();
                }

                wv = _ownedWebView;
            }

            if (!_initialized || wv.CoreWebView2 is null)
            {
                var env = await WebView2EnvironmentProvider.GetOrCreateAsync(_paths.WebView2UserDataDirectory);
                await wv.EnsureCoreWebView2Async(env);
                _initialized = true;
            }

            return wv.CoreWebView2!;
        }).Task.Unwrap();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        var dispatcher = Application.Current?.Dispatcher;
        void CloseHost()
        {
            try { _ownedWebView?.Dispose(); } catch { }
            try { _offscreenWindow?.Close(); } catch { }
            _ownedWebView = null;
            _offscreenWindow = null;
        }

        if (dispatcher is null || dispatcher.CheckAccess())
        {
            CloseHost();
        }
        else
        {
            try { dispatcher.Invoke(CloseHost); } catch { }
        }
    }

    private Task<T> OnUiAsync<T>(Func<CoreWebView2, Task<T>> action, CancellationToken ct) =>
        EnsureCoreAsync(ct).ContinueWith(t =>
        {
            var core = t.Result;
            var dispatcher = Application.Current!.Dispatcher;
            return dispatcher.InvokeAsync(() => action(core)).Task.Unwrap();
        }, ct, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default).Unwrap();

    private async Task NavigateAndWaitAsync(CoreWebView2 core, string url, int timeoutMs, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(object? s, CoreWebView2NavigationCompletedEventArgs e)
        {
            tcs.TrySetResult(e.IsSuccess);
        }

        core.NavigationCompleted += Handler;
        try
        {
            core.Navigate(url);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeoutMs);
            using var reg = timeoutCts.Token.Register(() => tcs.TrySetCanceled(timeoutCts.Token));
            await tcs.Task;
        }
        finally
        {
            core.NavigationCompleted -= Handler;
        }
    }

    public Task<NoteAccountInfo> GetCurrentAccountAsync(string noteBaseUrl, CancellationToken ct = default)
    {
        return OnUiAsync(async core =>
        {
            // Must be on exact origin https://note.com (NOT editor.note.com) so same-origin
            // fetch('/api/v2/current_user', { credentials: 'include' }) succeeds without CORS issues.
            var currentUrl = core.Source ?? string.Empty;
            bool isNoteMainOrigin = Uri.TryCreate(currentUrl, UriKind.Absolute, out var uri) &&
                                    string.Equals(uri.Host, "note.com", StringComparison.OrdinalIgnoreCase);

            if (!isNoteMainOrigin)
            {
                var target = string.IsNullOrWhiteSpace(noteBaseUrl) ? "https://note.com/notes" : noteBaseUrl;
                await NavigateAndWaitAsync(core, target, 25000, ct);
                await Task.Delay(800, ct);
            }

            await core.ExecuteScriptAsync("""
(() => {
  window.__aiblog_acct = null;
  (async () => {
    const url = location.href || '';
    if (url.includes('/login')) {
      window.__aiblog_acct = JSON.stringify({ isLoggedIn: false, accountId: '', displayName: '', profileUrl: '' });
      return;
    }

    const endpoints = ['/api/v2/current_user', '/api/v1/current_user'];
    for (const ep of endpoints) {
      try {
        const resp = await fetch(ep, { credentials: 'include' });
        if (!resp.ok) continue;
        const json = await resp.json();
        const d = json && (json.data || json);
        const id = d && (d.urlname || d.id) ? String(d.urlname || d.id) : '';
        const name = d && (d.nickname || d.name || id) ? String(d.nickname || d.name || id) : '';
        if (id) {
          window.__aiblog_acct = JSON.stringify({
            isLoggedIn: true,
            accountId: id,
            displayName: name,
            profileUrl: 'https://note.com/' + id
          });
          return;
        }
      } catch (e) {}
    }

    window.__aiblog_acct = JSON.stringify({ isLoggedIn: false, accountId: '', displayName: '', profileUrl: '' });
  })();
})()
""");

            for (int i = 0; i < 40; i++)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(250, ct);
                var poll = await core.ExecuteScriptAsync("window.__aiblog_acct");
                if (!string.IsNullOrWhiteSpace(poll) && poll != "null")
                {
                    var dto = ParseScriptJson<NoteAccountInfo>(poll);
                    if (dto is not null)
                    {
                        return dto;
                    }
                    break;
                }
            }

            return new NoteAccountInfo { IsLoggedIn = false };
        }, ct);
    }

    public Task<string> NavigateToNewEditorAsync(string newArticleUrl, CancellationToken ct = default)
    {
        return OnUiAsync(async core =>
        {
            // note.com/notes/new redirects through editor.note.com/new -> editor.note.com/notes/<key>/edit/
            core.Navigate(string.IsNullOrWhiteSpace(newArticleUrl) ? "https://note.com/notes/new" : newArticleUrl);

            for (int i = 0; i < 100; i++)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(300, ct);
                var checkJson = await core.ExecuteScriptAsync("""
(() => {
  const url = location.href || '';
  if (url.includes('/login')) return JSON.stringify({ state: 'login', url });
  const titleEl = document.querySelector('textarea[placeholder*="タイトル"], textarea[placeholder*="記事タイトル"], textarea[data-testid*="title"]');
  const pmEl = document.querySelector('.ProseMirror[contenteditable="true"], [contenteditable="true"].ProseMirror');
  if (titleEl && pmEl) return JSON.stringify({ state: 'ready', url });
  return JSON.stringify({ state: 'loading', url });
})()
""");
                var dto = ParseScriptJson<EditorReadyDto>(checkJson);
                if (dto?.State == "login")
                {
                    throw new InvalidOperationException("note.com のログイン画面へリダイレクトされました。内蔵ブラウザでログインしてください。");
                }
                if (dto?.State == "ready")
                {
                    await Task.Delay(600, ct);
                    return dto.Url;
                }
            }

            throw new TimeoutException("note.com の新規記事エディタの読み込みがタイムアウトしました。");
        }, ct);
    }

    public Task<string> OpenDraftEditorAsync(string draftEditUrl, CancellationToken ct = default)
    {
        return OnUiAsync(async core =>
        {
            if (string.IsNullOrWhiteSpace(draftEditUrl))
            {
                throw new InvalidOperationException("下書きURLが設定されていません。先に「4. note投稿支援」で note に下書き保存してください。");
            }

            core.Navigate(draftEditUrl.Trim());

            for (int i = 0; i < 100; i++)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(300, ct);
                var checkJson = await core.ExecuteScriptAsync("""
(() => {
  const url = location.href || '';
  if (url.includes('/login')) return JSON.stringify({ state: 'login', url });
  if (/^https?:\/\/note\.com\/notes(\?.*)?\/?$/i.test(url) || /^https?:\/\/note\.com\/?$/i.test(url)) {
    return JSON.stringify({ state: 'deleted_redirect', url });
  }
  const titleEl = document.querySelector('textarea[placeholder*="タイトル"], textarea[placeholder*="記事タイトル"], textarea[data-testid*="title"]');
  const pmEl = document.querySelector('.ProseMirror[contenteditable="true"], [contenteditable="true"].ProseMirror');
  if (titleEl && pmEl) return JSON.stringify({ state: 'ready', url });
  return JSON.stringify({ state: 'loading', url });
})()
""");
                var dto = ParseScriptJson<EditorReadyDto>(checkJson);
                if (dto?.State == "login")
                {
                    throw new InvalidOperationException("note.com のログイン画面へリダイレクトされました。内蔵ブラウザでログインしてください。");
                }
                if (dto?.State == "deleted_redirect")
                {
                    throw new InvalidOperationException("note側で対象の下書きが削除されているため開けませんでした（記事一覧へリダイレクトされました）。「4. note投稿支援」から下書きを再作成してください。");
                }
                if (dto?.State == "ready")
                {
                    await Task.Delay(900, ct);
                    return dto.Url;
                }
            }

            throw new TimeoutException("note.com の下書き編集ページの読み込みがタイムアウトしました。");
        }, ct);
    }

    public Task SetTitleAsync(string title, CancellationToken ct = default) =>
        OnUiAsync(async core =>
        {
            await SetTitleCoreAsync(core, title, ct);
            return true;
        }, ct);

    internal static async Task SetTitleCoreAsync(CoreWebView2 core, string title, CancellationToken ct = default)
    {
        var titleJson = JsonSerializer.Serialize(title);
        var ok = await core.ExecuteScriptAsync($$"""
(() => {
  const ta = document.querySelector('textarea[placeholder*="タイトル"], textarea[placeholder*="記事タイトル"], textarea[data-testid*="title"]');
  if (!ta) return false;
  ta.focus();
  const descriptor = Object.getOwnPropertyDescriptor(window.HTMLTextAreaElement.prototype, 'value');
  if (descriptor && descriptor.set) {
    descriptor.set.call(ta, {{titleJson}});
  } else {
    ta.value = {{titleJson}};
  }
  ta.dispatchEvent(new Event('input', { bubbles: true }));
  ta.dispatchEvent(new Event('change', { bubbles: true }));
  return true;
})()
""");
        if (!string.Equals(ok, "true", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("noteエディタのタイトル欄が見つかりませんでした。");
        }
        await Task.Delay(300, ct);
    }

    internal static async Task ClearEditorBodyCoreAsync(CoreWebView2 core, CancellationToken ct = default)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var hasContent = await core.ExecuteScriptAsync("""
(() => {
  const pm = document.querySelector('.ProseMirror[contenteditable="true"], [contenteditable="true"].ProseMirror');
  if (!pm) return 'missing';
  const text = (pm.innerText || pm.textContent || '').replace(/\u200B/g, '').trim();
  const imgs = pm.querySelectorAll('img, figure').length;
  if (text.length === 0 && imgs === 0) return 'empty';
  pm.focus();
  const sel = window.getSelection();
  const range = document.createRange();
  range.selectNodeContents(pm);
  sel.removeAllRanges();
  sel.addRange(range);
  return 'selected';
})()
""");
            var state = UnwrapString(hasContent);
            if (state is "empty" or "missing")
            {
                return;
            }

            await Task.Delay(120, ct);
            await core.CallDevToolsProtocolMethodAsync(
                "Input.dispatchKeyEvent",
                "{\"type\":\"rawKeyDown\",\"key\":\"Backspace\",\"code\":\"Backspace\",\"windowsVirtualKeyCode\":8,\"nativeVirtualKeyCode\":8}");
            await core.CallDevToolsProtocolMethodAsync(
                "Input.dispatchKeyEvent",
                "{\"type\":\"keyUp\",\"key\":\"Backspace\",\"code\":\"Backspace\",\"windowsVirtualKeyCode\":8,\"nativeVirtualKeyCode\":8}");
            await Task.Delay(260, ct);
        }
    }

    public Task UploadEyecatchImageAsync(string absoluteImagePath, CancellationToken ct = default) =>
        OnUiAsync(async core =>
        {
            await UploadEyecatchImageCoreAsync(core, absoluteImagePath, replaceExisting: false, ct);
            return true;
        }, ct);

    internal static async Task<bool> UploadEyecatchImageCoreAsync(
        CoreWebView2 core,
        string absoluteImagePath,
        bool replaceExisting,
        CancellationToken ct = default)
    {
        if (!File.Exists(absoluteImagePath))
        {
            throw new FileNotFoundException("見出し画像ファイルが見つかりません。", absoluteImagePath);
        }

        // If an eyecatch is already set (e.g. re-reflecting onto an existing draft), try removing it first when replaceExisting is true
        var alreadyHasEyecatch = await core.ExecuteScriptAsync("""
(() => {
  const explicitEye = document.querySelector('img[alt="eyecatch"], img[alt*="見出し"]');
  if (!explicitEye) return 'none';
  const container = explicitEye.closest('figure, div');
  const delBtn = container ? container.querySelector('button[aria-label*="削除"], button[aria-label*="クリア"]') : null;
  if (delBtn) {
    delBtn.click();
    return 'deleted';
  }
  return 'exists_no_delete';
})()
""");
        var eyeState = UnwrapString(alreadyHasEyecatch);
        if (eyeState == "deleted")
        {
            await Task.Delay(450, ct);
        }
        else if (eyeState == "exists_no_delete" && replaceExisting)
        {
            return false;
        }

        // Intercept dynamically created file chooser via CDP so no OS file dialog ever opens
        await core.CallDevToolsProtocolMethodAsync("Page.enable", "{}");
        await core.CallDevToolsProtocolMethodAsync("Page.setInterceptFileChooserDialog", "{\"enabled\":true}");

        var fcReceiver = core.GetDevToolsProtocolEventReceiver("Page.fileChooserOpened");
        var fcTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnFileChooser(object? sender, CoreWebView2DevToolsProtocolEventReceivedEventArgs e)
        {
            try
            {
                using var doc = JsonDocument.Parse(e.ParameterObjectAsJson);
                if (doc.RootElement.TryGetProperty("backendNodeId", out var bn))
                {
                    fcTcs.TrySetResult(bn.GetInt32());
                }
            }
            catch (Exception ex)
            {
                fcTcs.TrySetException(ex);
            }
        }

        fcReceiver.DevToolsProtocolEventReceived += OnFileChooser;
        try
        {
            // Step 1: Click the eyecatch icon button located right above the title textarea
            var clickedIcon = await core.ExecuteScriptAsync("""
(() => {
  const ta = document.querySelector('textarea[placeholder*="タイトル"], textarea[placeholder*="記事タイトル"], textarea[data-testid*="title"]');
  if (!ta) return false;
  const taRect = ta.getBoundingClientRect();
  const btn = Array.from(document.querySelectorAll('button')).find(b => {
    const r = b.getBoundingClientRect();
    return r.width >= 20 && r.height >= 20 &&
           r.top > 40 && r.bottom <= taRect.top + 15 &&
           r.left >= taRect.left - 40 && r.left <= taRect.right;
  });
  if (!btn) return false;
  btn.click();
  return true;
})()
""");
            if (!string.Equals(clickedIcon, "true", StringComparison.OrdinalIgnoreCase))
            {
                if (replaceExisting)
                {
                    return false;
                }
                throw new InvalidOperationException("noteエディタの見出し画像追加ボタンが見つかりませんでした。");
            }

            // Step 2: Click "画像をアップロード" in the revealed menu
            bool clickedUpload = false;
            for (int i = 0; i < 15; i++)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(250, ct);
                var res = await core.ExecuteScriptAsync("""
(() => {
  const btn = Array.from(document.querySelectorAll('button, [role="menuitem"], label'))
    .find(el => /画像をアップロード/.test((el.textContent || '').trim()));
  if (!btn) return false;
  btn.click();
  return true;
})()
""");
                if (string.Equals(res, "true", StringComparison.OrdinalIgnoreCase))
                {
                    clickedUpload = true;
                    break;
                }
            }

            if (!clickedUpload)
            {
                throw new InvalidOperationException("見出し画像の「画像をアップロード」メニューが見つかりませんでした。");
            }

            // Step 3: Supply local image file to intercepted file chooser
            using var fcTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            fcTimeout.CancelAfter(12000);
            using var reg = fcTimeout.Token.Register(() => fcTcs.TrySetCanceled(fcTimeout.Token));
            var backendNodeId = await fcTcs.Task;

            var setFilesParams = JsonSerializer.Serialize(new { backendNodeId, files = new[] { absoluteImagePath } });
            await core.CallDevToolsProtocolMethodAsync("DOM.setFileInputFiles", setFilesParams);
        }
        finally
        {
            fcReceiver.DevToolsProtocolEventReceived -= OnFileChooser;
            try { await core.CallDevToolsProtocolMethodAsync("Page.setInterceptFileChooserDialog", "{\"enabled\":false}"); } catch { }
        }

        // Step 4: Click "保存" on the crop/preview modal when it appears
        bool clickedSave = false;
        for (int i = 0; i < 30; i++)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(350, ct);
            var saveRes = await core.ExecuteScriptAsync("""
(() => {
  const btn = Array.from(document.querySelectorAll('button'))
    .find(b => !b.disabled && b.getBoundingClientRect().width > 0 && /^(保存|適用|決定)$/.test((b.textContent || '').trim()));
  if (btn) {
    btn.click();
    return 'clicked';
  }
  const hasEye = !!document.querySelector('img[alt="eyecatch"], img[alt*="見出し"]');
  return hasEye ? 'already_ready' : 'waiting';
})()
""");
            var state = UnwrapString(saveRes);
            if (state == "clicked")
            {
                clickedSave = true;
                break;
            }
            if (state == "already_ready")
            {
                break;
            }
        }

        if (clickedSave)
        {
            await Task.Delay(1000, ct);
        }

        // Step 5: Verify eyecatch image finished uploading and loading (non-blob, complete && naturalWidth > 0)
        for (int i = 0; i < 40; i++)
        {
            ct.ThrowIfCancellationRequested();
            var loaded = await core.ExecuteScriptAsync("""
(() => {
  const pm = document.querySelector('.ProseMirror[contenteditable="true"], [contenteditable="true"].ProseMirror');
  const explicitEye = document.querySelector('img[alt="eyecatch"], img[alt*="見出し"]');
  const candidates = explicitEye
    ? [explicitEye]
    : Array.from(document.querySelectorAll('img')).filter(img => {
        if (pm && pm.contains(img)) return false;
        const rect = img.getBoundingClientRect();
        return rect.width >= 120 && rect.height >= 60;
      });
  return candidates.some(img => img.complete && img.naturalWidth > 0 && !(img.src || '').startsWith('blob:') && !(img.src || '').startsWith('data:'));
})()
""");
            if (string.Equals(loaded, "true", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            await Task.Delay(500, ct);
        }

        throw new TimeoutException("見出し画像のアップロード・読み込み完了を確認できませんでした。");
    }

    public Task InsertBodyHtmlSegmentAsync(string html, string plainText, CancellationToken ct = default) =>
        OnUiAsync(async core =>
        {
            await InsertBodyHtmlSegmentCoreAsync(core, html, plainText, ct);
            return true;
        }, ct);

    internal static async Task InsertBodyHtmlSegmentCoreAsync(CoreWebView2 core, string html, string plainText, CancellationToken ct = default)
    {
        // Ensure caret is NEVER inside a trailing <figure>/<figcaption> before pasting body text
        await EnsureCaretAfterTrailingFigureAsync(core, ct);

        var htmlPayload = JsonSerializer.Serialize(html);
        var textPayload = JsonSerializer.Serialize(plainText);

        var ok = await core.ExecuteScriptAsync($$"""
(() => {
  const pm = document.querySelector('.ProseMirror[contenteditable="true"], [contenteditable="true"].ProseMirror');
  if (!pm) return false;
  pm.focus();
  const sel = window.getSelection();
  const range = document.createRange();
  const last = pm.lastElementChild;
  if (last && last.tagName !== 'FIGURE') {
    range.selectNodeContents(last);
    range.collapse(false);
  } else {
    range.selectNodeContents(pm);
    range.collapse(false);
  }
  sel.removeAllRanges();
  sel.addRange(range);

  const dt = new DataTransfer();
  dt.setData('text/html', {{htmlPayload}});
  dt.setData('text/plain', {{textPayload}});
  const pasteEvent = new ClipboardEvent('paste', {
    clipboardData: dt,
    bubbles: true,
    cancelable: true
  });
  pm.dispatchEvent(pasteEvent);
  return true;
})()
""");
        if (!string.Equals(ok, "true", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("note本文エディタへのテキスト反映に失敗しました。");
        }

        await Task.Delay(350, ct);
    }

    public Task InsertInlineImageAsync(string absoluteImagePath, string? caption, CancellationToken ct = default) =>
        OnUiAsync(async core =>
        {
            await InsertInlineImageCoreAsync(core, absoluteImagePath, caption, ct);
            return true;
        }, ct);

    internal static async Task InsertInlineImageCoreAsync(CoreWebView2 core, string absoluteImagePath, string? caption, CancellationToken ct = default)
    {
        if (!File.Exists(absoluteImagePath))
        {
            throw new FileNotFoundException("本文挿絵ファイルが見つかりません。", absoluteImagePath);
        }

        await EnsureCaretAfterTrailingFigureAsync(core, ct);

        int beforeCount = await GetInlineImageCountAsync(core);

        var bytes = await File.ReadAllBytesAsync(absoluteImagePath, ct);
        var base64 = Convert.ToBase64String(bytes);
        var mime = ArticleMarkdownService.GetMimeType(absoluteImagePath);
        var fileName = Path.GetFileName(absoluteImagePath);

        var b64Json = JsonSerializer.Serialize(base64);
        var mimeJson = JsonSerializer.Serialize(mime);
        var nameJson = JsonSerializer.Serialize(fileName);

        await core.ExecuteScriptAsync($$"""
(() => {
  const pm = document.querySelector('.ProseMirror[contenteditable="true"], [contenteditable="true"].ProseMirror');
  if (!pm) return false;
  pm.focus();
  const sel = window.getSelection();
  const range = document.createRange();
  const last = pm.lastElementChild;
  if (last && last.tagName !== 'FIGURE') {
    range.selectNodeContents(last);
    range.collapse(false);
  } else {
    range.selectNodeContents(pm);
    range.collapse(false);
  }
  sel.removeAllRanges();
  sel.addRange(range);

  const bin = atob({{b64Json}});
  const arr = new Uint8Array(bin.length);
  for (let i = 0; i < bin.length; i++) arr[i] = bin.charCodeAt(i);
  const file = new File([arr], {{nameJson}}, { type: {{mimeJson}} });
  const dt = new DataTransfer();
  dt.items.add(file);
  const pasteEvent = new ClipboardEvent('paste', {
    clipboardData: dt,
    bubbles: true,
    cancelable: true
  });
  pm.dispatchEvent(pasteEvent);
  return true;
})()
""");

        bool appeared = await WaitForInlineImageCountAsync(core, beforeCount + 1, 15000, ct);
        if (!appeared)
        {
            throw new InvalidOperationException($"本文挿絵「{fileName}」のエディタ挿入を確認できませんでした。");
        }

        // Wait for upload completion (loaded & non-blob)
        bool uploaded = false;
        for (int i = 0; i < 45; i++)
        {
            ct.ThrowIfCancellationRequested();
            var ready = await core.ExecuteScriptAsync($$"""
(() => {
  const pm = document.querySelector('.ProseMirror[contenteditable="true"], [contenteditable="true"].ProseMirror');
  if (!pm) return false;
  const imgs = Array.from(pm.querySelectorAll('img'));
  if (imgs.length < {{beforeCount + 1}}) return false;
  const last = imgs[imgs.length - 1];
  const src = last.getAttribute('src') || last.src || '';
  return last.complete && last.naturalWidth > 0 && !src.startsWith('blob:') && !src.startsWith('data:');
})()
""");
            if (string.Equals(ready, "true", StringComparison.OrdinalIgnoreCase))
            {
                uploaded = true;
                break;
            }
            await Task.Delay(500, ct);
        }

        if (!uploaded)
        {
            throw new TimeoutException($"本文挿絵「{fileName}」のアップロード完了がタイムアウトしました。");
        }

        // Set caption inside the newly inserted <figure>'s <figcaption> using ProseMirror-native paste
        if (!string.IsNullOrWhiteSpace(caption))
        {
            var capJson = JsonSerializer.Serialize(caption.Trim());
            await core.ExecuteScriptAsync($$"""
(() => {
  const pm = document.querySelector('.ProseMirror[contenteditable="true"], [contenteditable="true"].ProseMirror');
  if (!pm) return false;
  const figs = pm.querySelectorAll('figure');
  const lastFig = figs[figs.length - 1];
  const capEl = lastFig ? lastFig.querySelector('figcaption') : null;
  if (!capEl) return false;
  pm.focus();
  const sel = window.getSelection();
  const range = document.createRange();
  range.selectNodeContents(capEl);
  range.collapse(false);
  sel.removeAllRanges();
  sel.addRange(range);

  const dt = new DataTransfer();
  dt.setData('text/plain', {{capJson}});
  pm.dispatchEvent(new ClipboardEvent('paste', { clipboardData: dt, bubbles: true, cancelable: true }));
  return true;
})()
""");
            await Task.Delay(350, ct);
        }

        // Always exit <figure>/<figcaption> cleanly by sending a native Enter key via CDP
        // so ProseMirror creates a fresh trailing <p> after <figure> for subsequent blocks.
        await EnsureCaretAfterTrailingFigureAsync(core, ct);
    }

    private static async Task EnsureCaretAfterTrailingFigureAsync(CoreWebView2 core, CancellationToken ct)
    {
        var isTrailingFigure = await core.ExecuteScriptAsync("""
(() => {
  const pm = document.querySelector('.ProseMirror[contenteditable="true"], [contenteditable="true"].ProseMirror');
  if (!pm || !pm.lastElementChild) return false;
  if (pm.lastElementChild.tagName !== 'FIGURE') return false;
  const cap = pm.lastElementChild.querySelector('figcaption');
  pm.focus();
  if (cap) {
    const sel = window.getSelection();
    const range = document.createRange();
    range.selectNodeContents(cap);
    range.collapse(false);
    sel.removeAllRanges();
    sel.addRange(range);
  }
  return true;
})()
""");
        if (!string.Equals(isTrailingFigure, "true", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // Dispatch native Enter key via CDP so ProseMirror exits <figcaption> and creates a new <p> after <figure>
        await core.CallDevToolsProtocolMethodAsync(
            "Input.dispatchKeyEvent",
            "{\"type\":\"rawKeyDown\",\"key\":\"Enter\",\"code\":\"Enter\",\"windowsVirtualKeyCode\":13,\"nativeVirtualKeyCode\":13}");
        await core.CallDevToolsProtocolMethodAsync(
            "Input.dispatchKeyEvent",
            "{\"type\":\"keyUp\",\"key\":\"Enter\",\"code\":\"Enter\",\"windowsVirtualKeyCode\":13,\"nativeVirtualKeyCode\":13}");
        await Task.Delay(250, ct);
    }

    public Task<NoteEditorDomSnapshot> CaptureEditorSnapshotAsync(CancellationToken ct = default) =>
        OnUiAsync(core => CaptureEditorSnapshotCoreAsync(core, ct), ct);

    internal static async Task<NoteEditorDomSnapshot> CaptureEditorSnapshotCoreAsync(CoreWebView2 core, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var rawJson = await core.ExecuteScriptAsync("""
(() => {
  const url = location.href || '';
  const ta = document.querySelector('textarea[placeholder*="タイトル"], textarea[placeholder*="記事タイトル"], textarea[data-testid*="title"]');
  const pm = document.querySelector('.ProseMirror[contenteditable="true"], [contenteditable="true"].ProseMirror');

  const explicitEye = document.querySelector('img[alt="eyecatch"], img[alt*="見出し"]');
  const outsideImgs = explicitEye
    ? [explicitEye]
    : Array.from(document.querySelectorAll('img')).filter(img => {
        if (pm && pm.contains(img)) return false;
        const rect = img.getBoundingClientRect();
        return rect.width >= 120 && rect.height >= 60;
      });
  const eyecatchImg = outsideImgs.length > 0 ? outsideImgs[0] : null;
  const eyeSrc = eyecatchImg ? (eyecatchImg.getAttribute('src') || eyecatchImg.src || '') : '';

  const segments = [];
  if (pm) {
    for (const child of Array.from(pm.children)) {
      const img = child.tagName === 'IMG' ? child : child.querySelector('img');
      if (img) {
        const capEl = child.querySelector('figcaption, input[placeholder*="キャプション"], textarea[placeholder*="キャプション"]');
        const capText = capEl
          ? ((capEl.tagName === 'INPUT' || capEl.tagName === 'TEXTAREA') ? (capEl.value || '') : (capEl.innerText || capEl.textContent || ''))
          : '';
        const src = img.getAttribute('src') || img.src || '';
        segments.push({
          kind: 'InlineImage',
          text: '',
          imageSrc: src,
          imageLoaded: !!(img.complete && img.naturalWidth > 0),
          isTemporaryBlob: src.startsWith('blob:') || src.startsWith('data:'),
          caption: capText.trim()
        });
      } else {
        const txt = (child.innerText || child.textContent || '').trim();
        if (txt.length > 0) {
          segments.push({
            kind: 'TextParagraph',
            text: txt,
            imageSrc: null,
            imageLoaded: false,
            isTemporaryBlob: false,
            caption: ''
          });
        }
      }
    }
  }

  return JSON.stringify({
    currentUrl: url,
    hasTitle: !!ta,
    titleText: ta ? (ta.value || '') : '',
    hasEditor: !!pm,
    rawBodyText: pm ? (pm.innerText || pm.textContent || '') : '',
    hasEyecatchImage: !!eyecatchImg,
    eyecatchLoaded: !!(eyecatchImg && eyecatchImg.complete && eyecatchImg.naturalWidth > 0 && !eyeSrc.startsWith('blob:') && !eyeSrc.startsWith('data:')),
    bodySegments: segments
  });
})()
""");
        return ParseScriptJson<NoteEditorDomSnapshot>(rawJson) ?? new NoteEditorDomSnapshot();
    }

    public Task<string?> GetCurrentEditorUrlAsync(CancellationToken ct = default)
    {
        return OnUiAsync(core => Task.FromResult<string?>(core.Source), ct);
    }

    public Task<NoteDraftSaveOutcome> SaveDraftAsync(
        IReadOnlyList<string> resolvedTags,
        Action<string?> beforeSubmitCommit,
        CancellationToken ct = default)
    {
        return OnUiAsync(async core =>
        {
            var hasDraftBtn = await core.ExecuteScriptAsync("""
(() => {
  const btns = Array.from(document.querySelectorAll('button'));
  return btns.some(b => !b.disabled && /下書き保存|一時保存/.test((b.textContent || '').trim()));
})()
""");
            if (!string.Equals(hasDraftBtn, "true", StringComparison.OrdinalIgnoreCase))
            {
                return new NoteDraftSaveOutcome
                {
                    Confirmed = false,
                    ResultUncertain = false,
                    NoteDraftUrl = core.Source,
                    Summary = "noteエディタ上で「下書き保存」ボタンが見つかりませんでした（送信前停止）。"
                };
            }

            beforeSubmitCommit(core.Source);

            await core.ExecuteScriptAsync("""
(() => {
  const btns = Array.from(document.querySelectorAll('button'));
  const btn = btns.find(b => !b.disabled && /下書き保存|一時保存/.test((b.textContent || '').trim()));
  if (btn) btn.click();
})()
""");

            // Confirm via explicit saved toast/message (do NOT rely solely on /notes/<key>/edit/ URL
            // because editor.note.com assigns the edit URL before clicking Save Draft).
            for (int i = 0; i < 40; i++)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(400, ct);
                var statusJson = await core.ExecuteScriptAsync("""
(() => {
  const url = location.href || '';
  const bodyText = document.body ? (document.body.innerText || '') : '';
  const hasSavedText = /下書きを保存しました|保存しました/.test(bodyText);
  return JSON.stringify({ url, hasSavedText });
})()
""");
                var dto = ParseScriptJson<DraftStatusDto>(statusJson);
                if (dto is not null && dto.HasSavedText)
                {
                    var hasTags = resolvedTags.Count > 0;
                    var tagNotice = hasTags
                        ? $"タグ未反映（noteの下書き保存画面ではタグを設定できないため、確定タグ [{string.Join(", ", resolvedTags)}] はローカル記事データへ保持しました）"
                        : null;

                    return new NoteDraftSaveOutcome
                    {
                        Confirmed = true,
                        NoteDraftUrl = dto.Url,
                        TagsAppliedToNote = !hasTags,
                        TagNoticeMessage = tagNotice,
                        Summary = hasTags
                            ? $"noteへ下書き保存しました（{dto.Url}）。※ {tagNotice}"
                            : $"noteへ下書き保存しました（{dto.Url}）。"
                    };
                }
            }

            return new NoteDraftSaveOutcome
            {
                Confirmed = false,
                ResultUncertain = true,
                NoteDraftUrl = core.Source,
                Summary = "下書き保存ボタン押下後に完了確認（「下書きを保存しました」）がタイムアウトしました。二重投稿防止のためロックしました。noteの下書き一覧を確認してください。"
            };
        }, ct);
    }

    public Task<NotePublishSubmitOutcome> PublishArticleAsync(
        IReadOnlyList<string> resolvedTags,
        Action<string?> beforeSubmitCommit,
        CancellationToken ct = default)
    {
        return OnUiAsync(async core =>
        {
            var clickedProceed = await core.ExecuteScriptAsync("""
(() => {
  const btns = Array.from(document.querySelectorAll('button'));
  const btn = btns.find(b => !b.disabled && /公開に進む/.test((b.textContent || '').trim()));
  if (!btn) return false;
  btn.click();
  return true;
})()
""");
            if (!string.Equals(clickedProceed, "true", StringComparison.OrdinalIgnoreCase))
            {
                return new NotePublishSubmitOutcome
                {
                    Confirmed = false,
                    ResultUncertain = false,
                    NoteDraftUrl = core.Source,
                    Summary = "「公開に進む」ボタンが見つかりませんでした（未送信）。"
                };
            }

            bool settingsReady = false;
            var needTags = resolvedTags.Count > 0;
            for (int i = 0; i < 40; i++)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(400, ct);
                var ready = await core.ExecuteScriptAsync($$"""
(() => {
  const btns = Array.from(document.querySelectorAll('button'));
  const hasPublishBtn = btns.some(b => !b.disabled && /^(投稿する|公開する)$/.test((b.textContent || '').trim()));
  if (!hasPublishBtn) return false;
  if ({{(needTags ? "true" : "false")}}) {
    const tagInput = document.querySelector('input[placeholder*="ハッシュタグ"], input[placeholder*="タグ"], input[aria-label*="ハッシュタグ"]');
    if (!tagInput) return false;
  }
  return true;
})()
""");
                if (string.Equals(ready, "true", StringComparison.OrdinalIgnoreCase))
                {
                    settingsReady = true;
                    break;
                }
            }

            if (!settingsReady)
            {
                return new NotePublishSubmitOutcome
                {
                    Confirmed = false,
                    ResultUncertain = false,
                    NoteDraftUrl = core.Source,
                    Summary = "公開設定画面（投稿ボタン・ハッシュタグ欄）の表示を確認できませんでした（未送信）。"
                };
            }

            var verifiedTags = new List<string>();
            if (resolvedTags.Count > 0)
            {
                // Read existing attached tag chips strictly inside input.parentElement (buttons with [aria-label="削除"]),
                // ignoring recommended hashtag buttons in the sibling container.
                var existingJson = await core.ExecuteScriptAsync("""
(() => {
  const input = document.querySelector('input[placeholder*="ハッシュタグ"], input[placeholder*="タグ"], input[aria-label*="ハッシュタグ"]');
  if (!input || !input.parentElement) return JSON.stringify([]);
  const chips = Array.from(input.parentElement.querySelectorAll('button'))
    .filter(btn => !!btn.querySelector('[aria-label*="削除"]'))
    .map(btn => (btn.textContent || '').trim().replace(/^#/, '').trim())
    .filter(t => t.length > 0);
  return JSON.stringify(chips);
})()
""");
                var existingTags = PublishedArticleRecord.NormalizeTags(ParseScriptJson<List<string>>(existingJson) ?? []);
                var desiredSet = new HashSet<string>(resolvedTags, StringComparer.OrdinalIgnoreCase);

                // Remove any pre-existing tags on the draft that are NOT in desiredSet
                foreach (var oldTag in existingTags.Where(t => !desiredSet.Contains(t)))
                {
                    var oldTagJson = JsonSerializer.Serialize(oldTag);
                    await core.ExecuteScriptAsync($$"""
(() => {
  const input = document.querySelector('input[placeholder*="ハッシュタグ"], input[placeholder*="タグ"], input[aria-label*="ハッシュタグ"]');
  if (!input || !input.parentElement) return false;
  const btn = Array.from(input.parentElement.querySelectorAll('button'))
    .find(b => !!b.querySelector('[aria-label*="削除"]') && (b.textContent || '').trim().replace(/^#/, '').trim().toLowerCase() === ({{oldTagJson}}).toLowerCase());
  if (!btn) return false;
  btn.click();
  return true;
})()
""");
                    await Task.Delay(250, ct);
                }

                // Add each missing tag using CDP Input.insertText + native CDP Enter
                var existingSet = new HashSet<string>(existingTags, StringComparer.OrdinalIgnoreCase);
                foreach (var tag in resolvedTags)
                {
                    if (existingSet.Contains(tag))
                    {
                        continue;
                    }

                    var focused = await core.ExecuteScriptAsync("""
(() => {
  const input = document.querySelector('input[placeholder*="ハッシュタグ"], input[placeholder*="タグ"], input[aria-label*="ハッシュタグ"]');
  if (!input) return false;
  input.focus();
  input.click();
  return true;
})()
""");
                    if (!string.Equals(focused, "true", StringComparison.OrdinalIgnoreCase))
                    {
                        return new NotePublishSubmitOutcome
                        {
                            Confirmed = false,
                            ResultUncertain = false,
                            NoteDraftUrl = core.Source,
                            Summary = "公開設定画面でハッシュタグ入力欄が見つからなかったため、公開を中止しました（未送信）。"
                        };
                    }

                    await Task.Delay(180, ct);
                    await core.CallDevToolsProtocolMethodAsync("Input.insertText", JsonSerializer.Serialize(new { text = tag }));
                    await Task.Delay(250, ct);
                    await core.CallDevToolsProtocolMethodAsync(
                        "Input.dispatchKeyEvent",
                        "{\"type\":\"rawKeyDown\",\"key\":\"Enter\",\"code\":\"Enter\",\"windowsVirtualKeyCode\":13,\"nativeVirtualKeyCode\":13}");
                    await core.CallDevToolsProtocolMethodAsync(
                        "Input.dispatchKeyEvent",
                        "{\"type\":\"keyUp\",\"key\":\"Enter\",\"code\":\"Enter\",\"windowsVirtualKeyCode\":13,\"nativeVirtualKeyCode\":13}");
                    await Task.Delay(380, ct);
                }

                // Read back ONLY actually attached hashtag chips (inside input.parentElement, containing [aria-label="削除"])
                var tagsReadJson = await core.ExecuteScriptAsync("""
(() => {
  const input = document.querySelector('input[placeholder*="ハッシュタグ"], input[placeholder*="タグ"], input[aria-label*="ハッシュタグ"]');
  if (!input || !input.parentElement) return JSON.stringify([]);
  const chips = Array.from(input.parentElement.querySelectorAll('button'))
    .filter(btn => !!btn.querySelector('[aria-label*="削除"]'))
    .map(btn => (btn.textContent || '').trim().replace(/^#/, '').trim())
    .filter(t => t.length > 0 && t.length <= 40);
  return JSON.stringify(Array.from(new Set(chips)));
})()
""");
                verifiedTags = PublishedArticleRecord.NormalizeTags(ParseScriptJson<List<string>>(tagsReadJson) ?? []);
                if (!NoteAutoPublishService.AreTagSetsEqual(resolvedTags, verifiedTags))
                {
                    return new NotePublishSubmitOutcome
                    {
                        Confirmed = false,
                        ResultUncertain = false,
                        TagsVerifiedOnNote = false,
                        VerifiedTags = verifiedTags,
                        NoteDraftUrl = core.Source,
                        Summary = $"ハッシュタグの反映確認に失敗したため、公開を中止しました（未送信。期待: [{string.Join(", ", resolvedTags)}] / 実際: [{string.Join(", ", verifiedTags)}]）。"
                    };
                }
            }

            var prePublishUrl = core.Source;
            var noteKey = ExtractNoteKeyFromUrl(prePublishUrl);
            var cleanDraftEditUrl = !string.IsNullOrWhiteSpace(noteKey)
                ? $"https://editor.note.com/notes/{noteKey}/edit/"
                : prePublishUrl;
            beforeSubmitCommit(cleanDraftEditUrl);

            await core.ExecuteScriptAsync("""
(() => {
  const btns = Array.from(document.querySelectorAll('button'));
  const btn = btns.find(b => !b.disabled && /^(投稿する|公開する)$/.test((b.textContent || '').trim()));
  if (btn) btn.click();
})()
""");

            // Phase 1: Wait briefly (up to 4s) for direct browser redirect to https://note.com/<user>/n/<noteKey>
            var noteKeyJson = JsonSerializer.Serialize(noteKey ?? string.Empty);
            for (int i = 0; i < 8; i++)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(500, ct);
                var pubJson = await core.ExecuteScriptAsync($$"""
(() => {
  const url = location.href || '';
  const key = {{noteKeyJson}};
  const isPublishedUrl = key
    ? (new RegExp('^https://note\\.com/[^/]+/n/' + key + '([/?#]|$)', 'i')).test(url)
    : /^https:\/\/note\.com\/(?!info\/)[^\/]+\/n\/n[a-zA-Z0-9]+/.test(url);
  const articleLink = key
    ? document.querySelector('a[href*="/n/' + key + '"]')
    : null;
  const extractedUrl = isPublishedUrl ? url : (articleLink ? articleLink.href : '');
  const bodyText = document.body ? (document.body.innerText || '') : '';
  const hasDoneText = /公開しました|投稿しました|記事を公開しました/.test(bodyText);
  return JSON.stringify({ url, extractedUrl, isPublishedUrl, hasDoneText });
})()
""");
                var dto = ParseScriptJson<PublishStatusDto>(pubJson);
                if (dto is not null && (dto.IsPublishedUrl || (dto.HasDoneText && !string.IsNullOrWhiteSpace(dto.ExtractedUrl))))
                {
                    var finalUrl = !string.IsNullOrWhiteSpace(dto.ExtractedUrl) ? dto.ExtractedUrl : dto.Url;
                    return new NotePublishSubmitOutcome
                    {
                        Confirmed = true,
                        TagsVerifiedOnNote = true,
                        VerifiedTags = verifiedTags.Count > 0 ? verifiedTags : resolvedTags.ToList(),
                        NoteDraftUrl = cleanDraftEditUrl,
                        PublishedNoteUrl = finalUrl,
                        Summary = $"noteへの公開投稿が完了しました ({finalUrl})。"
                    };
                }
            }

            // Phase 2: Authoritative server-side verification via https://note.com/api/v3/notes/<noteKey>.
            // In WebView2, editor.note.com/notes/<key>/publish/ often stays on /publish/ even after
            // note's backend completes publication, so querying the note status API on https://note.com
            // confirms publication reliably and returns the canonical note_url.
            if (!string.IsNullOrWhiteSpace(noteKey))
            {
                await NavigateAndWaitAsync(core, "https://note.com/notes", 20000, ct);
                await Task.Delay(600, ct);

                for (int attempt = 0; attempt < 10; attempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    var apiStatus = await QueryNotePublishStatusApiAsync(core, noteKey, ct);
                    if (apiStatus is not null &&
                        string.Equals(apiStatus.Status, "published", StringComparison.OrdinalIgnoreCase))
                    {
                        var finalUrl = !string.IsNullOrWhiteSpace(apiStatus.NoteUrl)
                            ? apiStatus.NoteUrl
                            : $"https://note.com/n/{noteKey}";
                        return new NotePublishSubmitOutcome
                        {
                            Confirmed = true,
                            TagsVerifiedOnNote = true,
                            VerifiedTags = verifiedTags.Count > 0 ? verifiedTags : resolvedTags.ToList(),
                            NoteDraftUrl = cleanDraftEditUrl,
                            PublishedNoteUrl = finalUrl,
                            Summary = $"noteへの公開投稿が完了しました ({finalUrl})。"
                        };
                    }

                    await Task.Delay(2000, ct);
                }
            }

            return new NotePublishSubmitOutcome
            {
                Confirmed = false,
                ResultUncertain = true,
                NoteDraftUrl = cleanDraftEditUrl,
                Summary = "「投稿する」ボタン押下後に公開完了を確認できませんでした。二重投稿防止のためロックしました。noteの公開記事・下書き一覧を確認してください。"
            };
        }, ct);
    }

    public static string? ExtractNoteKeyFromUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var match = Regex.Match(url, @"/(?:notes|n)/(n[a-zA-Z0-9]+)(?:[/?#]|$)", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value : null;
    }

    private static async Task<NoteApiStatusDto?> QueryNotePublishStatusApiAsync(CoreWebView2 core, string noteKey, CancellationToken ct)
    {
        var keyJson = JsonSerializer.Serialize(noteKey);
        await core.ExecuteScriptAsync($$"""
(() => {
  window.__aiblog_pubchk = null;
  (async () => {
    try {
      const resp = await fetch('/api/v3/notes/' + encodeURIComponent({{keyJson}}), { credentials: 'include' });
      if (!resp.ok) {
        window.__aiblog_pubchk = JSON.stringify({ status: '', noteUrl: '' });
        return;
      }
      const json = await resp.json();
      const d = json && (json.data || json);
      window.__aiblog_pubchk = JSON.stringify({
        status: d && d.status ? String(d.status) : '',
        noteUrl: d && d.note_url ? String(d.note_url) : ''
      });
    } catch (e) {
      window.__aiblog_pubchk = JSON.stringify({ status: '', noteUrl: '' });
    }
  })();
})()
""");

        for (int i = 0; i < 20; i++)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(200, ct);
            var poll = await core.ExecuteScriptAsync("window.__aiblog_pubchk");
            if (!string.IsNullOrWhiteSpace(poll) && poll != "null")
            {
                return ParseScriptJson<NoteApiStatusDto>(poll);
            }
        }

        return null;
    }

    private static async Task<int> GetInlineImageCountAsync(CoreWebView2 core)
    {
        var raw = await core.ExecuteScriptAsync("""
(() => {
  const pm = document.querySelector('.ProseMirror[contenteditable="true"], [contenteditable="true"].ProseMirror');
  return pm ? pm.querySelectorAll('img').length : 0;
})()
""");
        return int.TryParse(raw, out var count) ? count : 0;
    }

    private static async Task<bool> WaitForInlineImageCountAsync(CoreWebView2 core, int expectedCount, int timeoutMs, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (await GetInlineImageCountAsync(core) >= expectedCount)
            {
                return true;
            }
            await Task.Delay(300, ct);
        }
        return false;
    }

    private static string UnwrapString(string raw)
    {
        try
        {
            return JsonSerializer.Deserialize<string>(raw) ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static T? ParseScriptJson<T>(string rawExecuteScriptResult)
    {
        try
        {
            var unwrapped = JsonSerializer.Deserialize<string>(rawExecuteScriptResult);
            if (string.IsNullOrWhiteSpace(unwrapped))
            {
                return default;
            }
            return JsonSerializer.Deserialize<T>(unwrapped, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch
        {
            return default;
        }
    }

    private sealed class EditorReadyDto
    {
        public string State { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
    }

    private sealed class DraftStatusDto
    {
        public string Url { get; set; } = string.Empty;
        public bool HasSavedText { get; set; }
    }

    private sealed class PublishStatusDto
    {
        public string Url { get; set; } = string.Empty;
        public string ExtractedUrl { get; set; } = string.Empty;
        public bool IsPublishedUrl { get; set; }
        public bool HasDoneText { get; set; }
    }

    private sealed class NoteApiStatusDto
    {
        public string Status { get; set; } = string.Empty;
        public string NoteUrl { get; set; } = string.Empty;
    }
}
