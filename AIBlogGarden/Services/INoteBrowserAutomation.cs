using AIBlogGarden.Models;

namespace AIBlogGarden.Services;

public sealed class NoteDraftSaveOutcome
{
    public bool Confirmed { get; set; }
    public bool ResultUncertain { get; set; }
    public string? NoteDraftUrl { get; set; }
    public bool TagsAppliedToNote { get; set; }
    public string? TagNoticeMessage { get; set; }
    public string Summary { get; set; } = string.Empty;
}

public sealed class NotePublishSubmitOutcome
{
    public bool Confirmed { get; set; }
    public bool ResultUncertain { get; set; }
    public bool TagsVerifiedOnNote { get; set; }
    public List<string> VerifiedTags { get; set; } = [];
    public string? NoteDraftUrl { get; set; }
    public string? PublishedNoteUrl { get; set; }
    public string Summary { get; set; } = string.Empty;
}

/// <summary>
/// Abstraction over note.com browser automation so the entire auto-publish pipeline and
/// all pre-submit validation / safety guards can be unit-tested without touching real note.com.
/// </summary>
public interface INoteBrowserAutomation
{
    Task<NoteAccountInfo> GetCurrentAccountAsync(string noteBaseUrl, CancellationToken ct = default);
    Task<string> NavigateToNewEditorAsync(string newArticleUrl, CancellationToken ct = default);
    Task<string> OpenDraftEditorAsync(string draftEditUrl, CancellationToken ct = default) => NavigateToNewEditorAsync(draftEditUrl, ct);
    Task SetTitleAsync(string title, CancellationToken ct = default);
    Task UploadEyecatchImageAsync(string absoluteImagePath, CancellationToken ct = default);
    Task InsertBodyHtmlSegmentAsync(string html, string plainText, CancellationToken ct = default);
    Task InsertInlineImageAsync(string absoluteImagePath, string? caption, CancellationToken ct = default);
    Task<NoteEditorDomSnapshot> CaptureEditorSnapshotAsync(CancellationToken ct = default);
    Task<string?> GetCurrentEditorUrlAsync(CancellationToken ct = default);
    Task<NoteDraftSaveOutcome> SaveDraftAsync(
        IReadOnlyList<string> resolvedTags,
        Action<string?> beforeSubmitCommit,
        CancellationToken ct = default);
    Task<NotePublishSubmitOutcome> PublishArticleAsync(
        IReadOnlyList<string> resolvedTags,
        Action<string?> beforeSubmitCommit,
        CancellationToken ct = default);
}
