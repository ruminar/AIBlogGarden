using System.Text;
using System.Text.Json;
using AIBlogGarden.Models;
using Microsoft.Web.WebView2.Core;

namespace AIBlogGarden.Services;

public interface IBlogPublisher
{
    string PlatformId { get; }
    string DisplayName { get; }
    string DefaultEditorUrl { get; }

    Task<NoteReflectionResult> ReflectToEditorAsync(
        CoreWebView2 webView,
        BlogArticle article,
        bool clearExistingBody,
        Action<string>? onProgress = null,
        CancellationToken ct = default);

    Task<NotePrePublishCheckResult> CheckPrePublishAsync(
        CoreWebView2 webView,
        BlogArticle? article,
        CancellationToken ct = default);
}

/// <summary>
/// Reflects article title and Markdown body (preserving body {{ILLUSTRATION:id}} markers as
/// standalone paragraphs while excluding eyecatch markers) into note.com's editor inside WebView2,
/// and provides read-only pre-publish marker checks.
/// Strictly never modifies the editor during checks and never performs publishing actions.
/// </summary>
public sealed class NoteBlogPublisher : IBlogPublisher
{
    public string PlatformId => "note";
    public string DisplayName => "note (note.com)";
    public string DefaultEditorUrl => "https://note.com/notes/new";

    public NoteBlogPublisher(ArticleMarkdownService _)
    {
    }

