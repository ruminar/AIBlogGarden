using System.IO;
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
}

/// <summary>
/// Reflects article title, Markdown body, and generated illustrations into note.com's
/// React + ProseMirror editor inside WebView2.
/// Strictly stops after reflecting the draft — publishing is always performed by the human user.
/// </summary>
public sealed class NoteBlogPublisher : IBlogPublisher
{
    private readonly ArticleMarkdownService _markdownService;

    public string PlatformId => "note";
    public string DisplayName => "note (note.com)";
    public string DefaultEditorUrl => "https://note.com/notes/new";

    public NoteBlogPublisher(ArticleMarkdownService markdownService)
    {
        _markdownService = markdownService;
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
            Log("noteの記事編集画面（ProseMirrorエディタ）が検出できませんでした。");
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

        // 3. Focus ProseMirror & optionally clear existing body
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

        // 4. Sequentially inject text & illustration blocks
        var blocks = _markdownService.BuildNoteContentBlocks(article);
        Log($"反映ブロック数: {blocks.Count}（テキスト {blocks.Count(b => b.Kind == NoteContentBlockKind.MarkdownText)} / イラスト {blocks.Count(b => b.Kind == NoteContentBlockKind.Image)}）");

        var textIndex = 0;
        var imgIndex = 0;

        for (var i = 0; i < blocks.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var block = blocks[i];

            if (block.Kind == NoteContentBlockKind.MarkdownText)
            {
                textIndex++;
                var textPayload = JsonSerializer.Serialize(block.Text);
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
                Log($"本文ブロック {textIndex} を反映しました（{block.Text.Length}文字）。");
                await Task.Delay(350, ct);
            }
            else if (block.Kind == NoteContentBlockKind.Image && !string.IsNullOrWhiteSpace(block.AbsoluteImagePath) && File.Exists(block.AbsoluteImagePath))
            {
                imgIndex++;
                var bytes = await File.ReadAllBytesAsync(block.AbsoluteImagePath, ct);
                var b64 = Convert.ToBase64String(bytes);
                var fileName = Path.GetFileName(block.AbsoluteImagePath);
                var mime = ArticleMarkdownService.GetMimeType(block.AbsoluteImagePath);

                var beforeImgCount = await GetProseMirrorImageCountAsync(webView);
                Log($"イラスト {imgIndex} ({fileName}) を貼り付け中...");

                var b64Json = JsonSerializer.Serialize(b64);
                var fileNameJson = JsonSerializer.Serialize(fileName);
                var mimeJson = JsonSerializer.Serialize(mime);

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

  const binary = atob({{b64Json}});
  const len = binary.length;
  const arr = new Uint8Array(len);
  for (let idx = 0; idx < len; idx++) arr[idx] = binary.charCodeAt(idx);
  const file = new File([arr], {{fileNameJson}}, { type: {{mimeJson}} });

  const dt = new DataTransfer();
  dt.items.add(file);

  const pasteEv = new ClipboardEvent('paste', {
    clipboardData: dt,
    bubbles: true,
    cancelable: true
  });
  pm.dispatchEvent(pasteEv);
  return true;
})()
""");

                // Wait for ProseMirror to insert and upload the image
                var uploaded = await WaitForImageIncreaseAsync(webView, beforeImgCount, ct);
                if (!uploaded)
                {
                    // Fallback: try synthetic DragEvent('drop')
                    await webView.ExecuteScriptAsync($$"""
(() => {
  const pm = document.querySelector('.ProseMirror[contenteditable="true"], [contenteditable="true"].ProseMirror');
  if (!pm) return false;
  const binary = atob({{b64Json}});
  const arr = new Uint8Array(binary.length);
  for (let idx = 0; idx < binary.length; idx++) arr[idx] = binary.charCodeAt(idx);
  const file = new File([arr], {{fileNameJson}}, { type: {{mimeJson}} });
  const dt = new DataTransfer();
  dt.items.add(file);
  pm.dispatchEvent(new DragEvent('drop', { dataTransfer: dt, bubbles: true, cancelable: true }));
  return true;
})()
""");
                    uploaded = await WaitForImageIncreaseAsync(webView, beforeImgCount, ct);
                }

                Log(uploaded
                    ? $"イラスト {imgIndex} の挿入を確認しました。"
                    : $"イラスト {imgIndex} の自動挿入を検出できませんでした（右側パネルの「画像をコピー」から Ctrl+V で貼り付け可能です）。");

                // Insert paragraph break after image so subsequent text starts cleanly below
                await InsertParagraphBreakAtEndAsync(webView);
                await Task.Delay(300, ct);
            }

            // Ensure paragraph separation between consecutive blocks
            if (i < blocks.Count - 1 && block.Kind == NoteContentBlockKind.MarkdownText)
            {
                await InsertParagraphBreakAtEndAsync(webView);
                await Task.Delay(150, ct);
            }
        }

        Log("反映処理が完了しました。内容を確認のうえ、下書き保存・公開操作はご自身で行ってください。");
        return new NoteReflectionResult
        {
            Success = true,
            Summary = "noteエディタへの反映が完了しました。内容を確認し、下書き保存または公開操作は人間が行ってください。",
            Logs = logs
        };
    }

    private static async Task InsertParagraphBreakAtEndAsync(CoreWebView2 webView)
    {
        await webView.ExecuteScriptAsync("""
(() => {
  const pm = document.querySelector('.ProseMirror[contenteditable="true"], [contenteditable="true"].ProseMirror');
  if (!pm) return;
  pm.focus();
  const sel = window.getSelection();
  const range = document.createRange();
  range.selectNodeContents(pm);
  range.collapse(false);
  sel.removeAllRanges();
  sel.addRange(range);
  pm.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', code: 'Enter', keyCode: 13, bubbles: true }));
})()
""");
    }

    private static async Task<int> GetProseMirrorImageCountAsync(CoreWebView2 webView)
    {
        var json = await webView.ExecuteScriptAsync("""
(() => {
  const pm = document.querySelector('.ProseMirror[contenteditable="true"], [contenteditable="true"].ProseMirror');
  return pm ? pm.querySelectorAll('img').length : 0;
})()
""");
        return int.TryParse(json, out var count) ? count : 0;
    }

    private static async Task<bool> WaitForImageIncreaseAsync(CoreWebView2 webView, int beforeCount, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 16; attempt++)
        {
            await Task.Delay(450, ct);
            var json = await webView.ExecuteScriptAsync("""
(() => {
  const pm = document.querySelector('.ProseMirror[contenteditable="true"], [contenteditable="true"].ProseMirror');
  if (!pm) return JSON.stringify({ count: 0, uploading: false });
  const imgs = Array.from(pm.querySelectorAll('img'));
  const uploading = imgs.some(img => !img.src || img.src.startsWith('blob:'));
  return JSON.stringify({ count: imgs.length, uploading });
})()
""");
            var state = ParseScriptJson<ImageStateDto>(json);
            if (state is not null && state.Count > beforeCount && !state.Uploading)
            {
                return true;
            }
        }

        var finalCount = await GetProseMirrorImageCountAsync(webView);
        return finalCount > beforeCount;
    }

    private static T? ParseScriptJson<T>(string rawExecuteScriptResult)
    {
        try
        {
            // ExecuteScriptAsync returns a JSON-encoded string when JS returns JSON.stringify(...)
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

    private sealed class ImageStateDto
    {
        public int Count { get; set; }
        public bool Uploading { get; set; }
    }
}
