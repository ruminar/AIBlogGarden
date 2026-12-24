using System.Text.Json.Serialization;

namespace AIBlogGarden.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PublishTargetMode
{
    Draft,
    Publish
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TagSelectionMode
{
    UserSpecified,
    AiAuto
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum MissedSchedulePolicy
{
    HoldAsMissed,
    RunDraftOnlyHoldPublish,
    RunImmediatelyOnStartup
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DuplicateCheckMode
{
    LocalAndAi,
    LocalOnly,
    Disabled
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DuplicateCheckSensitivity
{
    Strict,
    Standard,
    Relaxed
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ScheduledJobStatus
{
    Pending,
    Running,
    Succeeded,
    Failed,
    Missed,
    InvalidatedByEdit,
    OnHoldAccountMismatch,
    UncertainResult,
    Canceled
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PublishLockState
{
    InFlight,
    UncertainResult
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PublishExecutionSource
{
    Immediate,
    Scheduled
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DuplicateCandidateSourceKind
{
    PublishedArticle,
    ScheduledJob
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DuplicateRiskLevel
{
    None,
    Low,
    Medium,
    High
}

/// <summary>
/// Per-article persistent anti-double-submit lock shared across immediate and scheduled publishing.
/// </summary>
public sealed class ArticlePublishLock
{
    public string ArticleId { get; set; } = string.Empty;
    public string ArticleTitleSnapshot { get; set; } = string.Empty;
    public PublishLockState State { get; set; } = PublishLockState.InFlight;
    public PublishExecutionSource Source { get; set; } = PublishExecutionSource.Immediate;
    public PublishTargetMode TargetMode { get; set; } = PublishTargetMode.Draft;
    public string? JobId { get; set; }
    public DateTimeOffset AcquiredAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? CommitAttemptedAt { get; set; }
    public string? NoteDraftUrl { get; set; }
    public string? ExpectedAccountId { get; set; }
    public string Reason { get; set; } = string.Empty;
}

public sealed class PublishLockStoreDocument
{
    public int SchemaVersion { get; set; } = 1;
    public List<ArticlePublishLock> Locks { get; set; } = [];
}

/// <summary>
/// Scheduled publishing job persisted in data/publish/schedule.json.
/// Tags and article content hash are finalized at schedule/re-schedule time so unattended execution
/// performs zero AI calls and detects any post-schedule edit or account mismatch.
/// </summary>
public sealed class ScheduledPublishJob
{
    public string JobId { get; set; } = $"job_{DateTime.Now:yyyyMMddHHmmss}_{Guid.NewGuid().ToString("N")[..6]}";
    public string ArticleId { get; set; } = string.Empty;
    public string ArticleFolderName { get; set; } = string.Empty;
    public string ArticleTitleSnapshot { get; set; } = string.Empty;
    public string ArticleSummarySnapshot { get; set; } = string.Empty;
    public string? SeriesId { get; set; }
    public DateTimeOffset ScheduledAt { get; set; } = DateTimeOffset.Now.AddHours(1);
    public PublishTargetMode PublishMode { get; set; } = PublishTargetMode.Draft;
    public TagSelectionMode TagMode { get; set; } = TagSelectionMode.UserSpecified;

    /// <summary>
    /// Finalized normalized tags determined at schedule / re-schedule time (including AiAuto results).
    /// </summary>
    public List<string> ResolvedTags { get; set; } = [];

    /// <summary>
    /// SHA-256 fingerprint of title, body, summary, tags, captions, illustration slots, and selected image files.
    /// </summary>
    public string ArticleContentHash { get; set; } = string.Empty;

    /// <summary>
    /// Logged-in note account identifier captured at schedule time; verified before execution.
    /// </summary>
    public string ExpectedNoteAccountId { get; set; } = string.Empty;
    public string ExpectedNoteAccountDisplayName { get; set; } = string.Empty;

    public ScheduledJobStatus Status { get; set; } = ScheduledJobStatus.Pending;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? LastAttemptAt { get; set; }
    public DateTimeOffset? CommitAttemptedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? NoteDraftUrl { get; set; }
    public string? PublishedNoteUrl { get; set; }
    public bool TagsAppliedToNote { get; set; }
    public string? TagNoticeMessage { get; set; }
    public string? ErrorMessage { get; set; }
    public List<string> Logs { get; set; } = [];

    [JsonIgnore]
    public bool IsActiveForArticle => Status is
        ScheduledJobStatus.Pending or
        ScheduledJobStatus.Running or
        ScheduledJobStatus.Missed or
        ScheduledJobStatus.OnHoldAccountMismatch or
        ScheduledJobStatus.UncertainResult;

    [JsonIgnore]
    public bool IsComparisonTargetForDuplicateCheck => Status is
        ScheduledJobStatus.Pending or
        ScheduledJobStatus.Running or
        ScheduledJobStatus.Missed or
        ScheduledJobStatus.OnHoldAccountMismatch or
        ScheduledJobStatus.UncertainResult;

    [JsonIgnore]
    public string StatusDisplayName => Status switch
    {
        ScheduledJobStatus.Pending => "投稿待ち",
        ScheduledJobStatus.Running => "実行中...",
        ScheduledJobStatus.Succeeded => "成功",
        ScheduledJobStatus.Failed => "失敗",
        ScheduledJobStatus.Missed => "予定超過（確認待ち）",
        ScheduledJobStatus.InvalidatedByEdit => "記事変更により解除",
        ScheduledJobStatus.OnHoldAccountMismatch => "アカウント不一致（保留）",
        ScheduledJobStatus.UncertainResult => "結果不明（要確認・再実行禁止）",
        ScheduledJobStatus.Canceled => "取消済み",
        _ => Status.ToString()
    };

    [JsonIgnore]
    public string PublishModeDisplayName => PublishMode == PublishTargetMode.Publish ? "公開投稿" : "下書き保存";

    [JsonIgnore]
    public string TagModeDisplayName => TagMode == TagSelectionMode.AiAuto ? "AI自動決定" : "ユーザー指定";

    [JsonIgnore]
    public string ResolvedTagsText => ResolvedTags.Count == 0 ? "(タグなし)" : string.Join(", ", ResolvedTags.Select(t => $"#{t}"));
}

public sealed class ScheduleStoreDocument
{
    public int SchemaVersion { get; set; } = 1;
    public List<ScheduledPublishJob> Jobs { get; set; } = [];
}

/// <summary>
/// Lightweight published-article metadata stored in data/publish/published-index.json.
/// Strictly excludes article body and images (note is the source of truth after publishing).
/// </summary>
public sealed class PublishedArticleRecord
{
    public string RecordId { get; set; } = $"pub_{DateTime.Now:yyyyMMddHHmmss}_{Guid.NewGuid().ToString("N")[..6]}";
    public string? SourceArticleId { get; set; }
    public string? SeriesId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public List<string> Tags { get; set; } = [];
    public DateTimeOffset PublishedAt { get; set; } = DateTimeOffset.Now;
    public string ArticleUrl { get; set; } = string.Empty;

    [JsonIgnore]
    public string TagsText
    {
        get => string.Join(", ", Tags);
        set => Tags = NormalizeTags(value);
    }

    public static List<string> NormalizeTags(string? raw, int maxCount = 20)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        return NormalizeTags(
            raw.Split([',', '、', ' ', '　', '\r', '\n', '#'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            maxCount);
    }

    public static List<string> NormalizeTags(IEnumerable<string>? tags, int maxCount = 20)
    {
        if (tags is null)
        {
            return [];
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in tags)
        {
            var cleaned = (raw ?? string.Empty).Trim().TrimStart('#', '＃').Trim();
            if (string.IsNullOrWhiteSpace(cleaned))
            {
                continue;
            }
            if (seen.Add(cleaned))
            {
                result.Add(cleaned);
                if (result.Count >= maxCount)
                {
                    break;
                }
            }
        }
        return result;
    }
}

public sealed class PublishedIndexDocument
{
    public int SchemaVersion { get; set; } = 1;
    public List<PublishedArticleRecord> Records { get; set; } = [];
}

public sealed class DuplicateMatchItem
{
    public DuplicateCandidateSourceKind SourceKind { get; set; }
    public string RecordId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public List<string> Tags { get; set; } = [];
    public DateTimeOffset Timestamp { get; set; }
    public string? ArticleUrl { get; set; }
    public double LocalScore { get; set; }
    public DuplicateRiskLevel Level { get; set; } = DuplicateRiskLevel.Medium;
    public string Reason { get; set; } = string.Empty;

    [JsonIgnore]
    public string SourceKindDisplayName => SourceKind == DuplicateCandidateSourceKind.ScheduledJob ? "予約済み記事" : "投稿済み記事";

    [JsonIgnore]
    public string TimestampLabel => SourceKind == DuplicateCandidateSourceKind.ScheduledJob
        ? $"投稿予定: {Timestamp:yyyy/MM/dd HH:mm}"
        : $"投稿日時: {Timestamp:yyyy/MM/dd HH:mm}";

    [JsonIgnore]
    public string LevelDisplayName => Level switch
    {
        DuplicateRiskLevel.High => "高（内容重複の疑い）",
        DuplicateRiskLevel.Medium => "中（類似内容あり）",
        DuplicateRiskLevel.Low => "低",
        _ => "なし"
    };
}

public sealed class DuplicateCheckResult
{
    public bool HasWarning => Matches.Count > 0;
    public bool UsedAi { get; set; }
    public bool AiSkippedAsUnnecessary { get; set; }
    public string? FallbackNotice { get; set; }
    public List<DuplicateMatchItem> Matches { get; set; } = [];
    public string Summary { get; set; } = string.Empty;
}

public sealed class TagSuggestionResult
{
    public List<string> Tags { get; set; } = [];
    public string Reason { get; set; } = string.Empty;
}

public sealed class AiDuplicateCandidateInput
{
    public string CandidateId { get; set; } = string.Empty;
    public string SourceKind { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public List<string> Tags { get; set; } = [];
    public bool SameSeries { get; set; }
    public double LocalScore { get; set; }
}

public sealed class AiDuplicateJudgmentItem
{
    public string CandidateId { get; set; } = string.Empty;
    public bool IsContentDuplicate { get; set; }
    public string RiskLevel { get; set; } = "None";
    public string Reason { get; set; } = string.Empty;
}

public sealed class AiDuplicateEvaluationResult
{
    public List<AiDuplicateJudgmentItem> Judgments { get; set; } = [];
}

public sealed class NoteAccountInfo
{
    public bool IsLoggedIn { get; set; }
    public string AccountId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string ProfileUrl { get; set; } = string.Empty;
}

public sealed class AutoPublishOptions
{
    public PublishTargetMode TargetMode { get; set; } = PublishTargetMode.Draft;
    public TagSelectionMode TagMode { get; set; } = TagSelectionMode.UserSpecified;
    public List<string> ResolvedTags { get; set; } = [];
    public PublishExecutionSource Source { get; set; } = PublishExecutionSource.Immediate;
    public string? JobId { get; set; }
    public string? ExpectedNoteAccountId { get; set; }
    public string? ExpectedArticleContentHash { get; set; }
    public string? ExistingDraftUrl { get; set; }
}

public sealed class AutoPublishResult
{
    public bool Success { get; set; }
    public bool IsUncertainResult { get; set; }
    public bool IsAccountMismatch { get; set; }
    public bool IsInvalidatedByEdit { get; set; }
    public bool IsBlockedByLock { get; set; }
    public PublishTargetMode TargetMode { get; set; }
    public string? NoteDraftUrl { get; set; }
    public string? PublishedNoteUrl { get; set; }
    public List<string> AppliedTags { get; set; } = [];
    public bool TagsAppliedToNote { get; set; }
    public string? TagNoticeMessage { get; set; }
    public string? ActualNoteAccountId { get; set; }
    public string Summary { get; set; } = string.Empty;
    public List<string> Logs { get; set; } = [];
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum NoteDomSegmentKind
{
    TextParagraph,
    InlineImage
}

public sealed class NoteDomSegment
{
    public NoteDomSegmentKind Kind { get; set; }
    public string Text { get; set; } = string.Empty;
    public string? ImageSrc { get; set; }
    public bool ImageLoaded { get; set; }
    public bool IsTemporaryBlob { get; set; }
    public string Caption { get; set; } = string.Empty;
}

public sealed class NoteEditorDomSnapshot
{
    public string CurrentUrl { get; set; } = string.Empty;
    public bool HasTitle { get; set; }
    public string TitleText { get; set; } = string.Empty;
    public bool HasEditor { get; set; }
    public string RawBodyText { get; set; } = string.Empty;
    public bool HasEyecatchImage { get; set; }
    public bool EyecatchLoaded { get; set; }
    public List<NoteDomSegment> BodySegments { get; set; } = [];
}

public sealed class NoteExpectedInlineImage
{
    public string SlotId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string AbsoluteImagePath { get; set; } = string.Empty;
    public string Caption { get; set; } = string.Empty;
}

public sealed class NoteExpectedSegment
{
    public NoteDomSegmentKind Kind { get; set; }
    public string NormalizedText { get; set; } = string.Empty;
    public string RawText { get; set; } = string.Empty;
    public NoteExpectedInlineImage? Image { get; set; }
}

public sealed class NoteExpectedVerificationModel
{
    public string ExpectedTitle { get; set; } = string.Empty;
    public NoteExpectedInlineImage? Eyecatch { get; set; }
    public List<NoteExpectedSegment> ExpectedSegments { get; set; } = [];
    public List<string> MissingAssetErrors { get; set; } = [];
}

public sealed class NotePreSubmitValidationResult
{
    public bool IsValid => Errors.Count == 0;
    public List<string> Errors { get; set; } = [];
}

public enum NoteViewTargetKind
{
    NewEditor,
    DraftPage,
    PublishedPage
}

public sealed record NoteViewNavigationTarget(
    string Url,
    bool IsNewEditorFallback,
    string? ArticleId,
    NoteViewTargetKind TargetKind);
