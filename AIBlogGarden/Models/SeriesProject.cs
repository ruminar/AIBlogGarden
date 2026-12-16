using System.Text.Json.Serialization;

namespace AIBlogGarden.Models;

public sealed class CharacterProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];

    public string Name { get; set; } = string.Empty;

    public string Role { get; set; } = string.Empty;

    public string PersonalityAndSpeech { get; set; } = string.Empty;

    public string VisualAppearance { get; set; } = string.Empty;

    /// <summary>
    /// Reference asset IDs (character sheets) associated with this character.
    /// </summary>
    public List<string> ReferenceAssetIds { get; set; } = [];
}

public sealed class SeriesProject
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];

    public string Slug { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    /// <summary>
    /// Shared world setting, lore, premises, and rules inherited across episodes.
    /// </summary>
    public string WorldSetting { get; set; } = string.Empty;

    /// <summary>
    /// Writing tone, perspective, reader address, and visual style consistency notes.
    /// </summary>
    public string StyleGuide { get; set; } = string.Empty;

    public List<CharacterProfile> Characters { get; set; } = [];

    /// <summary>
    /// Default reference images (e.g., main character sheets, style guide) suggested for episodes in this series.
    /// </summary>
    public List<string> DefaultReferenceAssetIds { get; set; } = [];

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;

    [JsonIgnore]
    public string DisplayTitle => string.IsNullOrWhiteSpace(Title) ? "(無題の連載)" : Title;
}
