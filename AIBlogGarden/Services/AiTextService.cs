using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AIBlogGarden.Models;

namespace AIBlogGarden.Services;

public interface ITextAiService
{
    Task<ArticleDraftResult> DraftArticleAsync(ArticleDraftRequest request, AppSettings settings, CancellationToken ct = default);
    Task<ArticleRevisionResult> ReviseArticleAsync(ArticleRevisionRequest request, AppSettings settings, CancellationToken ct = default);
    Task<IllustrationProposalResult> ProposeIllustrationsAsync(BlogArticle article, SeriesProject? series, IReadOnlyList<ReferenceAsset> availableAssets, AppSettings settings, CancellationToken ct = default);
    Task<EpisodeSummaryResult> GenerateEpisodeSummaryAsync(BlogArticle article, SeriesProject? series, AppSettings settings, CancellationToken ct = default);
    Task<TagSuggestionResult> SuggestTagsAsync(BlogArticle article, SeriesProject? series, int maxTags, AppSettings settings, CancellationToken ct = default);
    Task<AiDuplicateEvaluationResult> EvaluateDuplicateSimilarityAsync(BlogArticle targetArticle, IReadOnlyList<AiDuplicateCandidateInput> candidates, AppSettings settings, CancellationToken ct = default);
}

public sealed partial class AiTextService : ITextAiService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private const string DraftJsonSchema = """
{
  "type": "object",
  "properties": {
    "title": { "type": "string" },
    "bodyMarkdown": { "type": "string" },
    "summary": { "type": "string" },
    "keyEvents": { "type": "string" },
    "tags": { "type": "array", "items": { "type": "string" } }
  },
  "required": ["title", "bodyMarkdown", "summary", "keyEvents", "tags"]
}
""";

    private const string RevisionJsonSchema = """
{
  "type": "object",
  "properties": {
    "title": { "type": "string" },
    "revisedMarkdown": { "type": "string" },
    "changeNotes": { "type": "string" }
  },
  "required": ["title", "revisedMarkdown", "changeNotes"]
}
""";

    private const string IllustrationProposalJsonSchema = """
{
  "type": "object",
  "properties": {
    "proposals": {
      "type": "array",
      "items": {
        "type": "object",
        "properties": {
          "title": { "type": "string" },
          "isEyecatch": { "type": "boolean" },
          "placementDescription": { "type": "string" },
          "insertAfterHeadingOrLine": { "type": "string" },
          "purpose": { "type": "string" },
          "prompt": { "type": "string" },
          "caption": { "type": "string" },
          "aspectRatio": { "type": "string" },
          "suggestedReferenceAssetNames": { "type": "array", "items": { "type": "string" } }
        },
        "required": ["title", "isEyecatch", "placementDescription", "insertAfterHeadingOrLine", "purpose", "prompt", "caption", "aspectRatio", "suggestedReferenceAssetNames"]
      }
    }
  },
  "required": ["proposals"]
}
""";

    private const string SummaryJsonSchema = """
{
  "type": "object",
  "properties": {
    "summary": { "type": "string" },
    "keyEvents": { "type": "string" }
  },
  "required": ["summary", "keyEvents"]
}
""";

    private const string TagSuggestionJsonSchema = """
{
  "type": "object",
  "properties": {
    "tags": { "type": "array", "items": { "type": "string" } },
    "reason": { "type": "string" }
  },
  "required": ["tags", "reason"]
}
""";

    private const string DuplicateEvaluationJsonSchema = """
{
  "type": "object",
  "properties": {
    "judgments": {
      "type": "array",
      "items": {
        "type": "object",
        "properties": {
          "candidateId": { "type": "string" },
          "isContentDuplicate": { "type": "boolean" },
          "riskLevel": { "type": "string" },
          "reason": { "type": "string" }
        },
        "required": ["candidateId", "isContentDuplicate", "riskLevel", "reason"]
      }
    }
  },
  "required": ["judgments"]
}
""";

    private readonly AntigravityCliRunner _cliRunner;
    private readonly ISecretStore _secretStore;
    private readonly HttpClient _httpClient;

    public AiTextService(AntigravityCliRunner cliRunner, ISecretStore secretStore, HttpClient? httpClient = null)
    {
        _cliRunner = cliRunner;
        _secretStore = secretStore;
        _httpClient = httpClient ?? new HttpClient();
    }

    public async Task<ArticleDraftResult> DraftArticleAsync(ArticleDraftRequest request, AppSettings settings, CancellationToken ct = default)
    {
        var prompt = BuildDraftPrompt(request);
        var raw = await InvokeTextAiAsync(prompt, DraftJsonSchema, settings, ct);
        return ParseDraftResult(raw);
    }

    public async Task<ArticleRevisionResult> ReviseArticleAsync(ArticleRevisionRequest request, AppSettings settings, CancellationToken ct = default)
    {
        var prompt = BuildRevisionPrompt(request);
        var raw = await InvokeTextAiAsync(prompt, RevisionJsonSchema, settings, ct);
        return ParseRevisionResult(raw, !string.IsNullOrWhiteSpace(request.SelectedExcerpt), request.Title);
    }

    public async Task<IllustrationProposalResult> ProposeIllustrationsAsync(
        BlogArticle article,
        SeriesProject? series,
        IReadOnlyList<ReferenceAsset> availableAssets,
        AppSettings settings,
        CancellationToken ct = default)
    {
        var prompt = BuildIllustrationProposalPrompt(article, series, availableAssets);
        var raw = await InvokeTextAiAsync(prompt, IllustrationProposalJsonSchema, settings, ct);
        return ParseIllustrationProposalResult(raw);
    }

    public async Task<EpisodeSummaryResult> GenerateEpisodeSummaryAsync(
        BlogArticle article,
        SeriesProject? series,
        AppSettings settings,
        CancellationToken ct = default)
    {
        var prompt = BuildEpisodeSummaryPrompt(article, series);
        var raw = await InvokeTextAiAsync(prompt, SummaryJsonSchema, settings, ct);
        return ParseEpisodeSummaryResult(raw);
    }

    public async Task<TagSuggestionResult> SuggestTagsAsync(
        BlogArticle article,
        SeriesProject? series,
        int maxTags,
        AppSettings settings,
        CancellationToken ct = default)
    {
        var clampedMax = Math.Clamp(maxTags, 1, 10);
        var prompt = BuildTagSuggestionPrompt(article, series, clampedMax);
        var raw = await InvokeTextAiAsync(prompt, TagSuggestionJsonSchema, settings, ct);
        return ParseTagSuggestionResult(raw, clampedMax);
    }

    public async Task<AiDuplicateEvaluationResult> EvaluateDuplicateSimilarityAsync(
        BlogArticle targetArticle,
        IReadOnlyList<AiDuplicateCandidateInput> candidates,
        AppSettings settings,
        CancellationToken ct = default)
    {
        var prompt = BuildDuplicateEvaluationPrompt(targetArticle, candidates);
        var raw = await InvokeTextAiAsync(prompt, DuplicateEvaluationJsonSchema, settings, ct);
        return ParseDuplicateEvaluationResult(raw);
    }

    private async Task<string> InvokeTextAiAsync(string prompt, string jsonSchema, AppSettings settings, CancellationToken ct)
    {
        if (settings.TextAiProvider == TextAiProviderKind.AntigravityCli)
        {
            // Strictly uses Antigravity CLI subscription quota; NEVER silently falls back to pay-as-you-go API.
            var res = await _cliRunner.RunPromptAsync(
                settings,
                prompt,
                new AntigravityRunOptions
                {
                    JsonSchemaContent = jsonSchema,
                    TextOnlyStrictMode = true,
                    AllowImageGenerationTools = false
                },
                ct);

            if (!res.Success)
            {
                throw new InvalidOperationException(res.ErrorMessage ?? "Antigravity CLI の呼び出しに失敗しました（従量課金APIへの自動切替は行いません）。");
            }

            return !string.IsNullOrWhiteSpace(res.StructuredOutputJson)
                ? res.StructuredOutputJson
                : res.ResponseText;
        }

        // Pay-as-you-go Gemini REST API — executed ONLY when explicitly selected by the user in Settings.
        var apiKey = _secretStore.GetSecret(SecretKeys.GeminiApiKey)
                     ?? Environment.GetEnvironmentVariable("GEMINI_API_KEY");
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("Gemini API キーが未設定です。設定画面でAPIキーを登録するか、Antigravity CLI（Google AI Pro サブスクリプション枠）に切り替えてください。");
        }

        var model = string.IsNullOrWhiteSpace(settings.GeminiApiTextModel)
            ? "gemini-2.5-flash"
            : settings.GeminiApiTextModel.Trim();

        var url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:generateContent";
        var payload = new
        {
            contents = new[]
            {
                new
                {
                    role = "user",
                    parts = new[] { new { text = prompt } }
                }
            },
            generationConfig = new
            {
                temperature = 0.7
            }
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.Add("x-goog-api-key", apiKey);
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(30, settings.AiTimeoutSeconds)));

        using var resp = await _httpClient.SendAsync(req, cts.Token);
        var body = await resp.Content.ReadAsStringAsync(cts.Token);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Gemini API エラー ({(int)resp.StatusCode}): {Truncate(body, 400)}");
        }

        using var doc = JsonDocument.Parse(body);
        var sb = new StringBuilder();
        if (doc.RootElement.TryGetProperty("candidates", out var candidates) && candidates.GetArrayLength() > 0)
        {
            var parts = candidates[0].GetProperty("content").GetProperty("parts");
            foreach (var part in parts.EnumerateArray())
            {
                if (part.TryGetProperty("text", out var t))
                {
                    sb.Append(t.GetString());
                }
            }
        }

        return sb.ToString();
    }

    public static string BuildDraftPrompt(ArticleDraftRequest request)
    {
        var sb = new StringBuilder();
        sb.AppendLine("あなたは日本語のブログ編集者兼ライターです。ツールやファイル操作は一切使わず、テキスト応答のみを行ってください。");
        sb.AppendLine("読者が楽しく最後まで読めるnote向けのブログ記事を執筆してください。");
        sb.AppendLine();
        sb.AppendLine("## ユーザーからの雑な執筆メモ");
        sb.AppendLine(request.RoughIdea);
        sb.AppendLine();
        sb.AppendLine("## 執筆条件");
        sb.AppendLine($"- 文体・トーン: {(string.IsNullOrWhiteSpace(request.Tone) ? "親しみやすく分かりやすい" : request.Tone)}");
        sb.AppendLine($"- 目安文字数: 約{request.TargetWordCount}文字");
        sb.AppendLine("- 本文は標準的なMarkdown（`##` 見出し、箇条書き、引用などを適切に使用）で記述すること。");
        sb.AppendLine("- 本文中に `# タイトル` は含めず、`title` フィールドにタイトルを入れること。");

        if (request.Series is not null)
        {
            sb.AppendLine();
            sb.AppendLine("## 連載設定（必ず一貫性を保って引き継ぐこと）");
            sb.AppendLine($"- 連載タイトル: {request.Series.Title}");
            if (request.EpisodeNumber.HasValue)
            {
                sb.AppendLine($"- 今回の話数: 第{request.EpisodeNumber}話");
            }
            if (!string.IsNullOrWhiteSpace(request.Series.Description))
            {
                sb.AppendLine($"- 連載概要: {request.Series.Description}");
            }
            if (!string.IsNullOrWhiteSpace(request.Series.WorldSetting))
            {
                sb.AppendLine("- 世界観・舞台設定:");
                sb.AppendLine(request.Series.WorldSetting);
            }
            if (!string.IsNullOrWhiteSpace(request.Series.StyleGuide))
            {
                sb.AppendLine("- 文体・語り口ルール:");
                sb.AppendLine(request.Series.StyleGuide);
            }
            if (request.Series.Characters.Count > 0)
            {
                sb.AppendLine("- 登場キャラクター設定:");
                foreach (var c in request.Series.Characters)
                {
                    sb.AppendLine($"  * {c.Name}（{c.Role}）: 性格・口調={c.PersonalityAndSpeech} / 外見={c.VisualAppearance}");
                }
            }
            if (request.PreviousEpisodes.Count > 0)
            {
                sb.AppendLine("- これまでの過去記事（話の流れ・出来事を引き継ぐこと）:");
                foreach (var ep in request.PreviousEpisodes.OrderBy(e => e.EpisodeNumber ?? int.MaxValue).ThenBy(e => e.CreatedAt))
                {
                    var epLabel = ep.EpisodeNumber.HasValue ? $"第{ep.EpisodeNumber}話" : "過去回";
                    var summary = !string.IsNullOrWhiteSpace(ep.Summary)
                        ? ep.Summary
                        : Truncate(ep.BodyMarkdown, 260);
                    sb.AppendLine($"  * [{epLabel}] {ep.Title}: {summary}");
                    if (!string.IsNullOrWhiteSpace(ep.KeyEvents))
                    {
                        sb.AppendLine($"    引き継ぎメモ: {ep.KeyEvents}");
                    }
                }
            }
        }

        sb.AppendLine();
        sb.AppendLine("## 出力形式（必ず指定スキーマのJSONのみを出力してください）");
        sb.AppendLine("""
```json
{
  "title": "読者の目を引くブログ記事タイトル",
  "bodyMarkdown": "Markdown形式の本文（改行は \\n で表現）",
  "summary": "連載の次回以降に引き継ぐための200文字以内のあらすじ",
  "keyEvents": "次回に引き継ぐ重要事項・登場キャラの変化・伏線など（箇条書き可）",
  "tags": ["タグ1", "タグ2", "タグ3"]
}
```
""");
        return sb.ToString();
    }

    public static string BuildRevisionPrompt(ArticleRevisionRequest request)
    {
        var sb = new StringBuilder();
        sb.AppendLine("あなたは日本語のブログ編集者です。ツールやファイル操作は一切使わず、以下の指示に従ってブログ原稿を修正してください。");
        sb.AppendLine("記事内に `{{ILLUSTRATION:xxxx}}` というマーカーがある場合は、意図的な削除指示がない限り絶対に壊さず残してください。");
        sb.AppendLine();
        sb.AppendLine($"## 現在のタイトル\n{request.Title}");
        sb.AppendLine();
        sb.AppendLine($"## 修正指示\n{request.RevisionInstruction}");
        sb.AppendLine();

        if (request.Series is not null)
        {
            sb.AppendLine($"## 連載の世界観・ルール（維持すること）\n連載: {request.Series.Title}\n{request.Series.WorldSetting}\n{request.Series.StyleGuide}");
            sb.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(request.SelectedExcerpt))
        {
            sb.AppendLine("## 修正対象の抜粋箇所（この抜粋の差し替えテキストのみ revisedMarkdown に出力）");
            sb.AppendLine(request.SelectedExcerpt);
            sb.AppendLine();
            sb.AppendLine("## 参考: 記事全文");
            sb.AppendLine(request.FullBodyMarkdown);
        }
        else
        {
            sb.AppendLine("## 修正対象の本文全文");
            sb.AppendLine(request.FullBodyMarkdown);
        }

        sb.AppendLine();
        sb.AppendLine("## 出力形式（必ず指定スキーマのJSONのみを出力してください）");
        sb.AppendLine("""
```json
{
  "title": "タイトル（変更不要なら元のタイトルをそのまま）",
  "revisedMarkdown": "修正後のMarkdownテキスト",
  "changeNotes": "変更点の短い要約"
}
```
""");
        return sb.ToString();
    }

    public static string BuildIllustrationProposalPrompt(
        BlogArticle article,
        SeriesProject? series,
        IReadOnlyList<ReferenceAsset> availableAssets)
    {
        var sb = new StringBuilder();
        sb.AppendLine("あなたはブログのアートディレクターです。ツールやファイル操作は一切使わず、JSONでイラスト提案のみを返してください。");
        sb.AppendLine("以下のブログ記事を読み、読者の理解と没入感を高めるイラストの内容と最適な挿入位置を提案してください。");
        sb.AppendLine("提案数は記事の長さに応じて2〜4点（アイキャッチ1点＋本文中の挿絵1〜3点）にしてください。");
        sb.AppendLine("作画指示(`prompt`)は、Nano Banana へそのまま渡して高品質なイラストが得られるよう、被写体・構図・表情・背景・光・色彩・画風を具体的に記述してください（不要な文字入れは避けること）。");
        sb.AppendLine();
        sb.AppendLine($"## 記事タイトル\n{article.DisplayTitle}");
        sb.AppendLine();
        sb.AppendLine($"## 記事本文\n{article.BodyMarkdown}");

        if (series is not null)
        {
            sb.AppendLine();
            sb.AppendLine("## 連載の世界観・キャラクター設定");
            sb.AppendLine($"連載名: {series.Title}");
            if (!string.IsNullOrWhiteSpace(series.WorldSetting))
            {
                sb.AppendLine($"世界観: {series.WorldSetting}");
            }
            if (!string.IsNullOrWhiteSpace(series.StyleGuide))
            {
                sb.AppendLine($"共通テイスト: {series.StyleGuide}");
            }
            foreach (var c in series.Characters)
            {
                sb.AppendLine($"- キャラ: {c.Name} / 外見: {c.VisualAppearance}");
            }
        }

        if (availableAssets.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## 利用可能な登録済み参考画像・キャラクターシート（該当する名前を suggestedReferenceAssetNames に指定可能）");
            foreach (var asset in availableAssets)
            {
                sb.AppendLine($"- 名前: {asset.Name}（種別: {asset.CategoryDisplayName}） / ヒント: {asset.PromptHint} / 説明: {asset.Description}");
            }
        }

        sb.AppendLine();
        sb.AppendLine("## 出力形式（必ず指定スキーマのJSONのみを出力してください）");
        sb.AppendLine("""
```json
{
  "proposals": [
    {
      "title": "イラストの短い管理名（例: 記事アイキャッチ / 黒猫との出会い）",
      "isEyecatch": true,
      "placementDescription": "記事冒頭（アイキャッチ）または『## 見出し名』の直後",
      "insertAfterHeadingOrLine": "挿入直前の見出しまたは一文（本文から正確に抜粋。アイキャッチなら空文字）",
      "purpose": "この位置にイラストを入れる狙い",
      "prompt": "Nano Banana向けの具体的な作画指示プロンプト",
      "caption": "読者に表示する短いキャプション（不要なら空文字）",
      "aspectRatio": "16:9",
      "suggestedReferenceAssetNames": ["登録済み参考画像の名前"]
    }
  ]
}
```
""");
        return sb.ToString();
    }

    public static string BuildEpisodeSummaryPrompt(BlogArticle article, SeriesProject? series)
    {
        var sb = new StringBuilder();
        sb.AppendLine("ツールやファイル操作は一切使わず、以下のブログ記事から連載の次回以降に引き継ぐための「あらすじ」と「重要事項・設定引き継ぎメモ」をJSONで抽出してください。");
        if (series is not null)
        {
            sb.AppendLine($"連載タイトル: {series.Title}");
        }
        sb.AppendLine($"記事タイトル: {article.DisplayTitle}");
        sb.AppendLine();
        sb.AppendLine("## 記事本文");
        sb.AppendLine(article.BodyMarkdown);
        sb.AppendLine();
        sb.AppendLine("""
## 出力形式（必ず指定スキーマのJSONのみを出力してください）
```json
{
  "summary": "200文字以内の簡潔なあらすじ",
  "keyEvents": "次回に引き継ぐ出来事・キャラの関係変化・新設定・伏線など"
}
```
""");
        return sb.ToString();
    }

    public static ArticleDraftResult ParseDraftResult(string raw)
    {
        var json = ExtractJsonBlock(raw);
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<ArticleDraftResult>(json, JsonOptions);
                if (parsed is not null && (!string.IsNullOrWhiteSpace(parsed.Title) || !string.IsNullOrWhiteSpace(parsed.BodyMarkdown)))
                {
                    parsed.RawResponse = raw;
                    parsed.Tags ??= [];
                    return parsed;
                }
            }
            catch
            {
                // Fall back to plain markdown parsing below
            }
        }

        var lines = raw.Replace("\r\n", "\n").Split('\n');
        var title = "AI生成記事";
        var bodyLines = new List<string>();
        var titleFound = false;
        foreach (var line in lines)
        {
            if (!titleFound && line.TrimStart().StartsWith("# ", StringComparison.Ordinal))
            {
                title = line.TrimStart()[2..].Trim();
                titleFound = true;
            }
            else
            {
                bodyLines.Add(line);
            }
        }

        return new ArticleDraftResult
        {
            Title = title,
            BodyMarkdown = string.Join("\n", bodyLines).Trim(),
            RawResponse = raw
        };
    }

    public static ArticleRevisionResult ParseRevisionResult(string raw, bool isPartial, string fallbackTitle)
    {
        var json = ExtractJsonBlock(raw);
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<ArticleRevisionResult>(json, JsonOptions);
                if (parsed is not null && !string.IsNullOrWhiteSpace(parsed.RevisedMarkdown))
                {
                    if (string.IsNullOrWhiteSpace(parsed.Title))
                    {
                        parsed.Title = fallbackTitle;
                    }
                    parsed.IsPartialReplacement = isPartial;
                    return parsed;
                }
            }
            catch
            {
                // Fallback
            }
        }

        return new ArticleRevisionResult
        {
            Title = fallbackTitle,
            RevisedMarkdown = raw.Trim(),
            IsPartialReplacement = isPartial,
            ChangeNotes = "AI応答を本文として反映しました。"
        };
    }

    public static IllustrationProposalResult ParseIllustrationProposalResult(string raw)
    {
        var json = ExtractJsonBlock(raw);
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<IllustrationProposalResult>(json, JsonOptions);
                if (parsed?.Proposals is not null && parsed.Proposals.Count > 0)
                {
                    parsed.RawResponse = raw;
                    return parsed;
                }

                var list = JsonSerializer.Deserialize<List<IllustrationProposalItem>>(json, JsonOptions);
                if (list is not null && list.Count > 0)
                {
                    return new IllustrationProposalResult
                    {
                        Proposals = list,
                        RawResponse = raw
                    };
                }
            }
            catch
            {
                // Fall through
            }
        }

        throw new InvalidOperationException("AIのイラスト提案結果をJSONとして解析できませんでした。再度お試しください。");
    }

    public static EpisodeSummaryResult ParseEpisodeSummaryResult(string raw)
    {
        var json = ExtractJsonBlock(raw);
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<EpisodeSummaryResult>(json, JsonOptions);
                if (parsed is not null && !string.IsNullOrWhiteSpace(parsed.Summary))
                {
                    return parsed;
                }
            }
            catch
            {
                // Fallback
            }
        }

        return new EpisodeSummaryResult
        {
            Summary = Truncate(raw.Trim(), 300),
            KeyEvents = string.Empty
        };
    }

    public static string BuildTagSuggestionPrompt(BlogArticle article, SeriesProject? series, int maxTags)
    {
        var sb = new StringBuilder();
        sb.AppendLine("あなたはnote.com向けのブログ編集者です。ツールやファイル操作は使わず、指定スキーマのJSONのみを返してください。");
        sb.AppendLine($"以下の記事に最も適したnote.com用ハッシュタグを1〜{maxTags}個選定してください。");
        sb.AppendLine("- 各タグは先頭の「#」を含めない短い日本語または英単語にすること。");
        sb.AppendLine("- 記事の主題・読者層・ジャンルを的確に表すタグを選ぶこと。");
        sb.AppendLine();
        sb.AppendLine($"タイトル: {article.Title}");
        if (series is not null)
        {
            sb.AppendLine($"連載: {series.Title}");
        }
        if (!string.IsNullOrWhiteSpace(article.Summary))
        {
            sb.AppendLine($"要約: {article.Summary}");
        }
        if (article.Tags.Count > 0)
        {
            sb.AppendLine($"現在のタグ候補: {string.Join(", ", article.Tags)}");
        }
        sb.AppendLine("本文:");
        sb.AppendLine(Truncate(article.BodyMarkdown, 3500));
        sb.AppendLine();
        sb.AppendLine("""
```json
{
  "tags": ["タグ1", "タグ2", "タグ3"],
  "reason": "選定理由の簡潔な説明"
}
```
""");
        return sb.ToString();
    }

    public static TagSuggestionResult ParseTagSuggestionResult(string raw, int maxTags)
    {
        var json = ExtractJsonBlock(raw);
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<TagSuggestionResult>(json, JsonOptions);
                if (parsed is not null)
                {
                    var normalized = PublishedArticleRecord.NormalizeTags(parsed.Tags, maxTags);
                    if (normalized.Count > 0)
                    {
                        return new TagSuggestionResult
                        {
                            Tags = normalized,
                            Reason = parsed.Reason ?? string.Empty
                        };
                    }
                }
            }
            catch
            {
                // Fall through
            }
        }

        throw new InvalidOperationException("AIによるタグ自動決定の結果をJSONとして解析できませんでした。");
    }

    public static string BuildDuplicateEvaluationPrompt(BlogArticle targetArticle, IReadOnlyList<AiDuplicateCandidateInput> candidates)
    {
        var sb = new StringBuilder();
        sb.AppendLine("あなたはブログ編集部の重複チェック担当です。ツールやファイル操作は使わず、指定スキーマのJSONのみを返してください。");
        sb.AppendLine("これから投稿または投稿予約しようとしている対象記事と、候補となる投稿済み記事・予約済み記事を比較し、「記事内容の実質的な重複」があるかを判定してください。");
        sb.AppendLine();
        sb.AppendLine("## 重要：テーマの重複と記事内容の重複を厳密に区別すること");
        sb.AppendLine("以下のケースは、それだけを理由に重複（isContentDuplicate: true）と判定してはいけません：");
        sb.AppendLine("- 同一テーマの継続的な考察・深掘り");
        sb.AppendLine("- 過去記事の続報・経過報告");
        sb.AppendLine("- 製品やアプリのバージョンアップ報告（バージョン番号が異なるリリースなど）");
        sb.AppendLine("- 同じ問題に対する新しい発見や別の解決策");
        sb.AppendLine("- 同一連載における異なるエピソード");
        sb.AppendLine("実質的に同じ話題・同じ結論・同じ内容を繰り返している（二重投稿や焼き直し相当）場合のみ isContentDuplicate: true とし、riskLevel を \"High\" または \"Medium\" にしてください。");
        sb.AppendLine();
        sb.AppendLine("## 対象記事");
        sb.AppendLine($"- タイトル: {targetArticle.Title}");
        sb.AppendLine($"- 要約/抜粋: {DuplicateCheckService.BuildComparableExcerpt(targetArticle)}");
        sb.AppendLine($"- タグ: {string.Join(", ", PublishedArticleRecord.NormalizeTags(targetArticle.Tags))}");
        sb.AppendLine();
        sb.AppendLine("## 比較候補記事");
        foreach (var c in candidates)
        {
            sb.AppendLine($"- candidateId: {c.CandidateId} ({c.SourceKind}, sameSeries={c.SameSeries}, localScore={c.LocalScore})");
            sb.AppendLine($"  タイトル: {c.Title}");
            sb.AppendLine($"  要約: {c.Summary}");
            sb.AppendLine($"  タグ: {string.Join(", ", c.Tags)}");
        }
        sb.AppendLine();
        sb.AppendLine("""
```json
{
  "judgments": [
    {
      "candidateId": "候補ID",
      "isContentDuplicate": false,
      "riskLevel": "None",
      "reason": "日本語での簡潔な判定理由"
    }
  ]
}
```
""");
        return sb.ToString();
    }

    public static AiDuplicateEvaluationResult ParseDuplicateEvaluationResult(string raw)
    {
        var json = ExtractJsonBlock(raw);
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<AiDuplicateEvaluationResult>(json, JsonOptions);
                if (parsed is not null)
                {
                    return parsed;
                }
            }
            catch
            {
                // Fall through
            }
        }

        throw new InvalidOperationException("AIによる類似記事判定結果をJSONとして解析できませんでした。");
    }

    public static string? ExtractJsonBlock(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var fenceMatch = JsonFenceRegex().Match(text);
        if (fenceMatch.Success)
        {
            return fenceMatch.Groups[1].Value.Trim();
        }

        var firstObj = text.IndexOf('{');
        var lastObj = text.LastIndexOf('}');
        if (firstObj >= 0 && lastObj > firstObj)
        {
            return text[firstObj..(lastObj + 1)].Trim();
        }

        var firstArr = text.IndexOf('[');
        var lastArr = text.LastIndexOf(']');
        if (firstArr >= 0 && lastArr > firstArr)
        {
            return text[firstArr..(lastArr + 1)].Trim();
        }

        return null;
    }

    private static string Truncate(string s, int max) =>
        string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..max] + "...";

    [GeneratedRegex(@"```(?:json)?\s*([\s\S]*?)\s*```", RegexOptions.IgnoreCase)]
    private static partial Regex JsonFenceRegex();
}
