using System.Text.Json.Serialization;

namespace AIBlogGarden.Models;

public enum IllustrationStatus
{
    Proposed,
    Approved,
    Generating,
    Generated,
    Error
}

public sealed class IllustrationVersion
{
    public string VersionId { get; set; } = Guid.NewGuid().ToString("N")[..8];

    /// <summary>
    /// Path relative to the article folder (e.g., "images/ill-01_v1.png").
    /// </summary>
    public string RelativeImagePath { get; set; } = string.Empty;

    public string PromptUsed { get; set; } = string.Empty;

    public string Source { get; set; } = "Nano Banana";

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
}

public sealed class IllustrationSlot
{
    public string Id { get; set; } = $"ill-{Guid.NewGuid().ToString("N")[..6]}";

    public int Order { get; set; }

    public string Title { get; set; } = string.Empty;

    /// <summary>
    /// Human-readable description of where this illustration is inserted in the article.
    /// </summary>
    public string PlacementDescription { get; set; } = string.Empty;

    /// <summary>
    /// Editorial purpose / why this illustration helps readers at this spot.
    /// </summary>
    public string Purpose { get; set; } = string.Empty;

    /// <summary>
    /// Drawing prompt reviewed/edited/approved by the user before Nano Banana generation.
    /// </summary>
    public string Prompt { get; set; } = string.Empty;

    public string Caption { get; set; } = string.Empty;

    public string AspectRatio { get; set; } = "16:9";

    public bool IsEyecatch { get; set; }

    public List<string> ReferenceAssetIds { get; set; } = [];

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public IllustrationStatus Status { get; set; } = IllustrationStatus.Proposed;

    /// <summary>
    /// Currently selected image path relative to the article folder (e.g., "images/ill-01_v2.png").
    /// </summary>
    public string? SelectedImageRelativePath { get; set; }

    public List<IllustrationVersion> Versions { get; set; } = [];

    public DateTimeOffset? ApprovedAt { get; set; }

    public string? LastError { get; set; }

    [JsonIgnore]
    public string MarkerToken => $"{{{{ILLUSTRATION:{Id}}}}}";

    [JsonIgnore]
    public bool IsApproved => Status is IllustrationStatus.Approved or IllustrationStatus.Generating or IllustrationStatus.Generated || ApprovedAt.HasValue;

    [JsonIgnore]
    public bool HasImage => !string.IsNullOrWhiteSpace(SelectedImageRelativePath);

    [JsonIgnore]
    public string StatusDisplayName => Status switch
    {
        IllustrationStatus.Proposed => "提案中（未承認）",
        IllustrationStatus.Approved => "承認済み（生成可）",
        IllustrationStatus.Generating => "生成中...",
        IllustrationStatus.Generated => "生成済み",
        IllustrationStatus.Error => "エラー",
        _ => "未定"
    };
}
