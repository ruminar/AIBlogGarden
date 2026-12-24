using System.Text.Json.Serialization;

namespace AIBlogGarden.Models;

public enum TextAiProviderKind
{
    AntigravityCli,
    GeminiApi
}

public enum ImageAiProviderKind
{
    AntigravityCliNanoBanana,
    GeminiApiNanobanana,
    OfflinePlaceholder
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AppThemeMode
{
    System,
    Light,
    Dark
}

public sealed class PanelWidths
{
    public double? ArticleList { get; set; }
    public double? ArticleEditor { get; set; }
    public double? IllustrationList { get; set; }
    public double? IllustrationPreview { get; set; }
    public double? NoteQuickAssist { get; set; }
    public double? SeriesList { get; set; }
    public double? ReferenceAssetDetails { get; set; }
    public double? ScheduleList { get; set; }
    public double? PublishedHistoryList { get; set; }
}

public sealed class AppSettings
{
    private PanelWidths _panelWidths = new();

    public PanelWidths PanelWidths
    {
        get => _panelWidths;
        set => _panelWidths = value ?? new();
    }
    public int SchemaVersion { get; set; } = 2;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public TextAiProviderKind TextAiProvider { get; set; } = TextAiProviderKind.AntigravityCli;

    /// <summary>
    /// Executable name or full path for Antigravity CLI (default: "agy", auto-detects %LOCALAPPDATA%\agy\bin\agy.exe).
    /// </summary>
    public string AntigravityCliExecutable { get; set; } = "agy";

    /// <summary>
    /// Optional model slug for Antigravity CLI (--model, e.g. gemini-4-neon-high, gemini-4-hydrogen-high).
    /// Leave blank to use the CLI's default subscription model.
    /// </summary>
    public string AntigravityCliModel { get; set; } = string.Empty;

    /// <summary>
    /// Optional reasoning effort for Antigravity CLI (--effort: low|medium|high|xhigh|max).
    /// </summary>
    public string AntigravityCliEffort { get; set; } = string.Empty;

    /// <summary>
    /// Optional extra CLI flags appended when invoking Antigravity CLI.
    /// </summary>
    public string AntigravityCliExtraArgs { get; set; } = string.Empty;

    /// <summary>
    /// Optional model slug for Antigravity CLI when invoking built-in Nano Banana image generation.
    /// Leave blank to use the same model as text generation / CLI default.
    /// </summary>
    public string AntigravityImageCliModel { get; set; } = string.Empty;

    /// <summary>
    /// Model name used ONLY when the user explicitly selects GeminiApi (pay-as-you-go).
    /// </summary>
    public string GeminiApiTextModel { get; set; } = "gemini-2.5-flash";

    public int AiTimeoutSeconds { get; set; } = 180;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public ImageAiProviderKind ImageAiProvider { get; set; } = ImageAiProviderKind.AntigravityCliNanoBanana;

    /// <summary>
    /// Nano Banana REST API model identifier used ONLY when the user explicitly selects GeminiApiNanobanana (pay-as-you-go).
    /// </summary>
    public string NanoBananaApiModel { get; set; } = "gemini-3.1-flash-image-preview";

    /// <summary>
    /// Optional custom command template for advanced image generation workflows.
    /// Leave empty to use built-in Antigravity CLI Nano Banana (subscription quota).
    /// Supported placeholders: {promptFile}, {outputDir}, {outputFile}, {aspectRatio}, {refArgs}.
    /// </summary>
    public string NanoBananaCustomCommandTemplate { get; set; } = string.Empty;

    public string DefaultTone { get; set; } = "親しみやすく分かりやすい";

    public int DefaultTargetWordCount { get; set; } = 2200;

    public string DefaultArtStyleHint { get; set; } = "温かみのある現代的なデジタルイラスト、柔らかく自然な色彩、ブログ記事に馴染むクリーンな構図";

    public string NoteNewArticleUrl { get; set; } = "https://note.com/notes/new";

    public string NoteDraftsUrl { get; set; } = "https://note.com/notes";

    public bool AutoExportMarkdownOnSave { get; set; } = true;

    public bool CheckUpdatesOnStartup { get; set; } = true;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public AppThemeMode ThemeMode { get; set; } = AppThemeMode.System;

    // Auto-publish, timer schedule, and duplicate warning settings
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public PublishTargetMode DefaultAutoPublishMode { get; set; } = PublishTargetMode.Draft;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public TagSelectionMode DefaultAutoTagMode { get; set; } = TagSelectionMode.UserSpecified;

    public int MaxAutoTags { get; set; } = 5;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public MissedSchedulePolicy MissedSchedulePolicy { get; set; } = MissedSchedulePolicy.HoldAsMissed;

    /// <summary>
    /// Grace window in minutes for startup / sleep-resume missed schedule detection (default: 15, 0 allowed).
    /// </summary>
    public int MissedScheduleGraceMinutes { get; set; } = 15;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public DuplicateCheckMode DuplicateCheckMode { get; set; } = DuplicateCheckMode.LocalAndAi;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public DuplicateCheckSensitivity DuplicateCheckSensitivity { get; set; } = DuplicateCheckSensitivity.Standard;
}
