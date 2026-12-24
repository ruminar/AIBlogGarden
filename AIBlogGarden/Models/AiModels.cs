namespace AIBlogGarden.Models;

public sealed class ArticleDraftRequest
{
    public string RoughIdea { get; set; } = string.Empty;
    public string Tone { get; set; } = string.Empty;
    public int TargetWordCount { get; set; } = 2200;
    public SeriesProject? Series { get; set; }
    public int? EpisodeNumber { get; set; }
    public List<BlogArticle> PreviousEpisodes { get; set; } = [];
    public List<ReferenceAsset> AvailableReferenceAssets { get; set; } = [];
}

public sealed class ArticleDraftResult
{
    public string Title { get; set; } = string.Empty;
    public string BodyMarkdown { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public string KeyEvents { get; set; } = string.Empty;
    public List<string> Tags { get; set; } = [];
    public string RawResponse { get; set; } = string.Empty;
}

public sealed class ArticleRevisionRequest
{
    public string Title { get; set; } = string.Empty;
    public string FullBodyMarkdown { get; set; } = string.Empty;
    public string? SelectedExcerpt { get; set; }
    public string RevisionInstruction { get; set; } = string.Empty;
    public SeriesProject? Series { get; set; }
}

public sealed class ArticleRevisionResult
{
    public string Title { get; set; } = string.Empty;
    public string RevisedMarkdown { get; set; } = string.Empty;
    public bool IsPartialReplacement { get; set; }
    public string ChangeNotes { get; set; } = string.Empty;
}

public sealed class IllustrationProposalItem
{
    public string Title { get; set; } = string.Empty;
    public string PlacementDescription { get; set; } = string.Empty;
    public string InsertAfterHeadingOrLine { get; set; } = string.Empty;
    public string Purpose { get; set; } = string.Empty;
    public string Prompt { get; set; } = string.Empty;
    public string Caption { get; set; } = string.Empty;
    public string AspectRatio { get; set; } = "16:9";
    public bool IsEyecatch { get; set; }
    public List<string> SuggestedReferenceAssetNames { get; set; } = [];
}

public sealed class IllustrationProposalResult
{
    public List<IllustrationProposalItem> Proposals { get; set; } = [];
    public string RawResponse { get; set; } = string.Empty;
}

public sealed class EpisodeSummaryResult
{
    public string Summary { get; set; } = string.Empty;
    public string KeyEvents { get; set; } = string.Empty;
}

public sealed class IllustrationGenerationRequest
{
    public required IllustrationSlot Slot { get; set; }
    public required string ArticleFolderAbsolutePath { get; set; }
    public string ArtStyleHint { get; set; } = string.Empty;
    public List<ResolvedReferenceAsset> ReferenceAssets { get; set; } = [];
}

public sealed class ResolvedReferenceAsset
{
    public required ReferenceAsset Asset { get; set; }
    public required string AbsoluteImagePath { get; set; }
}

public sealed class IllustrationGenerationResult
{
    public bool Success { get; set; }
    public string? RelativeImagePath { get; set; }
    public string? AbsoluteImagePath { get; set; }
    public string SourceLabel { get; set; } = "Nano Banana";
    public string? Message { get; set; }
    public string? ErrorDetail { get; set; }
}

public sealed class CliDiagnosticResult
{
    public bool IsAvailable { get; set; }
    public bool IsAuthenticated { get; set; }
    public string ResolvedExecutable { get; set; } = string.Empty;
    public string VersionInfo { get; set; } = string.Empty;
    public string UsageSummary { get; set; } = string.Empty;
    public List<string> AvailableModels { get; set; } = [];
    public string Message { get; set; } = string.Empty;
}

public enum NoteContentBlockKind
{
    MarkdownText,
    Image
}

public sealed class NoteContentBlock
{
    public NoteContentBlockKind Kind { get; set; }
    public string Text { get; set; } = string.Empty;
    public string? AbsoluteImagePath { get; set; }
    public string? Caption { get; set; }
    public string? SlotId { get; set; }
}

public sealed record PreviewNavigationTarget(
    string ArticleDirectory,
    string PreviewHtmlPath,
    long VersionTicks);

public sealed class NoteReflectionResult
{
    public bool Success { get; set; }
    public string Summary { get; set; } = string.Empty;
    public string? EditorUrl { get; set; }
    public List<string> Logs { get; set; } = [];
}

public sealed record NotePrePublishCheckItem(
    string SlotId,
    string MarkerToken,
    string IllustrationTitle,
    bool IsRegistered,
    bool IsEyecatch);

public sealed class NotePrePublishCheckResult
{
    public bool BodyRetrieved { get; set; }
    public List<NotePrePublishCheckItem> RemainingMarkers { get; set; } = [];
    public bool HasRemainingMarkers => RemainingMarkers.Count > 0;
    public string Summary { get; set; } = string.Empty;
}
