using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using AIBlogGarden.Infrastructure;
using AIBlogGarden.Models;
using AIBlogGarden.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace AIBlogGarden.ViewModels;

public enum AppSection
{
    Editor,
    Illustrations,
    Preview,
    NotePublish,
    Schedule,
    Series,
    Assets,
    Settings
}

public sealed partial class MainViewModel : ObservableObject
{
    public PortablePathService Paths { get; }
    public ISecretStore SecretStore { get; }
    public WorkspaceRepository Repository { get; }
    public ArticleMarkdownService MarkdownService { get; }
    public AntigravityCliRunner CliRunner { get; }
    public ITextAiService TextAiService { get; }
    public INanoBananaImageService NanoBananaService { get; }
    public IBlogPublisher BlogPublisher { get; }

    public event EventHandler<PreviewNavigationTarget>? PreviewTargetUpdated;
    public event EventHandler<string>? RequestInsertTextInBodyEditor;
    public event EventHandler<string>? RequestFindMarkerInNote;
    public event EventHandler? RequestSyncNoteBrowserForArticle;
    public Func<string?>? GetSelectedBodyTextFunc { get; set; }
    public Action<string>? ReplaceSelectedBodyTextAction { get; set; }
    public Func<Task>? CheckForUpdatesHandlerAsync { get; set; }
    public bool IsReadOnlyProbe { get; }

    private AppSection _activeSection = AppSection.Editor;
    public AppSection ActiveSection
    {
        get => _activeSection;
        set
        {
            if (SetProperty(ref _activeSection, value))
            {
                OnPropertyChanged(nameof(IsEditorActive));
                OnPropertyChanged(nameof(IsIllustrationsActive));
                OnPropertyChanged(nameof(IsPreviewActive));
                OnPropertyChanged(nameof(IsNotePublishActive));
                OnPropertyChanged(nameof(IsScheduleActive));
                OnPropertyChanged(nameof(IsSeriesActive));
                OnPropertyChanged(nameof(IsAssetsActive));
                OnPropertyChanged(nameof(IsSettingsActive));

                if (value == AppSection.Preview)
                {
                    RefreshPreview();
                }
                else if (value == AppSection.Illustrations)
                {
                    RebuildSlotReferenceSelectors();
                }
                else if (value == AppSection.Schedule)
                {
                    RefreshScheduleAndHistoryCollections();
                }
                else if (value == AppSection.NotePublish)
                {
                    RequestSyncNoteBrowserForArticle?.Invoke(this, EventArgs.Empty);
                }
            }
        }
    }

