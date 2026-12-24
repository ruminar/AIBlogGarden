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
/// Reflects the full article (title, eyecatch image, Markdown body, inline images, and captions)
/// into the currently open note.com editor inside WebView2 without ever touching or altering
/// note.com's own "下書き保存" or "公開に進む" buttons.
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
            Log("noteの記事編集画面（エディタ）が検出できませんでした。");
            return new NoteReflectionResult
            {
                Success = false,
                Summary = "note.comの記事編集画面を開いてログインした状態で実行してください（右側の折りたたみ内にある手動コピー支援も利用できます）。",
                Logs = logs
            };
        }

        Log($"note編集画面を検出しました ({check.Url})");

        // 2. Build expected model (also validates generated image paths)
        var expected = _markdownService.BuildNoteExpectedVerificationModel(article);

        // 3. Set article title via native React textarea setter
        if (check.HasTitle && !string.IsNullOrWhiteSpace(expected.ExpectedTitle))
        {
            await WebView2NoteBrowserAutomation.SetTitleCoreAsync(webView, expected.ExpectedTitle, ct);
            Log($"タイトルを反映しました: {expected.ExpectedTitle}");
        }

        // 4. Reliably clear existing ProseMirror body via Selection + CDP Backspace
        if (clearExistingBody)
        {
            await WebView2NoteBrowserAutomation.ClearEditorBodyCoreAsync(webView, ct);
            Log("既存本文をクリアしました。");
        }

        // 5. Upload eyecatch image if present and ready
        if (expected.Eyecatch is not null)
        {
            Log($"見出し画像（アイキャッチ）「{expected.Eyecatch.Title}」を反映中...");
            var eyeReplaced = await WebView2NoteBrowserAutomation.UploadEyecatchImageCoreAsync(
                webView,
                expected.Eyecatch.AbsoluteImagePath,
                replaceExisting: true,
                ct);
            Log(eyeReplaced
                ? "見出し画像を反映しました。"
                : "見出し画像は既に設定済みのため維持しました（差し替える場合は note 上で見出し画像を削除してから再反映してください）。");
        }

        // 6. Sequentially insert body text segments & inline images (+ captions) in exact order
        var bodyBlocks = _markdownService.BuildNoteBodyBlocksExcludingEyecatch(article);
        int insertedImages = 0;
        foreach (var block in bodyBlocks)
        {
            ct.ThrowIfCancellationRequested();
            if (block.Kind == NoteContentBlockKind.MarkdownText)
            {
                var html = ArticleMarkdownService.BuildNoteClipboardHtmlFromMarkdownSegment(block.Text);
                var plain = ArticleMarkdownService.NormalizeBlockquotesForNote(block.Text, forHtmlRendering: false);
                await WebView2NoteBrowserAutomation.InsertBodyHtmlSegmentCoreAsync(webView, html, plain, ct);
            }
            else if (block.Kind == NoteContentBlockKind.Image)
            {
                if (!string.IsNullOrWhiteSpace(block.AbsoluteImagePath))
                {
                    insertedImages++;
                    Log($"本文挿絵 {insertedImages}枚目を挿入中...");
                    await WebView2NoteBrowserAutomation.InsertInlineImageCoreAsync(webView, block.AbsoluteImagePath, block.Caption, ct);
                    Log($"本文挿絵 {insertedImages}枚目を挿入しました{(string.IsNullOrWhiteSpace(block.Caption) ? string.Empty : "（キャプション設定済み）")}。");
                }
                else
                {
                    var slotTitle = article.Illustrations.FirstOrDefault(s => string.Equals(s.Id, block.SlotId, StringComparison.OrdinalIgnoreCase))?.Title;
                    Log($"⚠ 未生成のイラスト枠をスキップしました（{slotTitle ?? block.SlotId ?? "不明"}）。");
                }
            }
        }

        var currentEditorUrl = webView.Source;

        // 7. Automatic post-reflection integrity check (read-only)
        string verificationSuffix = string.Empty;
        if (expected.MissingAssetErrors.Count == 0)
        {
            var snapshot = await WebView2NoteBrowserAutomation.CaptureEditorSnapshotCoreAsync(webView, ct);
            var validation = ArticleMarkdownService.ValidateEditorSnapshot(expected, snapshot, article);
            if (validation.IsValid)
            {
                Log("✅ 反映後の整合性チェックに合格しました（本文・見出し画像・挿絵の件数/順序・キャプション一致）。");
                verificationSuffix = "整合性チェックも合格しています。";
            }
            else
            {
                var errText = string.Join(" / ", validation.Errors);
                Log($"⚠ 反映後チェックで差異を検出しました: {errText}");
                verificationSuffix = $"※確認点: {errText}";
            }
        }
        else
        {
            Log($"⚠ 未生成のイラストがあるため一部画像をスキップしました: {string.Join(" / ", expected.MissingAssetErrors)}");
            verificationSuffix = "（※未生成イラストはスキップしました）";
        }

        Log("内容をご確認のうえ、note 画面の「下書き保存」または「公開に進む」をご自身で操作してください。");

        return new NoteReflectionResult
        {
            Success = true,
            EditorUrl = currentEditorUrl,
            Summary = $"タイトル・本文・画像（挿絵 {insertedImages}枚{(expected.Eyecatch is not null ? "＋見出し画像" : string.Empty)}）を note エディタへ反映しました。{verificationSuffix}\n内容を確認後、note の「下書き保存」または「公開に進む」を行ってください。",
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
