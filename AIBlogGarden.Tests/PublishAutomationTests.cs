using System.IO;
using AIBlogGarden.Models;
using AIBlogGarden.Services;
using Xunit;

namespace AIBlogGarden.Tests;

public sealed class PublishAutomationTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"AIBlogGardenPubAuto_{Guid.NewGuid():N}");

    public PublishAutomationTests()
    {
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup errors
        }
    }

    [Fact]
    public void PreSubmitValidation_AcceptsLegitimateMarkdownConversion_AndRejectsEvenTinyOmissionDuplicationOrImageOrderDrift()
    {
        var (paths, markdown, repo) = CreateWorkspace("strict-validation");
        var article = CreateSampleArticleWithImages(paths, repo, "art-val", includeEyecatch: true, caption: "雨宿りする黒猫");

        var expected = markdown.BuildNoteExpectedVerificationModel(article);
        Assert.Empty(expected.MissingAssetErrors);
        Assert.NotNull(expected.Eyecatch);

        // 1. Legitimate Markdown->note conversion (bold **, heading ##, blockquote > 1. normalized) -> PASSES
        var validSnapshot = BuildMatchingSnapshot(expected);
        var okResult = ArticleMarkdownService.ValidateEditorSnapshot(expected, validSnapshot, article);
        Assert.True(okResult.IsValid, string.Join(" | ", okResult.Errors));

        // 2. Tiny omission (even >95% of characters present — NOT an 85% threshold!) -> FAILS
        var omittedSnapshot = BuildMatchingSnapshot(expected);
        var lastTextIdx = omittedSnapshot.BodySegments.FindLastIndex(s => s.Kind == NoteDomSegmentKind.TextParagraph);
        omittedSnapshot.BodySegments[lastTextIdx].Text = omittedSnapshot.BodySegments[lastTextIdx].Text[..^3];
        var omittedResult = ArticleMarkdownService.ValidateEditorSnapshot(expected, omittedSnapshot, article);
        Assert.False(omittedResult.IsValid);
        Assert.Contains(omittedResult.Errors, e => e.Contains("欠落"));

        // 3. Body duplication (double paste of a paragraph) -> FAILS
        var duplicatedSnapshot = BuildMatchingSnapshot(expected);
        duplicatedSnapshot.BodySegments.Insert(0, new NoteDomSegment
        {
            Kind = NoteDomSegmentKind.TextParagraph,
            Text = duplicatedSnapshot.BodySegments[0].Text
        });
        var dupResult = ArticleMarkdownService.ValidateEditorSnapshot(expected, duplicatedSnapshot, article);
        Assert.False(dupResult.IsValid);
        Assert.Contains(dupResult.Errors, e => e.Contains("重複"));

        // 4. Image insertion order drift (same image count & text, but image moved after last paragraph) -> FAILS
        var wrongOrderSnapshot = BuildMatchingSnapshot(expected);
        var imgSeg = wrongOrderSnapshot.BodySegments.First(s => s.Kind == NoteDomSegmentKind.InlineImage);
        wrongOrderSnapshot.BodySegments.Remove(imgSeg);
        wrongOrderSnapshot.BodySegments.Add(imgSeg);
        var orderResult = ArticleMarkdownService.ValidateEditorSnapshot(expected, wrongOrderSnapshot, article);
        Assert.False(orderResult.IsValid);

        // 5. Caption mismatch -> FAILS
        var badCaptionSnapshot = BuildMatchingSnapshot(expected);
        badCaptionSnapshot.BodySegments.First(s => s.Kind == NoteDomSegmentKind.InlineImage).Caption = "別のキャプション";
        var capResult = ArticleMarkdownService.ValidateEditorSnapshot(expected, badCaptionSnapshot, article);
        Assert.False(capResult.IsValid);
        Assert.Contains(capResult.Errors, e => e.Contains("キャプション"));

        // 6. Temporary blob image (upload incomplete) -> FAILS
        var blobSnapshot = BuildMatchingSnapshot(expected);
        blobSnapshot.BodySegments.First(s => s.Kind == NoteDomSegmentKind.InlineImage).IsTemporaryBlob = true;
        var blobResult = ArticleMarkdownService.ValidateEditorSnapshot(expected, blobSnapshot, article);
        Assert.False(blobResult.IsValid);

        // 7. Missing eyecatch -> FAILS
        var noEyecatchSnapshot = BuildMatchingSnapshot(expected);
        noEyecatchSnapshot.HasEyecatchImage = false;
        var eyeResult = ArticleMarkdownService.ValidateEditorSnapshot(expected, noEyecatchSnapshot, article);
        Assert.False(eyeResult.IsValid);
        Assert.Contains(eyeResult.Errors, e => e.Contains("見出し画像"));
    }

    [Fact]
    public async Task DraftMode_ReportsUnappliedTagsExplicitly_AndDoesNotAutoRegisterPublishedLedger()
    {
        var (paths, markdown, repo) = CreateWorkspace("draft-tags");
        var article = CreateSampleArticleWithImages(paths, repo, "art-draft", includeEyecatch: true, caption: "黒猫の挿絵");
        article.Tags = ["日記", "猫"];
        repo.SaveArticle(article);

        using var coordinator = new PublishExecutionCoordinator(repo);
        var browser = new FakeNoteBrowserAutomation(markdown, article)
        {
            LoggedInAccount = new NoteAccountInfo { IsLoggedIn = true, AccountId = "alice", DisplayName = "Alice" }
        };
        var service = new NoteAutoPublishService(markdown, repo, coordinator, browser);

        var res = await service.ExecuteAsync(
            article,
            new AutoPublishOptions
            {
                TargetMode = PublishTargetMode.Draft,
                TagMode = TagSelectionMode.UserSpecified,
                ResolvedTags = ["日記", "猫"],
                Source = PublishExecutionSource.Immediate
            },
            new AppSettings());

        Assert.True(res.Success, res.Summary);
        Assert.False(res.TagsAppliedToNote);
        Assert.Contains("タグ未反映", res.TagNoticeMessage ?? string.Empty);
        Assert.Equal(1, browser.DraftSaveCallCount);
        Assert.Equal(0, browser.PublishCallCount);
        Assert.Null(coordinator.GetLockForArticle(article.Id));
        Assert.Empty(repo.LoadPublishedRecords());
    }

    [Fact]
    public async Task UncertainResultLock_BlocksCrossPathReExecution_AndRecoversSafelyAfterCrash()
    {
        var (paths, markdown, repo) = CreateWorkspace("anti-double-submit");
        var article = CreateSampleArticleWithImages(paths, repo, "art-lock", includeEyecatch: false, caption: "挿絵1");
        var settings = new AppSettings();
        var account = new NoteAccountInfo { IsLoggedIn = true, AccountId = "alice", DisplayName = "Alice" };

        using var coordinator = new PublishExecutionCoordinator(repo);
        var browser = new FakeNoteBrowserAutomation(markdown, article)
        {
            LoggedInAccount = account,
            SimulateUncertainAfterSubmit = true
        };
        var autoService = new NoteAutoPublishService(markdown, repo, coordinator, browser);
        using var scheduler = new PublishSchedulerService(
            repo,
            coordinator,
            autoService,
            id => id == article.Id ? article : null,
            () => settings);

        // 1. Immediate publish becomes uncertain AFTER submit click
        var first = await autoService.ExecuteAsync(
            article,
            new AutoPublishOptions
            {
                TargetMode = PublishTargetMode.Publish,
                ResolvedTags = ["テスト"],
                Source = PublishExecutionSource.Immediate
            },
            settings);

        Assert.False(first.Success);
        Assert.True(first.IsUncertainResult);
        Assert.Equal(PublishLockState.UncertainResult, coordinator.GetLockForArticle(article.Id)?.State);

        // 2. Re-attempt via Immediate path is strictly blocked (no browser call!)
        var callsBefore = browser.PublishCallCount;
        var secondImmediate = await autoService.ExecuteAsync(
            article,
            new AutoPublishOptions
            {
                TargetMode = PublishTargetMode.Publish,
                ResolvedTags = ["テスト"],
                Source = PublishExecutionSource.Immediate
            },
            settings);
        Assert.True(secondImmediate.IsBlockedByLock);
        Assert.Equal(callsBefore, browser.PublishCallCount);

        // 3. Attempting to schedule via Timer path is ALSO blocked!
        Assert.Throws<InvalidOperationException>(() =>
            scheduler.ScheduleArticle(article, DateTimeOffset.Now.AddHours(1), PublishTargetMode.Publish, TagSelectionMode.UserSpecified, ["テスト"], account));

        // 4. Reload coordinator from disk (simulating app restart) -> lock persists!
        using var restartedCoordinator = new PublishExecutionCoordinator(repo);
        Assert.Equal(PublishLockState.UncertainResult, restartedCoordinator.GetLockForArticle(article.Id)?.State);

        // 5. Simulate an InFlight crash with CommitAttemptedAt recorded -> escalates to UncertainResult on startup
        var art2 = CreateSampleArticleWithImages(paths, repo, "art-crash", includeEyecatch: false, caption: "挿絵2");
        restartedCoordinator.TryAcquireArticleLock(art2, PublishExecutionSource.Scheduled, PublishTargetMode.Publish, "job-crash", "alice");
        restartedCoordinator.MarkCommitAttempted(art2.Id, "https://note.com/notes/n999/edit");

        using var crashRecoveredCoordinator = new PublishExecutionCoordinator(repo);
        var escalated = crashRecoveredCoordinator.RecoverStaleLocksOnStartup();
        Assert.Single(escalated);
        Assert.Equal(art2.Id, escalated[0].ArticleId);
        Assert.Equal(PublishLockState.UncertainResult, crashRecoveredCoordinator.GetLockForArticle(art2.Id)?.State);
    }

    [Fact]
    public async Task ScheduledPublish_InvalidatesOnEdit_HoldsOnAccountMismatch_AndExecutesWithZeroAiCalls()
    {
        var (paths, markdown, repo) = CreateWorkspace("scheduler-guards");
        var article = CreateSampleArticleWithImages(paths, repo, "art-sched", includeEyecatch: true, caption: "元のキャプション");
        article.Tags = ["エッセイ", "猫"];
        repo.SaveArticle(article);

        var now = new DateTimeOffset(2026, 12, 24, 19, 0, 0, TimeSpan.FromHours(9));
        var settings = new AppSettings { MissedScheduleGraceMinutes = 15, MissedSchedulePolicy = MissedSchedulePolicy.HoldAsMissed };
        var alice = new NoteAccountInfo { IsLoggedIn = true, AccountId = "alice", DisplayName = "Alice" };
        var bob = new NoteAccountInfo { IsLoggedIn = true, AccountId = "bob", DisplayName = "Bob" };

        using var coordinator = new PublishExecutionCoordinator(repo);
        var browser = new FakeNoteBrowserAutomation(markdown, article) { LoggedInAccount = alice };
        var autoService = new NoteAutoPublishService(markdown, repo, coordinator, browser);
        var fakeAi = new FakeTextAiService();

        using var scheduler = new PublishSchedulerService(
            repo,
            coordinator,
            autoService,
            id => id == article.Id ? article : null,
            () => settings,
            clock: () => now);

        // 1. Schedule article with finalized tags
        ScheduledPublishJob? invalidatedJob = null;
        scheduler.JobInvalidatedByEdit += (_, e) => invalidatedJob = e.Job;
        var job = scheduler.ScheduleArticle(article, now.AddMinutes(30), PublishTargetMode.Publish, TagSelectionMode.AiAuto, ["エッセイ", "猫"], alice);
        Assert.Equal(ScheduledJobStatus.Pending, job.Status);

        // 2. Edit article after scheduling -> automatically cancels reservation & fires warning
        article.Title += "（加筆）";
        repo.SaveArticle(article);
        var invalidated = scheduler.NotifyArticleModified(article);
        Assert.Single(invalidated);
        Assert.Equal(ScheduledJobStatus.InvalidatedByEdit, job.Status);
        Assert.NotNull(invalidatedJob);

        // 3. Re-schedule with updated content, then switch logged-in account to Bob -> held as OnHoldAccountMismatch
        scheduler.ScheduleArticle(article, now.AddMinutes(10), PublishTargetMode.Publish, TagSelectionMode.AiAuto, ["エッセイ", "猫"], alice, rescheduleJobId: job.JobId);
        browser.LoggedInAccount = bob;
        now = now.AddMinutes(10);
        await scheduler.ProcessDueJobsAsync(isStartupOrResume: false);
        Assert.Equal(ScheduledJobStatus.OnHoldAccountMismatch, scheduler.GetJob(job.JobId)!.Status);
        Assert.Equal(0, browser.PublishCallCount);

        // 4. Switch account back to Alice and run now -> succeeds with ZERO AI calls & returns PublishedArticleRecord
        browser.LoggedInAccount = alice;
        PublishedArticleRecord? publishedRecord = null;
        scheduler.JobExecuted += (_, e) => publishedRecord = e.PublishedRecord;
        var runRes = await scheduler.RunJobNowAsync(job.JobId);
        Assert.True(runRes.Success, runRes.Summary);
        Assert.Equal(ScheduledJobStatus.Succeeded, scheduler.GetJob(job.JobId)!.Status);
        Assert.Equal(0, fakeAi.SuggestTagsCallCount);
        Assert.Equal(0, fakeAi.DuplicateEvalCallCount);
        Assert.NotNull(publishedRecord);
        Assert.Equal(article.Title, publishedRecord!.Title);
        Assert.Contains("note.com", publishedRecord.ArticleUrl);
    }

    [Fact]
    public async Task GraceZeroMinutes_DoesNotMisfireOnNormalPollingTick_ButStartupOverdueBecomesMissed()
    {
        var (paths, markdown, repo) = CreateWorkspace("grace-zero");
        var article1 = CreateSampleArticleWithImages(paths, repo, "art-g1", includeEyecatch: false, caption: "挿絵1");
        var article2 = CreateSampleArticleWithImages(paths, repo, "art-g2", includeEyecatch: false, caption: "挿絵2");
        var now = new DateTimeOffset(2026, 12, 24, 19, 0, 0, TimeSpan.FromHours(9));
        var alice = new NoteAccountInfo { IsLoggedIn = true, AccountId = "alice", DisplayName = "Alice" };
        var settings = new AppSettings
        {
            MissedScheduleGraceMinutes = 0,
            MissedSchedulePolicy = MissedSchedulePolicy.HoldAsMissed
        };

        using var coordinator = new PublishExecutionCoordinator(repo);
        var articles = new Dictionary<string, BlogArticle> { [article1.Id] = article1, [article2.Id] = article2 };
        var browser = new FakeNoteBrowserAutomation(markdown, article1) { LoggedInAccount = alice };
        var autoService = new NoteAutoPublishService(markdown, repo, coordinator, browser);

        using var scheduler = new PublishSchedulerService(
            repo,
            coordinator,
            autoService,
            id => articles.GetValueOrDefault(id),
            () => settings,
            clock: () => now);

        // Job 1 scheduled for 19:00:00, normal polling tick arrives 12 seconds late at 19:00:12 with grace=0 -> MUST EXECUTE (not Missed!)
        var job1 = scheduler.ScheduleArticle(article1, now, PublishTargetMode.Draft, TagSelectionMode.UserSpecified, [], alice);
        now = now.AddSeconds(12);
        await scheduler.ProcessDueJobsAsync(isStartupOrResume: false);
        Assert.Equal(ScheduledJobStatus.Succeeded, scheduler.GetJob(job1.JobId)!.Status);

        // Job 2 scheduled for 19:05:00, app was closed and restarted at 19:06:00 (isStartupOrResume: true) with grace=0 -> MUST become Missed!
        browser.ActiveArticleForSnapshot = article2;
        var job2 = scheduler.ScheduleArticle(article2, new DateTimeOffset(2026, 12, 24, 19, 5, 0, TimeSpan.FromHours(9)), PublishTargetMode.Publish, TagSelectionMode.UserSpecified, [], alice);
        now = new DateTimeOffset(2026, 12, 24, 19, 6, 0, TimeSpan.FromHours(9));
        await scheduler.ProcessDueJobsAsync(isStartupOrResume: true);
        Assert.Equal(ScheduledJobStatus.Missed, scheduler.GetJob(job2.JobId)!.Status);
    }

    [Fact]
    public async Task DuplicateCheck_ReducesAiCalls_ComparesScheduledJobs_DistinguishesVersionUpgrades_AndFallsBackSafely()
    {
        var fakeAi = new FakeTextAiService();
        var checker = new DuplicateCheckService(fakeAi);
        var settings = new AppSettings
        {
            DuplicateCheckMode = DuplicateCheckMode.LocalAndAi,
            DuplicateCheckSensitivity = DuplicateCheckSensitivity.Standard
        };

        var target = new BlogArticle
        {
            Id = "new-art",
            Title = "AIBlogGarden 0.2.0 リリースのお知らせ",
            Summary = "タイマー投稿機能と自動投稿機能を追加した0.2.0の新機能紹介です。",
            Tags = ["AIBlogGarden", "リリース", "WPF"]
        };

        // 1. Empty history -> 0 AI calls
        var emptyRes = await checker.CheckAsync(target, [], [], settings);
        Assert.False(emptyRes.HasWarning);
        Assert.Equal(0, fakeAi.DuplicateEvalCallCount);

        // 2. Clearly unrelated article -> 0 AI calls
        var unrelated = new PublishedArticleRecord
        {
            Title = "週末に京都の喫茶店でプリンを食べた記録",
            Summary = "レトロな純喫茶で固めのカスタードプリンと深煎り珈琲を楽しみました。",
            Tags = ["京都", "グルメ", "カフェ"]
        };
        var unrelatedRes = await checker.CheckAsync(target, [unrelated], [], settings);
        Assert.False(unrelatedRes.HasWarning);
        Assert.True(unrelatedRes.AiSkippedAsUnnecessary);
        Assert.Equal(0, fakeAi.DuplicateEvalCallCount);

        // 3. Version upgrade (0.1.0 vs 0.2.0) -> AI distinguishes topic continuity from content duplication -> NO warning
        var olderVersion = new PublishedArticleRecord
        {
            RecordId = "pub-010",
            Title = "AIBlogGarden 0.1.0 リリースのお知らせ",
            Summary = "初回リリース0.1.0でAI執筆とnote半自動投稿に対応しました。",
            Tags = ["AIBlogGarden", "リリース", "WPF"],
            ArticleUrl = "https://note.com/example/n/n010"
        };
        fakeAi.NextDuplicateJudgments =
        [
            new AiDuplicateJudgmentItem
            {
                CandidateId = "pub-010",
                IsContentDuplicate = false,
                RiskLevel = "None",
                Reason = "バージョンアップ報告（0.1.0と0.2.0）であり記事内容の重複ではありません。"
            }
        ];
        var versionRes = await checker.CheckAsync(target, [olderVersion], [], settings);
        Assert.False(versionRes.HasWarning);
        Assert.True(versionRes.UsedAi);
        Assert.Equal(1, fakeAi.DuplicateEvalCallCount);

        // 4. Other scheduled article with near-identical content -> detected WITHOUT unnecessary AI call!
        var scheduledDup = new ScheduledPublishJob
        {
            JobId = "job-other",
            ArticleId = "other-art",
            ArticleTitleSnapshot = "AIBlogGarden 0.2.0 リリースのお知らせ",
            ArticleSummarySnapshot = "タイマー投稿機能と自動投稿機能を追加した0.2.0の新機能紹介です。",
            ResolvedTags = ["AIBlogGarden", "リリース", "WPF"],
            Status = ScheduledJobStatus.Pending,
            ScheduledAt = DateTimeOffset.Now.AddHours(2)
        };
        var beforeCalls = fakeAi.DuplicateEvalCallCount;
        var schedDupRes = await checker.CheckAsync(target, [], [scheduledDup], settings);
        Assert.True(schedDupRes.HasWarning);
        Assert.Equal(DuplicateCandidateSourceKind.ScheduledJob, schedDupRes.Matches[0].SourceKind);
        Assert.Equal(beforeCalls, fakeAi.DuplicateEvalCallCount); // Obvious match skipped AI!

        // 5. AI failure falls back safely to local scoring (never crashes or switches to PAYG API)
        var similarPublished = new PublishedArticleRecord
        {
            RecordId = "pub-sim",
            Title = "AIBlogGardenの新機能まとめと使い方ガイド",
            Summary = "タイマー投稿機能と自動投稿機能を追加したAIBlogGardenの使い方を詳しく解説しています。",
            Tags = ["AIBlogGarden", "WPF", "自動化"]
        };
        fakeAi.ThrowOnDuplicateEval = true;
        var fbRes = await checker.CheckAsync(target, [similarPublished], [], settings);
        Assert.False(fbRes.UsedAi);
        Assert.NotNull(fbRes.FallbackNotice);
    }

    [Fact]
    public void SchedulerInstanceLock_PreventsMultipleInstances_AndProbeModeWritesNothing()
    {
        var probeRoot = Path.Combine(_tempRoot, "probe-only");
        Directory.CreateDirectory(probeRoot);
        var probePaths = new PortablePathService(probeRoot, readOnly: true);
        using (var probeLock = SchedulerInstanceLock.TryAcquire(probePaths, readOnlyProbe: true))
        {
            Assert.False(probeLock.IsAcquired);
            Assert.False(Directory.Exists(probePaths.PublishDirectory));
        }

        var normalPaths = new PortablePathService(Path.Combine(_tempRoot, "multi-inst"));
        using var first = SchedulerInstanceLock.TryAcquire(normalPaths, readOnlyProbe: false);
        Assert.True(first.IsAcquired);

        using var second = SchedulerInstanceLock.TryAcquire(normalPaths, readOnlyProbe: false);
        Assert.False(second.IsAcquired);
        Assert.Contains("すでに起動中", second.ConflictMessage ?? string.Empty);
    }

    [Fact]
    public void PublishedIndex_StoresMetadataOnly_WithoutBodyOrImages()
    {
        var (paths, _, repo) = CreateWorkspace("ledger-meta");
        var rec = new PublishedArticleRecord
        {
            Title = "公開記事タイトル",
            Summary = "200文字の要約",
            Tags = ["タグA", "タグB"],
            PublishedAt = DateTimeOffset.Now,
            ArticleUrl = "https://note.com/user/n/n12345"
        };
        repo.SavePublishedRecords([rec]);

        var rawJson = File.ReadAllText(paths.PublishedIndexFilePath);
        Assert.DoesNotContain("BodyMarkdown", rawJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SelectedImageRelativePath", rawJson, StringComparison.OrdinalIgnoreCase);
        var loaded = repo.LoadPublishedRecords();
        Assert.Single(loaded);
        Assert.Equal("https://note.com/user/n/n12345", loaded[0].ArticleUrl);
    }

    [Fact]
    public async Task PublishTagMismatchStopsBeforeCommit_AndExternalImageEditInvalidatesScheduledJob()
    {
        var (paths, markdown, repo) = CreateWorkspace("tag-mismatch-and-ext-edit");
        var article = CreateSampleArticleWithImages(paths, repo, "art-tag-ext", includeEyecatch: true, caption: "挿絵キャプション");
        var alice = new NoteAccountInfo { IsLoggedIn = true, AccountId = "alice", DisplayName = "Alice" };
        var now = new DateTimeOffset(2026, 12, 24, 19, 0, 0, TimeSpan.FromHours(9));
        var settings = new AppSettings { MissedScheduleGraceMinutes = 15, MissedSchedulePolicy = MissedSchedulePolicy.HoldAsMissed };

        using var coordinator = new PublishExecutionCoordinator(repo);
        var browser = new FakeNoteBrowserAutomation(markdown, article)
        {
            LoggedInAccount = alice,
            SimulatePreCommitTagMismatch = true
        };
        var autoService = new NoteAutoPublishService(markdown, repo, coordinator, browser);

        // 1. Tag verification mismatch stops BEFORE commit -> no UncertainResult lock left behind
        var tagFail = await autoService.ExecuteAsync(
            article,
            new AutoPublishOptions
            {
                TargetMode = PublishTargetMode.Publish,
                ResolvedTags = ["期待タグA", "期待タグB"],
                Source = PublishExecutionSource.Immediate
            },
            settings);
        Assert.False(tagFail.Success);
        Assert.False(tagFail.IsUncertainResult);
        Assert.Null(coordinator.GetLockForArticle(article.Id));

        // 2. External modification of image file on disk -> caught by content hash right before scheduled execution
        browser.SimulatePreCommitTagMismatch = false;
        using var scheduler = new PublishSchedulerService(
            repo,
            coordinator,
            autoService,
            id => id == article.Id ? article : null,
            () => settings,
            clock: () => now);

        var job = scheduler.ScheduleArticle(article, now.AddMinutes(5), PublishTargetMode.Publish, TagSelectionMode.UserSpecified, ["タグA"], alice);
        var inlineImgPath = paths.ResolveArticleRelativePath(article.FolderName, "images/ill-inline_v1.png");
        File.WriteAllBytes(inlineImgPath, [0x89, 0x50, 0x4E, 0x47, 0xFF, 0xFF, 0xFF, 0xFF, 0x01]);

        now = now.AddMinutes(5);
        await scheduler.ProcessDueJobsAsync(isStartupOrResume: false);
        Assert.Equal(ScheduledJobStatus.InvalidatedByEdit, scheduler.GetJob(job.JobId)!.Status);
        Assert.Equal(0, browser.PublishCallCount);
    }

    [Fact]
    public async Task Default15MinuteGraceWindow_RunsWithinGraceOnStartup_AndHoldsBeyondGrace()
    {
        var (paths, markdown, repo) = CreateWorkspace("grace-15m");
        var artWithin = CreateSampleArticleWithImages(paths, repo, "art-w", includeEyecatch: false, caption: "挿絵");
        var artBeyond = CreateSampleArticleWithImages(paths, repo, "art-b", includeEyecatch: false, caption: "挿絵");
        var baseTime = new DateTimeOffset(2026, 12, 24, 19, 0, 0, TimeSpan.FromHours(9));
        var now = baseTime;
        var alice = new NoteAccountInfo { IsLoggedIn = true, AccountId = "alice", DisplayName = "Alice" };
        var settings = new AppSettings { MissedScheduleGraceMinutes = 15, MissedSchedulePolicy = MissedSchedulePolicy.HoldAsMissed };

        using var coordinator = new PublishExecutionCoordinator(repo);
        var map = new Dictionary<string, BlogArticle> { [artWithin.Id] = artWithin, [artBeyond.Id] = artBeyond };
        var browser = new FakeNoteBrowserAutomation(markdown, artWithin) { LoggedInAccount = alice };
        var autoService = new NoteAutoPublishService(markdown, repo, coordinator, browser);

        using var scheduler = new PublishSchedulerService(
            repo,
            coordinator,
            autoService,
            id => map.GetValueOrDefault(id),
            () => settings,
            clock: () => now);

        var jobWithin = scheduler.ScheduleArticle(artWithin, baseTime.AddMinutes(-10), PublishTargetMode.Draft, TagSelectionMode.UserSpecified, [], alice);
        var jobBeyond = scheduler.ScheduleArticle(artBeyond, baseTime.AddMinutes(-16), PublishTargetMode.Publish, TagSelectionMode.UserSpecified, [], alice);

        await scheduler.ProcessDueJobsAsync(isStartupOrResume: true);
        Assert.Equal(ScheduledJobStatus.Succeeded, scheduler.GetJob(jobWithin.JobId)!.Status);
        Assert.Equal(ScheduledJobStatus.Missed, scheduler.GetJob(jobBeyond.JobId)!.Status);
    }

    [Fact]
    public void ThemeMode_ResolvesSystemLightDark_AndPersistsInSettingsJson()
    {
        Assert.True(AIBlogGarden.Infrastructure.ThemeManager.ResolveIsDark(AppThemeMode.Dark, () => false));
        Assert.False(AIBlogGarden.Infrastructure.ThemeManager.ResolveIsDark(AppThemeMode.Light, () => true));
        Assert.True(AIBlogGarden.Infrastructure.ThemeManager.ResolveIsDark(AppThemeMode.System, () => true));
        Assert.False(AIBlogGarden.Infrastructure.ThemeManager.ResolveIsDark(AppThemeMode.System, () => false));

        var (_, _, repo) = CreateWorkspace("theme_settings");
        var settings = repo.LoadSettings();
        Assert.Equal(AppThemeMode.System, settings.ThemeMode);

        settings.ThemeMode = AppThemeMode.Dark;
        repo.SaveSettings(settings);

        var reloaded = repo.LoadSettings();
        Assert.Equal(AppThemeMode.Dark, reloaded.ThemeMode);
    }

    [Fact]
    public void ResolveNoteViewTarget_ReturnsPublishedDraftOrNewEditorUrl_ByArticleState()
    {
        var settings = new AppSettings { NoteNewArticleUrl = "https://editor.note.com/new" };

        // 1. Published article -> published URL
        var publishedArticle = new BlogArticle
        {
            Id = "art-pub",
            Status = ArticleStatus.PublishedToNote,
            PublishedNoteUrl = "https://note.com/alice/n/n1234567890ab"
        };
        var pubTarget = AIBlogGarden.ViewModels.MainViewModel.ResolveNoteViewTarget(publishedArticle, [], [], settings);
        Assert.Equal(NoteViewTargetKind.PublishedPage, pubTarget.TargetKind);
        Assert.Equal("https://note.com/alice/n/n1234567890ab", pubTarget.Url);
        Assert.False(pubTarget.IsNewEditorFallback);

        // 2. Published via ledger fallback even if article.PublishedNoteUrl was cleared
        var ledgerArticle = new BlogArticle { Id = "art-ledger", Status = ArticleStatus.ReadyToPublish };
        var ledger = new[]
        {
            new PublishedArticleRecord
            {
                SourceArticleId = "art-ledger",
                Title = "台帳記録済み",
                ArticleUrl = "https://note.com/alice/n/n9999999999zz"
            }
        };
        var ledgerTarget = AIBlogGarden.ViewModels.MainViewModel.ResolveNoteViewTarget(ledgerArticle, [], ledger, settings);
        Assert.Equal(NoteViewTargetKind.PublishedPage, ledgerTarget.TargetKind);
        Assert.Equal("https://note.com/alice/n/n9999999999zz", ledgerTarget.Url);

        // 3. Draft-saved article -> draft edit URL
        var draftArticle = new BlogArticle
        {
            Id = "art-draft",
            Status = ArticleStatus.DraftSavedToNote,
            PublishedNoteUrl = "https://editor.note.com/notes/n7777777777aa/edit/"
        };
        var draftTarget = AIBlogGarden.ViewModels.MainViewModel.ResolveNoteViewTarget(draftArticle, [], [], settings);
        Assert.Equal(NoteViewTargetKind.DraftPage, draftTarget.TargetKind);
        Assert.Equal("https://editor.note.com/notes/n7777777777aa/edit/", draftTarget.Url);
        Assert.False(draftTarget.IsNewEditorFallback);

        // 4. Draft URL recorded on schedule job
        var jobDraftArticle = new BlogArticle { Id = "art-job-draft", Status = ArticleStatus.ReadyToPublish };
        var jobs = new[]
        {
            new ScheduledPublishJob
            {
                ArticleId = "art-job-draft",
                NoteDraftUrl = "https://note.com/notes/n8888888888bb/edit"
            }
        };
        var jobDraftTarget = AIBlogGarden.ViewModels.MainViewModel.ResolveNoteViewTarget(jobDraftArticle, jobs, [], settings);
        Assert.Equal(NoteViewTargetKind.DraftPage, jobDraftTarget.TargetKind);
        Assert.Equal("https://note.com/notes/n8888888888bb/edit", jobDraftTarget.Url);

        // 5. Unpublished article -> explicit /new URL
        var unpublished = new BlogArticle { Id = "art-new", Status = ArticleStatus.ReadyToPublish };
        var newTarget = AIBlogGarden.ViewModels.MainViewModel.ResolveNoteViewTarget(unpublished, [], [], settings);
        Assert.Equal(NoteViewTargetKind.NewEditor, newTarget.TargetKind);
        Assert.Equal("https://editor.note.com/new", newTarget.Url);
        Assert.True(newTarget.IsNewEditorFallback);
    }

    [Fact]
    public void ShouldNavigateNoteBrowser_ExplicitlyReturnsToNewEditor_AfterEditorClosedWithX()
    {
        var newTarget = new NoteViewNavigationTarget(
            "https://editor.note.com/new",
            IsNewEditorFallback: true,
            ArticleId: "art-1",
            TargetKind: NoteViewTargetKind.NewEditor);

        // Closed editor via top-left X -> landed on note.com/notes -> MUST explicitly return to /new
        Assert.True(AIBlogGarden.ViewModels.MainViewModel.ShouldNavigateNoteBrowser(
            newTarget,
            currentBrowserUrl: "https://note.com/notes",
            lastSyncedArticleId: "art-1"));

        // Still actively editing the same unpublished article in editor -> do NOT wipe editor
        Assert.False(AIBlogGarden.ViewModels.MainViewModel.ShouldNavigateNoteBrowser(
            newTarget,
            currentBrowserUrl: "https://editor.note.com/notes/n123456/edit/",
            lastSyncedArticleId: "art-1"));

        // Switched to a different unpublished article -> MUST navigate to fresh /new
        Assert.True(AIBlogGarden.ViewModels.MainViewModel.ShouldNavigateNoteBrowser(
            newTarget,
            currentBrowserUrl: "https://editor.note.com/notes/n123456/edit/",
            lastSyncedArticleId: "art-other"));

        // Published / draft target -> navigate unless already on that exact page
        var draftTarget = new NoteViewNavigationTarget(
            "https://editor.note.com/notes/n999999/edit/",
            IsNewEditorFallback: false,
            ArticleId: "art-2",
            TargetKind: NoteViewTargetKind.DraftPage);
        Assert.True(AIBlogGarden.ViewModels.MainViewModel.ShouldNavigateNoteBrowser(
            draftTarget,
            currentBrowserUrl: "https://editor.note.com/new",
            lastSyncedArticleId: "art-1"));
        Assert.False(AIBlogGarden.ViewModels.MainViewModel.ShouldNavigateNoteBrowser(
            draftTarget,
            currentBrowserUrl: "https://editor.note.com/notes/n999999/edit",
            lastSyncedArticleId: "art-2"));
    }

    [Fact]
    public void BuildPreviewHtml_DarkTheme_AppliesDarkCssStyles()
    {
        var (paths, markdown, repo) = CreateWorkspace("dark_preview");
        var article = CreateSampleArticleWithImages(paths, repo, "art-dark", includeEyecatch: false, caption: "キャプション");

        var lightHtml = markdown.BuildPreviewHtml(article, null, embedImagesAsDataUri: false, isDarkTheme: false);
        var darkHtml = markdown.BuildPreviewHtml(article, null, embedImagesAsDataUri: false, isDarkTheme: true);

        Assert.Contains("--page-bg: #f6f8f7;", lightHtml);
        Assert.DoesNotContain("--page-bg: #0f172a;", lightHtml);
        Assert.Contains("--page-bg: #0f172a;", darkHtml);
        Assert.Contains("--bg: #1e293b;", darkHtml);
        Assert.Contains(".article-body h2, .article-body h3 { color: #f8fafc !important; }", darkHtml);
    }

    [Fact]
    public void IsDeletedDraftRedirectUrl_DetectsNoteArticlesListRedirect_AndIgnoresEditorOrLogin()
    {
        const string draftUrl = "https://editor.note.com/notes/n1234567890ab/edit/";

        Assert.True(AIBlogGarden.ViewModels.MainViewModel.IsDeletedDraftRedirectUrl(draftUrl, "https://note.com/notes"));
        Assert.True(AIBlogGarden.ViewModels.MainViewModel.IsDeletedDraftRedirectUrl(draftUrl, "https://note.com/notes/"));
        Assert.True(AIBlogGarden.ViewModels.MainViewModel.IsDeletedDraftRedirectUrl(draftUrl, "https://note.com/notes?status=draft"));
        Assert.True(AIBlogGarden.ViewModels.MainViewModel.IsDeletedDraftRedirectUrl(draftUrl, "https://note.com/"));

        Assert.False(AIBlogGarden.ViewModels.MainViewModel.IsDeletedDraftRedirectUrl(draftUrl, "https://editor.note.com/notes/n1234567890ab/edit/"));
        Assert.False(AIBlogGarden.ViewModels.MainViewModel.IsDeletedDraftRedirectUrl(draftUrl, "https://editor.note.com/notes/n1234567890ab/publish/"));
        Assert.False(AIBlogGarden.ViewModels.MainViewModel.IsDeletedDraftRedirectUrl(draftUrl, "https://note.com/login"));
        Assert.False(AIBlogGarden.ViewModels.MainViewModel.IsDeletedDraftRedirectUrl("https://editor.note.com/new", "https://note.com/notes"));
    }

    [Fact]
    public async Task DraftToPublishSchedule_OpensExistingDraftWithoutReuploading_AndPublishesWithFinalizedTags()
    {
        var (paths, markdown, repo) = CreateWorkspace("draft_to_publish");
        var article = CreateSampleArticleWithImages(paths, repo, "art-d2p", includeEyecatch: true, caption: "黒猫");
        article.PublishedNoteUrl = "https://editor.note.com/notes/n_saved_draft_1/edit/";
        article.Status = ArticleStatus.DraftSavedToNote;
        repo.SaveArticle(article, exportStandaloneFiles: false);

        using var coordinator = new PublishExecutionCoordinator(repo);
        var browser = new FakeNoteBrowserAutomation(markdown, article);
        var autoService = new NoteAutoPublishService(markdown, repo, coordinator, browser);

        var now = new DateTimeOffset(2026, 12, 24, 19, 0, 0, TimeSpan.FromHours(9));
        var settings = new AppSettings();
        var alice = new NoteAccountInfo { IsLoggedIn = true, AccountId = "alice", DisplayName = "Alice" };

        using var scheduler = new PublishSchedulerService(
            repo,
            coordinator,
            autoService,
            id => id == article.Id ? article : null,
            () => settings,
            clock: () => now);

        var job = scheduler.ScheduleArticle(
            article,
            now.AddMinutes(-1),
            PublishTargetMode.Publish,
            TagSelectionMode.UserSpecified,
            ["創作", "黒猫"],
            alice,
            rescheduleJobId: null,
            noteDraftUrl: article.PublishedNoteUrl);

        Assert.Equal("https://editor.note.com/notes/n_saved_draft_1/edit/", job.NoteDraftUrl);

        await scheduler.ProcessDueJobsAsync(isStartupOrResume: false);

        var done = scheduler.GetJob(job.JobId)!;
        Assert.Equal(ScheduledJobStatus.Succeeded, done.Status);
        Assert.Equal(1, browser.OpenDraftCallCount);
        Assert.Equal(0, browser.NavigateNewCallCount);
        Assert.Equal(1, browser.PublishCallCount);
    }

    [Fact]
    public void ComboBoxModels_ToString_ReturnsReadableDisplayName()
    {
        var opt = new AIBlogGarden.ViewModels.SeriesOptionItem { SeriesId = null, DisplayName = "すべての記事" };
        Assert.Equal("すべての記事", opt.ToString());

        var art = new BlogArticle { Title = "星見の魔法学院", Status = ArticleStatus.ReflectedToBlog };
        Assert.Equal("星見の魔法学院", art.ToString());

        var changedProps = new List<string?>();
        art.PropertyChanged += (_, e) => changedProps.Add(e.PropertyName);
        art.Status = ArticleStatus.ReadyToPublish;
        Assert.Contains(nameof(BlogArticle.Status), changedProps);
        Assert.Contains(nameof(BlogArticle.StatusDisplayName), changedProps);
        Assert.Equal("投稿準備完了", art.StatusDisplayName);
    }

    [Fact]
    public void ExtractNoteKeyFromUrl_ParsesPublishEditAndPublicNoteUrls()
    {
        Assert.Equal("nd8b0db19a6be", WebView2NoteBrowserAutomation.ExtractNoteKeyFromUrl("https://editor.note.com/notes/nd8b0db19a6be/publish/"));
        Assert.Equal("nd8b0db19a6be", WebView2NoteBrowserAutomation.ExtractNoteKeyFromUrl("https://editor.note.com/notes/nd8b0db19a6be/edit/"));
        Assert.Equal("n67d15e7da1da", WebView2NoteBrowserAutomation.ExtractNoteKeyFromUrl("https://note.com/ruminar/n/n67d15e7da1da"));
        Assert.Null(WebView2NoteBrowserAutomation.ExtractNoteKeyFromUrl("https://note.com/notes"));
    }

    private (PortablePathService Paths, ArticleMarkdownService Markdown, WorkspaceRepository Repo) CreateWorkspace(string name)
    {
        var dir = Path.Combine(_tempRoot, name);
        Directory.CreateDirectory(dir);
        var paths = new PortablePathService(dir);
        var markdown = new ArticleMarkdownService(paths);
        var repo = new WorkspaceRepository(paths, markdown);
        return (paths, markdown, repo);
    }

    private static BlogArticle CreateSampleArticleWithImages(
        PortablePathService paths,
        WorkspaceRepository repo,
        string id,
        bool includeEyecatch,
        string caption)
    {
        var article = new BlogArticle
        {
            Id = id,
            Title = "雨の日の黒猫と魔法学院",
            Summary = "雨の日の猫カフェでのほっこり体験記。",
            Tags = ["日記", "猫"],
            BodyMarkdown = """
## はじめに

雨の日の午後、静かな路地裏のカフェに入りました。**温かい紅茶**の香りが広がります。

> **星見の魔法学院・心得**
> 1. 穏やかに過ごすこと
> 2. 猫をなでること

{{ILLUSTRATION:ill-inline}}

膝の上で丸くなった黒猫のおかげで、あっという間に夕暮れになりました。
"""
        };

        repo.SaveArticle(article, exportStandaloneFiles: false);
        var imagesDir = paths.GetArticleImagesDirectory(article.FolderName);
        Directory.CreateDirectory(imagesDir);

        var inlineFile = Path.Combine(imagesDir, "ill-inline_v1.png");
        File.WriteAllBytes(inlineFile, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        article.Illustrations.Add(new IllustrationSlot
        {
            Id = "ill-inline",
            Order = 1,
            Title = "膝の上の黒猫",
            Caption = caption,
            IsEyecatch = false,
            SelectedImageRelativePath = "images/ill-inline_v1.png",
            Status = IllustrationStatus.Generated
        });

        if (includeEyecatch)
        {
            var eyeFile = Path.Combine(imagesDir, "ill-eye_v1.png");
            File.WriteAllBytes(eyeFile, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
            article.Illustrations.Add(new IllustrationSlot
            {
                Id = "ill-eye",
                Order = 0,
                Title = "見出し画像",
                IsEyecatch = true,
                SelectedImageRelativePath = "images/ill-eye_v1.png",
                Status = IllustrationStatus.Generated
            });
        }

        repo.SaveArticle(article, exportStandaloneFiles: false);
        return article;
    }

    private static NoteEditorDomSnapshot BuildMatchingSnapshot(NoteExpectedVerificationModel expected)
    {
        var snapshot = new NoteEditorDomSnapshot
        {
            CurrentUrl = "https://note.com/notes/n12345/edit",
            HasTitle = true,
            TitleText = expected.ExpectedTitle,
            HasEditor = true,
            HasEyecatchImage = expected.Eyecatch is not null,
            EyecatchLoaded = expected.Eyecatch is not null
        };

        var rawLines = new List<string>();
        foreach (var seg in expected.ExpectedSegments)
        {
            if (seg.Kind == NoteDomSegmentKind.TextParagraph)
            {
                snapshot.BodySegments.Add(new NoteDomSegment
                {
                    Kind = NoteDomSegmentKind.TextParagraph,
                    Text = seg.RawText
                });
                rawLines.Add(seg.RawText);
            }
            else if (seg.Image is not null)
            {
                snapshot.BodySegments.Add(new NoteDomSegment
                {
                    Kind = NoteDomSegmentKind.InlineImage,
                    ImageSrc = "https://assets.st-note.com/img/uploaded.png",
                    ImageLoaded = true,
                    IsTemporaryBlob = false,
                    Caption = seg.Image.Caption
                });
            }
        }

        snapshot.RawBodyText = string.Join("\n\n", rawLines);
        return snapshot;
    }

    private sealed class FakeNoteBrowserAutomation : INoteBrowserAutomation
    {
        private readonly ArticleMarkdownService _markdown;
        public BlogArticle ActiveArticleForSnapshot { get; set; }
        public NoteAccountInfo LoggedInAccount { get; set; } = new() { IsLoggedIn = true, AccountId = "alice", DisplayName = "Alice" };
        public bool SimulateUncertainAfterSubmit { get; set; }
        public bool SimulatePreCommitTagMismatch { get; set; }
        public int DraftSaveCallCount { get; private set; }
        public int PublishCallCount { get; private set; }
        public int OpenDraftCallCount { get; private set; }
        public int NavigateNewCallCount { get; private set; }

        public FakeNoteBrowserAutomation(ArticleMarkdownService markdown, BlogArticle article)
        {
            _markdown = markdown;
            ActiveArticleForSnapshot = article;
        }

        public Task<NoteAccountInfo> GetCurrentAccountAsync(string noteBaseUrl, CancellationToken ct = default) =>
            Task.FromResult(LoggedInAccount);

        public Task<string> NavigateToNewEditorAsync(string newArticleUrl, CancellationToken ct = default)
        {
            NavigateNewCallCount++;
            return Task.FromResult("https://note.com/notes/n_fake_draft/edit");
        }

        public Task<string> OpenDraftEditorAsync(string draftEditUrl, CancellationToken ct = default)
        {
            OpenDraftCallCount++;
            return Task.FromResult(draftEditUrl);
        }

        public Task SetTitleAsync(string title, CancellationToken ct = default) => Task.CompletedTask;
        public Task UploadEyecatchImageAsync(string absoluteImagePath, CancellationToken ct = default) => Task.CompletedTask;
        public Task InsertBodyHtmlSegmentAsync(string html, string plainText, CancellationToken ct = default) => Task.CompletedTask;
        public Task InsertInlineImageAsync(string absoluteImagePath, string? caption, CancellationToken ct = default) => Task.CompletedTask;

        public Task<NoteEditorDomSnapshot> CaptureEditorSnapshotAsync(CancellationToken ct = default)
        {
            var expected = _markdown.BuildNoteExpectedVerificationModel(ActiveArticleForSnapshot);
            return Task.FromResult(BuildMatchingSnapshot(expected));
        }

        public Task<string?> GetCurrentEditorUrlAsync(CancellationToken ct = default) =>
            Task.FromResult<string?>("https://note.com/notes/n_fake_draft/edit");

        public Task<NoteDraftSaveOutcome> SaveDraftAsync(
            IReadOnlyList<string> resolvedTags,
            Action<string?> beforeSubmitCommit,
            CancellationToken ct = default)
        {
            DraftSaveCallCount++;
            beforeSubmitCommit("https://note.com/notes/n_fake_draft/edit");
            if (SimulateUncertainAfterSubmit)
            {
                return Task.FromResult(new NoteDraftSaveOutcome
                {
                    Confirmed = false,
                    ResultUncertain = true,
                    NoteDraftUrl = "https://note.com/notes/n_fake_draft/edit",
                    Summary = "下書き保存結果がタイムアウトしました。"
                });
            }

            var hasTags = resolvedTags.Count > 0;
            return Task.FromResult(new NoteDraftSaveOutcome
            {
                Confirmed = true,
                NoteDraftUrl = "https://note.com/notes/n_fake_draft/edit",
                TagsAppliedToNote = !hasTags,
                TagNoticeMessage = hasTags ? $"タグ未反映（ローカル保持: {string.Join(", ", resolvedTags)}）" : null,
                Summary = "下書き保存完了"
            });
        }

        public Task<NotePublishSubmitOutcome> PublishArticleAsync(
            IReadOnlyList<string> resolvedTags,
            Action<string?> beforeSubmitCommit,
            CancellationToken ct = default)
        {
            if (SimulatePreCommitTagMismatch)
            {
                return Task.FromResult(new NotePublishSubmitOutcome
                {
                    Confirmed = false,
                    ResultUncertain = false,
                    TagsVerifiedOnNote = false,
                    NoteDraftUrl = "https://note.com/notes/n_fake_draft/edit",
                    Summary = "ハッシュタグの反映確認に失敗したため、公開を中止しました（未送信）。"
                });
            }

            PublishCallCount++;
            beforeSubmitCommit("https://note.com/notes/n_fake_draft/edit");
            if (SimulateUncertainAfterSubmit)
            {
                return Task.FromResult(new NotePublishSubmitOutcome
                {
                    Confirmed = false,
                    ResultUncertain = true,
                    NoteDraftUrl = "https://note.com/notes/n_fake_draft/edit",
                    Summary = "公開結果がタイムアウトしました。"
                });
            }

            return Task.FromResult(new NotePublishSubmitOutcome
            {
                Confirmed = true,
                TagsVerifiedOnNote = true,
                VerifiedTags = resolvedTags.ToList(),
                NoteDraftUrl = "https://note.com/notes/n_fake_draft/edit",
                PublishedNoteUrl = $"https://note.com/{LoggedInAccount.AccountId}/n/n_fake_{PublishCallCount}",
                Summary = "公開完了"
            });
        }
    }

    private sealed class FakeTextAiService : ITextAiService
    {
        public int SuggestTagsCallCount { get; private set; }
        public int DuplicateEvalCallCount { get; private set; }
        public bool ThrowOnDuplicateEval { get; set; }
        public List<AiDuplicateJudgmentItem> NextDuplicateJudgments { get; set; } = [];

        public Task<ArticleDraftResult> DraftArticleAsync(ArticleDraftRequest request, AppSettings settings, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<ArticleRevisionResult> ReviseArticleAsync(ArticleRevisionRequest request, AppSettings settings, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<IllustrationProposalResult> ProposeIllustrationsAsync(BlogArticle article, SeriesProject? series, IReadOnlyList<ReferenceAsset> availableAssets, AppSettings settings, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<EpisodeSummaryResult> GenerateEpisodeSummaryAsync(BlogArticle article, SeriesProject? series, AppSettings settings, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<TagSuggestionResult> SuggestTagsAsync(BlogArticle article, SeriesProject? series, int maxTags, AppSettings settings, CancellationToken ct = default)
        {
            SuggestTagsCallCount++;
            return Task.FromResult(new TagSuggestionResult { Tags = ["AIタグ1", "AIタグ2"] });
        }

        public Task<AiDuplicateEvaluationResult> EvaluateDuplicateSimilarityAsync(
            BlogArticle targetArticle,
            IReadOnlyList<AiDuplicateCandidateInput> candidates,
            AppSettings settings,
            CancellationToken ct = default)
        {
            DuplicateEvalCallCount++;
            if (ThrowOnDuplicateEval)
            {
                throw new InvalidOperationException("CLI quota exhausted (simulated)");
            }

            return Task.FromResult(new AiDuplicateEvaluationResult { Judgments = NextDuplicateJudgments });
        }
    }
}
