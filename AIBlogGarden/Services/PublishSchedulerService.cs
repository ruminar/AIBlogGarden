using System.Runtime.InteropServices;
using AIBlogGarden.Models;
using Microsoft.Win32;

namespace AIBlogGarden.Services;

public sealed class ScheduleInvalidatedEventArgs(ScheduledPublishJob job, string message) : EventArgs
{
    public ScheduledPublishJob Job { get; } = job;
    public string Message { get; } = message;
}

public sealed class ScheduledJobCompletedEventArgs(ScheduledPublishJob job, AutoPublishResult result, PublishedArticleRecord? publishedRecord) : EventArgs
{
    public ScheduledPublishJob Job { get; } = job;
    public AutoPublishResult Result { get; } = result;
    public PublishedArticleRecord? PublishedRecord { get; } = publishedRecord;
}

/// <summary>
/// Manages persistent scheduled publishing jobs, startup crash recovery, missed-schedule policy
/// (distinguishing normal polling ticks from startup/sleep-resume so grace=0 never misfires),
/// automatic invalidation on post-schedule article edits, and serial execution with sleep prevention.
/// </summary>
public sealed class PublishSchedulerService : IDisposable
{
    private const int DefaultPollIntervalSeconds = 15;
    private const uint ES_CONTINUOUS = 0x80000000;
    private const uint ES_SYSTEM_REQUIRED = 0x00000001;

    private readonly WorkspaceRepository _repository;
    private readonly PublishExecutionCoordinator _coordinator;
    private readonly NoteAutoPublishService _autoPublishService;
    private readonly Func<string, BlogArticle?> _articleResolver;
    private readonly Func<AppSettings> _settingsProvider;
    private readonly Func<DateTimeOffset> _clock;
    private readonly bool _readOnlyProbe;
    private readonly bool _canExecuteScheduled;

    private readonly object _jobsSync = new();
    private readonly List<ScheduledPublishJob> _jobs;
    private readonly SemaphoreSlim _tickGate = new(1, 1);

    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private DateTimeOffset? _lastTickAt;
    private bool _disposed;

    public bool IsRunningJob { get; private set; }
    public bool CanExecuteScheduled => _canExecuteScheduled && !_readOnlyProbe;

    public event EventHandler? JobsChanged;
    public event EventHandler<ScheduleInvalidatedEventArgs>? JobInvalidatedByEdit;
    public event EventHandler<ScheduledJobCompletedEventArgs>? JobExecuted;
    public event EventHandler<string>? SchedulerNotice;

    public PublishSchedulerService(
        WorkspaceRepository repository,
        PublishExecutionCoordinator coordinator,
        NoteAutoPublishService autoPublishService,
        Func<string, BlogArticle?> articleResolver,
        Func<AppSettings> settingsProvider,
        bool canExecuteScheduled = true,
        bool readOnlyProbe = false,
        Func<DateTimeOffset>? clock = null)
    {
        _repository = repository;
        _coordinator = coordinator;
        _autoPublishService = autoPublishService;
        _articleResolver = articleResolver;
        _settingsProvider = settingsProvider;
        _canExecuteScheduled = canExecuteScheduled;
        _readOnlyProbe = readOnlyProbe;
        _clock = clock ?? (() => DateTimeOffset.Now);
        _jobs = _repository.LoadScheduleJobs(readOnly: readOnlyProbe);
    }

    public IReadOnlyList<ScheduledPublishJob> GetAllJobs()
    {
        lock (_jobsSync)
        {
            return _jobs
                .OrderBy(j => j.IsActiveForArticle ? 0 : 1)
                .ThenBy(j => j.ScheduledAt)
                .ThenByDescending(j => j.UpdatedAt)
                .ToList();
        }
    }

    public ScheduledPublishJob? GetJob(string jobId)
    {
        lock (_jobsSync)
        {
            return _jobs.FirstOrDefault(j => string.Equals(j.JobId, jobId, StringComparison.OrdinalIgnoreCase));
        }
    }

