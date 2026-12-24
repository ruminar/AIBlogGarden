using System.Text.Json.Serialization;
using AIBlogGarden.Infrastructure;

namespace AIBlogGarden.Models;

public enum ArticleStatus
{
    Draft,
    Illustrating,
    ReadyToPublish,
    ReflectedToBlog,
    DraftSavedToNote,
    PublishedToNote
}

public sealed class BlogArticle : ObservableObject
{
    private string _title = string.Empty;
    private ArticleStatus _status = ArticleStatus.Draft;
    private string? _publishedNoteUrl;
    private DateTimeOffset _updatedAt = DateTimeOffset.Now;

    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];

    /// <summary>
    /// Directory name under data/articles/ (portable relative folder name).
    /// </summary>
    public string FolderName { get; set; } = string.Empty;

    public string Title
    {
        get => _title;
        set
        {
            if (SetProperty(ref _title, value))
            {
                OnPropertyChanged(nameof(DisplayTitle));
            }
        }
    }

    /// <summary>
    /// Rough user memo / prompt describing what to write.
    /// </summary>
    public string RoughIdea { get; set; } = string.Empty;

    public string Tone { get; set; } = "親しみやすく分かりやすい";

    public int TargetWordCount { get; set; } = 2200;

    /// <summary>
    /// Article Markdown containing {{ILLUSTRATION:id}} insertion markers.
    /// </summary>
    public string BodyMarkdown { get; set; } = string.Empty;

    /// <summary>
    /// Concise summary passed forward to subsequent episodes in a series.
    /// </summary>
    public string Summary { get; set; } = string.Empty;

    /// <summary>
    /// Key facts, character developments, or plot points carried forward in a series.
    /// </summary>
    public string KeyEvents { get; set; } = string.Empty;

    public List<string> Tags { get; set; } = [];

    public string? SeriesId { get; set; }

    public int? EpisodeNumber { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public ArticleStatus Status
    {
        get => _status;
        set
        {
            if (SetProperty(ref _status, value))
            {
                OnPropertyChanged(nameof(StatusDisplayName));
            }
        }
    }

    public List<IllustrationSlot> Illustrations { get; set; } = [];

    public string? PublishedNoteUrl
    {
        get => _publishedNoteUrl;
        set => SetProperty(ref _publishedNoteUrl, value);
    }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;

    public DateTimeOffset UpdatedAt
    {
        get => _updatedAt;
        set => SetProperty(ref _updatedAt, value);
    }

    [JsonIgnore]
    public string DisplayTitle => string.IsNullOrWhiteSpace(Title) ? "(無題の記事)" : Title;

    [JsonIgnore]
    public string StatusDisplayName => Status switch
    {
        ArticleStatus.Draft => "下書き",
        ArticleStatus.Illustrating => "イラスト調整中",
        ArticleStatus.ReadyToPublish => "投稿準備完了",
        ArticleStatus.ReflectedToBlog => "note反映済み",
        ArticleStatus.DraftSavedToNote => "note下書き保存済み",
        ArticleStatus.PublishedToNote => "note公開済み",
        _ => "下書き"
    };

    [JsonIgnore]
    public string TagsText
    {
        get => string.Join(", ", Tags);
        set => Tags = value
            .Split([',', '、', ' ', '#'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public override string ToString() => DisplayTitle;
}
