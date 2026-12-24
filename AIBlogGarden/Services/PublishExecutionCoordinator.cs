using AIBlogGarden.Models;

namespace AIBlogGarden.Services;

/// <summary>
/// Coordinates exclusive publish execution and maintains per-article persistent anti-double-submit
/// locks (data/publish/publish-locks.json) shared across both immediate and scheduled publishing.
/// </summary>
public sealed class PublishExecutionCoordinator : IDisposable
{
    private readonly WorkspaceRepository _repository;
    private readonly SemaphoreSlim _executionGate = new(1, 1);
    private readonly object _storeSync = new();
    private readonly List<ArticlePublishLock> _locks;

    public event EventHandler? LocksChanged;

    public PublishExecutionCoordinator(WorkspaceRepository repository, bool readOnlyProbe = false)
    {
        _repository = repository;
        _locks = _repository.LoadPublishLocks(readOnly: readOnlyProbe);
    }

    public IReadOnlyList<ArticlePublishLock> GetAllLocks()
    {
        lock (_storeSync)
        {
            return _locks.Select(CloneLock).ToList();
        }
    }

    public ArticlePublishLock? GetLockForArticle(string articleId)
    {
        if (string.IsNullOrWhiteSpace(articleId))
        {
            return null;
        }

        lock (_storeSync)
        {
            var found = _locks.FirstOrDefault(l => string.Equals(l.ArticleId, articleId, StringComparison.OrdinalIgnoreCase));
            return found is null ? null : CloneLock(found);
        }
    }

    /// <summary>
    /// On startup, converts any leftover InFlight lock from a previous crash:
    /// - If CommitAttemptedAt was recorded -> escalate to UncertainResult (strictly blocks auto re-run).
    /// - Otherwise -> remove stale pre-submit lock cleanly.
    /// </summary>
    public List<ArticlePublishLock> RecoverStaleLocksOnStartup()
    {
        var escalated = new List<ArticlePublishLock>();
        bool changed = false;

        lock (_storeSync)
        {
            for (int i = _locks.Count - 1; i >= 0; i--)
            {
                var item = _locks[i];
                if (item.State != PublishLockState.InFlight)
                {
                    continue;
                }

                if (item.CommitAttemptedAt.HasValue)
                {
                    item.State = PublishLockState.UncertainResult;
                    item.Reason = "前回の投稿送信処理中にアプリが終了したため、投稿結果が不明です。note側の公開記事・下書き一覧を確認してください。";
                    escalated.Add(CloneLock(item));
                }
                else
                {
                    _locks.RemoveAt(i);
                }
                changed = true;
            }

            if (changed)
            {
                _repository.SavePublishLocks(_locks);
            }
        }

        if (changed)
        {
            LocksChanged?.Invoke(this, EventArgs.Empty);
        }

        return escalated;
    }

    public async Task<T> RunExclusiveAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct = default)
    {
        await _executionGate.WaitAsync(ct);
        try
        {
            return await work(ct);
        }
        finally
        {
            _executionGate.Release();
        }
    }

    public (bool Acquired, ArticlePublishLock? ExistingLock) TryAcquireArticleLock(
        BlogArticle article,
        PublishExecutionSource source,
        PublishTargetMode targetMode,
        string? jobId,
        string? expectedAccountId)
    {
        lock (_storeSync)
        {
            var existing = _locks.FirstOrDefault(l =>
                string.Equals(l.ArticleId, article.Id, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                return (false, CloneLock(existing));
            }

            var created = new ArticlePublishLock
            {
                ArticleId = article.Id,
                ArticleTitleSnapshot = article.DisplayTitle,
                State = PublishLockState.InFlight,
                Source = source,
                TargetMode = targetMode,
                JobId = jobId,
                AcquiredAt = DateTimeOffset.Now,
                ExpectedAccountId = expectedAccountId,
                Reason = "自動投稿処理を実行中です。"
            };

            _locks.Add(created);
            _repository.SavePublishLocks(_locks);
        }

        LocksChanged?.Invoke(this, EventArgs.Empty);
        return (true, null);
    }

    public void MarkCommitAttempted(string articleId, string? noteDraftUrl)
    {
        lock (_storeSync)
        {
            var item = _locks.FirstOrDefault(l => string.Equals(l.ArticleId, articleId, StringComparison.OrdinalIgnoreCase));
            if (item is null)
            {
                return;
            }

            item.CommitAttemptedAt = DateTimeOffset.Now;
            if (!string.IsNullOrWhiteSpace(noteDraftUrl))
            {
                item.NoteDraftUrl = noteDraftUrl;
            }
            item.Reason = "noteへの送信操作を実行中です。";
            _repository.SavePublishLocks(_locks);
        }

        LocksChanged?.Invoke(this, EventArgs.Empty);
    }

    public void MarkUncertainResult(string articleId, string? noteDraftUrl, string reason)
    {
        lock (_storeSync)
        {
            var item = _locks.FirstOrDefault(l => string.Equals(l.ArticleId, articleId, StringComparison.OrdinalIgnoreCase));
            if (item is null)
            {
                return;
            }

            item.State = PublishLockState.UncertainResult;
            item.CommitAttemptedAt ??= DateTimeOffset.Now;
            if (!string.IsNullOrWhiteSpace(noteDraftUrl))
            {
                item.NoteDraftUrl = noteDraftUrl;
            }
            item.Reason = string.IsNullOrWhiteSpace(reason)
                ? "投稿結果を確認できませんでした。二重投稿防止のため、note側を目視確認するまで再実行できません。"
                : reason;
            _repository.SavePublishLocks(_locks);
        }

        LocksChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ReleaseLock(string articleId)
    {
        bool removed;
        lock (_storeSync)
        {
            removed = _locks.RemoveAll(l => string.Equals(l.ArticleId, articleId, StringComparison.OrdinalIgnoreCase)) > 0;
            if (removed)
            {
                _repository.SavePublishLocks(_locks);
            }
        }

        if (removed)
        {
            LocksChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private static ArticlePublishLock CloneLock(ArticlePublishLock src) => new()
    {
        ArticleId = src.ArticleId,
        ArticleTitleSnapshot = src.ArticleTitleSnapshot,
        State = src.State,
        Source = src.Source,
        TargetMode = src.TargetMode,
        JobId = src.JobId,
        AcquiredAt = src.AcquiredAt,
        CommitAttemptedAt = src.CommitAttemptedAt,
        NoteDraftUrl = src.NoteDraftUrl,
        ExpectedAccountId = src.ExpectedAccountId,
        Reason = src.Reason
    };

    public void Dispose() => _executionGate.Dispose();
}