    public bool IsEditorActive => ActiveSection == AppSection.Editor;
    public bool IsIllustrationsActive => ActiveSection == AppSection.Illustrations;
    public bool IsPreviewActive => ActiveSection == AppSection.Preview;
    public bool IsNotePublishActive => ActiveSection == AppSection.NotePublish;
    public bool IsScheduleActive => ActiveSection == AppSection.Schedule;
    public bool IsSeriesActive => ActiveSection == AppSection.Series;
    public bool IsAssetsActive => ActiveSection == AppSection.Assets;
    public bool IsSettingsActive => ActiveSection == AppSection.Settings;

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (SetProperty(ref _isBusy, value))
            {
                RelayCommand.RaiseCanExecuteChanged();
            }
        }
    }

    private string _busyMessage = string.Empty;
    public string BusyMessage
    {
        get => _busyMessage;
        set => SetProperty(ref _busyMessage, value);
    }

    private string _statusMessage = "準備完了";
    public string StatusMessage
    {
        get => _statusMessage;
        set => SetProperty(ref _statusMessage, value);
    }

    private CancellationTokenSource? _activeCts;

    // Collections
    public ObservableCollection<BlogArticle> AllArticles { get; } = [];
    public ObservableCollection<BlogArticle> FilteredArticles { get; } = [];
    public ObservableCollection<SeriesProject> SeriesList { get; } = [];
    public ObservableCollection<SeriesOptionItem> SeriesFilterOptions { get; } = [];
    public ObservableCollection<SeriesOptionItem> ArticleSeriesOptions { get; } = [];
    public ObservableCollection<ReferenceAssetItemViewModel> ReferenceAssets { get; } = [];
    public ObservableCollection<IllustrationSlotViewModel> CurrentArticleIllustrations { get; } = [];
    public ObservableCollection<SelectableReferenceAssetItem> SelectedSlotReferenceOptions { get; } = [];
    public ObservableCollection<SelectableReferenceAssetItem> SelectedSeriesReferenceOptions { get; } = [];
    public ObservableCollection<CharacterProfileViewModel> SelectedSeriesCharacters { get; } = [];
    public ObservableCollection<BlogArticle> SelectedSeriesEpisodes { get; } = [];
    public ObservableCollection<string> NoteReflectionLogs { get; } = [];

    public IReadOnlyList<string> TonePresets { get; } =
    [
        "親しみやすく分かりやすい",
        "丁寧な解説・技術ブログ調",
        "やわらかいエッセイ・日常風",
        "ストーリー仕立て・物語風",
        "熱量のあるレビュー・体験談調"
    ];

    public IReadOnlyList<string> AspectRatioPresets { get; } = ["16:9", "4:3", "1:1", "3:4", "9:16"];

    public ObservableCollection<string> AntigravityModelPresets { get; } =
    [
        "",
        "gemini-4-neon-high",
        "gemini-4-neon-medium",
        "gemini-4-neon-low",
        "gemini-4-carbon-high",
        "gemini-4-carbon-medium",
        "gemini-4-hydrogen-high",
        "gemini-4-hydrogen-medium",
        "gemini-4-hydrogen-low"
    ];

    public IReadOnlyList<string> AntigravityEffortPresets { get; } = ["", "low", "medium", "high", "xhigh", "max"];

    public IReadOnlyList<string> NanoBananaApiModelPresets { get; } =
    [
        "gemini-3.1-flash-image-preview",
        "gemini-3-pro-image-preview",
        "gemini-2.5-flash-image"
    ];

    public IReadOnlyList<ReferenceAssetCategory> AssetCategories { get; } = Enum.GetValues<ReferenceAssetCategory>();

    // Filters
    private string? _selectedSeriesFilterId = "__ALL__";
    public string? SelectedSeriesFilterId
    {
        get => _selectedSeriesFilterId;
        set
        {
            if (SetProperty(ref _selectedSeriesFilterId, value))
            {
                ApplyArticleFilter();
            }
        }
    }

    // Selected Article
    private BlogArticle? _selectedArticle;
    public BlogArticle? SelectedArticle
    {
        get => _selectedArticle;
        set
        {
            if (SetProperty(ref _selectedArticle, value))
            {
                LoadSelectedArticleIntoEditor();
                OnPropertyChanged(nameof(HasSelectedArticle));
                if (ActiveSection == AppSection.NotePublish)
                {
                    RequestSyncNoteBrowserForArticle?.Invoke(this, EventArgs.Empty);
                }
            }
        }
    }

    public bool HasSelectedArticle => SelectedArticle is not null;

    // Bound Article Editor properties
    private string _articleTitle = string.Empty;
    public string ArticleTitle
    {
        get => _articleTitle;
        set
        {
            if (SetProperty(ref _articleTitle, value) && SelectedArticle is not null)
            {
                SelectedArticle.Title = value;
            }
        }
    }

    private string _articleRoughIdea = string.Empty;
    public string ArticleRoughIdea
    {
        get => _articleRoughIdea;
        set
        {
            if (SetProperty(ref _articleRoughIdea, value) && SelectedArticle is not null)
            {
                SelectedArticle.RoughIdea = value;
            }
        }
    }

    private string _articleTone = string.Empty;
    public string ArticleTone
    {
        get => _articleTone;
        set
        {
            if (SetProperty(ref _articleTone, value) && SelectedArticle is not null)
            {
                SelectedArticle.Tone = value;
            }
        }
    }

    private int _articleTargetWordCount = 2200;
    public int ArticleTargetWordCount
    {
        get => _articleTargetWordCount;
        set
        {
            if (SetProperty(ref _articleTargetWordCount, value) && SelectedArticle is not null)
            {
                SelectedArticle.TargetWordCount = value;
            }
        }
    }

    private string _articleBodyMarkdown = string.Empty;
    public string ArticleBodyMarkdown
    {
        get => _articleBodyMarkdown;
        set
        {
            if (SetProperty(ref _articleBodyMarkdown, value) && SelectedArticle is not null)
            {
                SelectedArticle.BodyMarkdown = value;
                OnPropertyChanged(nameof(ArticleCharCountText));
            }
        }
    }

    private string _articleTagsText = string.Empty;
    public string ArticleTagsText
    {
        get => _articleTagsText;
        set
        {
            if (SetProperty(ref _articleTagsText, value) && SelectedArticle is not null)
            {
                SelectedArticle.TagsText = value;
                SyncCurrentArticleTagChips();
            }
        }
    }

    private string _articleSummary = string.Empty;
    public string ArticleSummary
    {
        get => _articleSummary;
        set
        {
            if (SetProperty(ref _articleSummary, value) && SelectedArticle is not null)
            {
                SelectedArticle.Summary = value;
            }
        }
    }

    private string _articleKeyEvents = string.Empty;
    public string ArticleKeyEvents
    {
        get => _articleKeyEvents;
        set
        {
            if (SetProperty(ref _articleKeyEvents, value) && SelectedArticle is not null)
            {
                SelectedArticle.KeyEvents = value;
            }
        }
    }

    private string? _articleSeriesId;
    public string? ArticleSeriesId
    {
        get => _articleSeriesId;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? null : value;
            if (SetProperty(ref _articleSeriesId, normalized) && SelectedArticle is not null)
            {
                SelectedArticle.SeriesId = normalized;
                if (normalized is not null && !SelectedArticle.EpisodeNumber.HasValue)
                {
                    var maxEp = AllArticles
                        .Where(a => a.SeriesId == normalized && a.Id != SelectedArticle.Id)
                        .Select(a => a.EpisodeNumber ?? 0)
                        .DefaultIfEmpty(0)
                        .Max();
                    ArticleEpisodeNumberText = (maxEp + 1).ToString();
                }
                OnPropertyChanged(nameof(SeriesInheritanceBannerText));
                OnPropertyChanged(nameof(IsArticleInSeries));
            }
        }
    }

    private string _articleEpisodeNumberText = string.Empty;
    public string ArticleEpisodeNumberText
    {
        get => _articleEpisodeNumberText;
        set
        {
            if (SetProperty(ref _articleEpisodeNumberText, value) && SelectedArticle is not null)
            {
                SelectedArticle.EpisodeNumber = int.TryParse(value.Trim(), out var n) && n > 0 ? n : null;
                OnPropertyChanged(nameof(SeriesInheritanceBannerText));
            }
        }
    }

    private string _revisionInstruction = string.Empty;
    public string RevisionInstruction
    {
        get => _revisionInstruction;
        set => SetProperty(ref _revisionInstruction, value);
    }

    public bool IsArticleInSeries => !string.IsNullOrWhiteSpace(ArticleSeriesId);

    public string ArticleCharCountText =>
        $"約 {ArticleMarkdownService.CountReadableChars(ArticleBodyMarkdown):N0} 文字";

    public string SeriesInheritanceBannerText
    {
        get
        {
            if (string.IsNullOrWhiteSpace(ArticleSeriesId))
            {
                return "単発記事モード（連載を選択すると世界観・キャラ設定・過去記事をAIへ自動引き継ぎします）";
            }

            var series = SeriesList.FirstOrDefault(s => s.Id == ArticleSeriesId);
            if (series is null)
            {
                return string.Empty;
            }

            var prevCount = GetPreviousEpisodesForCurrentArticle().Count;
            return $"📚 連載「{series.DisplayTitle}」引き継ぎ有効 — キャラ {series.Characters.Count}名 / 参考画像 {series.DefaultReferenceAssetIds.Count}点 / 過去記事 {prevCount}話を自動参照";
        }
    }

    // Selected Illustration
    private IllustrationSlotViewModel? _selectedIllustration;
    public IllustrationSlotViewModel? SelectedIllustration
    {
        get => _selectedIllustration;
        set
        {
            if (SetProperty(ref _selectedIllustration, value))
            {
                RebuildSlotReferenceSelectors();
                OnPropertyChanged(nameof(HasSelectedIllustration));
                RelayCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasSelectedIllustration => SelectedIllustration is not null;

    // Selected Series
    private SeriesProject? _selectedSeries;
    public SeriesProject? SelectedSeries
    {
        get => _selectedSeries;
        set
        {
            if (SetProperty(ref _selectedSeries, value))
            {
                LoadSelectedSeriesIntoEditor();
                OnPropertyChanged(nameof(HasSelectedSeries));
            }
        }
    }

    public bool HasSelectedSeries => SelectedSeries is not null;

    private string _seriesTitle = string.Empty;
    public string SeriesTitle
    {
        get => _seriesTitle;
        set { if (SetProperty(ref _seriesTitle, value) && SelectedSeries is not null) SelectedSeries.Title = value; }
    }

    private string _seriesDescription = string.Empty;
    public string SeriesDescription
    {
        get => _seriesDescription;
        set { if (SetProperty(ref _seriesDescription, value) && SelectedSeries is not null) SelectedSeries.Description = value; }
    }

    private string _seriesWorldSetting = string.Empty;
    public string SeriesWorldSetting
    {
        get => _seriesWorldSetting;
        set { if (SetProperty(ref _seriesWorldSetting, value) && SelectedSeries is not null) SelectedSeries.WorldSetting = value; }
    }

    private string _seriesStyleGuide = string.Empty;
    public string SeriesStyleGuide
    {
        get => _seriesStyleGuide;
        set { if (SetProperty(ref _seriesStyleGuide, value) && SelectedSeries is not null) SelectedSeries.StyleGuide = value; }
    }

    // Selected Reference Asset
    private ReferenceAssetItemViewModel? _selectedReferenceAsset;
    public ReferenceAssetItemViewModel? SelectedReferenceAsset
    {
        get => _selectedReferenceAsset;
        set
        {
            if (SetProperty(ref _selectedReferenceAsset, value))
            {
                OnPropertyChanged(nameof(HasSelectedReferenceAsset));
            }
        }
    }

    public bool HasSelectedReferenceAsset => SelectedReferenceAsset is not null;

    // Settings
    public AppSettings Settings { get; private set; }

    public string PortableDataDirectory => Paths.DataDirectory;
    public string CliWorkspaceDirectory => Paths.CliWorkspaceDirectory;
    public string AppVersionDisplay => App.ReleaseProfile?.Test == true
        ? $"{App.Version}（更新試験用ビルド）"
        : App.Version;

    public string UpdateProfileStatusText => (App.Installation, App.ReleaseProfile) switch
    {
        (not null, { Test: true } p) => $"更新試験用ポータブル構成（リポジトリ: {p.Repository} / 公開鍵 {p.PublicKeys.Count}件）",
        (not null, { } p) => $"署名付きポータブル構成（リポジトリ: {p.Repository} / 公開鍵 {p.PublicKeys.Count}件）",
        (not null, null) => "未署名ローカルポータブル構成（自動更新には署名付き配布版が必要です）",
        _ => "開発実行モード（自動更新はポータブル版の AIBlogGarden.exe から起動した場合に有効です）"
    };

    private string _updateStatusMessage = string.Empty;
    public string UpdateStatusMessage
    {
        get => _updateStatusMessage;
        set => SetProperty(ref _updateStatusMessage, value);
    }

    private bool _isCheckingUpdate;
    public bool IsCheckingUpdate
    {
        get => _isCheckingUpdate;
        set
        {
            if (SetProperty(ref _isCheckingUpdate, value))
            {
                RelayCommand.RaiseCanExecuteChanged();
            }
        }
    }

    private string _cliDiagnosticMessage = "「Antigravity CLI 接続・ログイン・クォータ診断」を押すと agy の検出・ログイン状態・Google AI Pro クォータ残量を確認します。";
    public string CliDiagnosticMessage
    {
        get => _cliDiagnosticMessage;
        set => SetProperty(ref _cliDiagnosticMessage, value);
    }

    public bool HasGeminiApiKey => SecretStore.HasSecret(SecretKeys.GeminiApiKey);
    public bool HasNanoBananaApiKey => SecretStore.HasSecret(SecretKeys.NanoBananaApiKey);
    public string GeminiApiKeyStatusText => HasGeminiApiKey ? "設定済み（DPAPI暗号化保存）" : "未設定（Antigravity CLI 利用時は不要）";
    public string NanoBananaApiKeyStatusText => HasNanoBananaApiKey ? "設定済み（DPAPI暗号化保存）" : "未設定（Antigravity CLI 内蔵 Nano Banana 利用時は不要）";
    public string? SecretLoadWarning => SecretStore.LastLoadWarning;

    // Preview & Note
    private PreviewNavigationTarget? _currentPreviewTarget;
    public PreviewNavigationTarget? CurrentPreviewTarget
    {
        get => _currentPreviewTarget;
        private set
        {
            if (SetProperty(ref _currentPreviewTarget, value) && value is not null)
            {
                PreviewTargetUpdated?.Invoke(this, value);
            }
        }
    }

    private bool _clearExistingNoteBody = true;
    public bool ClearExistingNoteBody
    {
        get => _clearExistingNoteBody;
        set => SetProperty(ref _clearExistingNoteBody, value);
    }

    private string _noteBrowserUrl = "https://note.com/notes/new";
    public string NoteBrowserUrl
    {
        get => _noteBrowserUrl;
        set => SetProperty(ref _noteBrowserUrl, value);
    }

    private string _selectedCopiedIllustrationCaption = string.Empty;
    public string SelectedCopiedIllustrationCaption
    {
        get => _selectedCopiedIllustrationCaption;
        set => SetProperty(ref _selectedCopiedIllustrationCaption, value);
    }

    // Commands
    public ICommand NavigateCommand { get; }
    public ICommand CancelBusyCommand { get; }

    public ICommand NewArticleCommand { get; }
    public ICommand SaveArticleCommand { get; }
    public ICommand DuplicateArticleCommand { get; }
    public ICommand DeleteArticleCommand { get; }
    public ICommand OpenArticleFolderCommand { get; }

    public ICommand DraftArticleCommand { get; }
    public ICommand ReviseArticleCommand { get; }
    public ICommand ProposeIllustrationsCommand { get; }
    public ICommand GenerateSummaryCommand { get; }

    public ICommand AddManualIllustrationCommand { get; }
    public ICommand DeleteIllustrationCommand { get; }
    public ICommand InsertIllustrationMarkerCommand { get; }
    public ICommand ToggleApproveIllustrationCommand { get; }
    public ICommand GenerateIllustrationCommand { get; }
    public ICommand GenerateAllApprovedCommand { get; }
    public ICommand ReplaceIllustrationImageCommand { get; }
    public ICommand SelectIllustrationVersionCommand { get; }
    public ICommand CopyIllustrationImageCommand { get; }
    public ICommand OpenIllustrationExternalCommand { get; }

    public ICommand RefreshPreviewCommand { get; }
    public ICommand ExportStandaloneFilesCommand { get; }

    public ICommand CopyTitleCommand { get; }
    public ICommand CopyBodyMarkdownCommand { get; }

    public ICommand NewSeriesCommand { get; }
    public ICommand SaveSeriesCommand { get; }
    public ICommand DeleteSeriesCommand { get; }
    public ICommand AddCharacterCommand { get; }
    public ICommand RemoveCharacterCommand { get; }

    public ICommand ImportReferenceAssetsCommand { get; }
    public ICommand SaveReferenceAssetsCommand { get; }
    public ICommand DeleteReferenceAssetCommand { get; }

    public ICommand SaveSettingsCommand { get; }
    public ICommand DiagnoseCliCommand { get; }
    public ICommand OpenDataFolderCommand { get; }
    public ICommand CheckForUpdatesCommand { get; }

    public MainViewModel()
        : this(new PortablePathService(), readOnlyProbe: false)
    {
    }

    public MainViewModel(
        PortablePathService paths,
        bool readOnlyProbe = false,
        Func<Microsoft.Web.WebView2.Wpf.WebView2?>? autoPublishWebViewProvider = null,
        INoteBrowserAutomation? browserAutomationOverride = null)
    {
        IsReadOnlyProbe = readOnlyProbe;
        Paths = paths;
        SecretStore = new DpapiSecretStore(paths.SecretsFilePath);
        MarkdownService = new ArticleMarkdownService(paths);
        Repository = new WorkspaceRepository(paths, MarkdownService);
        CliRunner = new AntigravityCliRunner(paths);
        TextAiService = new AiTextService(CliRunner, SecretStore);
        NanoBananaService = new NanoBananaImageService(paths, CliRunner, SecretStore);
        BlogPublisher = new NoteBlogPublisher(MarkdownService);

        Settings = Repository.LoadSettings(readOnly: readOnlyProbe);
        NoteBrowserUrl = Settings.NoteNewArticleUrl;

        InitializePublishingAutomation(autoPublishWebViewProvider, browserAutomationOverride);

        NavigateCommand = new RelayCommand(p =>
        {
            AppSection? targetSection = p switch
            {
                AppSection sec => sec,
                string s when Enum.TryParse<AppSection>(s, true, out var parsed) => parsed,
                _ => null
            };
            if (targetSection is null) return;

            var sameSection = ActiveSection == targetSection.Value;
            ActiveSection = targetSection.Value;

            // Even if NotePublish is already active (e.g., user closed note editor via X to /notes),
            // clicking the "4. note投稿支援" tab again explicitly re-syncs to the article's target URL (/new or draft/published).
            if (sameSection && targetSection.Value == AppSection.NotePublish)
            {
                RequestSyncNoteBrowserForArticle?.Invoke(this, EventArgs.Empty);
            }
        });

        CancelBusyCommand = new RelayCommand(() => _activeCts?.Cancel(), () => IsBusy);

        NewArticleCommand = new RelayCommand(CreateNewArticle);
        SaveArticleCommand = new RelayCommand(() => SaveCurrentArticle(showStatus: true), () => SelectedArticle is not null);
        DuplicateArticleCommand = new RelayCommand(DuplicateCurrentArticle, () => SelectedArticle is not null);
        DeleteArticleCommand = new RelayCommand(DeleteCurrentArticle, () => SelectedArticle is not null);
        OpenArticleFolderCommand = new RelayCommand(OpenCurrentArticleFolder, () => SelectedArticle is not null);

        DraftArticleCommand = new AsyncRelayCommand(DraftArticleAsync, () => !IsBusy && SelectedArticle is not null, HandleError);
        ReviseArticleCommand = new AsyncRelayCommand(ReviseArticleAsync, () => !IsBusy && SelectedArticle is not null, HandleError);
        ProposeIllustrationsCommand = new AsyncRelayCommand(ProposeIllustrationsAsync, () => !IsBusy && SelectedArticle is not null, HandleError);
        GenerateSummaryCommand = new AsyncRelayCommand(GenerateSummaryAsync, () => !IsBusy && SelectedArticle is not null, HandleError);

        AddManualIllustrationCommand = new RelayCommand(AddManualIllustrationSlot, () => SelectedArticle is not null);
        DeleteIllustrationCommand = new RelayCommand(DeleteSelectedIllustration, () => SelectedIllustration is not null);
        InsertIllustrationMarkerCommand = new RelayCommand(InsertSelectedMarkerIntoBody, () => SelectedIllustration is not null);
        ToggleApproveIllustrationCommand = new RelayCommand(ToggleApproveSelectedIllustration, () => SelectedIllustration is not null);
        GenerateIllustrationCommand = new AsyncRelayCommand(GenerateSelectedIllustrationAsync, () => !IsBusy && SelectedIllustration is not null, HandleError);
        GenerateAllApprovedCommand = new AsyncRelayCommand(GenerateAllApprovedIllustrationsAsync, () => !IsBusy && SelectedArticle is not null, HandleError);
        ReplaceIllustrationImageCommand = new RelayCommand(ReplaceSelectedIllustrationWithLocalFile, () => SelectedIllustration is not null);
        SelectIllustrationVersionCommand = new RelayCommand(SelectIllustrationVersion);
        CopyIllustrationImageCommand = new RelayCommand(CopyIllustrationToClipboard);
        OpenIllustrationExternalCommand = new RelayCommand(OpenSelectedIllustrationExternal, () => SelectedIllustration?.HasImage == true);

        RefreshPreviewCommand = new RelayCommand(RefreshPreview, () => SelectedArticle is not null);
        ExportStandaloneFilesCommand = new RelayCommand(ExportCurrentArticleFiles, () => SelectedArticle is not null);

        CopyTitleCommand = new RelayCommand(() =>
        {
            if (SelectedArticle is not null)
            {
                Clipboard.SetText(SelectedArticle.DisplayTitle);
                StatusMessage = "記事タイトルをクリップボードにコピーしました。";
            }
        });

        CopyBodyMarkdownCommand = new RelayCommand(() =>
        {
            if (SelectedArticle is not null)
            {
                var plainText = ArticleMarkdownService.BuildNoteBodyMarkdownWithMarkers(SelectedArticle);
                var htmlFragment = ArticleMarkdownService.BuildNoteClipboardHtml(SelectedArticle);
                var cfHtmlString = System.Text.Encoding.UTF8.GetString(
                    ArticleMarkdownService.BuildWindowsCfHtmlBytes(htmlFragment));

                // Use WPF's native TextDataFormat.Html (serialized as UTF-8 CF_HTML by .NET 10 WPF)
                // plus UnicodeText fallback so note.com pastes blockquotes, bold text, lists, and
                // {{ILLUSTRATION:id}} markers cleanly without losing content.
                var dataObject = new DataObject();
                dataObject.SetText(cfHtmlString, TextDataFormat.Html);
                dataObject.SetText(plainText, TextDataFormat.UnicodeText);
                Clipboard.SetDataObject(dataObject, copy: true);

                StatusMessage = "記事本文（挿入位置マーカー付き・note対応書式）をクリップボードにコピーしました。";
            }
        });

        NewSeriesCommand = new RelayCommand(CreateNewSeries);
        SaveSeriesCommand = new RelayCommand(SaveCurrentSeries, () => SelectedSeries is not null);
        DeleteSeriesCommand = new RelayCommand(DeleteCurrentSeries, () => SelectedSeries is not null);
        AddCharacterCommand = new RelayCommand(AddCharacterToSeries, () => SelectedSeries is not null);
        RemoveCharacterCommand = new RelayCommand(RemoveCharacterFromSeries);

        ImportReferenceAssetsCommand = new RelayCommand(ImportReferenceAssets);
        SaveReferenceAssetsCommand = new RelayCommand(SaveAllReferenceAssets);
        DeleteReferenceAssetCommand = new RelayCommand(DeleteSelectedReferenceAsset, () => SelectedReferenceAsset is not null);

        SaveSettingsCommand = new RelayCommand(SaveSettings);
        DiagnoseCliCommand = new AsyncRelayCommand(DiagnoseCliAsync, () => !IsBusy, HandleError);
        OpenDataFolderCommand = new RelayCommand(() => OpenFolderInExplorer(Paths.DataDirectory));
        CheckForUpdatesCommand = new AsyncRelayCommand(
            async () =>
            {
                if (CheckForUpdatesHandlerAsync is not null)
                {
                    await CheckForUpdatesHandlerAsync();
                }
            },
            () => !IsBusy && !IsCheckingUpdate && !IsReadOnlyProbe,
            HandleError);

        LoadWorkspace();
    }

    public void LoadWorkspace()
    {
        ReferenceAssets.Clear();
        foreach (var asset in Repository.LoadReferenceAssets().OrderByDescending(a => a.UpdatedAt))
        {
            ReferenceAssets.Add(new ReferenceAssetItemViewModel(asset, Paths));
        }

        SeriesList.Clear();
        foreach (var s in Repository.LoadAllSeries(readOnly: IsReadOnlyProbe))
        {
            SeriesList.Add(s);
        }

        AllArticles.Clear();
        foreach (var a in Repository.LoadAllArticles(readOnly: IsReadOnlyProbe))
        {
            AllArticles.Add(a);
        }

        RebuildSeriesDropdownOptions();
        ApplyArticleFilter();

        if (AllArticles.Count == 0)
        {
            if (!IsReadOnlyProbe)
            {
                CreateNewArticle();
            }
        }
        else
        {
            SelectedArticle = FilteredArticles.FirstOrDefault() ?? AllArticles.First();
        }

        SelectedSeries = SeriesList.FirstOrDefault();
        SelectedReferenceAsset = ReferenceAssets.FirstOrDefault();
        LoadPublishingAutomationData();
    }

    private void RebuildSeriesDropdownOptions()
    {
        SeriesFilterOptions.Clear();
        SeriesFilterOptions.Add(new SeriesOptionItem { SeriesId = "__ALL__", DisplayName = "すべての記事" });
        SeriesFilterOptions.Add(new SeriesOptionItem { SeriesId = "__STANDALONE__", DisplayName = "単発記事のみ" });
        foreach (var s in SeriesList)
        {
            SeriesFilterOptions.Add(new SeriesOptionItem { SeriesId = s.Id, DisplayName = $"📚 {s.DisplayTitle}" });
        }

        ArticleSeriesOptions.Clear();
        ArticleSeriesOptions.Add(new SeriesOptionItem { SeriesId = null, DisplayName = "（単発記事）" });
        foreach (var s in SeriesList)
        {
            ArticleSeriesOptions.Add(new SeriesOptionItem { SeriesId = s.Id, DisplayName = $"📚 {s.DisplayTitle}" });
        }
    }

    private void ApplyArticleFilter()
    {
        var currentId = SelectedArticle?.Id;
        FilteredArticles.Clear();

        IEnumerable<BlogArticle> query = AllArticles.OrderByDescending(a => a.UpdatedAt);
        if (SelectedSeriesFilterId == "__STANDALONE__")
        {
            query = query.Where(a => string.IsNullOrWhiteSpace(a.SeriesId));
        }
        else if (!string.IsNullOrWhiteSpace(SelectedSeriesFilterId) && SelectedSeriesFilterId != "__ALL__")
        {
            query = query.Where(a => a.SeriesId == SelectedSeriesFilterId)
                         .OrderBy(a => a.EpisodeNumber ?? int.MaxValue)
                         .ThenBy(a => a.CreatedAt);
        }

        foreach (var a in query)
        {
            FilteredArticles.Add(a);
        }

        if (currentId is not null)
        {
            SelectedArticle = FilteredArticles.FirstOrDefault(a => a.Id == currentId) ?? FilteredArticles.FirstOrDefault();
        }
    }

    private void LoadSelectedArticleIntoEditor()
    {
        if (SelectedArticle is null)
        {
            _articleTitle = string.Empty;
            _articleRoughIdea = string.Empty;
            _articleTone = Settings.DefaultTone;
            _articleTargetWordCount = Settings.DefaultTargetWordCount;
            _articleBodyMarkdown = string.Empty;
            _articleTagsText = string.Empty;
            _articleSummary = string.Empty;
            _articleKeyEvents = string.Empty;
            _articleSeriesId = null;
            _articleEpisodeNumberText = string.Empty;
            CurrentArticleIllustrations.Clear();
            SelectedIllustration = null;
        }
        else
        {
            _articleTitle = SelectedArticle.Title;
            _articleRoughIdea = SelectedArticle.RoughIdea;
            _articleTone = string.IsNullOrWhiteSpace(SelectedArticle.Tone) ? Settings.DefaultTone : SelectedArticle.Tone;
            _articleTargetWordCount = SelectedArticle.TargetWordCount > 0 ? SelectedArticle.TargetWordCount : Settings.DefaultTargetWordCount;
            _articleBodyMarkdown = SelectedArticle.BodyMarkdown;
            _articleTagsText = SelectedArticle.TagsText;
            _articleSummary = SelectedArticle.Summary;
            _articleKeyEvents = SelectedArticle.KeyEvents;
            _articleSeriesId = SelectedArticle.SeriesId;
            _articleEpisodeNumberText = SelectedArticle.EpisodeNumber?.ToString() ?? string.Empty;

            RebuildCurrentArticleIllustrations();
        }

        OnPropertyChanged(nameof(ArticleTitle));
        OnPropertyChanged(nameof(ArticleRoughIdea));
        OnPropertyChanged(nameof(ArticleTone));
        OnPropertyChanged(nameof(ArticleTargetWordCount));
        OnPropertyChanged(nameof(ArticleBodyMarkdown));
        OnPropertyChanged(nameof(ArticleTagsText));
        OnPropertyChanged(nameof(ArticleSummary));
        OnPropertyChanged(nameof(ArticleKeyEvents));
        OnPropertyChanged(nameof(ArticleSeriesId));
        OnPropertyChanged(nameof(ArticleEpisodeNumberText));
        OnPropertyChanged(nameof(ArticleCharCountText));
        OnPropertyChanged(nameof(IsArticleInSeries));
        OnPropertyChanged(nameof(SeriesInheritanceBannerText));
        SyncCurrentArticleTagChips();
        SelectedCopiedIllustrationCaption = string.Empty;

        if (ActiveSection == AppSection.Preview)
        {
            RefreshPreview();
        }
    }

    private void RebuildCurrentArticleIllustrations()
    {
        var previousSelectedId = SelectedIllustration?.Id;
        CurrentArticleIllustrations.Clear();
        if (SelectedArticle is null)
        {
            SelectedIllustration = null;
            return;
        }

        foreach (var slot in SelectedArticle.Illustrations.OrderBy(i => i.Order))
        {
            CurrentArticleIllustrations.Add(new IllustrationSlotViewModel(slot, SelectedArticle.FolderName, Paths));
        }

        SelectedIllustration = CurrentArticleIllustrations.FirstOrDefault(s => s.Id == previousSelectedId)
                               ?? CurrentArticleIllustrations.FirstOrDefault();
    }

    private void RebuildSlotReferenceSelectors()
    {
        SelectedSlotReferenceOptions.Clear();
        if (SelectedIllustration is null)
        {
            return;
        }

        var selectedIds = SelectedIllustration.Model.ReferenceAssetIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var assetVm in ReferenceAssets)
        {
            SelectedSlotReferenceOptions.Add(new SelectableReferenceAssetItem(
                assetVm.Model,
                assetVm.AbsoluteImagePath,
                selectedIds.Contains(assetVm.Id),
                (id, isChecked) =>
                {
                    if (SelectedIllustration is null) return;
                    if (isChecked)
                    {
                        if (!SelectedIllustration.Model.ReferenceAssetIds.Contains(id))
                        {
                            SelectedIllustration.Model.ReferenceAssetIds.Add(id);
                        }
                    }
                    else
                    {
                        SelectedIllustration.Model.ReferenceAssetIds.Remove(id);
                    }
                    SelectedIllustration.RefreshVisualState();
                    SaveCurrentArticle(showStatus: false);
                }));
        }
    }

    private void CreateNewArticle()
    {
        string? defaultSeriesId = SelectedSeriesFilterId is not null and not "__ALL__" and not "__STANDALONE__"
            ? SelectedSeriesFilterId
            : null;

        int? nextEp = null;
        if (defaultSeriesId is not null)
        {
            var maxEp = AllArticles.Where(a => a.SeriesId == defaultSeriesId).Select(a => a.EpisodeNumber ?? 0).DefaultIfEmpty(0).Max();
            nextEp = maxEp + 1;
        }

        var article = new BlogArticle
        {
            Title = "新しいブログ記事",
            Tone = Settings.DefaultTone,
            TargetWordCount = Settings.DefaultTargetWordCount,
            SeriesId = defaultSeriesId,
            EpisodeNumber = nextEp
        };

        var series = SeriesList.FirstOrDefault(s => s.Id == article.SeriesId);
        Repository.SaveArticle(article, series, Settings.AutoExportMarkdownOnSave);

        AllArticles.Insert(0, article);
        ApplyArticleFilter();
        SelectedArticle = article;
        ActiveSection = AppSection.Editor;
        StatusMessage = "新規記事を作成しました。書きたい内容を雑に入力してAI執筆を始められます。";
    }

    public void SaveCurrentArticle(bool showStatus = true)
    {
        if (IsReadOnlyProbe || SelectedArticle is null)
        {
            return;
        }

        var series = SeriesList.FirstOrDefault(s => s.Id == SelectedArticle.SeriesId);
        Repository.SaveArticle(SelectedArticle, series, Settings.AutoExportMarkdownOnSave);

        NotifySchedulerOfCurrentArticleEdit(SelectedArticle);

        // Refresh sidebar display ordering/title
        var idx = FilteredArticles.IndexOf(SelectedArticle);
        if (idx >= 0)
        {
            OnPropertyChanged(nameof(FilteredArticles));
        }

        if (showStatus)
        {
            StatusMessage = $"保存しました ({DateTime.Now:HH:mm:ss}) — ローカルファイル (article.md / preview.html) も更新済み";
        }
    }

    private void DuplicateCurrentArticle()
    {
        if (SelectedArticle is null) return;

        var copy = new BlogArticle
        {
            Title = $"{SelectedArticle.DisplayTitle} (コピー)",
            RoughIdea = SelectedArticle.RoughIdea,
            Tone = SelectedArticle.Tone,
            TargetWordCount = SelectedArticle.TargetWordCount,
            BodyMarkdown = SelectedArticle.BodyMarkdown,
            Summary = SelectedArticle.Summary,
            KeyEvents = SelectedArticle.KeyEvents,
            Tags = [.. SelectedArticle.Tags],
            SeriesId = SelectedArticle.SeriesId,
            EpisodeNumber = SelectedArticle.EpisodeNumber.HasValue ? SelectedArticle.EpisodeNumber + 1 : null
        };

        var series = SeriesList.FirstOrDefault(s => s.Id == copy.SeriesId);
        Repository.SaveArticle(copy, series, Settings.AutoExportMarkdownOnSave);
        AllArticles.Insert(0, copy);
        ApplyArticleFilter();
        SelectedArticle = copy;
        StatusMessage = "記事を複製しました。";
    }

    private void DeleteCurrentArticle()
    {
        if (SelectedArticle is null) return;

        var res = MessageBox.Show(
            $"記事「{SelectedArticle.DisplayTitle}」とローカルフォルダを削除しますか？\n（この操作は元に戻せません）",
            "記事の削除",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (res != MessageBoxResult.Yes) return;

        var toDelete = SelectedArticle;
        Repository.DeleteArticle(toDelete);
        AllArticles.Remove(toDelete);
        ApplyArticleFilter();
        SelectedArticle = FilteredArticles.FirstOrDefault();
        StatusMessage = "記事を削除しました。";
    }

    private void OpenCurrentArticleFolder()
    {
        if (SelectedArticle is null) return;
        SaveCurrentArticle(showStatus: false);
        OpenFolderInExplorer(Paths.GetArticleDirectory(SelectedArticle.FolderName));
    }

    private List<BlogArticle> GetPreviousEpisodesForCurrentArticle()
    {
        if (SelectedArticle is null || string.IsNullOrWhiteSpace(SelectedArticle.SeriesId))
        {
            return [];
        }

        return AllArticles
            .Where(a => a.SeriesId == SelectedArticle.SeriesId && a.Id != SelectedArticle.Id)
            .Where(a => !SelectedArticle.EpisodeNumber.HasValue || !a.EpisodeNumber.HasValue || a.EpisodeNumber < SelectedArticle.EpisodeNumber)
            .OrderBy(a => a.EpisodeNumber ?? int.MaxValue)
            .ThenBy(a => a.CreatedAt)
            .ToList();
    }

    private async Task DraftArticleAsync()
    {
        if (SelectedArticle is null) return;
        if (string.IsNullOrWhiteSpace(ArticleRoughIdea))
        {
            MessageBox.Show("まずは「書きたい内容（雑なメモ）」を入力してください。", "入力確認", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await RunBusyAsync("AIがタイトルと記事本文を執筆しています...", async ct =>
        {
            var series = SeriesList.FirstOrDefault(s => s.Id == SelectedArticle.SeriesId);
            var req = new ArticleDraftRequest
            {
                RoughIdea = ArticleRoughIdea,
                Tone = ArticleTone,
                TargetWordCount = ArticleTargetWordCount,
                Series = series,
                EpisodeNumber = SelectedArticle.EpisodeNumber,
                PreviousEpisodes = GetPreviousEpisodesForCurrentArticle(),
                AvailableReferenceAssets = ReferenceAssets.Select(r => r.Model).ToList()
            };

            var result = await TextAiService.DraftArticleAsync(req, Settings, ct);
            ArticleTitle = result.Title;
            ArticleBodyMarkdown = result.BodyMarkdown;
            if (!string.IsNullOrWhiteSpace(result.Summary))
            {
                ArticleSummary = result.Summary;
            }
            if (!string.IsNullOrWhiteSpace(result.KeyEvents))
            {
                ArticleKeyEvents = result.KeyEvents;
            }
            if (result.Tags.Count > 0)
            {
                ArticleTagsText = string.Join(", ", result.Tags);
            }

            SelectedArticle.Status = ArticleStatus.Draft;
            SaveCurrentArticle(showStatus: false);
            StatusMessage = $"AIが記事「{ArticleTitle}」を執筆しました！次は「イラスト案をAI提案」へ進めます。";
        });
    }

    private async Task ReviseArticleAsync()
    {
        if (SelectedArticle is null) return;
        if (string.IsNullOrWhiteSpace(RevisionInstruction))
        {
            MessageBox.Show("修正指示を入力してください（例: 導入をもっと親しみやすく、具体例を増やして 等）。", "修正指示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var selectedExcerpt = GetSelectedBodyTextFunc?.Invoke();
        var isPartial = !string.IsNullOrWhiteSpace(selectedExcerpt);

        await RunBusyAsync(isPartial ? "AIが選択部分をリライトしています..." : "AIが記事全体を修正しています...", async ct =>
        {
            var series = SeriesList.FirstOrDefault(s => s.Id == SelectedArticle.SeriesId);
            var req = new ArticleRevisionRequest
            {
                Title = ArticleTitle,
                FullBodyMarkdown = ArticleBodyMarkdown,
                SelectedExcerpt = isPartial ? selectedExcerpt : null,
                RevisionInstruction = RevisionInstruction,
                Series = series
            };

            var result = await TextAiService.ReviseArticleAsync(req, Settings, ct);
            if (!string.IsNullOrWhiteSpace(result.Title))
            {
                ArticleTitle = result.Title;
            }

            if (result.IsPartialReplacement && ReplaceSelectedBodyTextAction is not null)
            {
                ReplaceSelectedBodyTextAction(result.RevisedMarkdown);
            }
            else
            {
                ArticleBodyMarkdown = result.RevisedMarkdown;
            }

            RevisionInstruction = string.Empty;
            SaveCurrentArticle(showStatus: false);
            StatusMessage = string.IsNullOrWhiteSpace(result.ChangeNotes)
                ? "AIによる原稿修正を反映しました。"
                : $"原稿を修正しました: {result.ChangeNotes}";
        });
    }

    private async Task ProposeIllustrationsAsync()
    {
        if (SelectedArticle is null) return;
        if (string.IsNullOrWhiteSpace(ArticleBodyMarkdown))
        {
            MessageBox.Show("先に記事本文を作成してください。", "本文が必要", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await RunBusyAsync("AIがイラストの内容と最適な挿入位置を提案しています...", async ct =>
        {
            var series = SeriesList.FirstOrDefault(s => s.Id == SelectedArticle.SeriesId);
            var proposalResult = await TextAiService.ProposeIllustrationsAsync(
                SelectedArticle,
                series,
                ReferenceAssets.Select(r => r.Model).ToList(),
                Settings,
                ct);

            var existingOrder = SelectedArticle.Illustrations.Count;
            var updatedMarkdown = ArticleBodyMarkdown;
            var allAssets = ReferenceAssets.Select(r => r.Model).ToList();

            foreach (var item in proposalResult.Proposals)
            {
                existingOrder++;
                var slot = new IllustrationSlot
                {
                    Order = existingOrder,
                    Title = string.IsNullOrWhiteSpace(item.Title) ? $"イラスト {existingOrder}" : item.Title,
                    PlacementDescription = item.PlacementDescription,
                    Purpose = item.Purpose,
                    Prompt = item.Prompt,
                    Caption = item.Caption,
                    AspectRatio = string.IsNullOrWhiteSpace(item.AspectRatio) ? "16:9" : item.AspectRatio,
                    IsEyecatch = item.IsEyecatch,
                    Status = IllustrationStatus.Proposed
                };

                // Auto-attach suggested reference assets + series defaults
                var matchedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var name in item.SuggestedReferenceAssetNames ?? [])
                {
                    var match = allAssets.FirstOrDefault(a =>
                        a.Name.Contains(name, StringComparison.OrdinalIgnoreCase) ||
                        name.Contains(a.Name, StringComparison.OrdinalIgnoreCase));
                    if (match is not null)
                    {
                        matchedIds.Add(match.Id);
                    }
                }

                if (series is not null)
                {
                    foreach (var defId in series.DefaultReferenceAssetIds)
                    {
                        matchedIds.Add(defId);
                    }
                }

                slot.ReferenceAssetIds = matchedIds.ToList();
                SelectedArticle.Illustrations.Add(slot);

                updatedMarkdown = ArticleMarkdownService.InsertMarkerInMarkdown(
                    updatedMarkdown,
                    slot.Id,
                    item.InsertAfterHeadingOrLine,
                    item.IsEyecatch);
            }

            ArticleBodyMarkdown = updatedMarkdown;
            SelectedArticle.Status = ArticleStatus.Illustrating;
            SaveCurrentArticle(showStatus: false);
            RebuildCurrentArticleIllustrations();
            ActiveSection = AppSection.Illustrations;
            StatusMessage = $"{proposalResult.Proposals.Count}件のイラスト案を提案しました。作画指示を確認・修正し、承認してからNano Bananaで生成してください。";
        });
    }

    private async Task GenerateSummaryAsync()
    {
        if (SelectedArticle is null || string.IsNullOrWhiteSpace(ArticleBodyMarkdown)) return;

        await RunBusyAsync("連載引き継ぎ用のあらすじと重要事項をAIで抽出しています...", async ct =>
        {
            var series = SeriesList.FirstOrDefault(s => s.Id == SelectedArticle.SeriesId);
            var res = await TextAiService.GenerateEpisodeSummaryAsync(SelectedArticle, series, Settings, ct);
            ArticleSummary = res.Summary;
            ArticleKeyEvents = res.KeyEvents;
            SaveCurrentArticle(showStatus: false);
            StatusMessage = "連載引き継ぎ用のあらすじを生成・保存しました。";
        });
    }

    private void AddManualIllustrationSlot()
    {
        if (SelectedArticle is null) return;

        var order = SelectedArticle.Illustrations.Count + 1;
        var slot = new IllustrationSlot
        {
            Order = order,
            Title = $"挿絵 {order}",
            PlacementDescription = "任意の挿入位置",
            Purpose = "手動追加イラスト",
            Prompt = "",
            AspectRatio = "16:9",
            Status = IllustrationStatus.Proposed
        };

        var series = SeriesList.FirstOrDefault(s => s.Id == SelectedArticle.SeriesId);
        if (series is not null)
        {
            slot.ReferenceAssetIds = [.. series.DefaultReferenceAssetIds];
        }

        SelectedArticle.Illustrations.Add(slot);
        ArticleBodyMarkdown = ArticleMarkdownService.InsertMarkerInMarkdown(ArticleBodyMarkdown, slot.Id, null, false);
        SaveCurrentArticle(showStatus: false);
        RebuildCurrentArticleIllustrations();
        SelectedIllustration = CurrentArticleIllustrations.LastOrDefault();
        StatusMessage = $"イラスト枠 ({slot.MarkerToken}) を追加しました。";
    }

    private void DeleteSelectedIllustration()
    {
        if (SelectedArticle is null || SelectedIllustration is null) return;

        var slot = SelectedIllustration.Model;
        SelectedArticle.Illustrations.Remove(slot);
        ArticleBodyMarkdown = ArticleMarkdownService.RemoveMarkerFromMarkdown(ArticleBodyMarkdown, slot.Id);
        SaveCurrentArticle(showStatus: false);
        RebuildCurrentArticleIllustrations();
        StatusMessage = $"イラスト枠「{slot.Title}」を削除しました。";
    }

    private void InsertSelectedMarkerIntoBody()
    {
        if (SelectedIllustration is null) return;
        var marker = SelectedIllustration.MarkerToken;
        if (RequestInsertTextInBodyEditor is not null && ActiveSection == AppSection.Editor)
        {
            RequestInsertTextInBodyEditor.Invoke(this, $"\n\n{marker}\n\n");
        }
        else if (!ArticleBodyMarkdown.Contains(marker, StringComparison.Ordinal))
        {
            ArticleBodyMarkdown = $"{ArticleBodyMarkdown.TrimEnd()}\n\n{marker}\n";
        }
        SaveCurrentArticle(showStatus: false);
        StatusMessage = $"本文へ挿入マーカー {marker} を配置しました。";
    }

    private void ToggleApproveSelectedIllustration()
    {
        if (SelectedIllustration is null) return;

        if (SelectedIllustration.IsApproved)
        {
            SelectedIllustration.Model.ApprovedAt = null;
            SelectedIllustration.Status = IllustrationStatus.Proposed;
            StatusMessage = $"「{SelectedIllustration.Title}」の承認を取り消しました。";
        }
        else
        {
            if (string.IsNullOrWhiteSpace(SelectedIllustration.Prompt))
            {
                MessageBox.Show("作画指示プロンプトを入力してから承認してください。", "確認", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            SelectedIllustration.Model.ApprovedAt = DateTimeOffset.Now;
            SelectedIllustration.Status = SelectedIllustration.HasImage ? IllustrationStatus.Generated : IllustrationStatus.Approved;
            StatusMessage = $"「{SelectedIllustration.Title}」の作画指示を承認しました。Nano Bananaで生成できます。";
        }

        SelectedIllustration.RefreshVisualState();
        SaveCurrentArticle(showStatus: false);
    }

    private async Task GenerateSelectedIllustrationAsync()
    {
        if (SelectedArticle is null || SelectedIllustration is null) return;

        if (!SelectedIllustration.IsApproved)
        {
            MessageBox.Show(
                "安全のため、作画指示を確認・修正して「✅ 作画指示を承認する」を押してからイラストを生成してください。",
                "承認が必要です",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        await RunBusyAsync($"Nano Bananaで「{SelectedIllustration.Title}」を生成しています...", async ct =>
        {
            await GenerateSlotInternalAsync(SelectedArticle, SelectedIllustration, ct);
        });
    }

    private async Task GenerateAllApprovedIllustrationsAsync()
    {
        if (SelectedArticle is null) return;

        var targets = CurrentArticleIllustrations
            .Where(s => s.IsApproved && s.Status != IllustrationStatus.Generated)
            .ToList();

        if (targets.Count == 0)
        {
            MessageBox.Show(
                "生成待ちの「承認済み」イラストがありません。\n作画指示を確認・承認してから一括生成を実行してください。",
                "対象なし",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        await RunBusyAsync($"承認済みイラスト {targets.Count}点を順番に生成しています...", async ct =>
        {
            var succeeded = 0;
            for (var i = 0; i < targets.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                BusyMessage = $"Nano Bananaで生成中 ({i + 1}/{targets.Count}): {targets[i].Title}";
                if (await GenerateSlotInternalAsync(SelectedArticle, targets[i], ct))
                {
                    succeeded++;
                }
            }
            StatusMessage = $"一括生成完了: {succeeded}/{targets.Count} 点のイラストを生成しました。";
        });
    }

    private async Task<bool> GenerateSlotInternalAsync(BlogArticle article, IllustrationSlotViewModel slotVm, CancellationToken ct)
    {
        SaveCurrentArticle(showStatus: false);
        slotVm.Status = IllustrationStatus.Generating;
        slotVm.LastError = null;
        slotVm.RefreshVisualState();

        var resolvedRefs = new List<ResolvedReferenceAsset>();
        foreach (var refId in slotVm.Model.ReferenceAssetIds)
        {
            var assetVm = ReferenceAssets.FirstOrDefault(a => a.Id == refId);
            if (assetVm is not null && File.Exists(assetVm.AbsoluteImagePath))
            {
                resolvedRefs.Add(new ResolvedReferenceAsset
                {
                    Asset = assetVm.Model,
                    AbsoluteImagePath = assetVm.AbsoluteImagePath
                });
            }
        }

        var series = SeriesList.FirstOrDefault(s => s.Id == article.SeriesId);
        var artStyle = !string.IsNullOrWhiteSpace(series?.StyleGuide)
            ? $"{Settings.DefaultArtStyleHint} / {series.StyleGuide}"
            : Settings.DefaultArtStyleHint;

        var req = new IllustrationGenerationRequest
        {
            Slot = slotVm.Model,
            ArticleFolderAbsolutePath = Paths.GetArticleDirectory(article.FolderName),
            ArtStyleHint = artStyle,
            ReferenceAssets = resolvedRefs
        };

        var result = await NanoBananaService.GenerateAsync(req, Settings, ct);
        if (result.Success && !string.IsNullOrWhiteSpace(result.RelativeImagePath))
        {
            slotVm.Model.Versions.Add(new IllustrationVersion
            {
                RelativeImagePath = result.RelativeImagePath,
                PromptUsed = slotVm.Model.Prompt,
                Source = result.SourceLabel,
                CreatedAt = DateTimeOffset.Now
            });
            slotVm.Model.SelectedImageRelativePath = result.RelativeImagePath;
            slotVm.Model.Status = IllustrationStatus.Generated;
            slotVm.Model.LastError = null;
            slotVm.RefreshVisualState();

            if (article.Illustrations.All(i => i.HasImage))
            {
                article.Status = ArticleStatus.ReadyToPublish;
            }

            SaveCurrentArticle(showStatus: false);
            StatusMessage = result.Message ?? $"イラスト「{slotVm.Title}」を生成しました。";
            return true;
        }

        slotVm.Model.Status = IllustrationStatus.Error;
        slotVm.Model.LastError = result.ErrorDetail ?? "イラスト生成に失敗しました。";
        slotVm.RefreshVisualState();
        SaveCurrentArticle(showStatus: false);
        StatusMessage = $"イラスト「{slotVm.Title}」の生成でエラーが発生しました。詳細を確認してください。";
        return false;
    }

    private void ReplaceSelectedIllustrationWithLocalFile()
    {
        if (SelectedArticle is null || SelectedIllustration is null) return;

        var dialog = new OpenFileDialog
        {
            Title = "差し替える画像ファイルを選択",
            Filter = "画像ファイル (*.png;*.jpg;*.jpeg;*.webp)|*.png;*.jpg;*.jpeg;*.webp|すべてのファイル (*.*)|*.*"
        };

        if (dialog.ShowDialog() != true) return;

        Repository.ImportLocalImageForSlot(SelectedArticle, SelectedIllustration.Model, dialog.FileName);
        SelectedIllustration.RefreshVisualState();
        SaveCurrentArticle(showStatus: false);
        StatusMessage = $"イラスト「{SelectedIllustration.Title}」をローカル画像に差し替えました。";
    }

    private void SelectIllustrationVersion(object? param)
    {
        if (SelectedIllustration is null || param is not IllustrationVersionItemViewModel versionVm) return;

        SelectedIllustration.Model.SelectedImageRelativePath = versionVm.Model.RelativeImagePath;
        SelectedIllustration.Model.Status = IllustrationStatus.Generated;
        SelectedIllustration.RefreshVisualState();
        SaveCurrentArticle(showStatus: false);
        StatusMessage = $"イラスト「{SelectedIllustration.Title}」を {versionVm.Label} に切り替えました。";
    }

    private void CopyIllustrationToClipboard(object? param)
    {
        var slotVm = param as IllustrationSlotViewModel ?? SelectedIllustration;
        if (slotVm is null || string.IsNullOrWhiteSpace(slotVm.SelectedImageAbsolutePath) || !File.Exists(slotVm.SelectedImageAbsolutePath))
        {
            StatusMessage = "コピーできる生成済み画像がありません。";
            return;
        }

        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
        bmp.UriSource = new Uri(slotVm.SelectedImageAbsolutePath, UriKind.Absolute);
        bmp.EndInit();
        bmp.Freeze();

        Clipboard.SetImage(bmp);
        UpdateCopiedIllustrationCaption(slotVm);
        if (slotVm.IsEyecatch)
        {
            StatusMessage = $"アイキャッチ画像「{slotVm.Title}」をクリップボードにコピーしました（noteの見出し画像欄へ設定してください）。";
        }
        else
        {
            if (ActiveSection == AppSection.NotePublish)
            {
                RequestFindMarkerInNote?.Invoke(this, slotVm.MarkerToken);
            }
            StatusMessage = $"イラスト「{slotVm.Title}」をコピーし、note画面内で {slotVm.MarkerToken} を検索・ハイライトしました。";
        }
    }

    internal void UpdateCopiedIllustrationCaption(IllustrationSlotViewModel? slotVm)
    {
        SelectedCopiedIllustrationCaption = string.IsNullOrWhiteSpace(slotVm?.Caption)
            ? string.Empty
            : slotVm.Caption;
    }

    private void OpenSelectedIllustrationExternal()
    {
        var path = SelectedIllustration?.SelectedImageAbsolutePath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
    }

    public void RefreshPreview()
    {
        if (SelectedArticle is null) return;
        var series = SeriesList.FirstOrDefault(s => s.Id == SelectedArticle.SeriesId);
        // Always write fresh relative-path preview.html inside the article directory so WebView2
        // renders arbitrarily large/numerous images without hitting NavigateToString's 2MB limit.
        Repository.SaveArticle(SelectedArticle, series, exportStandaloneFiles: true, isDarkPreview: ThemeManager.IsDarkActive);
        var articleDir = Paths.GetArticleDirectory(SelectedArticle.FolderName);
        var previewFile = Path.Combine(articleDir, "preview.html");
        CurrentPreviewTarget = new PreviewNavigationTarget(articleDir, previewFile, DateTime.UtcNow.Ticks);
        StatusMessage = "完成プレビューを更新しました。";
    }

    private void ExportCurrentArticleFiles()
    {
        if (SelectedArticle is null) return;
        var series = SeriesList.FirstOrDefault(s => s.Id == SelectedArticle.SeriesId);
        Repository.SaveArticle(SelectedArticle, series, exportStandaloneFiles: true);
        var dir = Paths.GetArticleDirectory(SelectedArticle.FolderName);
        StatusMessage = $"article.md と preview.html を書き出しました ({dir})";
    }

    public async Task ReflectToNoteAsync(CoreWebView2 webView)
    {
        if (SelectedArticle is null)
        {
            MessageBox.Show("反映する記事を選択してください。", "確認", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        SaveCurrentArticle(showStatus: false);
        NoteReflectionLogs.Clear();

        await RunBusyAsync("note.com エディタへタイトル・本文・見出し画像・挿絵を一括反映しています...", async ct =>
        {
            var result = await BlogPublisher.ReflectToEditorAsync(
                webView,
                SelectedArticle,
                clearExistingBody: true,
                msg => Application.Current?.Dispatcher.Invoke(() => NoteReflectionLogs.Add($"[{DateTime.Now:HH:mm:ss}] {msg}")),
                ct);

            if (result.Success)
            {
                var editorUrl = !string.IsNullOrWhiteSpace(result.EditorUrl) ? result.EditorUrl : webView.Source;
                SelectedArticle.Status = ArticleStatus.ReflectedToBlog;
                if (!string.IsNullOrWhiteSpace(editorUrl))
                {
                    SelectedArticle.PublishedNoteUrl = editorUrl;
                }
                SaveCurrentArticle(showStatus: false);
                RefreshDraftReadyArticles();
            }

            StatusMessage = result.Summary;
        });
    }

    public async Task<NotePrePublishCheckResult> CheckNotePrePublishAsync(CoreWebView2 webView)
    {
        var result = await BlogPublisher.CheckPrePublishAsync(webView, SelectedArticle);
        var prefix = !result.BodyRetrieved
            ? "⚠ [投稿前確認]"
            : result.HasRemainingMarkers
                ? $"⚠ [投稿前確認: 残存 {result.RemainingMarkers.Count}件]"
                : "✅ [投稿前確認: 問題なし]";

        NoteReflectionLogs.Add($"[{DateTime.Now:HH:mm:ss}] {prefix} {result.Summary.Replace("\r\n", " / ").Replace("\n", " / ")}");
        StatusMessage = !result.BodyRetrieved
            ? "投稿前確認: note編集画面から本文を取得できませんでした。"
            : result.HasRemainingMarkers
                ? $"投稿前確認: イラスト挿入位置マーカーが {result.RemainingMarkers.Count} 件残っています。"
                : "投稿前確認: 本文中にイラスト挿入位置マーカーの残存はありません。";
        return result;
    }

    // Series Management
    private void LoadSelectedSeriesIntoEditor()
    {
        SelectedSeriesCharacters.Clear();
        SelectedSeriesReferenceOptions.Clear();
        SelectedSeriesEpisodes.Clear();

        if (SelectedSeries is null)
        {
            _seriesTitle = string.Empty;
            _seriesDescription = string.Empty;
            _seriesWorldSetting = string.Empty;
            _seriesStyleGuide = string.Empty;
        }
        else
        {
            _seriesTitle = SelectedSeries.Title;
            _seriesDescription = SelectedSeries.Description;
            _seriesWorldSetting = SelectedSeries.WorldSetting;
            _seriesStyleGuide = SelectedSeries.StyleGuide;

            foreach (var c in SelectedSeries.Characters)
            {
                SelectedSeriesCharacters.Add(new CharacterProfileViewModel(c));
            }

            var selectedRefIds = SelectedSeries.DefaultReferenceAssetIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var assetVm in ReferenceAssets)
            {
                SelectedSeriesReferenceOptions.Add(new SelectableReferenceAssetItem(
                    assetVm.Model,
                    assetVm.AbsoluteImagePath,
                    selectedRefIds.Contains(assetVm.Id),
                    (id, isChecked) =>
                    {
                        if (SelectedSeries is null) return;
                        if (isChecked)
                        {
                            if (!SelectedSeries.DefaultReferenceAssetIds.Contains(id))
                            {
                                SelectedSeries.DefaultReferenceAssetIds.Add(id);
                            }
                        }
                        else
                        {
                            SelectedSeries.DefaultReferenceAssetIds.Remove(id);
                        }
                    }));
            }

            foreach (var ep in AllArticles
                         .Where(a => a.SeriesId == SelectedSeries.Id)
                         .OrderBy(a => a.EpisodeNumber ?? int.MaxValue)
                         .ThenBy(a => a.CreatedAt))
            {
                SelectedSeriesEpisodes.Add(ep);
            }
        }

        OnPropertyChanged(nameof(SeriesTitle));
        OnPropertyChanged(nameof(SeriesDescription));
        OnPropertyChanged(nameof(SeriesWorldSetting));
        OnPropertyChanged(nameof(SeriesStyleGuide));
    }

    private void CreateNewSeries()
    {
        var series = new SeriesProject
        {
            Title = "新しい連載シリーズ",
            WorldSetting = "舞台・時代・基本設定などを自由に記入してください。",
            StyleGuide = "文体やイラストの共通テイストを記入してください。"
        };
        Repository.SaveSeries(series);
        SeriesList.Insert(0, series);
        RebuildSeriesDropdownOptions();
        SelectedSeries = series;
        StatusMessage = "新規連載を作成しました。世界観やキャラクター設定を保存できます。";
    }

    private void SaveCurrentSeries()
    {
        if (SelectedSeries is null) return;
        Repository.SaveSeries(SelectedSeries);
        RebuildSeriesDropdownOptions();
        OnPropertyChanged(nameof(SeriesInheritanceBannerText));
        StatusMessage = $"連載「{SelectedSeries.DisplayTitle}」を保存しました。";
    }

    private void DeleteCurrentSeries()
    {
        if (SelectedSeries is null) return;
        var res = MessageBox.Show(
            $"連載「{SelectedSeries.DisplayTitle}」の設定を削除しますか？\n（紐づく記事ファイル自体は削除されず単発記事になります）",
            "連載の削除",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (res != MessageBoxResult.Yes) return;

        var id = SelectedSeries.Id;
        Repository.DeleteSeries(SelectedSeries);
        SeriesList.Remove(SelectedSeries);

        foreach (var art in AllArticles.Where(a => a.SeriesId == id))
        {
            art.SeriesId = null;
            Repository.SaveArticle(art, null, Settings.AutoExportMarkdownOnSave);
        }

        RebuildSeriesDropdownOptions();
        SelectedSeries = SeriesList.FirstOrDefault();
        StatusMessage = "連載設定を削除しました。";
    }

    private void AddCharacterToSeries()
    {
        if (SelectedSeries is null) return;
        var ch = new CharacterProfile
        {
            Name = $"キャラクター {SelectedSeries.Characters.Count + 1}",
            Role = "主人公 / 相棒 など"
        };
        SelectedSeries.Characters.Add(ch);
        SelectedSeriesCharacters.Add(new CharacterProfileViewModel(ch));
    }

    private void RemoveCharacterFromSeries(object? param)
    {
        if (SelectedSeries is null || param is not CharacterProfileViewModel chVm) return;
        SelectedSeries.Characters.Remove(chVm.Model);
        SelectedSeriesCharacters.Remove(chVm);
    }

    // Reference Assets Library
    private void ImportReferenceAssets()
    {
        var dialog = new OpenFileDialog
        {
            Title = "参考画像・キャラクターシートを選択（複数選択可）",
            Multiselect = true,
            Filter = "画像ファイル (*.png;*.jpg;*.jpeg;*.webp)|*.png;*.jpg;*.jpeg;*.webp|すべてのファイル (*.*)|*.*"
        };

        if (dialog.ShowDialog() != true) return;

        ReferenceAssetItemViewModel? lastAdded = null;
        foreach (var file in dialog.FileNames)
        {
            var asset = Repository.ImportReferenceAsset(
                file,
                Path.GetFileNameWithoutExtension(file),
                ReferenceAssetCategory.CharacterSheet);
            var vm = new ReferenceAssetItemViewModel(asset, Paths);
            ReferenceAssets.Insert(0, vm);
            lastAdded = vm;
        }

        SaveAllReferenceAssets();
        if (lastAdded is not null)
        {
            SelectedReferenceAsset = lastAdded;
        }
        RebuildSlotReferenceSelectors();
        LoadSelectedSeriesIntoEditor();
        StatusMessage = $"{dialog.FileNames.Length}点の参考画像を登録しました（アプリフォルダ内にポータブル保存済み）。";
    }

    private void SaveAllReferenceAssets()
    {
        Repository.SaveReferenceAssets(ReferenceAssets.Select(v => v.Model));
        RebuildSlotReferenceSelectors();
        StatusMessage = "参考画像ライブラリを保存しました。";
    }

    private void DeleteSelectedReferenceAsset()
    {
        if (SelectedReferenceAsset is null) return;
        var res = MessageBox.Show(
            $"参考画像「{SelectedReferenceAsset.Name}」をライブラリから削除しますか？",
            "参考画像の削除",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (res != MessageBoxResult.Yes) return;

        var target = SelectedReferenceAsset;
        Repository.DeleteReferenceAssetFileIfExists(target.Model);
        ReferenceAssets.Remove(target);
        SaveAllReferenceAssets();
        SelectedReferenceAsset = ReferenceAssets.FirstOrDefault();
        StatusMessage = "参考画像を削除しました。";
    }

    // Settings & Secrets
    private void SaveSettings()
    {
        Repository.SaveSettings(Settings);
        StatusMessage = "設定を保存しました（data/config/settings.json）。";
    }

    public void SaveSecret(string key, string plainValue)
    {
        SecretStore.SetSecret(key, plainValue);
        OnPropertyChanged(nameof(HasGeminiApiKey));
        OnPropertyChanged(nameof(HasNanoBananaApiKey));
        OnPropertyChanged(nameof(GeminiApiKeyStatusText));
        OnPropertyChanged(nameof(NanoBananaApiKeyStatusText));
        OnPropertyChanged(nameof(SecretLoadWarning));
        StatusMessage = string.IsNullOrWhiteSpace(plainValue)
            ? "認証情報を削除しました。"
            : "認証情報をWindows DPAPIで暗号化して保存しました。";
    }

    public void ClearSecret(string key)
    {
        SecretStore.RemoveSecret(key);
        OnPropertyChanged(nameof(HasGeminiApiKey));
        OnPropertyChanged(nameof(HasNanoBananaApiKey));
        OnPropertyChanged(nameof(GeminiApiKeyStatusText));
        OnPropertyChanged(nameof(NanoBananaApiKeyStatusText));
        StatusMessage = "保存済み認証情報を削除しました。";
    }

    private async Task DiagnoseCliAsync()
    {
        await RunBusyAsync("Antigravity CLI (agy) の接続・ログイン・クォータを診断しています...", async ct =>
        {
            var diag = await CliRunner.DiagnoseAsync(Settings, ct);
            CliDiagnosticMessage = diag.Message;
            if (diag.AvailableModels.Count > 0)
            {
                foreach (var slug in diag.AvailableModels)
                {
                    if (!AntigravityModelPresets.Contains(slug))
                    {
                        AntigravityModelPresets.Add(slug);
                    }
                }
            }
            StatusMessage = diag.IsAvailable && diag.IsAuthenticated
                ? "Antigravity CLI の接続とサインインを確認しました（サブスクリプション枠利用可能）。"
                : diag.IsAvailable
                    ? "Antigravity CLI は検出されましたが未ログインです。`agy login` を実行してください。"
                    : "Antigravity CLI (agy) が見つかりませんでした。";
        });
    }

    private async Task RunBusyAsync(string message, Func<CancellationToken, Task> work)
    {
        _activeCts?.Dispose();
        _activeCts = new CancellationTokenSource();
        IsBusy = true;
        BusyMessage = message;
        try
        {
            await work(_activeCts.Token);
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "処理をキャンセルしました。";
        }
        finally
        {
            IsBusy = false;
            BusyMessage = string.Empty;
        }
    }

    private void HandleError(Exception ex)
    {
        IsBusy = false;
        BusyMessage = string.Empty;
        StatusMessage = $"エラー: {ex.Message}";
        MessageBox.Show(ex.Message, "処理エラー", MessageBoxButton.OK, MessageBoxImage.Error);
    }

    private static void OpenFolderInExplorer(string folderPath)
    {
        if (Directory.Exists(folderPath))
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = folderPath,
                UseShellExecute = true
            });
        }
    }
}