    public async Task<NoteReflectionResult> ReflectToEditorAsync(
        CoreWebView2 webView,
        BlogArticle article,
        bool clearExistingBody,
        Action<string>? onProgress = null,
        CancellationToken ct = default)
    {
        var logs = new List<string>();
        void Log(string msg)
        {
            logs.Add($"[{DateTime.Now:HH:mm:ss}] {msg}");
            onProgress?.Invoke(msg);
        }

        // 1. Verify we are on a note.com editor page
        var editorCheckJson = await webView.ExecuteScriptAsync("""
(() => {
  const titleEl = document.querySelector('textarea[placeholder*="タイトル"], textarea[placeholder*="記事タイトル"], textarea[data-testid*="title"]');
  const pmEl = document.querySelector('.ProseMirror[contenteditable="true"], [contenteditable="true"].ProseMirror');
  return JSON.stringify({
    url: location.href,
    hasTitle: !!titleEl,
    hasEditor: !!pmEl
  });
})()
""");

        var check = ParseScriptJson<EditorCheckDto>(editorCheckJson);
        if (check is null || !check.HasEditor)
        {
            Log("noteの記事編集画面（エディタ）が検出できませんでした。");
            return new NoteReflectionResult
            {
                Success = false,
                Summary = "note.comの記事編集画面を開いてログインした状態で実行してください（右側の手動コピー支援も利用できます）。",
                Logs = logs
            };
        }

        Log($"note編集画面を検出しました ({check.Url})");

        // 2. Set article title via native React textarea setter
        if (check.HasTitle && !string.IsNullOrWhiteSpace(article.Title))
        {
            var titleJson = JsonSerializer.Serialize(article.Title);
            var setTitleScript = $$"""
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
""";
            await webView.ExecuteScriptAsync(setTitleScript);
            Log($"タイトルを反映しました: {article.Title}");
            await Task.Delay(250, ct);
        }

        // 3. Focus editor & optionally clear existing body
        if (clearExistingBody)
        {
            await webView.ExecuteScriptAsync("""
(() => {
  const pm = document.querySelector('.ProseMirror[contenteditable="true"], [contenteditable="true"].ProseMirror');
  if (!pm) return false;
  pm.focus();
  document.execCommand('selectAll', false, null);
  document.execCommand('delete', false, null);
  return true;
})()
""");
            Log("既存本文をクリアしました。");
            await Task.Delay(250, ct);
        }

        // 4. Reflect body using BOTH note-compatible HTML (prevents empty blockquotes / broken nested lists)
        //    and normalized plain-text Markdown, preserving body {{ILLUSTRATION:id}} markers as independent paragraphs.
        var bodyWithMarkers = ArticleMarkdownService.BuildNoteBodyMarkdownWithMarkers(article);
        var bodyHtmlWithMarkers = ArticleMarkdownService.BuildNoteClipboardHtml(article);
        var keptMarkers = ArticleMarkdownService.FindRemainingMarkers(bodyWithMarkers, article);

        if (!string.IsNullOrWhiteSpace(bodyWithMarkers))
        {
            var textPayload = JsonSerializer.Serialize(bodyWithMarkers);
            var htmlPayload = JsonSerializer.Serialize(bodyHtmlWithMarkers);
            await webView.ExecuteScriptAsync($$"""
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
            await Task.Delay(350, ct);
            Log($"本文を反映しました（{bodyWithMarkers.Length}文字 / 挿入位置マーカー {keptMarkers.Count}件を独立段落として維持）。");
        }
        else
        {
            Log("反映する本文がありませんでした。");
        }

        if (keptMarkers.Count > 0)
        {
            Log("右側の各イラストの「コピー」ボタンを押すと、該当マーカーをハイライト検索しつつ画像をコピーできます。");
        }

        if (article.Illustrations.Any(i => i.IsEyecatch))
        {
            Log("アイキャッチ画像は本文マーカーとは分離しています。従来どおりnoteの見出し画像欄へ設定してください。");
        }

        Log("イラスト差し替え後、「投稿前確認」でマーカーの残存がないか確認のうえ、公開操作はご自身で行ってください。");
        return new NoteReflectionResult
        {
            Success = true,
            Summary = keptMarkers.Count > 0
                ? $"タイトル・本文（イラスト挿入位置マーカー {keptMarkers.Count}件を含む）をnoteへ反映しました。"
                : "タイトル・本文をnoteへ反映しました。内容を確認し、公開操作はご自身で行ってください。",
            Logs = logs
        };
    }

    public async Task<NotePrePublishCheckResult> CheckPrePublishAsync(
        CoreWebView2 webView,
        BlogArticle? article,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        try
        {
            var rawJson = await webView.ExecuteScriptAsync("""
(() => {
  const pm = document.querySelector('.ProseMirror[contenteditable="true"], [contenteditable="true"].ProseMirror');
  if (!pm) return JSON.stringify({ ok: false, bodyText: '' });
  return JSON.stringify({ ok: true, bodyText: pm.innerText || pm.textContent || '' });
})()
""");

            var dto = ParseScriptJson<EditorBodyDto>(rawJson);
            if (dto is null || !dto.Ok)
            {
                return new NotePrePublishCheckResult
                {
                    BodyRetrieved = false,
                    Summary = "noteの記事編集画面から本文を取得できなかったため、確認できませんでした。noteの記事編集画面を開いた状態で再度お試しください。"
                };
            }

            var remaining = ArticleMarkdownService.FindRemainingMarkers(dto.BodyText, article);
            if (remaining.Count == 0)
            {
                return new NotePrePublishCheckResult
                {
                    BodyRetrieved = true,
                    RemainingMarkers = remaining,
                    Summary = "本文中にイラスト挿入位置マーカーの残存はありません。内容をご確認のうえ、note上で公開・下書き保存操作を行ってください。"
                };
            }

            var sb = new StringBuilder();
            sb.AppendLine($"本文中にイラスト挿入位置マーカーが {remaining.Count} 件残っています:");
            foreach (var item in remaining)
            {
                var eyecatchTag = item.IsEyecatch ? " [アイキャッチ]" : string.Empty;
                sb.AppendLine($"・{item.MarkerToken} : {item.IllustrationTitle}{eyecatchTag}");
            }
            sb.Append("該当イラストの「コピー」ボタンで位置をハイライトし、画像へ差し替えてから再度確認してください。");

            return new NotePrePublishCheckResult
            {
                BodyRetrieved = true,
                RemainingMarkers = remaining,
                Summary = sb.ToString()
            };
        }
        catch (Exception ex)
        {
            return new NotePrePublishCheckResult
            {
                BodyRetrieved = false,
                Summary = $"noteの記事編集画面から本文を取得できませんでした: {ex.Message}"
            };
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

    private sealed class EditorCheckDto
    {
        public string Url { get; set; } = string.Empty;
        public bool HasTitle { get; set; }
        public bool HasEditor { get; set; }
    }

    private sealed class EditorBodyDto
    {
        public bool Ok { get; set; }
        public string BodyText { get; set; } = string.Empty;
    }
}
