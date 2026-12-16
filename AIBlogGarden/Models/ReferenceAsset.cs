using System.Text.Json.Serialization;

namespace AIBlogGarden.Models;

public enum ReferenceAssetCategory
{
    CharacterSheet,
    Background,
    ArtStyle,
    Item,
    Other
}

public sealed class ReferenceAsset
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];

    public string Name { get; set; } = string.Empty;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public ReferenceAssetCategory Category { get; set; } = ReferenceAssetCategory.CharacterSheet;

    /// <summary>
    /// Path relative to the portable data directory (e.g., "assets/images/ref_abc123.png").
    /// </summary>
    public string RelativeImagePath { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    /// <summary>
    /// Visual traits / drawing cues passed alongside the reference image to Nano Banana.
    /// </summary>
    public string PromptHint { get; set; } = string.Empty;

    public List<string> Tags { get; set; } = [];

    /// <summary>
    /// Optional series link. Empty means globally reusable across all articles and series.
    /// </summary>
    public string? SeriesId { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;

    [JsonIgnore]
    public string CategoryDisplayName => Category switch
    {
        ReferenceAssetCategory.CharacterSheet => "キャラクターシート",
        ReferenceAssetCategory.Background => "背景・舞台",
        ReferenceAssetCategory.ArtStyle => "画風・テイスト",
        ReferenceAssetCategory.Item => "小物・アイテム",
        _ => "その他"
    };

    [JsonIgnore]
    public string TagsText
    {
        get => string.Join(", ", Tags);
        set => Tags = value
            .Split([',', '、', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
