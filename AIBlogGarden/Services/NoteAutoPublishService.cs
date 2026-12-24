using AIBlogGarden.Models;

namespace AIBlogGarden.Services;

/// <summary>
/// End-to-end automated note.com publishing pipeline with strict pre-submit validation
/// (body omission/duplication, image count & insertion order, eyecatch, captions, tags)
/// and per-article anti-double-submit locking across immediate and scheduled paths.
/// </summary>
public sealed class NoteAutoPublishService
{
    private readonly ArticleMarkdownService _markdownService;
    private readonly WorkspaceRepository _repository;
    private readonly PublishExecutionCoordinator _coordinator;
    private readonly INoteBrowserAutomation _browser;

    public NoteAutoPublishService(
        ArticleMarkdownService markdownService,
        WorkspaceRepository repository,
        PublishExecutionCoordinator coordinator,
        INoteBrowserAutomation browser)
    {
        _markdownService = markdownService;
        _repository = repository;
        _coordinator = coordinator;
        _browser = browser;
    }

    public Task<AutoPublishResult> ExecuteAsync(
        BlogArticle article,
        AutoPublishOptions options,
        AppSettings settings,
        Action<string>? onProgress = null,
        CancellationToken ct = default)
    {
        return _coordinator.RunExclusiveAsync(
            innerCt => ExecuteCoreAsync(article, options, settings, onProgress, innerCt),
            ct);
    }

