using System.IO;
using System.Text.Json;
using System.Windows;
using AIBlogGarden.Infrastructure;
using AIBlogGarden.Models;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace AIBlogGarden.Services;

/// <summary>
/// Dedicated WebView2 implementation of INoteBrowserAutomation sharing the portable data/webview2/
/// environment (login cookies) without disturbing the user's semi-automatic NotePublishView tab.
/// Uses standard DOM interactions and WebView2 CDP DOM.setFileInputFiles for non-interactive uploads.
/// </summary>
public sealed class WebView2NoteBrowserAutomation : INoteBrowserAutomation
{
    private readonly PortablePathService _paths;
    private readonly Func<WebView2?> _webViewProvider;
    private bool _initialized;

    public WebView2NoteBrowserAutomation(PortablePathService paths, Func<WebView2?> webViewProvider)
    {
        _paths = paths;
        _webViewProvider = webViewProvider;
    }

    private async Task<CoreWebView2> EnsureCoreAsync(CancellationToken ct)
    {
        var dispatcher = Application.Current?.Dispatcher
            ?? throw new InvalidOperationException("UIディスパッチャが利用できません。");

        return await dispatcher.InvokeAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            var wv = _webViewProvider()
                ?? throw new InvalidOperationException("自動投稿用WebView2ホストが初期化されていません。");

            if (!_initialized || wv.CoreWebView2 is null)
            {
                var env = await WebView2EnvironmentProvider.GetOrCreateAsync(_paths.WebView2UserDataDirectory);
                await wv.EnsureCoreWebView2Async(env);
                _initialized = true;
            }

            return wv.CoreWebView2!;
        }).Task.Unwrap();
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
            var current = core.Source ?? string.Empty;
            if (!current.StartsWith("https://note.com", StringComparison.OrdinalIgnoreCase))
            {
                await NavigateAndWaitAsync(core, string.IsNullOrWhiteSpace(noteBaseUrl) ? "https://note.com/notes" : noteBaseUrl, 25000, ct);
                await Task.Delay(1200, ct);
            }

            // Use note.com's own authenticated session endpoint from within the logged-in WebView2 context,
            // with DOM fallback to identify the logged-in user without storing or touching passwords.
            var rawJson = await core.ExecuteScriptAsync("""
(async () => {
  const url = location.href || '';
  if (url.includes('/login')) {
    return JSON.stringify({ isLoggedIn: false, accountId: '', displayName: '', profileUrl: '' });
  }
  try {
    const resp = await fetch('https://note.com/api/v2/users/me', { credentials: 'include' });
    if (resp.ok) {
      const json = await resp.json();
      const d = json && (json.data || json);
      const id = (d && (d.urlname || d.id || '')) ? String(d.urlname || d.id) : '';
      const name = (d && (d.nickname || d.name || id)) ? String(d.nickname || d.name || id) : '';
      if (id) {
        return JSON.stringify({ isLoggedIn: true, accountId: id, displayName: name, profileUrl: 'https://note.com/' + id });
      }
    }
  } catch (e) {}

  // DOM fallback: header profile menu / avatar link
  const profileLink = document.querySelector('a[href^="https://note.com/"][aria-label], header a[href^="/"][data-testid*="profile"], a[href*="/settings"]');
  const loginBtn = Array.from(document.querySelectorAll('a, button')).find(el => (el.textContent || '').trim() === 'ログイン');
  if (loginBtn && !profileLink) {
    return JSON.stringify({ isLoggedIn: false, accountId: '', displayName: '', profileUrl: '' });
  }
  return JSON.stringify({ isLoggedIn: false, accountId: '', displayName: '', profileUrl: '' });
})()
""");

            // ExecuteScriptAsync does not await async IIFE return promises in WebView2; use sync XHR / DOM fallback if needed.
            var parsed = ParseScriptJson<NoteAccountInfo>(rawJson);
            if (parsed is not null && (parsed.IsLoggedIn || !string.IsNullOrWhiteSpace(parsed.AccountId)))
            {
                return parsed;
            }

            // Synchronous WebView2 script using window.__aiblog_acct promise polling
            await core.ExecuteScriptAsync("""
(() => {
  window.__aiblog_acct = null;
  fetch('https://note.com/api/v2/users/me', { credentials: 'include' })
    .then(r => r.ok ? r.json() : null)
    .then(json => {
      const d = json && (json.data || json);
      const id = d && (d.urlname || d.id) ? String(d.urlname || d.id) : '';
      const name = d && (d.nickname || d.name || id) ? String(d.nickname || d.name || id) : '';
      window.__aiblog_acct = JSON.stringify({
        isLoggedIn: !!id,
        accountId: id,
        displayName: name,
        profileUrl: id ? ('https://note.com/' + id) : ''
      });
    })
    .catch(() => {
      window.__aiblog_acct = JSON.stringify({ isLoggedIn: false, accountId: '', displayName: '', profileUrl: '' });
    });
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
            await NavigateAndWaitAsync(core, newArticleUrl, 30000, ct);

            for (int i = 0; i < 60; i++)
            {
                ct.ThrowIfCancellationRequested();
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
                    await Task.Delay(400, ct);
                    return dto.Url;
                }
                await Task.Delay(300, ct);
            }

            throw new TimeoutException("note.com の新規記事エディタの読み込みがタイムアウトしました。");
        }, ct);
    }

    public Task SetTitleAsync(string title, CancellationToken ct = default)
    {
        return OnUiAsync(async core =>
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
            return true;
        }, ct);
    }

    public Task UploadEyecatchImageAsync(string absoluteImagePath, CancellationToken ct = default)
    {
        return OnUiAsync(async core =>
        {
            if (!File.Exists(absoluteImagePath))
            {
                throw new FileNotFoundException("見出し画像ファイルが見つかりません。", absoluteImagePath);
            }

            // Locate or reveal eyecatch file input
            var selector = await EnsureEyecatchFileInputAsync(core, ct);
            await SetFileInputViaCdpAsync(core, selector, absoluteImagePath);
            await Task.Delay(1200, ct);

            // If crop / save modal appears, click Save button
            for (int i = 0; i < 25; i++)
            {
                ct.ThrowIfCancellationRequested();
                var modalState = await core.ExecuteScriptAsync("""
(() => {
  const buttons = Array.from(document.querySelectorAll('div[role="dialog"] button, [class*="Modal"] button, [class*="modal"] button'));
  const saveBtn = buttons.find(b => !b.disabled && /^(保存|適用|決定|完了)$/.test((b.textContent || '').trim()));
  if (saveBtn) {
    saveBtn.click();
    return 'clicked_save';
  }
  const hasEyecatch = !!document.querySelector('img[alt*="見出し"], img[alt*="eyecatch"], [class*="eyecatch" i] img, [class*="Eyecatch"] img, [data-testid*="eyecatch"] img');
  return hasEyecatch ? 'ready' : 'waiting';
})()
""");
                var state = UnwrapString(modalState);
                if (state == "clicked_save")
                {
                    await Task.Delay(1200, ct);
                    continue;
                }
                if (state == "ready")
                {
                    break;
                }
                await Task.Delay(400, ct);
            }

            // Verify eyecatch image finished loading and is not temporary blob
            for (int i = 0; i < 30; i++)
            {
                ct.ThrowIfCancellationRequested();
                var loaded = await core.ExecuteScriptAsync("""
(() => {
  const pm = document.querySelector('.ProseMirror[contenteditable="true"], [contenteditable="true"].ProseMirror');
  const imgs = Array.from(document.querySelectorAll('img')).filter(img => {
    if (pm && pm.contains(img)) return false;
    const rect = img.getBoundingClientRect();
    return rect.width >= 120 && rect.height >= 60;
  });
  return imgs.some(img => img.complete && img.naturalWidth > 0 && !(img.src || '').startsWith('blob:'));
})()
""");
                if (string.Equals(loaded, "true", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                await Task.Delay(500, ct);
            }

            throw new TimeoutException("見出し画像のアップロード完了を確認できませんでした。");
        }, ct);
    }

    public Task InsertBodyHtmlSegmentAsync(string html, string plainText, CancellationToken ct = default)
    {
        return OnUiAsync(async core =>
        {
            var htmlPayload = JsonSerializer.Serialize(html);
            var textPayload = JsonSerializer.Serialize(plainText);

            var ok = await core.ExecuteScriptAsync($$"""
(() => {
  const pm = document.querySelector('.ProseMirror[contenteditable="true"], [contenteditable="true"].ProseMirror');
  if (!pm) return false;
  pm.focus();
  const sel = window.getSelection();
  const range = document.createRange();
  range.selectNodeContents(pm);
  range.collapse(false);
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
            return true;
        }, ct);
    }

    public Task InsertInlineImageAsync(string absoluteImagePath, string? caption, CancellationToken ct = default)
    {
        return OnUiAsync(async core =>
        {
            if (!File.Exists(absoluteImagePath))
            {
                throw new FileNotFoundException("本文挿絵ファイルが見つかりません。", absoluteImagePath);
            }

            int beforeCount = await GetInlineImageCountAsync(core);

            // Primary path: paste File via DataTransfer ClipboardEvent at end of ProseMirror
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
  range.selectNodeContents(pm);
  range.collapse(false);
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

            // Wait for image count to increase; fallback to CDP file input if paste did not trigger upload
            bool appeared = await WaitForInlineImageCountAsync(core, beforeCount + 1, 8000, ct);
            if (!appeared)
            {
                var inputSelector = await TryRevealInlineImageFileInputAsync(core, ct);
                if (!string.IsNullOrWhiteSpace(inputSelector))
                {
                    await SetFileInputViaCdpAsync(core, inputSelector, absoluteImagePath);
                    appeared = await WaitForInlineImageCountAsync(core, beforeCount + 1, 15000, ct);
                }
            }

            if (!appeared)
            {
                throw new InvalidOperationException($"本文挿絵「{fileName}」のエディタ挿入を確認できませんでした。");
            }

            // Wait for upload completion (loaded & non-blob)
            bool uploaded = false;
            for (int i = 0; i < 40; i++)
            {
                ct.ThrowIfCancellationRequested();
                var ready = await core.ExecuteScriptAsync($$"""
(() => {
  const pm = document.querySelector('.ProseMirror[contenteditable="true"], [contenteditable="true"].ProseMirror');
  if (!pm) return false;
  const imgs = Array.from(pm.querySelectorAll('img'));
  if (imgs.length < {{beforeCount + 1}}) return false;
  const last = imgs[imgs.length - 1];
  return last.complete && last.naturalWidth > 0 && !(last.src || '').startsWith('blob:');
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

            // Set caption on the newly inserted image figure if specified
            if (!string.IsNullOrWhiteSpace(caption))
            {
                var capJson = JsonSerializer.Serialize(caption.Trim());
                await core.ExecuteScriptAsync($$"""
(() => {
  const pm = document.querySelector('.ProseMirror[contenteditable="true"], [contenteditable="true"].ProseMirror');
  if (!pm) return false;
  const imgs = Array.from(pm.querySelectorAll('img'));
  const lastImg = imgs[imgs.length - 1];
  if (!lastImg) return false;
  const figure = lastImg.closest('figure') || lastImg.parentElement;
  if (!figure) return false;
  const capEl = figure.querySelector('figcaption, input[placeholder*="キャプション"], textarea[placeholder*="キャプション"]');
  if (!capEl) return false;
  capEl.focus();
  if (capEl.tagName === 'INPUT' || capEl.tagName === 'TEXTAREA') {
    const proto = capEl.tagName === 'INPUT' ? window.HTMLInputElement.prototype : window.HTMLTextAreaElement.prototype;
    const desc = Object.getOwnPropertyDescriptor(proto, 'value');
    if (desc && desc.set) desc.set.call(capEl, {{capJson}}); else capEl.value = {{capJson}};
    capEl.dispatchEvent(new Event('input', { bubbles: true }));
    capEl.dispatchEvent(new Event('change', { bubbles: true }));
  } else {
    capEl.textContent = {{capJson}};
    capEl.dispatchEvent(new InputEvent('input', { bubbles: true, data: {{capJson}}, inputType: 'insertText' }));
  }
  return true;
})()
""");
                await Task.Delay(300, ct);
            }

            return true;
        }, ct);
    }

    public Task<NoteEditorDomSnapshot> CaptureEditorSnapshotAsync(CancellationToken ct = default)
    {
        return OnUiAsync(async core =>
        {
            var rawJson = await core.ExecuteScriptAsync("""
(() => {
  const url = location.href || '';
  const ta = document.querySelector('textarea[placeholder*="タイトル"], textarea[placeholder*="記事タイトル"], textarea[data-testid*="title"]');
  const pm = document.querySelector('.ProseMirror[contenteditable="true"], [contenteditable="true"].ProseMirror');

  const outsideImgs = Array.from(document.querySelectorAll('img')).filter(img => {
    if (pm && pm.contains(img)) return false;
    const rect = img.getBoundingClientRect();
    return rect.width >= 120 && rect.height >= 60;
  });
  const eyecatchImg = outsideImgs.length > 0 ? outsideImgs[0] : null;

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
    eyecatchLoaded: !!(eyecatchImg && eyecatchImg.complete && eyecatchImg.naturalWidth > 0 && !(eyecatchImg.src || '').startsWith('blob:')),
    bodySegments: segments
  });
})()
""");
            return ParseScriptJson<NoteEditorDomSnapshot>(rawJson) ?? new NoteEditorDomSnapshot();
        }, ct);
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

            // Mark commit attempt right before clicking the save button
            beforeSubmitCommit(core.Source);

            await core.ExecuteScriptAsync("""
(() => {
  const btns = Array.from(document.querySelectorAll('button'));
  const btn = btns.find(b => !b.disabled && /下書き保存|一時保存/.test((b.textContent || '').trim()));
  if (btn) btn.click();
})()
""");

            // Wait for confirmation (saved toast / status text / /notes/<key>/edit URL)
            for (int i = 0; i < 40; i++)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(500, ct);
                var statusJson = await core.ExecuteScriptAsync("""
(() => {
  const url = location.href || '';
  const bodyText = document.body ? (document.body.innerText || '') : '';
  const hasSavedText = /保存しました|下書きを保存|保存済み/.test(bodyText);
  const hasEditKey = /\/notes\/[a-zA-Z0-9_-]+\/edit/.test(url);
  return JSON.stringify({ url, hasSavedText, hasEditKey });
})()
""");
                var dto = ParseScriptJson<DraftStatusDto>(statusJson);
                if (dto is not null && (dto.HasSavedText || dto.HasEditKey))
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
                Summary = "下書き保存ボタン押下後に完了確認がタイムアウトしました。二重投稿防止のためロックしました。noteの下書き一覧を確認してください。"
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
            // Step A: Open publish settings screen ("公開に進む") — still pre-submit!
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

            // Wait for publish settings modal / page with final submit button
            bool settingsReady = false;
            for (int i = 0; i < 30; i++)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(400, ct);
                var ready = await core.ExecuteScriptAsync("""
(() => {
  const btns = Array.from(document.querySelectorAll('button'));
  return btns.some(b => !b.disabled && /^(投稿する|公開する)$/.test((b.textContent || '').trim()));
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
                    Summary = "公開設定画面の表示を確認できませんでした（未送信）。"
                };
            }

            // Step B: Enter & strictly verify hashtags BEFORE clicking final publish button!
            var verifiedTags = new List<string>();
            if (resolvedTags.Count > 0)
            {
                foreach (var tag in resolvedTags)
                {
                    var tagJson = JsonSerializer.Serialize(tag);
                    var added = await core.ExecuteScriptAsync($$"""
(() => {
  const input = document.querySelector('input[placeholder*="ハッシュタグ"], input[placeholder*="タグ"], input[aria-label*="ハッシュタグ"]');
  if (!input) return false;
  input.focus();
  const desc = Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype, 'value');
  if (desc && desc.set) desc.set.call(input, {{tagJson}}); else input.value = {{tagJson}};
  input.dispatchEvent(new Event('input', { bubbles: true }));
  input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', code: 'Enter', keyCode: 13, bubbles: true }));
  input.dispatchEvent(new KeyboardEvent('keyup', { key: 'Enter', code: 'Enter', keyCode: 13, bubbles: true }));
  return true;
})()
""");
                    if (!string.Equals(added, "true", StringComparison.OrdinalIgnoreCase))
                    {
                        return new NotePublishSubmitOutcome
                        {
                            Confirmed = false,
                            ResultUncertain = false,
                            NoteDraftUrl = core.Source,
                            Summary = "公開設定画面でハッシュタグ入力欄が見つからなかったため、公開を中止しました（未送信）。"
                        };
                    }
                    await Task.Delay(250, ct);
                }

                // Read back applied tag chips from DOM and verify exact set match
                var tagsReadJson = await core.ExecuteScriptAsync("""
(() => {
  const input = document.querySelector('input[placeholder*="ハッシュタグ"], input[placeholder*="タグ"], input[aria-label*="ハッシュタグ"]');
  const container = input ? (input.closest('section, form, [class*="tag" i], [class*="Tag"]') || input.parentElement?.parentElement) : document.body;
  const chips = Array.from((container || document.body).querySelectorAll('[class*="chip" i], [class*="tag" i] span, [class*="Tag"] span, button[aria-label*="削除"], li'))
    .map(el => (el.textContent || '').trim().replace(/^#/, '').replace(/[×✕x]$/, '').trim())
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

            // Step C: Record CommitAttemptedAt right before final publish click!
            var prePublishUrl = core.Source;
            beforeSubmitCommit(prePublishUrl);

            await core.ExecuteScriptAsync("""
(() => {
  const btns = Array.from(document.querySelectorAll('button'));
  const btn = btns.find(b => !b.disabled && /^(投稿する|公開する)$/.test((b.textContent || '').trim()));
  if (btn) btn.click();
})()
""");

            // Step D: Wait for confirmed public article URL or completion notice
            for (int i = 0; i < 60; i++)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(500, ct);
                var pubJson = await core.ExecuteScriptAsync("""
(() => {
  const url = location.href || '';
  const isPublishedUrl = /^https:\/\/note\.com\/[^\/]+\/n\/n[a-zA-Z0-9]+/.test(url);
  const articleLink = document.querySelector('a[href*="/n/n"]');
  const extractedUrl = isPublishedUrl ? url : (articleLink ? articleLink.href : '');
  const bodyText = document.body ? (document.body.innerText || '') : '';
  const hasDoneText = /公開しました|投稿しました|記事を公開/.test(bodyText);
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
                        NoteDraftUrl = prePublishUrl,
                        PublishedNoteUrl = finalUrl,
                        Summary = $"noteへの公開投稿が完了しました ({finalUrl})。"
                    };
                }
            }

            return new NotePublishSubmitOutcome
            {
                Confirmed = false,
                ResultUncertain = true,
                NoteDraftUrl = prePublishUrl,
                Summary = "「投稿する」ボタン押下後に公開完了を確認できませんでした。二重投稿防止のためロックしました。noteの公開記事・下書き一覧を確認してください。"
            };
        }, ct);
    }

    private static async Task<string> EnsureEyecatchFileInputAsync(CoreWebView2 core, CancellationToken ct)
    {
        var selector = await core.ExecuteScriptAsync("""
(() => {
  const existing = document.querySelector('input[type="file"][accept*="image"]');
  if (existing) {
    existing.setAttribute('data-aiblog-target', 'eyecatch');
    return 'input[data-aiblog-target="eyecatch"]';
  }
  const addBtn = Array.from(document.querySelectorAll('button')).find(b => /画像を追加|見出し画像/.test((b.textContent || '') + (b.getAttribute('aria-label') || '')));
  if (addBtn) addBtn.click();
  return '';
})()
""");
        var unwrapped = UnwrapString(selector);
        if (!string.IsNullOrWhiteSpace(unwrapped))
        {
            return unwrapped;
        }

        for (int i = 0; i < 15; i++)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(300, ct);
            var retry = await core.ExecuteScriptAsync("""
(() => {
  const uploadBtn = Array.from(document.querySelectorAll('button, label')).find(el => /画像をアップロード|アップロード/.test((el.textContent || '').trim()));
  if (uploadBtn) {
    const inp = uploadBtn.querySelector('input[type="file"]') || document.querySelector('input[type="file"][accept*="image"]');
    if (inp) {
      inp.setAttribute('data-aiblog-target', 'eyecatch');
      return 'input[data-aiblog-target="eyecatch"]';
    }
  }
  const anyInp = document.querySelector('input[type="file"][accept*="image"]');
  if (anyInp) {
    anyInp.setAttribute('data-aiblog-target', 'eyecatch');
    return 'input[data-aiblog-target="eyecatch"]';
  }
  return '';
})()
""");
            unwrapped = UnwrapString(retry);
            if (!string.IsNullOrWhiteSpace(unwrapped))
            {
                return unwrapped;
            }
        }

        throw new InvalidOperationException("noteエディタの見出し画像アップロード入力欄が見つかりませんでした。");
    }

    private static async Task<string?> TryRevealInlineImageFileInputAsync(CoreWebView2 core, CancellationToken ct)
    {
        var sel = await core.ExecuteScriptAsync("""
(() => {
  const pm = document.querySelector('.ProseMirror[contenteditable="true"], [contenteditable="true"].ProseMirror');
  if (!pm) return '';
  const addBtn = Array.from(document.querySelectorAll('button')).find(b => /\+|画像/.test((b.getAttribute('aria-label') || '') + (b.textContent || '')));
  if (addBtn) addBtn.click();
  const inp = document.querySelector('input[type="file"][accept*="image"]:not([data-aiblog-target="eyecatch"])')
    || document.querySelector('input[type="file"][accept*="image"]');
  if (inp) {
    inp.setAttribute('data-aiblog-target', 'inline');
    return 'input[data-aiblog-target="inline"]';
  }
  return '';
})()
""");
        var unwrapped = UnwrapString(sel);
        if (!string.IsNullOrWhiteSpace(unwrapped))
        {
            return unwrapped;
        }
        await Task.Delay(300, ct);
        return null;
    }

    private static async Task SetFileInputViaCdpAsync(CoreWebView2 core, string cssSelector, string absoluteFilePath)
    {
        var docJson = await core.CallDevToolsProtocolMethodAsync("DOM.getDocument", "{\"depth\":-1,\"pierce\":true}");
        using var doc = JsonDocument.Parse(docJson);
        var rootNodeId = doc.RootElement.GetProperty("root").GetProperty("nodeId").GetInt32();

        var queryParams = JsonSerializer.Serialize(new { nodeId = rootNodeId, selector = cssSelector });
        var queryJson = await core.CallDevToolsProtocolMethodAsync("DOM.querySelector", queryParams);
        using var qDoc = JsonDocument.Parse(queryJson);
        var nodeId = qDoc.RootElement.GetProperty("nodeId").GetInt32();
        if (nodeId == 0)
        {
            throw new InvalidOperationException($"CDPでファイル入力要素を取得できませんでした: {cssSelector}");
        }

        var setFilesParams = JsonSerializer.Serialize(new { nodeId, files = new[] { absoluteFilePath } });
        await core.CallDevToolsProtocolMethodAsync("DOM.setFileInputFiles", setFilesParams);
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
        public bool HasEditKey { get; set; }
    }

    private sealed class PublishStatusDto
    {
        public string Url { get; set; } = string.Empty;
        public string ExtractedUrl { get; set; } = string.Empty;
        public bool IsPublishedUrl { get; set; }
        public bool HasDoneText { get; set; }
    }
}