    public ScheduledPublishJob? GetActiveJobForArticle(string articleId)
    {
        lock (_jobsSync)
        {
            return _jobs.FirstOrDefault(j =>
                string.Equals(j.ArticleId, articleId, StringComparison.OrdinalIgnoreCase) &&
                j.IsActiveForArticle);
        }
    }

    /// <summary>
    /// Performs startup crash recovery and evaluates startup missed schedules.
    /// Never writes anything in read-only probe mode.
    /// </summary>
    public List<ScheduledPublishJob> InitializeOnStartup()
    {
        if (_readOnlyProbe)
        {
            return [];
        }

        var affected = new List<ScheduledPublishJob>();
        var escalatedLocks = _coordinator.RecoverStaleLocksOnStartup();
        var escalatedByArticle = escalatedLocks
            .Select(l => l.ArticleId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        bool changed = false;
        var now = _clock();

        lock (_jobsSync)
        {
            // 1. Recover any job left in Running state from an unexpected crash
            foreach (var job in _jobs.Where(j => j.Status == ScheduledJobStatus.Running))
            {
                if (job.CommitAttemptedAt.HasValue || escalatedByArticle.Contains(job.ArticleId))
                {
                    job.Status = ScheduledJobStatus.UncertainResult;
                    job.ErrorMessage = "前回の送信実行中にアプリが終了したため、投稿結果が不明です。二重投稿防止のため自動再実行をロックしました。note側を確認してください。";
                    job.Logs.Add($"[{now:HH:mm:ss}] ⚠ 起動時復旧: 送信着手後の異常終了を検知し、結果不明ロックへ移行しました。");
                }
                else
                {
                    job.Status = ScheduledJobStatus.Failed;
                    job.ErrorMessage = "前回の実行が送信前に中断されました。必要に応じて再予約または再実行してください。";
                    job.Logs.Add($"[{now:HH:mm:ss}] ⚠ 起動時復旧: 送信前の異常終了を検知し、失敗状態へ移行しました。");
                }
                job.UpdatedAt = now;
                affected.Add(job);
                changed = true;
            }

            // 2. Also sync any active job whose article holds an UncertainResult lock from another path
            foreach (var job in _jobs.Where(j => j.Status == ScheduledJobStatus.Pending))
            {
                var artLock = _coordinator.GetLockForArticle(job.ArticleId);
                if (artLock?.State == PublishLockState.UncertainResult)
                {
                    job.Status = ScheduledJobStatus.UncertainResult;
                    job.NoteDraftUrl ??= artLock.NoteDraftUrl;
                    job.ErrorMessage = artLock.Reason;
                    job.UpdatedAt = now;
                    affected.Add(job);
                    changed = true;
                }
            }

            if (changed)
            {
                _repository.SaveScheduleJobs(_jobs);
            }
        }

        // 3. Apply missed-schedule policy for overdue jobs detected at startup
        var missed = ApplyMissedSchedulePolicy(now);
        affected.AddRange(missed);
        _lastTickAt = now;

        if (changed || missed.Count > 0)
        {
            JobsChanged?.Invoke(this, EventArgs.Empty);
        }

        return affected;
    }

    public void Start()
    {
        if (!CanExecuteScheduled || _loopTask is not null)
        {
            return;
        }

        _loopCts = new CancellationTokenSource();
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        _loopTask = Task.Run(() => RunTimerLoopAsync(_loopCts.Token));
    }

    public async Task StopAsync()
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        if (_loopCts is null)
        {
            return;
        }

        try
        {
            await _loopCts.CancelAsync();
            if (_loopTask is not null)
            {
                await _loopTask;
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _loopCts.Dispose();
            _loopCts = null;
            _loopTask = null;
        }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume && CanExecuteScheduled)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await ProcessDueJobsAsync(isStartupOrResume: true, _loopCts?.Token ?? CancellationToken.None);
                }
                catch
                {
                    // Ignore background resume errors
                }
            });
        }
    }

    private async Task RunTimerLoopAsync(CancellationToken ct)
    {
        // Initial startup evaluation (executes any RunImmediatelyOnStartup / RunDraftOnlyHoldPublish / within-grace jobs)
        try
        {
            await ProcessDueJobsAsync(isStartupOrResume: true, ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            SchedulerNotice?.Invoke(this, $"タイマー起動時チェックでエラーが発生しました: {ex.Message}");
        }

        while (!ct.IsCancellationRequested)
        {
            var delay = ComputeNextTimerDelay(_clock());
            try
            {
                await Task.Delay(delay, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            try
            {
                var now = _clock();
                // Detect unexpected suspend / clock jump exceeding 3x poll interval (>= 60s)
                var isResume = _lastTickAt.HasValue &&
                               (now - _lastTickAt.Value) > TimeSpan.FromSeconds(Math.Max(DefaultPollIntervalSeconds * 3, 60));
                await ProcessDueJobsAsync(isStartupOrResume: isResume, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                SchedulerNotice?.Invoke(this, $"タイマー監視中にエラーが発生しました: {ex.Message}");
            }
        }
    }

    public TimeSpan ComputeNextTimerDelay(DateTimeOffset now)
    {
        lock (_jobsSync)
        {
            var nextPending = _jobs
                .Where(j => j.Status == ScheduledJobStatus.Pending)
                .OrderBy(j => j.ScheduledAt)
                .FirstOrDefault();

            if (nextPending is null)
            {
                return TimeSpan.FromSeconds(DefaultPollIntervalSeconds);
            }

            var remaining = nextPending.ScheduledAt - now;
            if (remaining <= TimeSpan.Zero)
            {
                return TimeSpan.FromMilliseconds(250);
            }

            if (remaining <= TimeSpan.FromSeconds(60))
            {
                var ms = Math.Clamp(remaining.TotalMilliseconds, 250, DefaultPollIntervalSeconds * 1000);
                return TimeSpan.FromMilliseconds(ms);
            }

            return TimeSpan.FromSeconds(DefaultPollIntervalSeconds);
        }
    }

    /// <summary>
    /// Creates or re-schedules a job for an article with finalized tags, content hash, and note account.
    /// Rejects registration if the article holds an active anti-double-submit lock.
    /// </summary>
    public ScheduledPublishJob ScheduleArticle(
        BlogArticle article,
        DateTimeOffset scheduledAt,
        PublishTargetMode publishMode,
        TagSelectionMode tagMode,
        IReadOnlyList<string> finalizedTags,
        NoteAccountInfo accountInfo,
        string? rescheduleJobId = null,
        string? noteDraftUrl = null)
    {
        if (!accountInfo.IsLoggedIn || string.IsNullOrWhiteSpace(accountInfo.AccountId))
        {
            throw new InvalidOperationException("note.com にログインした状態で予約登録してください（実行時のアカウント変更検知に必要です）。");
        }

        var existingLock = _coordinator.GetLockForArticle(article.Id);
        if (existingLock is not null)
        {
            var reason = existingLock.State == PublishLockState.UncertainResult
                ? "この記事は前回の投稿結果が不明のためロック中です。note側を目視確認しロックを解除するまで予約できません。"
                : "この記事は現在自動投稿を実行中のため予約できません。";
            throw new InvalidOperationException(reason);
        }

        var contentHash = _repository.ComputeArticleContentHash(article);
        var normalizedTags = PublishedArticleRecord.NormalizeTags(finalizedTags);
        var summarySnapshot = DuplicateCheckService.BuildComparableExcerpt(article);
        var now = _clock();

        ScheduledPublishJob targetJob;
        lock (_jobsSync)
        {
            if (!string.IsNullOrWhiteSpace(rescheduleJobId))
            {
                var existing = _jobs.FirstOrDefault(j => string.Equals(j.JobId, rescheduleJobId, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException("更新対象の予約が見つかりませんでした。");
                if (existing.Status is ScheduledJobStatus.Running or ScheduledJobStatus.UncertainResult)
                {
                    throw new InvalidOperationException("実行中または結果不明ロック中の予約は変更できません。");
                }

                existing.ArticleFolderName = article.FolderName;
                existing.ArticleTitleSnapshot = article.DisplayTitle;
                existing.ArticleSummarySnapshot = summarySnapshot;
                existing.SeriesId = article.SeriesId;
                existing.ScheduledAt = scheduledAt;
                existing.PublishMode = publishMode;
                existing.TagMode = tagMode;
                existing.ResolvedTags = normalizedTags;
                existing.ArticleContentHash = contentHash;
                existing.ExpectedNoteAccountId = accountInfo.AccountId;
                existing.ExpectedNoteAccountDisplayName = accountInfo.DisplayName;
                if (!string.IsNullOrWhiteSpace(noteDraftUrl))
                {
                    existing.NoteDraftUrl = noteDraftUrl.Trim();
                }
                existing.Status = ScheduledJobStatus.Pending;
                existing.ErrorMessage = null;
                existing.TagNoticeMessage = null;
                existing.UpdatedAt = now;
                existing.Logs.Add($"[{now:HH:mm:ss}] 予約を更新・再登録しました（予定: {scheduledAt:yyyy/MM/dd HH:mm} / @{accountInfo.AccountId}）。");
                targetJob = existing;
            }
            else
            {
                var activeForSameArticle = _jobs.FirstOrDefault(j =>
                    string.Equals(j.ArticleId, article.Id, StringComparison.OrdinalIgnoreCase) &&
                    j.IsActiveForArticle);

                if (activeForSameArticle is not null)
                {
                    throw new InvalidOperationException($"この記事には既にアクティブな予約（{activeForSameArticle.StatusDisplayName} / {activeForSameArticle.ScheduledAt:yyyy/MM/dd HH:mm}）が存在します。既存の予約を変更または取消してください。");
                }

                targetJob = new ScheduledPublishJob
                {
                    ArticleId = article.Id,
                    ArticleFolderName = article.FolderName,
                    ArticleTitleSnapshot = article.DisplayTitle,
                    ArticleSummarySnapshot = summarySnapshot,
                    SeriesId = article.SeriesId,
                    ScheduledAt = scheduledAt,
                    PublishMode = publishMode,
                    TagMode = tagMode,
                    ResolvedTags = normalizedTags,
                    ArticleContentHash = contentHash,
                    ExpectedNoteAccountId = accountInfo.AccountId,
                    ExpectedNoteAccountDisplayName = accountInfo.DisplayName,
                    NoteDraftUrl = !string.IsNullOrWhiteSpace(noteDraftUrl)
                        ? noteDraftUrl.Trim()
                        : (article.PublishedNoteUrl is { } u && u.Contains("/notes/", StringComparison.OrdinalIgnoreCase) && u.Contains("/edit", StringComparison.OrdinalIgnoreCase) ? u.Trim() : null),
                    Status = ScheduledJobStatus.Pending,
                    CreatedAt = now,
                    UpdatedAt = now,
                    Logs =
                    [
                        $"[{now:HH:mm:ss}] 予約を登録しました（予定: {scheduledAt:yyyy/MM/dd HH:mm} / {(publishMode == PublishTargetMode.Publish ? "公開投稿" : "下書き保存")} / タグ: {(normalizedTags.Count > 0 ? string.Join(", ", normalizedTags) : "なし")} / @{accountInfo.AccountId}）。"
                    ]
                };

                _jobs.Add(targetJob);
            }

            _repository.SaveScheduleJobs(_jobs);
        }

        JobsChanged?.Invoke(this, EventArgs.Empty);
        return targetJob;
    }

    public bool CancelJob(string jobId)
    {
        var now = _clock();
        bool changed = false;

        lock (_jobsSync)
        {
            var job = _jobs.FirstOrDefault(j => string.Equals(j.JobId, jobId, StringComparison.OrdinalIgnoreCase));
            if (job is null || job.Status is ScheduledJobStatus.Running or ScheduledJobStatus.UncertainResult or ScheduledJobStatus.Succeeded)
            {
                return false;
            }

            job.Status = ScheduledJobStatus.Canceled;
            job.UpdatedAt = now;
            job.Logs.Add($"[{now:HH:mm:ss}] ユーザーにより予約を取り消しました。");
            _repository.SaveScheduleJobs(_jobs);
            changed = true;
        }

        if (changed)
        {
            JobsChanged?.Invoke(this, EventArgs.Empty);
        }

        return changed;
    }

    public bool DeleteFinishedJob(string jobId)
    {
        bool removed;
        lock (_jobsSync)
        {
            var job = _jobs.FirstOrDefault(j => string.Equals(j.JobId, jobId, StringComparison.OrdinalIgnoreCase));
            if (job is null || job.Status is ScheduledJobStatus.Running or ScheduledJobStatus.UncertainResult)
            {
                return false;
            }

            removed = _jobs.Remove(job);
            if (removed)
            {
                _repository.SaveScheduleJobs(_jobs);
            }
        }

        if (removed)
        {
            JobsChanged?.Invoke(this, EventArgs.Empty);
        }

        return removed;
    }

    /// <summary>
    /// Automatically cancels any Pending/Missed scheduled job when the article's title, body,
    /// tags, captions, or illustration images are modified after scheduling.
    /// </summary>
    public List<ScheduledPublishJob> NotifyArticleModified(BlogArticle article)
    {
        if (_readOnlyProbe)
        {
            return [];
        }

        var currentHash = _repository.ComputeArticleContentHash(article);
        var invalidated = new List<ScheduledPublishJob>();
        var now = _clock();

        lock (_jobsSync)
        {
            foreach (var job in _jobs.Where(j =>
                         string.Equals(j.ArticleId, article.Id, StringComparison.OrdinalIgnoreCase) &&
                         j.Status is ScheduledJobStatus.Pending or ScheduledJobStatus.Missed))
            {
                if (!string.Equals(job.ArticleContentHash, currentHash, StringComparison.OrdinalIgnoreCase))
                {
                    job.Status = ScheduledJobStatus.InvalidatedByEdit;
                    job.UpdatedAt = now;
                    job.ErrorMessage = "予約後に記事・タグ・画像・キャプションが変更されたため、投稿予約を自動解除しました。内容を確認のうえ再予約してください。";
                    job.Logs.Add($"[{now:HH:mm:ss}] ⚠ 記事または画像の変更を検知したため予約を自動解除しました。");
                    invalidated.Add(job);
                }
            }

            if (invalidated.Count > 0)
            {
                _repository.SaveScheduleJobs(_jobs);
            }
        }

        if (invalidated.Count > 0)
        {
            JobsChanged?.Invoke(this, EventArgs.Empty);
            foreach (var job in invalidated)
            {
                var msg = $"記事「{article.DisplayTitle}」または画像が変更されたため、投稿予約（予定: {job.ScheduledAt:yyyy/MM/dd HH:mm}）を自動解除しました。内容を確認のうえ再予約してください。";
                JobInvalidatedByEdit?.Invoke(this, new ScheduleInvalidatedEventArgs(job, msg));
            }
        }

        return invalidated;
    }

    /// <summary>
    /// Evaluates overdue schedules ONLY on startup / sleep-resume (never misfiring during normal polling
    /// ticks even when MissedScheduleGraceMinutes == 0), then serially executes due Pending jobs.
    /// </summary>
    public async Task ProcessDueJobsAsync(bool isStartupOrResume = false, CancellationToken ct = default)
    {
        if (!CanExecuteScheduled)
        {
            return;
        }

        await _tickGate.WaitAsync(ct);
        try
        {
            var now = _clock();
            if (isStartupOrResume)
            {
                var missed = ApplyMissedSchedulePolicy(now);
                if (missed.Count > 0)
                {
                    JobsChanged?.Invoke(this, EventArgs.Empty);
                    SchedulerNotice?.Invoke(this, $"予定日時を過ぎた予約投稿が {missed.Count} 件あります。「予約・投稿管理」で確認してください。");
                }
            }

            _lastTickAt = now;

            while (!ct.IsCancellationRequested)
            {
                ScheduledPublishJob? nextDue;
                lock (_jobsSync)
                {
                    var currentNow = _clock();
                    nextDue = _jobs
                        .Where(j => j.Status == ScheduledJobStatus.Pending && j.ScheduledAt <= currentNow)
                        .OrderBy(j => j.ScheduledAt)
                        .ThenBy(j => j.CreatedAt)
                        .FirstOrDefault();
                }

                if (nextDue is null)
                {
                    break;
                }

                await ExecuteJobCoreAsync(nextDue.JobId, onProgress: null, ct);
                _lastTickAt = _clock();
            }
        }
        finally
        {
            _tickGate.Release();
        }
    }

    public async Task<AutoPublishResult> RunJobNowAsync(string jobId, Action<string>? onProgress = null, CancellationToken ct = default)
    {
        if (!CanExecuteScheduled)
        {
            return new AutoPublishResult
            {
                Success = false,
                Summary = "多重起動中のため、このウィンドウからは予約ジョブを実行できません。"
            };
        }

        await _tickGate.WaitAsync(ct);
        try
        {
            return await ExecuteJobCoreAsync(jobId, onProgress, ct);
        }
        finally
        {
            _tickGate.Release();
        }
    }

    /// <summary>
    /// Resolves an UncertainResult job after the user manually verified note.com.
    /// </summary>
    public PublishedArticleRecord? ResolveUncertainJobAsPublished(string jobId, string publishedUrl)
    {
        var now = _clock();
        ScheduledPublishJob? job;
        BlogArticle? article;

        lock (_jobsSync)
        {
            job = _jobs.FirstOrDefault(j => string.Equals(j.JobId, jobId, StringComparison.OrdinalIgnoreCase));
            if (job is null || job.Status != ScheduledJobStatus.UncertainResult)
            {
                return null;
            }

            article = _articleResolver(job.ArticleId);
            job.Status = ScheduledJobStatus.Succeeded;
            job.PublishedNoteUrl = publishedUrl.Trim();
            job.CompletedAt = now;
            job.UpdatedAt = now;
            job.ErrorMessage = null;
            job.Logs.Add($"[{now:HH:mm:ss}] ✅ ユーザー目視確認により投稿済みとして確定しました ({job.PublishedNoteUrl})。");
            _repository.SaveScheduleJobs(_jobs);
        }

        _coordinator.ReleaseLock(job.ArticleId);

        PublishedArticleRecord? record = null;
        if (job.PublishMode == PublishTargetMode.Publish)
        {
            record = new PublishedArticleRecord
            {
                SourceArticleId = job.ArticleId,
                SeriesId = article?.SeriesId ?? job.SeriesId,
                Title = article?.DisplayTitle ?? job.ArticleTitleSnapshot,
                Summary = article is not null ? DuplicateCheckService.BuildComparableExcerpt(article) : job.ArticleSummarySnapshot,
                Tags = PublishedArticleRecord.NormalizeTags(job.ResolvedTags),
                PublishedAt = now,
                ArticleUrl = job.PublishedNoteUrl ?? string.Empty
            };
        }

        JobsChanged?.Invoke(this, EventArgs.Empty);
        return record;
    }

    public bool UnlockUncertainJobAsNotPublished(string jobId)
    {
        var now = _clock();
        ScheduledPublishJob? job;

        lock (_jobsSync)
        {
            job = _jobs.FirstOrDefault(j => string.Equals(j.JobId, jobId, StringComparison.OrdinalIgnoreCase));
            if (job is null || job.Status != ScheduledJobStatus.UncertainResult)
            {
                return false;
            }

            job.Status = ScheduledJobStatus.Failed;
            job.UpdatedAt = now;
            job.ErrorMessage = "ユーザーによりnote側未投稿を確認し、再実行ロックを解除しました。必要に応じて再予約または再実行してください。";
            job.Logs.Add($"[{now:HH:mm:ss}] 🔓 ユーザー目視確認により未投稿確定・再実行ロックを解除しました。");
            _repository.SaveScheduleJobs(_jobs);
        }

        _coordinator.ReleaseLock(job.ArticleId);
        JobsChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private List<ScheduledPublishJob> ApplyMissedSchedulePolicy(DateTimeOffset now)
    {
        var settings = _settingsProvider();
        var grace = TimeSpan.FromMinutes(Math.Max(0, settings.MissedScheduleGraceMinutes));
        var policy = settings.MissedSchedulePolicy;
        var newlyMissed = new List<ScheduledPublishJob>();

        lock (_jobsSync)
        {
            foreach (var job in _jobs.Where(j => j.Status == ScheduledJobStatus.Pending))
            {
                if (now <= job.ScheduledAt + grace)
                {
                    continue;
                }

                bool shouldHoldAsMissed = policy switch
                {
                    MissedSchedulePolicy.HoldAsMissed => true,
                    MissedSchedulePolicy.RunDraftOnlyHoldPublish => job.PublishMode == PublishTargetMode.Publish,
                    MissedSchedulePolicy.RunImmediatelyOnStartup => false,
                    _ => true
                };

                if (shouldHoldAsMissed)
                {
                    job.Status = ScheduledJobStatus.Missed;
                    job.UpdatedAt = now;
                    job.ErrorMessage = $"アプリ終了中またはPC停止中に予定日時（{job.ScheduledAt:yyyy/MM/dd HH:mm}）から猶予時間（{settings.MissedScheduleGraceMinutes}分）を超過したため、自動実行せず確認待ちにしました。";
                    job.Logs.Add($"[{now:HH:mm:ss}] ⏰ 予定時刻超過（猶予 {settings.MissedScheduleGraceMinutes}分超過）により確認待ちへ移行しました。");
                    newlyMissed.Add(job);
                }
            }

            if (newlyMissed.Count > 0)
            {
                _repository.SaveScheduleJobs(_jobs);
            }
        }

        return newlyMissed;
    }

    private async Task<AutoPublishResult> ExecuteJobCoreAsync(string jobId, Action<string>? onProgress, CancellationToken ct)
    {
        ScheduledPublishJob? job;
        var now = _clock();

        lock (_jobsSync)
        {
            job = _jobs.FirstOrDefault(j => string.Equals(j.JobId, jobId, StringComparison.OrdinalIgnoreCase));
            if (job is null)
            {
                return new AutoPublishResult { Success = false, Summary = "指定された予約ジョブが見つかりません。" };
            }

            if (job.Status == ScheduledJobStatus.UncertainResult)
            {
                return new AutoPublishResult
                {
                    Success = false,
                    IsUncertainResult = true,
                    IsBlockedByLock = true,
                    Summary = "結果不明ロック中の予約は自動実行できません。note側を目視確認してください。"
                };
            }

            job.Status = ScheduledJobStatus.Running;
            job.LastAttemptAt = now;
            job.UpdatedAt = now;
            job.ErrorMessage = null;
            job.Logs.Add($"[{now:HH:mm:ss}] ▶ 予約投稿の実行を開始します（AI呼出なし・予約時確定タグ使用）。");
            _repository.SaveScheduleJobs(_jobs);
        }

        JobsChanged?.Invoke(this, EventArgs.Empty);

        var article = _articleResolver(job.ArticleId);
        if (article is null)
        {
            var missingRes = new AutoPublishResult
            {
                Success = false,
                TargetMode = job.PublishMode,
                Summary = $"対象記事（{job.ArticleTitleSnapshot}）が見つからないため実行できませんでした。"
            };

            lock (_jobsSync)
            {
                job.Status = ScheduledJobStatus.Failed;
                job.ErrorMessage = missingRes.Summary;
                job.UpdatedAt = _clock();
                job.Logs.Add($"[{job.UpdatedAt:HH:mm:ss}] ❌ {missingRes.Summary}");
                _repository.SaveScheduleJobs(_jobs);
            }

            JobsChanged?.Invoke(this, EventArgs.Empty);
            JobExecuted?.Invoke(this, new ScheduledJobCompletedEventArgs(job, missingRes, null));
            return missingRes;
        }

        var options = new AutoPublishOptions
        {
            TargetMode = job.PublishMode,
            TagMode = job.TagMode,
            ResolvedTags = [.. job.ResolvedTags],
            Source = PublishExecutionSource.Scheduled,
            JobId = job.JobId,
            ExpectedNoteAccountId = job.ExpectedNoteAccountId,
            ExpectedArticleContentHash = job.ArticleContentHash,
            ExistingDraftUrl = job.NoteDraftUrl
        };

        IsRunningJob = true;
        PreventSystemSleep(true);
        try
        {
            var result = await _autoPublishService.ExecuteAsync(
                article,
                options,
                _settingsProvider(),
                msg => onProgress?.Invoke(msg),
                ct);

            var doneAt = _clock();
            PublishedArticleRecord? newPublishedRecord = null;

            lock (_jobsSync)
            {
                foreach (var line in result.Logs)
                {
                    job.Logs.Add(line);
                }

                var currentLock = _coordinator.GetLockForArticle(job.ArticleId);
                if (currentLock?.CommitAttemptedAt is { } committedAt)
                {
                    job.CommitAttemptedAt = committedAt;
                }

                job.NoteDraftUrl = result.NoteDraftUrl ?? job.NoteDraftUrl;
                job.PublishedNoteUrl = result.PublishedNoteUrl ?? job.PublishedNoteUrl;
                job.TagsAppliedToNote = result.TagsAppliedToNote;
                job.TagNoticeMessage = result.TagNoticeMessage;
                job.UpdatedAt = doneAt;

                if (result.Success)
                {
                    job.Status = ScheduledJobStatus.Succeeded;
                    job.CompletedAt = doneAt;
                    job.ErrorMessage = null;

                    if (job.PublishMode == PublishTargetMode.Publish)
                    {
                        newPublishedRecord = new PublishedArticleRecord
                        {
                            SourceArticleId = article.Id,
                            SeriesId = article.SeriesId,
                            Title = article.DisplayTitle,
                            Summary = DuplicateCheckService.BuildComparableExcerpt(article),
                            Tags = PublishedArticleRecord.NormalizeTags(result.AppliedTags.Count > 0 ? result.AppliedTags : job.ResolvedTags),
                            PublishedAt = doneAt,
                            ArticleUrl = result.PublishedNoteUrl ?? string.Empty
                        };
                    }
                }
                else if (result.IsUncertainResult)
                {
                    job.Status = ScheduledJobStatus.UncertainResult;
                    job.ErrorMessage = result.Summary;
                }
                else if (result.IsAccountMismatch)
                {
                    job.Status = ScheduledJobStatus.OnHoldAccountMismatch;
                    job.ErrorMessage = result.Summary;
                }
                else if (result.IsInvalidatedByEdit)
                {
                    job.Status = ScheduledJobStatus.InvalidatedByEdit;
                    job.ErrorMessage = result.Summary;
                }
                else
                {
                    job.Status = ScheduledJobStatus.Failed;
                    job.ErrorMessage = result.Summary;
                }

                _repository.SaveScheduleJobs(_jobs);
            }

            JobsChanged?.Invoke(this, EventArgs.Empty);
            JobExecuted?.Invoke(this, new ScheduledJobCompletedEventArgs(job, result, newPublishedRecord));
            return result;
        }
        finally
        {
            PreventSystemSleep(false);
            IsRunningJob = false;
        }
    }

    private static void PreventSystemSleep(bool prevent)
    {
        try
        {
            _ = SetThreadExecutionState(prevent ? (ES_CONTINUOUS | ES_SYSTEM_REQUIRED) : ES_CONTINUOUS);
        }
        catch
        {
            // Ignore platform P/Invoke failures
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SetThreadExecutionState(uint esFlags);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        try { _loopCts?.Cancel(); } catch { }
        _loopCts?.Dispose();
        _tickGate.Dispose();
    }
}
