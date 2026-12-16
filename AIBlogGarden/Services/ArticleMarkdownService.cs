using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using AIBlogGarden.Models;
using Markdig;

namespace AIBlogGarden.Services;

public sealed partial class ArticleMarkdownService
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .Build();

    private static readonly MarkdownPipeline NoteClipboardPipeline = new MarkdownPipelineBuilder()
        .UsePipeTables()
        .UseEmphasisExtras()
        .UseAutoLinks()
        .UseSoftlineBreakAsHardlineBreak()
        .Build();

    private readonly PortablePathService _paths;

    public ArticleMarkdownService(PortablePathService paths)
    {
        _paths = paths;
    }

    public static string BuildMarker(string slotId) => $"{{{{ILLUSTRATION:{slotId}}}}}";

    /// <summary>
    /// Inserts an illustration marker into Markdown after a matching heading/line, or appends cleanly.
    /// </summary>
    public static string InsertMarkerInMarkdown(string markdown, string slotId, string? insertAfterHint, bool isEyecatch = false)
    {
        var marker = BuildMarker(slotId);
        if (markdown.Contains(marker, StringComparison.Ordinal))
        {
            return markdown;
        }

        if (isEyecatch)
        {
            return $"{marker}\n\n{markdown.TrimStart()}";
        }

        var normalized = markdown.Replace("\r\n", "\n");
        var lines = normalized.Split('\n').ToList();

        if (!string.IsNullOrWhiteSpace(insertAfterHint))
        {
            var hintClean = insertAfterHint.Trim().TrimStart('#', ' ', '　');
            for (var i = 0; i < lines.Count; i++)
            {
                var lineClean = lines[i].Trim().TrimStart('#', ' ', '　');
                if (lineClean.Length > 0 &&
                    (lineClean.Contains(hintClean, StringComparison.OrdinalIgnoreCase) ||
                     hintClean.Contains(lineClean, StringComparison.OrdinalIgnoreCase) && lineClean.Length >= 4))
                {
                    // Insert after the paragraph or heading block
                    var insertIndex = i + 1;
                    while (insertIndex < lines.Count && !string.IsNullOrWhiteSpace(lines[insertIndex]))
                    {
                        insertIndex++;
                    }

                    lines.Insert(insertIndex, string.Empty);
                    lines.Insert(insertIndex + 1, marker);
                    lines.Insert(insertIndex + 2, string.Empty);
                    return CollapseExtraBlankLines(string.Join("\n", lines));
                }
            }
        }

        // Fallback: append at the end
        return CollapseExtraBlankLines($"{normalized.TrimEnd()}\n\n{marker}\n");
    }

    public static string RemoveMarkerFromMarkdown(string markdown, string slotId)
    {
        var marker = BuildMarker(slotId);
        var normalized = markdown.Replace("\r\n", "\n");
        var removed = normalized.Replace(marker, string.Empty, StringComparison.Ordinal);
        return CollapseExtraBlankLines(removed);
    }

    /// <summary>
    /// Exports a standard, app-independent Markdown document where illustration markers are replaced
    /// with standard Markdown image links ![caption](images/file.png).
    /// </summary>
    public string BuildStandaloneMarkdown(BlogArticle article, SeriesProject? series = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {article.DisplayTitle}");
        sb.AppendLine();

        if (series is not null)
        {
            var ep = article.EpisodeNumber.HasValue ? $" 第{article.EpisodeNumber}話" : string.Empty;
            sb.AppendLine($"> 連載: {series.DisplayTitle}{ep}");
            sb.AppendLine();
        }

        if (article.Tags.Count > 0)
        {
            sb.AppendLine(string.Join(" ", article.Tags.Select(t => t.StartsWith('#') ? t : $"#{t}")));
            sb.AppendLine();
        }

        var slotMap = article.Illustrations.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        var replaced = MarkerRegex().Replace(article.BodyMarkdown ?? string.Empty, match =>
        {
            var slotId = match.Groups[1].Value;
            if (!slotMap.TryGetValue(slotId, out var slot))
            {
                return string.Empty;
            }

            if (!string.IsNullOrWhiteSpace(slot.SelectedImageRelativePath))
            {
                var rel = slot.SelectedImageRelativePath.Replace('\\', '/');
                var alt = string.IsNullOrWhiteSpace(slot.Caption) ? slot.Title : slot.Caption;
                var mdImg = $"![{EscapeMarkdownAlt(alt)}]({rel})";
                return string.IsNullOrWhiteSpace(slot.Caption)
                    ? mdImg
                    : $"{mdImg}\n*{slot.Caption}*";
            }

            return $"> [イラスト未生成: {slot.Title} — {slot.PlacementDescription}]";
        });

        sb.AppendLine(replaced.Trim());
        return sb.ToString();
    }

    /// <summary>
    /// Builds plain-text Markdown for note.com editor reflection/copy while preserving inline illustration
    /// markers ({{ILLUSTRATION:id}}) as standalone paragraphs and flattening nested blockquote constructs
    /// (such as lists inside blockquotes) that note.com's ProseMirror schema drops.
    /// Eyecatch markers are excluded so eyecatch images stay cleanly separated from body marker management.
    /// </summary>
    public static string BuildNoteBodyMarkdownWithMarkers(BlogArticle article)
    {
        var withMarkers = PrepareNoteMarkdownCore(article);
        return NormalizeBlockquotesForNote(withMarkers, forHtmlRendering: false);
    }

    /// <summary>
    /// Builds clean, note.com ProseMirror-compatible HTML for clipboard (CF_HTML) and paste-event
    /// reflection. Keeps body {{ILLUSTRATION:id}} markers as standalone paragraphs and flattens nested
    /// lists/headings inside blockquotes into valid &lt;blockquote&gt;&lt;p&gt;...&lt;br /&gt;...&lt;/p&gt;&lt;/blockquote&gt;
    /// so note.com never produces empty blockquotes.
    /// </summary>
    public static string BuildNoteClipboardHtml(BlogArticle article)
    {
        var withMarkers = PrepareNoteMarkdownCore(article);
        var normalized = NormalizeBlockquotesForNote(withMarkers, forHtmlRendering: true);
        var html = Markdown.ToHtml(normalized, NoteClipboardPipeline);

        // note.com editor body supports h2 (大見出し) and h3 (小見出し); normalize h1/h4-h6 cleanly
        html = H1OpenRegex().Replace(html, "<h2>");
        html = H1CloseRegex().Replace(html, "</h2>");
        html = H4To6OpenRegex().Replace(html, "<h3>");
        html = H4To6CloseRegex().Replace(html, "</h3>");
        return html.Trim();
    }

    /// <summary>
    /// Wraps an HTML fragment in a valid Windows CF_HTML UTF-8 byte buffer using exact UTF-8 byte offsets
    /// (preventing Japanese text truncation or mojibake on Windows Clipboard).
    /// </summary>
    public static byte[] BuildWindowsCfHtmlBytes(string htmlFragment)
    {
        const string headerTemplate =
            "Version:0.9\r\n" +
            "StartHTML:0000000000\r\n" +
            "EndHTML:0000000000\r\n" +
            "StartFragment:0000000000\r\n" +
            "EndFragment:0000000000\r\n";

        const string prefix = "<html>\r\n<head><meta charset=\"utf-8\"></head>\r\n<body>\r\n<!--StartFragment-->";
        const string suffix = "<!--EndFragment-->\r\n</body>\r\n</html>\r\n";

        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        int headerLen = utf8.GetByteCount(headerTemplate);
        byte[] prefixBytes = utf8.GetBytes(prefix);
        byte[] fragmentBytes = utf8.GetBytes(htmlFragment);
        byte[] suffixBytes = utf8.GetBytes(suffix);

        int startHtml = headerLen;
        int startFragment = startHtml + prefixBytes.Length;
        int endFragment = startFragment + fragmentBytes.Length;
        int endHtml = endFragment + suffixBytes.Length;

        string header = string.Format(
            System.Globalization.CultureInfo.InvariantCulture,
            "Version:0.9\r\nStartHTML:{0:D10}\r\nEndHTML:{1:D10}\r\nStartFragment:{2:D10}\r\nEndFragment:{3:D10}\r\n",
            startHtml,
            endHtml,
            startFragment,
            endFragment);

        byte[] headerBytes = utf8.GetBytes(header);
        var result = new byte[headerBytes.Length + prefixBytes.Length + fragmentBytes.Length + suffixBytes.Length];
        int offset = 0;
        Buffer.BlockCopy(headerBytes, 0, result, offset, headerBytes.Length);
        offset += headerBytes.Length;
        Buffer.BlockCopy(prefixBytes, 0, result, offset, prefixBytes.Length);
        offset += prefixBytes.Length;
        Buffer.BlockCopy(fragmentBytes, 0, result, offset, fragmentBytes.Length);
        offset += fragmentBytes.Length;
        Buffer.BlockCopy(suffixBytes, 0, result, offset, suffixBytes.Length);
        return result;
    }

    private static string PrepareNoteMarkdownCore(BlogArticle article)
    {
        var eyecatchIds = article.Illustrations
            .Where(s => s.IsEyecatch)
            .Select(s => s.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var body = (article.BodyMarkdown ?? string.Empty).Replace("\r\n", "\n");
        var processed = MarkerRegex().Replace(body, match =>
        {
            var slotId = match.Groups[1].Value;
            if (eyecatchIds.Contains(slotId))
            {
                return string.Empty;
            }

            return $"\n\n{BuildMarker(slotId)}\n\n";
        });

        return CollapseExtraBlankLines(processed);
    }

    /// <summary>
    /// note.com's ProseMirror blockquote schema only supports paragraph text and forbids nested
    /// lists (&lt;ol&gt;/&lt;ul&gt;), headings (&lt;h2&gt;), and nested blockquotes inside &lt;blockquote&gt;.
    /// When nested lists appear inside a Markdown quote (e.g. "&gt; 1. ..."), note.com drops the
    /// invalid child nodes and produces an empty blockquote. This normalizer flattens nested
    /// block constructs inside quote lines while preserving all text and ordering.
    /// </summary>
    internal static string NormalizeBlockquotesForNote(string markdown, bool forHtmlRendering)
    {
        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        var output = new List<string>(lines.Length);
        bool inCodeFence = false;

        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                inCodeFence = !inCodeFence;
                output.Add(line);
                continue;
            }

            if (inCodeFence || !IsBlockquoteLine(line))
            {
                output.Add(line);
                continue;
            }

            // Collect contiguous blockquote lines
            var quoteLines = new List<string>();
            while (i < lines.Length && IsBlockquoteLine(lines[i]))
            {
                quoteLines.Add(StripAllQuotePrefixes(lines[i]));
                i++;
            }
            i--; // compensate for outer loop increment

            // Trim leading/trailing empty lines inside quote
            while (quoteLines.Count > 0 && string.IsNullOrWhiteSpace(quoteLines[0]))
            {
                quoteLines.RemoveAt(0);
            }
            while (quoteLines.Count > 0 && string.IsNullOrWhiteSpace(quoteLines[^1]))
            {
                quoteLines.RemoveAt(quoteLines.Count - 1);
            }

            foreach (var inner in quoteLines)
            {
                if (string.IsNullOrWhiteSpace(inner))
                {
                    output.Add(">");
                    continue;
                }

                output.Add("> " + FlattenBlockSyntaxInsideQuoteLine(inner, forHtmlRendering));
            }
        }

        return CollapseExtraBlankLines(string.Join("\n", output));
    }

    private static bool IsBlockquoteLine(string line) =>
        line.TrimStart().StartsWith('>');

    private static string StripAllQuotePrefixes(string line)
    {
        var current = line.TrimStart();
        while (current.StartsWith('>'))
        {
            current = current[1..];
            if (current.StartsWith(' '))
            {
                current = current[1..];
            }
            current = current.TrimStart();
        }
        return current;
    }

    private static string FlattenBlockSyntaxInsideQuoteLine(string innerLine, bool forHtmlRendering)
    {
        var trimmed = innerLine.TrimStart();

        // Ordered list inside blockquote: "1. text" -> escaped "1\. text" for Markdig HTML (<p>1. text</p>)
        // or "1．text" for plain-text paste so note.com does not parse it as an invalid nested <ol>.
        var orderedMatch = QuoteOrderedListRegex().Match(trimmed);
        if (orderedMatch.Success)
        {
            var num = orderedMatch.Groups[1].Value;
            var rest = orderedMatch.Groups[2].Value;
            return forHtmlRendering ? $@"{num}\. {rest}" : $"{num}．{rest}";
        }

        // Unordered list inside blockquote: "- text" / "* text" / "+ text" -> "・text"
        var unorderedMatch = QuoteUnorderedListRegex().Match(trimmed);
        if (unorderedMatch.Success)
        {
            return $"・{unorderedMatch.Groups[1].Value}";
        }

        // Heading inside blockquote: "## Title" -> "**Title**"
        var headingMatch = QuoteHeadingRegex().Match(trimmed);
        if (headingMatch.Success)
        {
            var title = headingMatch.Groups[1].Value.Trim();
            return title.StartsWith("**", StringComparison.Ordinal) ? title : $"**{title}**";
        }

        return innerLine;
    }

    /// <summary>
    /// Scans text retrieved from note.com's editor and reports any remaining {{ILLUSTRATION:id}} markers
    /// along with their matching illustration metadata.
    /// </summary>
    public static List<NotePrePublishCheckItem> FindRemainingMarkers(string noteBodyText, BlogArticle? article)
    {
        var results = new List<NotePrePublishCheckItem>();
        if (string.IsNullOrWhiteSpace(noteBodyText))
        {
            return results;
        }

        var slotMap = article?.Illustrations
            .GroupBy(s => s.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase)
            ?? new Dictionary<string, IllustrationSlot>(StringComparer.OrdinalIgnoreCase);

        foreach (Match match in MarkerRegex().Matches(noteBodyText))
        {
            var slotId = match.Groups[1].Value;
            var markerToken = match.Value;
            if (slotMap.TryGetValue(slotId, out var slot))
            {
                var title = string.IsNullOrWhiteSpace(slot.Title) ? slot.Id : slot.Title;
                results.Add(new NotePrePublishCheckItem(slotId, markerToken, title, IsRegistered: true, slot.IsEyecatch));
            }
            else
            {
                results.Add(new NotePrePublishCheckItem(slotId, markerToken, "(現在の記事に未登録のイラスト)", IsRegistered: false, IsEyecatch: false));
            }
        }

        return results;
    }

    /// <summary>
    /// Splits article body into ordered Markdown text segments and resolved illustration image blocks.
    /// </summary>
    public List<NoteContentBlock> BuildNoteContentBlocks(BlogArticle article)
    {
        var blocks = new List<NoteContentBlock>();
        var slotMap = article.Illustrations.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        var body = (article.BodyMarkdown ?? string.Empty).Replace("\r\n", "\n");
        var lastIndex = 0;

        foreach (Match match in MarkerRegex().Matches(body))
        {
            if (match.Index > lastIndex)
            {
                var textSlice = body[lastIndex..match.Index].Trim();
                if (!string.IsNullOrWhiteSpace(textSlice))
                {
                    blocks.Add(new NoteContentBlock
                    {
                        Kind = NoteContentBlockKind.MarkdownText,
                        Text = textSlice
                    });
                }
            }

            var slotId = match.Groups[1].Value;
            if (slotMap.TryGetValue(slotId, out var slot) &&
                !string.IsNullOrWhiteSpace(slot.SelectedImageRelativePath))
            {
                var absPath = _paths.ResolveArticleRelativePath(article.FolderName, slot.SelectedImageRelativePath);
                if (File.Exists(absPath))
                {
                    blocks.Add(new NoteContentBlock
                    {
                        Kind = NoteContentBlockKind.Image,
                        AbsoluteImagePath = absPath,
                        Caption = slot.Caption,
                        SlotId = slot.Id
                    });
                }
            }

            lastIndex = match.Index + match.Length;
        }

        if (lastIndex < body.Length)
        {
            var trailing = body[lastIndex..].Trim();
            if (!string.IsNullOrWhiteSpace(trailing))
            {
                blocks.Add(new NoteContentBlock
                {
                    Kind = NoteContentBlockKind.MarkdownText,
                    Text = trailing
                });
            }
        }

        // Also include any generated illustrations that weren't explicitly placed via marker in body
        var referencedIds = MarkerRegex().Matches(body).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var orphan in article.Illustrations.OrderBy(i => i.Order))
        {
            if (referencedIds.Contains(orphan.Id) || string.IsNullOrWhiteSpace(orphan.SelectedImageRelativePath))
            {
                continue;
            }

            var absPath = _paths.ResolveArticleRelativePath(article.FolderName, orphan.SelectedImageRelativePath);
            if (!File.Exists(absPath))
            {
                continue;
            }

            var block = new NoteContentBlock
            {
                Kind = NoteContentBlockKind.Image,
                AbsoluteImagePath = absPath,
                Caption = orphan.Caption,
                SlotId = orphan.Id
            };

            if (orphan.IsEyecatch)
            {
                blocks.Insert(0, block);
            }
            else
            {
                blocks.Add(block);
            }
        }

        return blocks;
    }

    /// <summary>
    /// Renders a complete, self-contained HTML preview of the article with integrated illustrations.
    /// Uses data URIs when embedImagesAsDataUri=true (for WebView2 NavigateToString), or relative paths when exporting preview.html.
    /// </summary>
    public string BuildPreviewHtml(BlogArticle article, SeriesProject? series, bool embedImagesAsDataUri)
    {
        var slotMap = article.Illustrations.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        var body = (article.BodyMarkdown ?? string.Empty).Replace("\r\n", "\n");
        var referencedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Replace markers with unique HTML placeholder tokens before Markdig rendering
        var placeholderHtmlMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var preprocessed = MarkerRegex().Replace(body, match =>
        {
            var slotId = match.Groups[1].Value;
            referencedIds.Add(slotId);
            var token = $"AIBG_ILLUSTRATION_PLACEHOLDER_{placeholderHtmlMap.Count}_TOKEN";

            if (slotMap.TryGetValue(slotId, out var slot))
            {
                placeholderHtmlMap[token] = RenderIllustrationFigureHtml(article, slot, embedImagesAsDataUri);
            }
            else
            {
                placeholderHtmlMap[token] = $"""<div class="ill-missing">未登録のイラスト枠: {WebUtility.HtmlEncode(slotId)}</div>""";
            }

            return $"\n\n{token}\n\n";
        });

        var renderedBodyHtml = Markdown.ToHtml(preprocessed, Pipeline);
        foreach (var (token, figureHtml) in placeholderHtmlMap)
        {
            renderedBodyHtml = renderedBodyHtml.Replace($"<p>{token}</p>", figureHtml, StringComparison.Ordinal);
            renderedBodyHtml = renderedBodyHtml.Replace(token, figureHtml, StringComparison.Ordinal);
        }

        // Eyecatch banner if any slot is marked as eyecatch and not already inside body
        var eyecatchHtml = string.Empty;
        var eyecatchSlot = article.Illustrations.FirstOrDefault(s => s.IsEyecatch);
        if (eyecatchSlot is not null && !referencedIds.Contains(eyecatchSlot.Id))
        {
            eyecatchHtml = RenderIllustrationFigureHtml(article, eyecatchSlot, embedImagesAsDataUri, isHeaderBanner: true);
        }

        // Append any unplaced slots at the bottom so user sees them in preview
        var extraFigures = new StringBuilder();
        foreach (var slot in article.Illustrations.OrderBy(i => i.Order))
        {
            if (referencedIds.Contains(slot.Id) || slot == eyecatchSlot)
            {
                continue;
            }
            extraFigures.AppendLine(RenderIllustrationFigureHtml(article, slot, embedImagesAsDataUri));
        }

        var seriesBadge = series is null
            ? string.Empty
            : $"""<div class="series-pill">📚 {WebUtility.HtmlEncode(series.DisplayTitle)}{(article.EpisodeNumber.HasValue ? $" ・ 第{article.EpisodeNumber}話" : "")}</div>""";

        var tagsHtml = article.Tags.Count == 0
            ? string.Empty
            : $"""<div class="tags">{string.Join("", article.Tags.Select(t => $"<span class=\"tag\">#{WebUtility.HtmlEncode(t.TrimStart('#'))}</span>"))}</div>""";

        var wordCount = CountReadableChars(body);

        return $$"""
<!DOCTYPE html>
<html lang="ja">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width, initial-scale=1" />
<title>{{WebUtility.HtmlEncode(article.DisplayTitle)}}</title>
<style>
  :root {
    --bg: #ffffff;
    --page-bg: #f6f8f7;
    --text: #1f2937;
    --muted: #64748b;
    --accent: #2e7d5b;
    --accent-soft: #e9f5ef;
    --border: #e5e7eb;
  }
  * { box-sizing: border-box; }
  body {
    margin: 0;
    padding: 32px 20px 72px;
    background: var(--page-bg);
    color: var(--text);
    font-family: "Yu Gothic UI", "Hiragino Kaku Gothic ProN", "Meiryo", sans-serif;
    line-height: 1.9;
    font-size: 16px;
  }
  .sheet {
    max-width: 720px;
    margin: 0 auto;
    background: var(--bg);
    border-radius: 16px;
    padding: 44px 48px 56px;
    box-shadow: 0 8px 30px rgba(15, 23, 42, 0.06);
    border: 1px solid var(--border);
  }
  .series-pill {
    display: inline-block;
    background: var(--accent-soft);
    color: var(--accent);
    font-weight: 600;
    font-size: 13px;
    padding: 4px 12px;
    border-radius: 999px;
    margin-bottom: 14px;
  }
  h1.article-title {
    font-size: 30px;
    line-height: 1.4;
    margin: 0 0 12px;
    font-weight: 800;
    color: #0f172a;
  }
  .meta {
    font-size: 13px;
    color: var(--muted);
    margin-bottom: 24px;
    display: flex;
    gap: 16px;
    flex-wrap: wrap;
  }
  .tags {
    display: flex;
    gap: 8px;
    flex-wrap: wrap;
    margin-bottom: 28px;
  }
  .tag {
    background: #f1f5f9;
    color: #475569;
    font-size: 12px;
    padding: 3px 10px;
    border-radius: 999px;
  }
  .article-body h2 {
    font-size: 22px;
    margin: 38px 0 14px;
    padding-bottom: 8px;
    border-bottom: 2px solid var(--accent-soft);
    color: #0f172a;
  }
  .article-body h3 {
    font-size: 18px;
    margin: 28px 0 10px;
    color: #1e293b;
  }
  .article-body p {
    margin: 0 0 18px;
  }
  .article-body blockquote {
    margin: 20px 0;
    padding: 12px 18px;
    border-left: 4px solid var(--accent);
    background: #f8fafc;
    color: #475569;
    border-radius: 0 8px 8px 0;
  }
  .article-body pre {
    background: #0f172a;
    color: #e2e8f0;
    padding: 16px;
    border-radius: 10px;
    overflow-x: auto;
    font-size: 13.5px;
    line-height: 1.6;
  }
  .article-body code {
    background: #f1f5f9;
    padding: 2px 6px;
    border-radius: 4px;
    font-family: Consolas, monospace;
    font-size: 0.92em;
  }
  .article-body pre code {
    background: transparent;
    padding: 0;
  }
  .article-body ul, .article-body ol {
    padding-left: 24px;
    margin: 0 0 18px;
  }
  .article-body hr {
    border: none;
    border-top: 1px solid var(--border);
    margin: 32px 0;
  }
  figure.ill-figure {
    margin: 28px 0;
    text-align: center;
  }
  figure.ill-figure.eyecatch {
    margin: 0 0 28px;
  }
  figure.ill-figure img {
    max-width: 100%;
    height: auto;
    border-radius: 12px;
    box-shadow: 0 4px 18px rgba(15, 23, 42, 0.08);
    display: block;
    margin: 0 auto;
  }
  figure.ill-figure figcaption {
    margin-top: 10px;
    font-size: 13px;
    color: var(--muted);
  }
  .ill-placeholder {
    margin: 24px 0;
    padding: 22px 24px;
    border: 2px dashed #cbd5e1;
    border-radius: 12px;
    background: #f8fafc;
    color: #475569;
  }
  .ill-placeholder-title {
    font-weight: 700;
    color: var(--accent);
    margin-bottom: 6px;
    font-size: 14px;
  }
  .ill-placeholder-prompt {
    font-size: 13px;
    color: #64748b;
    margin-top: 4px;
  }
  .ill-missing {
    padding: 12px 16px;
    background: #fef2f2;
    color: #991b1b;
    border-radius: 8px;
    font-size: 13px;
  }
  @media (max-width: 680px) {
    .sheet { padding: 24px 20px; }
    h1.article-title { font-size: 24px; }
  }
</style>
</head>
<body>
  <article class="sheet">
    {{eyecatchHtml}}
    {{seriesBadge}}
    <h1 class="article-title">{{WebUtility.HtmlEncode(article.DisplayTitle)}}</h1>
    <div class="meta">
      <span>更新: {{article.UpdatedAt:yyyy/MM/dd HH:mm}}</span>
      <span>文字数目安: 約{{wordCount:N0}}文字</span>
      <span>イラスト: {{article.Illustrations.Count(i => i.HasImage)}} / {{article.Illustrations.Count}} 生成済み</span>
    </div>
    {{tagsHtml}}
    <div class="article-body">
      {{renderedBodyHtml}}
      {{extraFigures}}
    </div>
  </article>
</body>
</html>
""";
    }

    private string RenderIllustrationFigureHtml(BlogArticle article, IllustrationSlot slot, bool embedAsDataUri, bool isHeaderBanner = false)
    {
        if (!string.IsNullOrWhiteSpace(slot.SelectedImageRelativePath))
        {
            var absPath = _paths.ResolveArticleRelativePath(article.FolderName, slot.SelectedImageRelativePath);
            if (File.Exists(absPath))
            {
                string src;
                if (embedAsDataUri)
                {
                    var bytes = File.ReadAllBytes(absPath);
                    var mime = GetMimeType(absPath);
                    src = $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
                }
                else
                {
                    src = slot.SelectedImageRelativePath.Replace('\\', '/');
                }

                var captionHtml = string.IsNullOrWhiteSpace(slot.Caption)
                    ? string.Empty
                    : $"<figcaption>{WebUtility.HtmlEncode(slot.Caption)}</figcaption>";
                var css = isHeaderBanner ? "ill-figure eyecatch" : "ill-figure";
                return $"""<figure class="{css}"><img src="{src}" alt="{WebUtility.HtmlEncode(slot.Title)}" />{captionHtml}</figure>""";
            }
        }

        return $"""
<div class="ill-placeholder">
  <div class="ill-placeholder-title">🎨 イラスト枠 [{WebUtility.HtmlEncode(slot.StatusDisplayName)}] : {WebUtility.HtmlEncode(slot.Title)}</div>
  <div>挿入位置: {WebUtility.HtmlEncode(slot.PlacementDescription)}</div>
  <div class="ill-placeholder-prompt">作画指示: {WebUtility.HtmlEncode(slot.Prompt)}</div>
</div>
""";
    }

    public static string GetMimeType(string filePath)
    {
        return Path.GetExtension(filePath).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            _ => "image/png"
        };
    }

    public static int CountReadableChars(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return 0;
        }

        var withoutMarkers = MarkerRegex().Replace(text, string.Empty);
        return withoutMarkers.Count(c => !char.IsWhiteSpace(c));
    }

    private static string EscapeMarkdownAlt(string text) =>
        text.Replace("[", "\\[").Replace("]", "\\]").Replace("\r", "").Replace("\n", " ");

    private static string CollapseExtraBlankLines(string text) =>
        TripleNewLineRegex().Replace(text, "\n\n").Trim();

    [GeneratedRegex(@"\{\{ILLUSTRATION:([A-Za-z0-9_\-]+)\}\}")]
    public static partial Regex MarkerRegex();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex TripleNewLineRegex();

    [GeneratedRegex(@"^(\d+)\.\s+(.*)$")]
    private static partial Regex QuoteOrderedListRegex();

    [GeneratedRegex(@"^[-*+]\s+(.*)$")]
    private static partial Regex QuoteUnorderedListRegex();

    [GeneratedRegex(@"^#{1,6}\s+(.*)$")]
    private static partial Regex QuoteHeadingRegex();

    [GeneratedRegex(@"<h1\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex H1OpenRegex();

    [GeneratedRegex(@"</h1>", RegexOptions.IgnoreCase)]
    private static partial Regex H1CloseRegex();

    [GeneratedRegex(@"<h[4-6]\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex H4To6OpenRegex();

    [GeneratedRegex(@"</h[4-6]>", RegexOptions.IgnoreCase)]
    private static partial Regex H4To6CloseRegex();
}