    private async Task<AutoPublishResult> ExecuteCoreAsync(
        BlogArticle article,
        AutoPublishOptions options,
        AppSettings settings,
        Action<string>? onProgress,
        CancellationToken ct)
    {
        var logs = new List<string>();
        void Log(string msg)
        {
            var entry = $"[{DateTime.Now:HH:mm:ss}] {msg}";
            logs.Add(entry);
            onProgress?.Invoke(msg);
        }

        // 1. Check article-level anti-double-submit lock (shared across immediate & scheduled paths)
        var (acquired, existingLock) = _coordinator.TryAcquireArticleLock(
            article,
            options.Source,
            options.TargetMode,
            options.JobId,
            options.ExpectedNoteAccountId);

        if (!acquired && existingLock is not null)
        {
            var lockMsg = existingLock.State == PublishLockState.UncertainResult
                ? $"前回の投稿結果が不明のため、二重投稿防止ロックがかかっています。note側を確認してロックを解除するまで再実行できません。（確認用URL: {existingLock.NoteDraftUrl ?? "note管理画面"}）"
                : "この記事は現在別の経路で自動投稿を実行中のため、同時実行を拒否しました。";
            Log($"⛔ {lockMsg}");
            return new AutoPublishResult
            {
                Success = false,
                IsBlockedByLock = true,
                IsUncertainResult = existingLock.State == PublishLockState.UncertainResult,
                TargetMode = options.TargetMode,
                NoteDraftUrl = existingLock.NoteDraftUrl,
                Summary = lockMsg,
                Logs = logs
            };
        }

        bool commitAttempted = false;
        string? latestDraftUrl = null;

        try
        {
            // 2. Verify article content hash (for scheduled runs — catches any external/missed edits)
            if (!string.IsNullOrWhiteSpace(options.ExpectedArticleContentHash))
            {
                var currentHash = _repository.ComputeArticleContentHash(article);
                if (!string.Equals(currentHash, options.ExpectedArticleContentHash, StringComparison.OrdinalIgnoreCase))
                {
                    const string msg = "予約登録後に記事または画像が変更されているため、自動投稿を中止し予約を解除しました。内容を確認のうえ再予約してください。";
                    Log($"⚠ {msg}");
                    _coordinator.ReleaseLock(article.Id);
                    return new AutoPublishResult
                    {
                        Success = false,
                        IsInvalidatedByEdit = true,
                        TargetMode = options.TargetMode,
                        Summary = msg,
                        Logs = logs
                    };
                }
            }

            var useExistingDraft = options.TargetMode == PublishTargetMode.Publish &&
                                   !string.IsNullOrWhiteSpace(options.ExistingDraftUrl);

            // 3. Local pre-flight validation (title, body, eyecatch, all inline images) when uploading from scratch
            var verificationModel = _markdownService.BuildNoteExpectedVerificationModel(article);
            if (!useExistingDraft && verificationModel.MissingAssetErrors.Count > 0)
            {
                var errText = string.Join(" / ", verificationModel.MissingAssetErrors);
                Log($"❌ 送信前チェックエラー: {errText}");
                _coordinator.ReleaseLock(article.Id);
                return new AutoPublishResult
                {
                    Success = false,
                    TargetMode = options.TargetMode,
                    Summary = $"投稿前の必須項目チェックで不備が見つかったため中止しました: {errText}",
                    Logs = logs
                };
            }

            var resolvedTags = PublishedArticleRecord.NormalizeTags(
                options.ResolvedTags,
                Math.Clamp(settings.MaxAutoTags, 1, 10));

            Log($"自動投稿を開始します（モード: {(options.TargetMode == PublishTargetMode.Publish ? "公開投稿" : "下書き保存")} / タグ: {(resolvedTags.Count > 0 ? string.Join(", ", resolvedTags) : "なし")}）");

            // 4. Verify account consistency BEFORE creating/touching editor (when expected account is set)
            var account = await _browser.GetCurrentAccountAsync(settings.NoteDraftsUrl, ct);
            if (!account.IsLoggedIn)
            {
                const string notLoggedIn = "note.com にログインしていません。内蔵ブラウザでログインしてから再実行してください。";
                Log($"❌ {notLoggedIn}");
                _coordinator.ReleaseLock(article.Id);
                return new AutoPublishResult
                {
                    Success = false,
                    TargetMode = options.TargetMode,
                    Summary = notLoggedIn,
                    Logs = logs
                };
            }

            if (!string.IsNullOrWhiteSpace(options.ExpectedNoteAccountId) &&
                !string.Equals(account.AccountId, options.ExpectedNoteAccountId, StringComparison.OrdinalIgnoreCase))
            {
                var mismatchMsg = $"予約時のnoteアカウント（@{options.ExpectedNoteAccountId}）と現在のログインアカウント（@{account.AccountId}）が異なるため、投稿を保留しました。";
                Log($"⚠ {mismatchMsg}");
                _coordinator.ReleaseLock(article.Id);
                return new AutoPublishResult
                {
                    Success = false,
                    IsAccountMismatch = true,
                    ActualNoteAccountId = account.AccountId,
                    TargetMode = options.TargetMode,
                    Summary = mismatchMsg,
                    Logs = logs
                };
            }

            Log($"ログインアカウントを確認しました: @{account.AccountId}");

            if (useExistingDraft)
            {
                // Draft-to-Publish flow: note's saved draft is the source of truth!
                latestDraftUrl = await _browser.OpenDraftEditorAsync(options.ExistingDraftUrl!, ct);
                Log($"保存済みの note 下書きを開きました ({latestDraftUrl})");

                var draftSnapshot = await _browser.CaptureEditorSnapshotAsync(ct);
                if (!draftSnapshot.HasEditor ||
                    string.IsNullOrWhiteSpace(draftSnapshot.TitleText) ||
                    string.IsNullOrWhiteSpace(draftSnapshot.RawBodyText))
                {
                    const string emptyErr = "下書きのタイトルまたは本文が空のため公開を中止しました。note側で下書き内容を確認してください。";
                    Log($"❌ {emptyErr}");
                    _coordinator.ReleaseLock(article.Id);
                    return new AutoPublishResult
                    {
                        Success = false,
                        TargetMode = options.TargetMode,
                        NoteDraftUrl = latestDraftUrl,
                        AppliedTags = resolvedTags,
                        ActualNoteAccountId = account.AccountId,
                        Summary = emptyErr,
                        Logs = logs
                    };
                }

                Log("✅ 保存済み下書きのタイトル・本文を確認しました。公開設定へ進みます。");
            }
            else
            {
                // 5. Navigate to new editor
                latestDraftUrl = await _browser.NavigateToNewEditorAsync(settings.NoteNewArticleUrl, ct);
                Log($"note新規記事エディタを開きました ({latestDraftUrl})");

                // 6. Set Title
                await _browser.SetTitleAsync(verificationModel.ExpectedTitle, ct);
                Log($"タイトルを設定しました: {verificationModel.ExpectedTitle}");

                // 7. Upload Eyecatch if present
                if (verificationModel.Eyecatch is not null)
                {
                    Log($"見出し画像（アイキャッチ）「{verificationModel.Eyecatch.Title}」をアップロード中...");
                    await _browser.UploadEyecatchImageAsync(verificationModel.Eyecatch.AbsoluteImagePath, ct);
                    Log("見出し画像を設定しました。");
                }

                // 8. Sequentially insert body text segments & inline images (+ captions)
                var bodyBlocks = _markdownService.BuildNoteBodyBlocksExcludingEyecatch(article);
                int imgIndex = 0;
                foreach (var block in bodyBlocks)
                {
                    ct.ThrowIfCancellationRequested();
                    if (block.Kind == NoteContentBlockKind.MarkdownText)
                    {
                        var html = ArticleMarkdownService.BuildNoteClipboardHtmlFromMarkdownSegment(block.Text);
                        var plain = ArticleMarkdownService.NormalizeBlockquotesForNote(block.Text, forHtmlRendering: false);
                        await _browser.InsertBodyHtmlSegmentAsync(html, plain, ct);
                    }
                    else if (block.Kind == NoteContentBlockKind.Image && !string.IsNullOrWhiteSpace(block.AbsoluteImagePath))
                    {
                        imgIndex++;
                        Log($"本文挿絵 {imgIndex}枚目を挿入中...");
                        await _browser.InsertInlineImageAsync(block.AbsoluteImagePath, block.Caption, ct);
                        Log($"本文挿絵 {imgIndex}枚目を挿入しました{(string.IsNullOrWhiteSpace(block.Caption) ? string.Empty : "（キャプション設定済み）")}。");
                    }
                }

                latestDraftUrl = await _browser.GetCurrentEditorUrlAsync(ct) ?? latestDraftUrl;

                // 9. Strict Pre-Submit DOM Verification (Title, Body omission/duplication, Markers=0, Image count & order, Eyecatch, Captions)
                Log("送信前の本文・画像・挿入順序・キャプション整合性を検証しています...");
                var snapshot = await _browser.CaptureEditorSnapshotAsync(ct);
                var validation = ArticleMarkdownService.ValidateEditorSnapshot(verificationModel, snapshot, article);
                if (!validation.IsValid)
                {
                    var errors = string.Join(" / ", validation.Errors);
                    Log($"❌ 送信前検証で不整合を検出したため送信を中止しました: {errors}");
                    _coordinator.ReleaseLock(article.Id);
                    return new AutoPublishResult
                    {
                        Success = false,
                        TargetMode = options.TargetMode,
                        NoteDraftUrl = latestDraftUrl,
                        AppliedTags = resolvedTags,
                        ActualNoteAccountId = account.AccountId,
                        Summary = $"送信前検証で不整合を検出したため投稿を中止しました: {errors}",
                        Logs = logs
                    };
                }

                Log("✅ 送信前の本文・見出し画像・本文挿絵（件数・順序）・キャプション検証に合格しました。");
            }

            // 10. Submit Draft or Publish (recording CommitAttemptedAt right before final commit click)
            if (options.TargetMode == PublishTargetMode.Draft)
            {
                var draftOutcome = await _browser.SaveDraftAsync(
                    resolvedTags,
                    draftUrl =>
                    {
                        commitAttempted = true;
                        latestDraftUrl = draftUrl ?? latestDraftUrl;
                        _coordinator.MarkCommitAttempted(article.Id, latestDraftUrl);
                    },
                    ct);

                latestDraftUrl = draftOutcome.NoteDraftUrl ?? latestDraftUrl;

                if (draftOutcome.Confirmed)
                {
                    _coordinator.ReleaseLock(article.Id);
                    Log($"✅ 下書き保存が完了しました ({latestDraftUrl ?? "URL取得待ち"})");
                    if (!draftOutcome.TagsAppliedToNote && resolvedTags.Count > 0)
                    {
                        var notice = draftOutcome.TagNoticeMessage
                            ?? "タグ未反映（noteの下書き保存仕様のためローカル記事データのみへ保持しました）";
                        Log($"⚠ {notice}");
                    }

                    return new AutoPublishResult
                    {
                        Success = true,
                        TargetMode = PublishTargetMode.Draft,
                        NoteDraftUrl = latestDraftUrl,
                        AppliedTags = resolvedTags,
                        TagsAppliedToNote = draftOutcome.TagsAppliedToNote,
                        TagNoticeMessage = draftOutcome.TagNoticeMessage,
                        ActualNoteAccountId = account.AccountId,
                        Summary = string.IsNullOrWhiteSpace(draftOutcome.Summary)
                            ? "noteへの下書き保存が完了しました。"
                            : draftOutcome.Summary,
                        Logs = logs
                    };
                }

                if (commitAttempted || draftOutcome.ResultUncertain)
                {
                    var uncertainMsg = string.IsNullOrWhiteSpace(draftOutcome.Summary)
                        ? "下書き保存の完了を確認できませんでした。二重投稿防止のためロックしました。noteの下書き一覧を確認してください。"
                        : draftOutcome.Summary;
                    _coordinator.MarkUncertainResult(article.Id, latestDraftUrl, uncertainMsg);
                    Log($"⚠ [結果不明ロック] {uncertainMsg}");
                    return new AutoPublishResult
                    {
                        Success = false,
                        IsUncertainResult = true,
                        TargetMode = PublishTargetMode.Draft,
                        NoteDraftUrl = latestDraftUrl,
                        AppliedTags = resolvedTags,
                        ActualNoteAccountId = account.AccountId,
                        Summary = uncertainMsg,
                        Logs = logs
                    };
                }

                _coordinator.ReleaseLock(article.Id);
                Log($"❌ 下書き保存に失敗しました: {draftOutcome.Summary}");
                return new AutoPublishResult
                {
                    Success = false,
                    TargetMode = PublishTargetMode.Draft,
                    NoteDraftUrl = latestDraftUrl,
                    AppliedTags = resolvedTags,
                    ActualNoteAccountId = account.AccountId,
                    Summary = draftOutcome.Summary,
                    Logs = logs
                };
            }
            else
            {
                var publishOutcome = await _browser.PublishArticleAsync(
                    resolvedTags,
                    draftUrl =>
                    {
                        commitAttempted = true;
                        latestDraftUrl = draftUrl ?? latestDraftUrl;
                        _coordinator.MarkCommitAttempted(article.Id, latestDraftUrl);
                    },
                    ct);

                latestDraftUrl = publishOutcome.NoteDraftUrl ?? latestDraftUrl;

                if (publishOutcome.Confirmed)
                {
                    _coordinator.ReleaseLock(article.Id);
                    Log($"✅ 公開投稿が完了しました ({publishOutcome.PublishedNoteUrl ?? latestDraftUrl})");
                    return new AutoPublishResult
                    {
                        Success = true,
                        TargetMode = PublishTargetMode.Publish,
                        NoteDraftUrl = latestDraftUrl,
                        PublishedNoteUrl = publishOutcome.PublishedNoteUrl,
                        AppliedTags = publishOutcome.VerifiedTags.Count > 0 ? publishOutcome.VerifiedTags : resolvedTags,
                        TagsAppliedToNote = publishOutcome.TagsVerifiedOnNote || resolvedTags.Count == 0,
                        ActualNoteAccountId = account.AccountId,
                        Summary = string.IsNullOrWhiteSpace(publishOutcome.Summary)
                            ? $"noteへの公開投稿が完了しました ({publishOutcome.PublishedNoteUrl})。"
                            : publishOutcome.Summary,
                        Logs = logs
                    };
                }

                if (commitAttempted || publishOutcome.ResultUncertain)
                {
                    var uncertainMsg = string.IsNullOrWhiteSpace(publishOutcome.Summary)
                        ? "公開投稿の完了を確認できませんでした。二重投稿防止のためロックしました。noteの公開記事・下書き一覧を確認してください。"
                        : publishOutcome.Summary;
                    _coordinator.MarkUncertainResult(article.Id, latestDraftUrl, uncertainMsg);
                    Log($"⚠ [結果不明ロック] {uncertainMsg}");
                    return new AutoPublishResult
                    {
                        Success = false,
                        IsUncertainResult = true,
                        TargetMode = PublishTargetMode.Publish,
                        NoteDraftUrl = latestDraftUrl,
                        AppliedTags = resolvedTags,
                        ActualNoteAccountId = account.AccountId,
                        Summary = uncertainMsg,
                        Logs = logs
                    };
                }

                _coordinator.ReleaseLock(article.Id);
                Log($"❌ 公開投稿を送信前に中止しました: {publishOutcome.Summary}");
                return new AutoPublishResult
                {
                    Success = false,
                    TargetMode = PublishTargetMode.Publish,
                    NoteDraftUrl = latestDraftUrl,
                    AppliedTags = resolvedTags,
                    ActualNoteAccountId = account.AccountId,
                    Summary = publishOutcome.Summary,
                    Logs = logs
                };
            }
        }
        catch (Exception ex)
        {
            if (commitAttempted)
            {
                var uncertainMsg = $"投稿送信の実行中にエラーまたは中断が発生し、投稿結果を確認できませんでした（{ex.Message}）。二重投稿防止のためロックしています。note側を確認してください。";
                _coordinator.MarkUncertainResult(article.Id, latestDraftUrl, uncertainMsg);
                Log($"⚠ [結果不明ロック] {uncertainMsg}");
                return new AutoPublishResult
                {
                    Success = false,
                    IsUncertainResult = true,
                    TargetMode = options.TargetMode,
                    NoteDraftUrl = latestDraftUrl,
                    Summary = uncertainMsg,
                    Logs = logs
                };
            }

            _coordinator.ReleaseLock(article.Id);
            Log($"❌ 自動投稿エラー（送信前）: {ex.Message}");
            return new AutoPublishResult
            {
                Success = false,
                TargetMode = options.TargetMode,
                NoteDraftUrl = latestDraftUrl,
                Summary = $"自動投稿に失敗しました（未送信）: {ex.Message}",
                Logs = logs
            };
        }
    }

    public static bool AreTagSetsEqual(IReadOnlyList<string> expectedTags, IReadOnlyList<string> actualTags)
    {
        var exp = PublishedArticleRecord.NormalizeTags(expectedTags);
        var act = PublishedArticleRecord.NormalizeTags(actualTags);
        if (exp.Count != act.Count)
        {
            return false;
        }

        var expSet = new HashSet<string>(exp, StringComparer.OrdinalIgnoreCase);
        return act.All(expSet.Contains);
    }
}
