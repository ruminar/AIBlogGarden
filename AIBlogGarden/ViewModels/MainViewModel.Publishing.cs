using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Input;
using AIBlogGarden.Infrastructure;
using AIBlogGarden.Models;
using AIBlogGarden.Services;
using Microsoft.Web.WebView2.Wpf;

namespace AIBlogGarden.ViewModels;

public sealed partial class MainViewModel
{
    public SchedulerInstanceLock InstanceLock { get; private set; } = null!;
    public PublishExecutionCoordinator PublishCoordinator { get; private set; } = null!;
    public DuplicateCheckService DuplicateChecker { get; private set; } = null!;
    public INoteBrowserAutomation NoteBrowserAutomation { get; private set; } = null!;
    public NoteAutoPublishService AutoPublishService { get; private set; } = null!;
    public PublishSchedulerService SchedulerService { get; private set; } = null!;

    private bool _suppressScheduleEditInvalidation;

    // Collections for Schedule & Published History
    public ObservableCollection<ScheduledPublishJob> ScheduleJobs { get; } = [];
    public ObservableCollection<ArticlePublishLock> ActivePublishLocks { get; } = [];
    public ObservableCollection<PublishedArticleRecord> AllPublishedRecords { get; } = [];
    public ObservableCollection<PublishedArticleRecord> FilteredPublishedRecords { get; } = [];
    public ObservableCollection<string> SelectedScheduleJobLogs { get; } = [];

    // Unified tag chip collections & draft-article selector for "5. 予約・投稿管理"
    public ObservableCollection<string> CurrentArticleTagItems { get; } = [];
    public ObservableCollection<BlogArticle> DraftReadyArticles { get; } = [];
    public ObservableCollection<string> ScheduleDraftTagItems { get; } = [];

    private string _newTagInputText = string.Empty;
    public string NewTagInputText
    {
        get => _newTagInputText;
        set => SetProperty(ref _newTagInputText, value);
    }

    private BlogArticle? _selectedDraftForSchedule;
    public BlogArticle? SelectedDraftForSchedule
    {
        get => _selectedDraftForSchedule;
        set
        {
            if (SetProperty(ref _selectedDraftForSchedule, value))
            {
                SyncScheduleDraftTagChips();
                OnPropertyChanged(nameof(HasSelectedDraftForSchedule));
                RelayCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasDraftReadyArticles => DraftReadyArticles.Count > 0;
    public bool HasSelectedDraftForSchedule => SelectedDraftForSchedule is not null;

    private string _scheduleNewTagInputText = string.Empty;
    public string ScheduleNewTagInputText
    {
        get => _scheduleNewTagInputText;
        set => SetProperty(ref _scheduleNewTagInputText, value);
    }

    // Settings preset lists
    public IReadOnlyList<PublishTargetMode> PublishTargetModes { get; } = Enum.GetValues<PublishTargetMode>();
    public IReadOnlyList<TagSelectionMode> TagSelectionModes { get; } = Enum.GetValues<TagSelectionMode>();
    public IReadOnlyList<MissedSchedulePolicy> MissedSchedulePolicies { get; } = Enum.GetValues<MissedSchedulePolicy>();
    public IReadOnlyList<DuplicateCheckMode> DuplicateCheckModes { get; } = Enum.GetValues<DuplicateCheckMode>();
    public IReadOnlyList<DuplicateCheckSensitivity> DuplicateCheckSensitivities { get; } = Enum.GetValues<DuplicateCheckSensitivity>();

    // Auto-publish / Schedule form state (on NotePublishView)
    private PublishTargetMode _autoPublishTargetMode = PublishTargetMode.Draft;
    public PublishTargetMode AutoPublishTargetMode
    {
        get => _autoPublishTargetMode;
        set => SetProperty(ref _autoPublishTargetMode, value);
    }

    private TagSelectionMode _autoPublishTagMode = TagSelectionMode.UserSpecified;
    public TagSelectionMode AutoPublishTagMode
    {
        get => _autoPublishTagMode;
        set => SetProperty(ref _autoPublishTagMode, value);
    }

    private DateTime _scheduleDate = DateTime.Today;
    public DateTime ScheduleDate
    {
        get => _scheduleDate;
        set => SetProperty(ref _scheduleDate, value);
    }

    private string _scheduleTimeText = DateTime.Now.AddHours(1).ToString("HH:00");
    public string ScheduleTimeText
    {
        get => _scheduleTimeText;
        set => SetProperty(ref _scheduleTimeText, value);
    }

    private string _autoPublishDraftTagNotice = string.Empty;
    public string AutoPublishDraftTagNotice
    {
        get => _autoPublishDraftTagNotice;
        set
        {
            if (SetProperty(ref _autoPublishDraftTagNotice, value))
            {
                OnPropertyChanged(nameof(HasAutoPublishDraftTagNotice));
            }
        }
    }

    public bool HasAutoPublishDraftTagNotice => !string.IsNullOrWhiteSpace(AutoPublishDraftTagNotice);

    public AppThemeMode SelectedThemeMode
    {
        get => Settings.ThemeMode;
        set
        {
            if (Settings.ThemeMode != value)
            {
                Settings.ThemeMode = value;
                OnPropertyChanged();
                ThemeManager.ApplyTheme(value);
                if (!IsReadOnlyProbe)
                {
                    Repository.SaveSettings(Settings);
                }
                if (ActiveSection == AppSection.Preview && SelectedArticle is not null)
                {
                    RefreshPreview();
                }
                StatusMessage = value switch
                {
                    AppThemeMode.Dark => "外観テーマを「ダーク」に切り替えました。",
                    AppThemeMode.Light => "外観テーマを「ライト」に切り替えました。",
                    _ => "外観テーマを「システム（Windows設定に連動）」に切り替えました。"
                };
            }
        }
    }

    public NoteViewNavigationTarget ResolveCurrentArticleNoteTarget() =>
        ResolveNoteViewTarget(SelectedArticle, SchedulerService.GetAllJobs(), AllPublishedRecords, Settings);

    /// <summary>
    /// Resolves the exact URL that "4. note投稿支援" should display for an article:
    /// 1. Published article page if published
    /// 2. Saved draft edit page if draft-saved / reflected
    /// 3. Explicit new-article URL (/new) if unpublished
    /// </summary>
    public static NoteViewNavigationTarget ResolveNoteViewTarget(
        BlogArticle? article,
        IReadOnlyList<ScheduledPublishJob> jobs,
        IReadOnlyList<PublishedArticleRecord> publishedRecords,
        AppSettings settings)
    {
        var newUrl = string.IsNullOrWhiteSpace(settings.NoteNewArticleUrl)
            ? "https://note.com/notes/new"
            : settings.NoteNewArticleUrl.Trim();

        if (article is null)
        {
            return new NoteViewNavigationTarget(newUrl, IsNewEditorFallback: true, ArticleId: null, TargetKind: NoteViewTargetKind.NewEditor);
        }

        // 1. Published URL (explicitly published article or recorded in published ledger)
        if (IsValidHttpUrl(article.PublishedNoteUrl) &&
            (article.Status == ArticleStatus.PublishedToNote || IsPublishedNoteArticleUrl(article.PublishedNoteUrl!)))
        {
            return new NoteViewNavigationTarget(article.PublishedNoteUrl!.Trim(), IsNewEditorFallback: false, ArticleId: article.Id, TargetKind: NoteViewTargetKind.PublishedPage);
        }

        var ledgerRec = publishedRecords.FirstOrDefault(r =>
            string.Equals(r.SourceArticleId, article.Id, StringComparison.OrdinalIgnoreCase) &&
            IsValidHttpUrl(r.ArticleUrl));
        if (ledgerRec is not null)
        {
            return new NoteViewNavigationTarget(ledgerRec.ArticleUrl.Trim(), IsNewEditorFallback: false, ArticleId: article.Id, TargetKind: NoteViewTargetKind.PublishedPage);
        }

        var jobPublishedUrl = jobs
            .Where(j => string.Equals(j.ArticleId, article.Id, StringComparison.OrdinalIgnoreCase) && IsValidHttpUrl(j.PublishedNoteUrl))
            .OrderByDescending(j => j.CompletedAt ?? j.UpdatedAt)
            .Select(j => j.PublishedNoteUrl!.Trim())
            .FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(jobPublishedUrl))
        {
            return new NoteViewNavigationTarget(jobPublishedUrl, IsNewEditorFallback: false, ArticleId: article.Id, TargetKind: NoteViewTargetKind.PublishedPage);
        }

        // 2. Draft edit URL (draft saved or reflected to editor, or recorded on schedule job)
        if (IsValidHttpUrl(article.PublishedNoteUrl) &&
            (IsNoteDraftEditUrl(article.PublishedNoteUrl!) || article.Status is ArticleStatus.DraftSavedToNote or ArticleStatus.ReflectedToBlog))
        {
            return new NoteViewNavigationTarget(article.PublishedNoteUrl!.Trim(), IsNewEditorFallback: false, ArticleId: article.Id, TargetKind: NoteViewTargetKind.DraftPage);
        }

        var jobDraftUrl = jobs
            .Where(j => string.Equals(j.ArticleId, article.Id, StringComparison.OrdinalIgnoreCase) && IsValidHttpUrl(j.NoteDraftUrl))
            .OrderByDescending(j => j.UpdatedAt)
            .Select(j => j.NoteDraftUrl!.Trim())
            .FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(jobDraftUrl))
        {
            return new NoteViewNavigationTarget(jobDraftUrl, IsNewEditorFallback: false, ArticleId: article.Id, TargetKind: NoteViewTargetKind.DraftPage);
        }

        // 3. Unpublished -> explicitly navigate to /new
        return new NoteViewNavigationTarget(newUrl, IsNewEditorFallback: true, ArticleId: article.Id, TargetKind: NoteViewTargetKind.NewEditor);
    }

    /// <summary>
    /// Decides whether the embedded NotePublishView WebView2 should navigate to the resolved target.
    /// Ensures:
    /// - Published / draft-saved articles always navigate to their exact page when browser shows something else.
    /// - Unpublished articles explicitly return to /new whenever the browser is NOT currently on a note editor
    ///   (e.g., after clicking X/Close on note's editor and landing on /notes) OR when switching articles.
    /// </summary>
    public static bool ShouldNavigateNoteBrowser(
        NoteViewNavigationTarget target,
        string? currentBrowserUrl,
        string? lastSyncedArticleId)
    {
        if (string.IsNullOrWhiteSpace(target.Url))
        {
            return false;
        }

        var normalizedCurrent = NormalizeUrlForComparison(currentBrowserUrl);
        var normalizedTarget = NormalizeUrlForComparison(target.Url);

        if (!target.IsNewEditorFallback)
        {
            return !string.Equals(normalizedCurrent, normalizedTarget, StringComparison.OrdinalIgnoreCase);
        }

        // Target is /new (unpublished article):
        if (string.IsNullOrWhiteSpace(normalizedCurrent))
        {
            return true;
        }

        // Switched from another article -> open a fresh /new editor
        if (!string.Equals(lastSyncedArticleId, target.ArticleId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Same unpublished article: if user closed editor with X (now on note.com/notes or another non-editor page),
        // explicitly navigate back to /new so they don't need to restart the app!
        return !IsNoteEditorPageUrl(normalizedCurrent);
    }

    private static bool IsValidHttpUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url) &&
        Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static bool IsPublishedNoteArticleUrl(string url) =>
        url.Contains("/n/n", StringComparison.OrdinalIgnoreCase) &&
        !url.Contains("/edit", StringComparison.OrdinalIgnoreCase);

    private static bool IsNoteDraftEditUrl(string url) =>
        url.Contains("/notes/", StringComparison.OrdinalIgnoreCase) &&
        url.Contains("/edit", StringComparison.OrdinalIgnoreCase);

    private static bool IsNoteEditorPageUrl(string url) =>
        IsNoteDraftEditUrl(url) ||
        url.EndsWith("/notes/new", StringComparison.OrdinalIgnoreCase) ||
        url.EndsWith("editor.note.com/new", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Detects when navigating to a previously saved draft edit URL redirects to note.com's
    /// articles list (/notes) or home page because the draft was deleted on note.com.
    /// </summary>
    public static bool IsDeletedDraftRedirectUrl(string? expectedDraftUrl, string? actualUrl)
    {
        if (string.IsNullOrWhiteSpace(expectedDraftUrl) || string.IsNullOrWhiteSpace(actualUrl))
        {
            return false;
        }

        if (!IsNoteDraftEditUrl(expectedDraftUrl))
        {
            return false;
        }

        var normalizedActual = NormalizeUrlForComparison(actualUrl);
        if (IsNoteEditorPageUrl(normalizedActual) ||
            normalizedActual.Contains("/login", StringComparison.OrdinalIgnoreCase) ||
            normalizedActual.Contains("/publish", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!Uri.TryCreate(normalizedActual, UriKind.Absolute, out var uri))
        {
            return false;
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        return string.Equals(uri.Host, "note.com", StringComparison.OrdinalIgnoreCase) &&
               (string.Equals(path, "/notes", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrEmpty(path) ||
                string.Equals(path, "/404", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Clears stale draft URL metadata when note.com reports that a saved draft was deleted.
    /// </summary>
    public bool HandleDeletedNoteDraftDetected(string articleId, string deletedDraftUrl)
    {
        var article = AllArticles.FirstOrDefault(a => string.Equals(a.Id, articleId, StringComparison.OrdinalIgnoreCase));
        if (article is null || article.Status == ArticleStatus.PublishedToNote)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(article.PublishedNoteUrl) || !IsNoteDraftEditUrl(article.PublishedNoteUrl))
        {
            return false;
        }

        _suppressScheduleEditInvalidation = true;
        try
        {
            article.PublishedNoteUrl = null;
            if (article.Status is ArticleStatus.DraftSavedToNote or ArticleStatus.ReflectedToBlog)
            {
                article.Status = DeterminePreNoteArticleStatus(article);
            }
            var series = SeriesList.FirstOrDefault(s => s.Id == article.SeriesId);
            Repository.SaveArticle(article, series, Settings.AutoExportMarkdownOnSave);
            RefreshDraftReadyArticles();
        }
        finally
        {
            _suppressScheduleEditInvalidation = false;
        }

        NoteReflectionLogs.Add($"[{DateTime.Now:HH:mm:ss}] ⚠ note側で下書き（{deletedDraftUrl}）が削除されていたため、ステータスを「{article.StatusDisplayName}」に戻し、新規記事画面（/new）へ切り替えました。");
        StatusMessage = $"note側で下書きが削除されていたため、ステータスを「{article.StatusDisplayName}」に戻して新規記事画面へ切り替えました。";
        return true;
    }

    private static ArticleStatus DeterminePreNoteArticleStatus(BlogArticle article)
    {
        if (string.IsNullOrWhiteSpace(article.BodyMarkdown))
        {
            return ArticleStatus.Draft;
        }
        if (article.Illustrations.Any(i => string.IsNullOrWhiteSpace(i.SelectedImageRelativePath)))
        {
            return ArticleStatus.Illustrating;
        }
        return ArticleStatus.ReadyToPublish;
    }

    private static string NormalizeUrlForComparison(string? url) =>
        (url ?? string.Empty).Trim().TrimEnd('/');

    // Alert banner (Missed / InvalidatedByEdit / OnHoldAccountMismatch / UncertainResult / Multi-instance)
    private string _schedulerAlertBannerText = string.Empty;
    public string SchedulerAlertBannerText
    {
        get => _schedulerAlertBannerText;
        set
        {
            if (SetProperty(ref _schedulerAlertBannerText, value))
            {
                OnPropertyChanged(nameof(HasSchedulerAlertBanner));
            }
        }
    }

    public bool HasSchedulerAlertBanner => !string.IsNullOrWhiteSpace(SchedulerAlertBannerText);

    public bool IsAutoPublishOrScheduleRunning =>
        SchedulerService?.IsRunningJob == true ||
        PublishCoordinator?.GetAllLocks().Any(l => l.State == PublishLockState.InFlight) == true;

    // Selected Schedule Job & Edit fields
    private ScheduledPublishJob? _selectedScheduleJob;
    public ScheduledPublishJob? SelectedScheduleJob
    {
        get => _selectedScheduleJob;
        set
        {
            if (SetProperty(ref _selectedScheduleJob, value))
            {
                LoadSelectedScheduleJobIntoForm();
                OnPropertyChanged(nameof(HasSelectedScheduleJob));
                OnPropertyChanged(nameof(IsSelectedJobUncertain));
                OnPropertyChanged(nameof(CanEditSelectedJob));
                OnPropertyChanged(nameof(CanRunSelectedJobNow));
                RelayCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasSelectedScheduleJob => SelectedScheduleJob is not null;
    public bool IsSelectedJobUncertain => SelectedScheduleJob?.Status == ScheduledJobStatus.UncertainResult;
    public bool CanEditSelectedJob => SelectedScheduleJob is not null &&
        SelectedScheduleJob.Status is not (ScheduledJobStatus.Running or ScheduledJobStatus.UncertainResult or ScheduledJobStatus.Succeeded);
    public bool CanRunSelectedJobNow => SelectedScheduleJob is not null &&
        SelectedScheduleJob.Status is ScheduledJobStatus.Pending or ScheduledJobStatus.Missed or ScheduledJobStatus.Failed or ScheduledJobStatus.OnHoldAccountMismatch;

    private DateTime _editJobDate = DateTime.Today;
    public DateTime EditJobDate
    {
        get => _editJobDate;
        set => SetProperty(ref _editJobDate, value);
    }

    private string _editJobTimeText = "19:00";
    public string EditJobTimeText
    {
        get => _editJobTimeText;
        set => SetProperty(ref _editJobTimeText, value);
    }

    private PublishTargetMode _editJobPublishMode = PublishTargetMode.Draft;
    public PublishTargetMode EditJobPublishMode
    {
        get => _editJobPublishMode;
        set => SetProperty(ref _editJobPublishMode, value);
    }

    private TagSelectionMode _editJobTagMode = TagSelectionMode.UserSpecified;
    public TagSelectionMode EditJobTagMode
    {
        get => _editJobTagMode;
        set => SetProperty(ref _editJobTagMode, value);
    }

    private string _editJobTagsText = string.Empty;
    public string EditJobTagsText
    {
        get => _editJobTagsText;
        set => SetProperty(ref _editJobTagsText, value);
    }

    private string _uncertainConfirmUrlText = string.Empty;
    public string UncertainConfirmUrlText
    {
        get => _uncertainConfirmUrlText;
        set => SetProperty(ref _uncertainConfirmUrlText, value);
    }

    // Immediate/article-level Uncertain Lock selection
    private ArticlePublishLock? _selectedPublishLock;
    public ArticlePublishLock? SelectedPublishLock
    {
        get => _selectedPublishLock;
        set
        {
            if (SetProperty(ref _selectedPublishLock, value))
            {
                OnPropertyChanged(nameof(HasSelectedPublishLock));
                if (value is not null && string.IsNullOrWhiteSpace(UncertainConfirmUrlText))
                {
                    UncertainConfirmUrlText = value.NoteDraftUrl ?? string.Empty;
                }
                RelayCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasSelectedPublishLock => SelectedPublishLock is not null;

    // Published Article Ledger state
    private string _publishedSearchQuery = string.Empty;
    public string PublishedSearchQuery
    {
        get => _publishedSearchQuery;
        set
        {
            if (SetProperty(ref _publishedSearchQuery, value))
            {
                ApplyPublishedRecordFilter();
            }
        }
    }

    private PublishedArticleRecord? _selectedPublishedRecord;
    public PublishedArticleRecord? SelectedPublishedRecord
    {
        get => _selectedPublishedRecord;
        set
        {
            if (SetProperty(ref _selectedPublishedRecord, value))
            {
                LoadSelectedPublishedRecordIntoEditor();
                OnPropertyChanged(nameof(HasSelectedPublishedRecord));
                RelayCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasSelectedPublishedRecord => SelectedPublishedRecord is not null;

    private string _pubEditTitle = string.Empty;
    public string PubEditTitle { get => _pubEditTitle; set => SetProperty(ref _pubEditTitle, value); }

    private string _pubEditSummary = string.Empty;
    public string PubEditSummary { get => _pubEditSummary; set => SetProperty(ref _pubEditSummary, value); }

    private string _pubEditTagsText = string.Empty;
    public string PubEditTagsText { get => _pubEditTagsText; set => SetProperty(ref _pubEditTagsText, value); }

    private string _pubEditUrl = string.Empty;
    public string PubEditUrl { get => _pubEditUrl; set => SetProperty(ref _pubEditUrl, value); }

    private string _pubEditPublishedAtText = string.Empty;
    public string PubEditPublishedAtText { get => _pubEditPublishedAtText; set => SetProperty(ref _pubEditPublishedAtText, value); }

    // Commands
    public ICommand RunImmediateAutoPublishCommand { get; private set; } = null!;
    public ICommand ScheduleCurrentArticleCommand { get; private set; } = null!;
    public ICommand RecordCurrentArticleAsPublishedCommand { get; private set; } = null!;
    public ICommand RescheduleSelectedJobCommand { get; private set; } = null!;
    public ICommand CancelSelectedScheduleJobCommand { get; private set; } = null!;
    public ICommand RunSelectedScheduleJobNowCommand { get; private set; } = null!;
    public ICommand DeleteSelectedScheduleJobCommand { get; private set; } = null!;
    public ICommand ResolveUncertainJobPublishedCommand { get; private set; } = null!;
    public ICommand UnlockUncertainJobNotPublishedCommand { get; private set; } = null!;
    public ICommand ResolveSelectedLockPublishedCommand { get; private set; } = null!;
    public ICommand UnlockSelectedLockNotPublishedCommand { get; private set; } = null!;
    public ICommand OpenSelectedJobUrlCommand { get; private set; } = null!;
    public ICommand AddPublishedRecordCommand { get; private set; } = null!;
    public ICommand SavePublishedRecordCommand { get; private set; } = null!;
    public ICommand DeletePublishedRecordCommand { get; private set; } = null!;
    public ICommand OpenPublishedRecordUrlCommand { get; private set; } = null!;

    // Unified Tag Chip & Support Commands
    public ICommand AddArticleTagCommand { get; private set; } = null!;
    public ICommand RemoveArticleTagCommand { get; private set; } = null!;
    public ICommand SuggestArticleTagsWithAiCommand { get; private set; } = null!;
    public ICommand RunDuplicateCheckCommand { get; private set; } = null!;
    public ICommand AddScheduleDraftTagCommand { get; private set; } = null!;
    public ICommand RemoveScheduleDraftTagCommand { get; private set; } = null!;
    public ICommand SuggestScheduleDraftTagsWithAiCommand { get; private set; } = null!;
    public ICommand ScheduleSelectedDraftForPublishCommand { get; private set; } = null!;
    public ICommand SuggestEditJobTagsWithAiCommand { get; private set; } = null!;

    private void InitializePublishingAutomation(
        Func<WebView2?>? autoPublishWebViewProvider,
        INoteBrowserAutomation? browserAutomationOverride)
    {
        InstanceLock = SchedulerInstanceLock.TryAcquire(Paths, readOnlyProbe: IsReadOnlyProbe);
        PublishCoordinator = new PublishExecutionCoordinator(Repository, readOnlyProbe: IsReadOnlyProbe);
        DuplicateChecker = new DuplicateCheckService(TextAiService);
        NoteBrowserAutomation = browserAutomationOverride
            ?? new WebView2NoteBrowserAutomation(Paths, autoPublishWebViewProvider);
        AutoPublishService = new NoteAutoPublishService(MarkdownService, Repository, PublishCoordinator, NoteBrowserAutomation);
        SchedulerService = new PublishSchedulerService(
            Repository,
            PublishCoordinator,
            AutoPublishService,
            articleId => AllArticles.FirstOrDefault(a => string.Equals(a.Id, articleId, StringComparison.OrdinalIgnoreCase)),
            () => Settings,
            canExecuteScheduled: InstanceLock.IsAcquired,
            readOnlyProbe: IsReadOnlyProbe);

        AutoPublishTargetMode = Settings.DefaultAutoPublishMode;
        AutoPublishTagMode = Settings.DefaultAutoTagMode;

        PublishCoordinator.LocksChanged += (_, _) => RunOnUi(RefreshScheduleAndHistoryCollections);
        SchedulerService.JobsChanged += (_, _) => RunOnUi(RefreshScheduleAndHistoryCollections);
        SchedulerService.JobInvalidatedByEdit += (_, e) => RunOnUi(() =>
        {
            RefreshScheduleAndHistoryCollections();
            StatusMessage = e.Message;
            MessageBox.Show(e.Message, "投稿予約の自動解除", MessageBoxButton.OK, MessageBoxImage.Warning);
        });
        SchedulerService.JobExecuted += (_, e) => RunOnUi(() =>
        {
            var art = AllArticles.FirstOrDefault(a => string.Equals(a.Id, e.Job.ArticleId, StringComparison.OrdinalIgnoreCase));
            if (art is not null && e.Result.Success)
            {
                _suppressScheduleEditInvalidation = true;
                try
                {
                    art.Status = e.Result.TargetMode == PublishTargetMode.Publish
                        ? ArticleStatus.PublishedToNote
                        : ArticleStatus.DraftSavedToNote;
                    if (!string.IsNullOrWhiteSpace(e.Result.PublishedNoteUrl ?? e.Result.NoteDraftUrl))
                    {
                        art.PublishedNoteUrl = e.Result.PublishedNoteUrl ?? e.Result.NoteDraftUrl;
                    }
                    var series = SeriesList.FirstOrDefault(s => s.Id == art.SeriesId);
                    Repository.SaveArticle(art, series, Settings.AutoExportMarkdownOnSave);
                    OnPropertyChanged(nameof(FilteredArticles));
                }
                finally
                {
                    _suppressScheduleEditInvalidation = false;
                }
            }

            if (e.PublishedRecord is not null)
            {
                AddOrUpdatePublishedRecordInternal(e.PublishedRecord);
            }

            RefreshScheduleAndHistoryCollections();
            StatusMessage = $"[タイマー投稿] {e.Job.ArticleTitleSnapshot}: {e.Result.Summary}";
        });
        SchedulerService.SchedulerNotice += (_, msg) => RunOnUi(() =>
        {
            RefreshScheduleAndHistoryCollections();
            StatusMessage = msg;
        });
        ThemeManager.ThemeChanged += OnThemeChanged;

        RunImmediateAutoPublishCommand = new AsyncRelayCommand(RunImmediateAutoPublishAsync, () => !IsBusy && SelectedArticle is not null, HandleError);
        ScheduleCurrentArticleCommand = new AsyncRelayCommand(ScheduleCurrentArticleAsync, () => !IsBusy && SelectedArticle is not null, HandleError);
        RecordCurrentArticleAsPublishedCommand = new RelayCommand(RecordCurrentArticleAsPublished, () => SelectedArticle is not null);

        RescheduleSelectedJobCommand = new AsyncRelayCommand(RescheduleSelectedJobAsync, () => !IsBusy && CanEditSelectedJob, HandleError);
        CancelSelectedScheduleJobCommand = new RelayCommand(CancelSelectedScheduleJob, () => CanEditSelectedJob);
        RunSelectedScheduleJobNowCommand = new AsyncRelayCommand(RunSelectedScheduleJobNowAsync, () => !IsBusy && CanRunSelectedJobNow, HandleError);
        DeleteSelectedScheduleJobCommand = new RelayCommand(DeleteSelectedScheduleJob, () => SelectedScheduleJob is not null && SelectedScheduleJob.Status is not (ScheduledJobStatus.Running or ScheduledJobStatus.UncertainResult));
        ResolveUncertainJobPublishedCommand = new RelayCommand(ResolveUncertainJobAsPublished, () => IsSelectedJobUncertain);
        UnlockUncertainJobNotPublishedCommand = new RelayCommand(UnlockUncertainJobAsNotPublished, () => IsSelectedJobUncertain);
        ResolveSelectedLockPublishedCommand = new RelayCommand(ResolveSelectedLockAsPublished, () => SelectedPublishLock?.State == PublishLockState.UncertainResult);
        UnlockSelectedLockNotPublishedCommand = new RelayCommand(UnlockSelectedLockAsNotPublished, () => SelectedPublishLock?.State == PublishLockState.UncertainResult);
        OpenSelectedJobUrlCommand = new RelayCommand(OpenSelectedJobUrl, () => !string.IsNullOrWhiteSpace(SelectedScheduleJob?.PublishedNoteUrl ?? SelectedScheduleJob?.NoteDraftUrl));

        AddPublishedRecordCommand = new RelayCommand(AddNewPublishedRecord);
        SavePublishedRecordCommand = new RelayCommand(SaveSelectedPublishedRecord, () => SelectedPublishedRecord is not null);
        DeletePublishedRecordCommand = new RelayCommand(DeleteSelectedPublishedRecord, () => SelectedPublishedRecord is not null);
        OpenPublishedRecordUrlCommand = new RelayCommand(OpenSelectedPublishedRecordUrl, () => !string.IsNullOrWhiteSpace(SelectedPublishedRecord?.ArticleUrl));

        AddArticleTagCommand = new RelayCommand(AddArticleTagsFromInput, () => SelectedArticle is not null);
        RemoveArticleTagCommand = new RelayCommand(p => RemoveArticleTag(p as string), p => SelectedArticle is not null && p is string);
        SuggestArticleTagsWithAiCommand = new AsyncRelayCommand(SuggestCurrentArticleTagsWithAiAsync, () => !IsBusy && SelectedArticle is not null, HandleError);
        RunDuplicateCheckCommand = new AsyncRelayCommand(RunOnDemandDuplicateCheckAsync, () => !IsBusy && SelectedArticle is not null, HandleError);

        AddScheduleDraftTagCommand = new RelayCommand(AddScheduleDraftTagsFromInput, () => SelectedDraftForSchedule is not null);
        RemoveScheduleDraftTagCommand = new RelayCommand(p => RemoveScheduleDraftTag(p as string), p => SelectedDraftForSchedule is not null && p is string);
        SuggestScheduleDraftTagsWithAiCommand = new AsyncRelayCommand(SuggestScheduleDraftTagsWithAiAsync, () => !IsBusy && SelectedDraftForSchedule is not null, HandleError);
        ScheduleSelectedDraftForPublishCommand = new AsyncRelayCommand(ScheduleSelectedDraftForPublishAsync, () => !IsBusy && SelectedDraftForSchedule is not null, HandleError);
        SuggestEditJobTagsWithAiCommand = new AsyncRelayCommand(SuggestEditJobTagsWithAiAsync, () => !IsBusy && CanEditSelectedJob, HandleError);
    }

    private void LoadPublishingAutomationData()
    {
        AllPublishedRecords.Clear();
        foreach (var rec in Repository.LoadPublishedRecords(readOnly: IsReadOnlyProbe))
        {
            AllPublishedRecords.Add(rec);
        }
        ApplyPublishedRecordFilter();
        SelectedPublishedRecord = FilteredPublishedRecords.FirstOrDefault();
        RefreshScheduleAndHistoryCollections();
    }

    public void StartPublishingAutomation()
    {
        if (IsReadOnlyProbe)
        {
            return;
        }

        if (!InstanceLock.IsAcquired)
        {
            UpdateSchedulerAlertBanner();
            if (!string.IsNullOrWhiteSpace(InstanceLock.ConflictMessage))
            {
                MessageBox.Show(InstanceLock.ConflictMessage, "多重起動の検出", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return;
        }

        SchedulerService.InitializeOnStartup();
        RefreshScheduleAndHistoryCollections();
        SchedulerService.Start();
    }

    public async Task StopPublishingAutomationAsync()
    {
        if (SchedulerService is not null)
        {
            await SchedulerService.StopAsync();
        }
    }

    public void DisposePublishingAutomation()
    {
        ThemeManager.ThemeChanged -= OnThemeChanged;
        SchedulerService?.Dispose();
        PublishCoordinator?.Dispose();
        if (NoteBrowserAutomation is IDisposable disposableBrowser)
        {
            disposableBrowser.Dispose();
        }
        InstanceLock?.Dispose();
    }

    private void OnThemeChanged(object? sender, bool isDark)
    {
        RunOnUi(() =>
        {
            if (ActiveSection == AppSection.Preview && SelectedArticle is not null)
            {
                RefreshPreview();
            }
        });
    }

    private void NotifySchedulerOfCurrentArticleEdit(BlogArticle article)
    {
        if (_suppressScheduleEditInvalidation || IsReadOnlyProbe || SchedulerService is null)
        {
            return;
        }

        SchedulerService.NotifyArticleModified(article);
    }

    private void RefreshScheduleAndHistoryCollections()
    {
        var previousJobId = SelectedScheduleJob?.JobId;
        ScheduleJobs.Clear();
        foreach (var job in SchedulerService.GetAllJobs())
        {
            ScheduleJobs.Add(job);
        }

        SelectedScheduleJob = !string.IsNullOrWhiteSpace(previousJobId)
            ? ScheduleJobs.FirstOrDefault(j => string.Equals(j.JobId, previousJobId, StringComparison.OrdinalIgnoreCase)) ?? ScheduleJobs.FirstOrDefault()
            : ScheduleJobs.FirstOrDefault();

        var previousLockArticleId = SelectedPublishLock?.ArticleId;
        ActivePublishLocks.Clear();
        foreach (var lk in PublishCoordinator.GetAllLocks())
        {
            ActivePublishLocks.Add(lk);
        }
        SelectedPublishLock = !string.IsNullOrWhiteSpace(previousLockArticleId)
            ? ActivePublishLocks.FirstOrDefault(l => string.Equals(l.ArticleId, previousLockArticleId, StringComparison.OrdinalIgnoreCase)) ?? ActivePublishLocks.FirstOrDefault()
            : ActivePublishLocks.FirstOrDefault();

        UpdateSchedulerAlertBanner();
        RefreshDraftReadyArticles();
        RelayCommand.RaiseCanExecuteChanged();
    }

    // -------------------------------------------------------------------------
    // Unified Tag Chip UI & AI Tag Suggestion + Draft-to-Publish Scheduling
    // -------------------------------------------------------------------------
    private void SyncCurrentArticleTagChips()
    {
        CurrentArticleTagItems.Clear();
        if (SelectedArticle is null) return;
        foreach (var tag in PublishedArticleRecord.NormalizeTags(SelectedArticle.Tags, 10))
        {
            CurrentArticleTagItems.Add(tag);
        }
        if (SelectedDraftForSchedule?.Id == SelectedArticle.Id)
        {
            SyncScheduleDraftTagChips();
        }
    }

    private void SyncScheduleDraftTagChips()
    {
        ScheduleDraftTagItems.Clear();
        if (SelectedDraftForSchedule is null) return;
        foreach (var tag in PublishedArticleRecord.NormalizeTags(SelectedDraftForSchedule.Tags, 10))
        {
            ScheduleDraftTagItems.Add(tag);
        }
    }

    public void RefreshDraftReadyArticles()
    {
        var prevId = SelectedDraftForSchedule?.Id ?? SelectedArticle?.Id;
        DraftReadyArticles.Clear();

        foreach (var art in AllArticles
            .Where(a => a.Status != ArticleStatus.PublishedToNote &&
                        IsValidHttpUrl(a.PublishedNoteUrl) &&
                        IsNoteDraftEditUrl(a.PublishedNoteUrl!))
            .OrderByDescending(a => a.UpdatedAt))
        {
            DraftReadyArticles.Add(art);
        }

        OnPropertyChanged(nameof(HasDraftReadyArticles));
        SelectedDraftForSchedule = !string.IsNullOrWhiteSpace(prevId)
            ? DraftReadyArticles.FirstOrDefault(a => string.Equals(a.Id, prevId, StringComparison.OrdinalIgnoreCase)) ?? DraftReadyArticles.FirstOrDefault()
            : DraftReadyArticles.FirstOrDefault();
    }

    private void AddTagsToArticle(BlogArticle article, string rawInput)
    {
        var toAdd = PublishedArticleRecord.NormalizeTags(rawInput, 10);
        if (toAdd.Count == 0) return;

        var merged = PublishedArticleRecord.NormalizeTags(article.Tags.Concat(toAdd), 10);
        ApplyArticleTags(article, merged);
    }

    private void RemoveTagFromArticle(BlogArticle article, string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return;
        var next = article.Tags
            .Where(t => !string.Equals(t.Trim().TrimStart('#'), tag.Trim().TrimStart('#'), StringComparison.OrdinalIgnoreCase))
            .ToList();
        ApplyArticleTags(article, next);
    }

    private void ApplyArticleTags(BlogArticle article, List<string> tags)
    {
        _suppressScheduleEditInvalidation = true;
        try
        {
            article.Tags = PublishedArticleRecord.NormalizeTags(tags, 10);
            if (SelectedArticle?.Id == article.Id)
            {
                _articleTagsText = article.TagsText;
                OnPropertyChanged(nameof(ArticleTagsText));
                SyncCurrentArticleTagChips();
            }
            if (SelectedDraftForSchedule?.Id == article.Id)
            {
                SyncScheduleDraftTagChips();
            }
            var series = SeriesList.FirstOrDefault(s => s.Id == article.SeriesId);
            Repository.SaveArticle(article, series, Settings.AutoExportMarkdownOnSave);
        }
        finally
        {
            _suppressScheduleEditInvalidation = false;
        }
    }

    private void AddArticleTagsFromInput()
    {
        if (SelectedArticle is null || string.IsNullOrWhiteSpace(NewTagInputText)) return;
        AddTagsToArticle(SelectedArticle, NewTagInputText);
        NewTagInputText = string.Empty;
        StatusMessage = "タグを追加しました。";
    }

    private void RemoveArticleTag(string? tag)
    {
        if (SelectedArticle is null || string.IsNullOrWhiteSpace(tag)) return;
        RemoveTagFromArticle(SelectedArticle, tag);
        StatusMessage = $"タグ「#{tag}」を削除しました。";
    }

    private async Task SuggestCurrentArticleTagsWithAiAsync()
    {
        if (SelectedArticle is null) return;
        await SuggestTagsForArticleAsync(SelectedArticle);
    }

    private void AddScheduleDraftTagsFromInput()
    {
        if (SelectedDraftForSchedule is null || string.IsNullOrWhiteSpace(ScheduleNewTagInputText)) return;
        AddTagsToArticle(SelectedDraftForSchedule, ScheduleNewTagInputText);
        ScheduleNewTagInputText = string.Empty;
        StatusMessage = "予約対象記事のタグを追加しました。";
    }

    private void RemoveScheduleDraftTag(string? tag)
    {
        if (SelectedDraftForSchedule is null || string.IsNullOrWhiteSpace(tag)) return;
        RemoveTagFromArticle(SelectedDraftForSchedule, tag);
        StatusMessage = $"タグ「#{tag}」を削除しました。";
    }

    private async Task SuggestScheduleDraftTagsWithAiAsync()
    {
        if (SelectedDraftForSchedule is null) return;
        await SuggestTagsForArticleAsync(SelectedDraftForSchedule);
    }

    private async Task SuggestTagsForArticleAsync(BlogArticle article)
    {
        var maxTags = Math.Clamp(Settings.MaxAutoTags, 1, 10);
        List<string>? suggested = null;

        await RunBusyAsync("AIで記事に合うタグ候補を提案しています...", async ct =>
        {
            var series = SeriesList.FirstOrDefault(s => s.Id == article.SeriesId);
            var res = await TextAiService.SuggestTagsAsync(article, series, maxTags, Settings, ct);
            suggested = PublishedArticleRecord.NormalizeTags(res.Tags, maxTags);
        });

        if (suggested is null) return;

        var existingSet = new HashSet<string>(article.Tags.Select(t => t.Trim().TrimStart('#')), StringComparer.OrdinalIgnoreCase);
        var newlyAdded = suggested.Where(t => !existingSet.Contains(t)).ToList();
        if (newlyAdded.Count == 0)
        {
            StatusMessage = "AIのタグ候補はすべて登録済みでした。";
            return;
        }

        var merged = PublishedArticleRecord.NormalizeTags(article.Tags.Concat(newlyAdded), 10);
        ApplyArticleTags(article, merged);
        StatusMessage = $"AI提案タグを追加しました: {string.Join(", ", newlyAdded.Select(t => "#" + t))}（不要なタグは × で削除できます）";
    }

    private async Task SuggestEditJobTagsWithAiAsync()
    {
        if (SelectedScheduleJob is null) return;
        var article = AllArticles.FirstOrDefault(a => string.Equals(a.Id, SelectedScheduleJob.ArticleId, StringComparison.OrdinalIgnoreCase));
        if (article is null) return;

        var maxTags = Math.Clamp(Settings.MaxAutoTags, 1, 10);
        List<string>? suggested = null;
        await RunBusyAsync("AIでタグ候補を提案しています...", async ct =>
        {
            var series = SeriesList.FirstOrDefault(s => s.Id == article.SeriesId);
            var res = await TextAiService.SuggestTagsAsync(article, series, maxTags, Settings, ct);
            suggested = PublishedArticleRecord.NormalizeTags(res.Tags, maxTags);
        });

        if (suggested is null) return;
        var current = PublishedArticleRecord.NormalizeTags(EditJobTagsText, 10);
        var merged = PublishedArticleRecord.NormalizeTags(current.Concat(suggested), 10);
        EditJobTagsText = string.Join(", ", merged);
        StatusMessage = "AI提案タグを候補欄へ追加しました。不要なタグを編集してから「変更して再予約」を押してください。";
    }

    private async Task RunOnDemandDuplicateCheckAsync()
    {
        if (SelectedArticle is null) return;
        SaveCurrentArticle(showStatus: false);
        var article = SelectedArticle;

        DuplicateCheckResult? dupResult = null;
        await RunBusyAsync("投稿済み記事・予約記事との類似性をチェックしています...", async ct =>
        {
            dupResult = await DuplicateChecker.CheckAsync(
                article,
                AllPublishedRecords.ToList(),
                SchedulerService.GetAllJobs(),
                Settings,
                ct);
        });

        if (dupResult is null) return;

        if (!dupResult.HasWarning)
        {
            var okMsg = string.IsNullOrWhiteSpace(dupResult.FallbackNotice)
                ? "投稿済み記事・予約済み記事に重複の可能性がある記事は見つかりませんでした。"
                : $"重複の可能性がある記事は見つかりませんでした。\n{dupResult.FallbackNotice}";
            NoteReflectionLogs.Add($"[{DateTime.Now:HH:mm:ss}] ✅ [類似記事チェック] 重複候補なし");
            StatusMessage = "類似記事チェック: 重複候補はありませんでした。";
            MessageBox.Show(okMsg, "類似記事チェック", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var sb = new StringBuilder();
        sb.AppendLine(dupResult.Summary);
        if (!string.IsNullOrWhiteSpace(dupResult.FallbackNotice))
        {
            sb.AppendLine(dupResult.FallbackNotice);
        }
        sb.AppendLine();
        foreach (var match in dupResult.Matches.Take(5))
        {
            sb.AppendLine($"■ [{match.SourceKindDisplayName} / 類似度: {match.LevelDisplayName}] {match.Title}");
            sb.AppendLine($"  {match.TimestampLabel}");
            if (!string.IsNullOrWhiteSpace(match.ArticleUrl))
            {
                sb.AppendLine($"  URL: {match.ArticleUrl}");
            }
            sb.AppendLine($"  理由: {match.Reason}");
            sb.AppendLine();
        }
        NoteReflectionLogs.Add($"[{DateTime.Now:HH:mm:ss}] ⚠ [類似記事チェック] 類似候補 {dupResult.Matches.Count}件を検出");
        StatusMessage = $"類似記事チェック: 類似候補 {dupResult.Matches.Count}件を検出しました。";
        MessageBox.Show(sb.ToString(), "類似記事チェック（警告）", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private async Task ScheduleSelectedDraftForPublishAsync()
    {
        var article = SelectedDraftForSchedule;
        if (article is null)
        {
            MessageBox.Show(
                "予約対象の下書き保存済み記事を選択してください。\n先に「4. note投稿支援」でエディタへ反映し、note側で「下書き保存」を行うと選択できるようになります。",
                "公開予約",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        if (!IsValidHttpUrl(article.PublishedNoteUrl) || !IsNoteDraftEditUrl(article.PublishedNoteUrl!))
        {
            MessageBox.Show(
                "この記事には有効な note 下書きURLが記録されていません。\n「4. note投稿支援」でエディタへ反映し、note側で「下書き保存」してから再度お試しください。",
                "公開予約",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        if (!TryParseScheduleDateTime(ScheduleDate, ScheduleTimeText, out var scheduledAt, out var parseErr))
        {
            MessageBox.Show(parseErr, "予定日時の入力確認", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        await ScheduleOrRescheduleInternalAsync(
            article,
            scheduledAt,
            PublishTargetMode.Publish,
            TagSelectionMode.UserSpecified,
            customTags: PublishedArticleRecord.NormalizeTags(article.Tags, 10),
            rescheduleJobId: null,
            noteDraftUrl: article.PublishedNoteUrl);
    }

    private void UpdateSchedulerAlertBanner()
    {
        var parts = new List<string>();
        if (!IsReadOnlyProbe && !InstanceLock.IsAcquired)
        {
            parts.Add("多重起動検知: このウィンドウではタイマー/自動投稿を無効化中");
        }

        var uncertainCount = PublishCoordinator.GetAllLocks().Count(l => l.State == PublishLockState.UncertainResult);
        if (uncertainCount > 0)
        {
            parts.Add($"結果不明ロック {uncertainCount}件（要確認）");
        }

        var jobs = SchedulerService.GetAllJobs();
        var missedCount = jobs.Count(j => j.Status == ScheduledJobStatus.Missed);
        if (missedCount > 0)
        {
            parts.Add($"予定超過 {missedCount}件");
        }

        var accountMismatchCount = jobs.Count(j => j.Status == ScheduledJobStatus.OnHoldAccountMismatch);
        if (accountMismatchCount > 0)
        {
            parts.Add($"アカウント不一致保留 {accountMismatchCount}件");
        }

        var invalidatedCount = jobs.Count(j => j.Status == ScheduledJobStatus.InvalidatedByEdit);
        if (invalidatedCount > 0)
        {
            parts.Add($"記事変更で予約解除 {invalidatedCount}件");
        }

        SchedulerAlertBannerText = parts.Count == 0
            ? string.Empty
            : "⚠ " + string.Join(" / ", parts);
    }

    // -------------------------------------------------------------------------
    // Immediate Auto-Publish (with Duplicate Check & Anti-Double-Submit Lock)
    // -------------------------------------------------------------------------
    private async Task RunImmediateAutoPublishAsync()
    {
        if (SelectedArticle is null) return;
        if (!InstanceLock.IsAcquired)
        {
            MessageBox.Show(InstanceLock.ConflictMessage ?? "多重起動中のため自動投稿できません。", "自動投稿", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SaveCurrentArticle(showStatus: false);
        var article = SelectedArticle;
        AutoPublishDraftTagNotice = string.Empty;

        // Guard 1: Check article-level anti-double-submit lock before anything else
        var existingLock = PublishCoordinator.GetLockForArticle(article.Id);
        if (existingLock is not null)
        {
            MessageBox.Show(
                existingLock.State == PublishLockState.UncertainResult
                    ? $"この記事は前回の投稿結果が不明のためロック中です。\n「5. 予約・投稿管理」から note 側を目視確認しロックを解除してください。\n\n確認用URL: {existingLock.NoteDraftUrl ?? "(未取得)"}"
                    : "この記事は現在別の経路で自動投稿を実行中です。",
                "二重投稿防止ロック",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        // Guard 2: Confirm if already published to note
        if (AutoPublishTargetMode == PublishTargetMode.Publish && article.Status == ArticleStatus.PublishedToNote)
        {
            var confirmRepublish = MessageBox.Show(
                $"この記事は既に note 公開済みとして記録されています。\nURL: {article.PublishedNoteUrl ?? "(未記録)"}\n\n本当に新規記事として再度公開投稿しますか？",
                "再投稿の確認",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (confirmRepublish != MessageBoxResult.Yes)
            {
                return;
            }
        }

        // Guard 3: Local pre-flight asset check
        var preCheck = MarkdownService.BuildNoteExpectedVerificationModel(article);
        if (preCheck.MissingAssetErrors.Count > 0)
        {
            MessageBox.Show(
                "自動投稿を開始する前に、以下の不足・不備を修正してください:\n\n・" + string.Join("\n・", preCheck.MissingAssetErrors),
                "投稿前チェック",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        // Guard 4: Resolve tags (UserSpecified or AiAuto) + Duplicate Check (decision point #1)
        List<string> resolvedTags = [];
        DuplicateCheckResult? dupResult = null;

        await RunBusyAsync("タグ確定および類似記事の重複チェックを実行しています...", async ct =>
        {
            resolvedTags = await ResolveTagsForDecisionAsync(article, AutoPublishTagMode, customTags: null, ct);
            dupResult = await DuplicateChecker.CheckAsync(
                article,
                AllPublishedRecords.ToList(),
                SchedulerService.GetAllJobs(),
                Settings,
                ct);
        });

        if (dupResult is null)
        {
            return; // Canceled or failed in RunBusyAsync
        }

        if (!string.IsNullOrWhiteSpace(dupResult.FallbackNotice))
        {
            NoteReflectionLogs.Add($"[{DateTime.Now:HH:mm:ss}] ℹ {dupResult.FallbackNotice}");
        }

        if (dupResult.HasWarning && !ConfirmDuplicateWarningDialog(dupResult, "即時自動投稿"))
        {
            StatusMessage = "重複警告を確認し、自動投稿を中止しました。";
            return;
        }

        if (AutoPublishTargetMode == PublishTargetMode.Publish)
        {
            var finalConfirm = MessageBox.Show(
                $"以下の内容で note.com へ公開投稿を実行します。よろしいですか？\n\nタイトル: {article.DisplayTitle}\nタグ: {(resolvedTags.Count > 0 ? string.Join(", ", resolvedTags) : "(なし)")}",
                "公開投稿の最終確認",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question,
                MessageBoxResult.No);
            if (finalConfirm != MessageBoxResult.Yes)
            {
                return;
            }
        }

        NoteReflectionLogs.Clear();
        AutoPublishResult? pubResult = null;

        await RunBusyAsync(
            AutoPublishTargetMode == PublishTargetMode.Publish
                ? "note.com へ記事を自動公開投稿しています（検証付き）..."
                : "note.com へ記事を自動下書き保存しています（検証付き）...",
            async ct =>
            {
                var options = new AutoPublishOptions
                {
                    TargetMode = AutoPublishTargetMode,
                    TagMode = AutoPublishTagMode,
                    ResolvedTags = resolvedTags,
                    Source = PublishExecutionSource.Immediate
                };

                pubResult = await AutoPublishService.ExecuteAsync(
                    article,
                    options,
                    Settings,
                    msg => RunOnUi(() => NoteReflectionLogs.Add($"[{DateTime.Now:HH:mm:ss}] {msg}")),
                    ct);
            });

        if (pubResult is null)
        {
            return;
        }

        if (pubResult.Success)
        {
            _suppressScheduleEditInvalidation = true;
            try
            {
                article.Status = pubResult.TargetMode == PublishTargetMode.Publish
                    ? ArticleStatus.PublishedToNote
                    : ArticleStatus.DraftSavedToNote;
                article.PublishedNoteUrl = pubResult.PublishedNoteUrl ?? pubResult.NoteDraftUrl ?? article.PublishedNoteUrl;
                var series = SeriesList.FirstOrDefault(s => s.Id == article.SeriesId);
                Repository.SaveArticle(article, series, Settings.AutoExportMarkdownOnSave);
                OnPropertyChanged(nameof(FilteredArticles));
            }
            finally
            {
                _suppressScheduleEditInvalidation = false;
            }

            if (pubResult.TargetMode == PublishTargetMode.Publish)
            {
                AddOrUpdatePublishedRecordInternal(new PublishedArticleRecord
                {
                    SourceArticleId = article.Id,
                    SeriesId = article.SeriesId,
                    Title = article.DisplayTitle,
                    Summary = DuplicateCheckService.BuildComparableExcerpt(article),
                    Tags = PublishedArticleRecord.NormalizeTags(pubResult.AppliedTags),
                    PublishedAt = DateTimeOffset.Now,
                    ArticleUrl = pubResult.PublishedNoteUrl ?? string.Empty
                });
            }
            else if (!pubResult.TagsAppliedToNote && !string.IsNullOrWhiteSpace(pubResult.TagNoticeMessage))
            {
                AutoPublishDraftTagNotice = pubResult.TagNoticeMessage;
            }

            StatusMessage = pubResult.Summary;
            if (ActiveSection == AppSection.NotePublish && SelectedArticle?.Id == article.Id)
            {
                RequestSyncNoteBrowserForArticle?.Invoke(this, EventArgs.Empty);
            }
            MessageBox.Show(pubResult.Summary, "自動投稿完了", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else
        {
            StatusMessage = pubResult.Summary;
            var icon = pubResult.IsUncertainResult ? MessageBoxImage.Error : MessageBoxImage.Warning;
            MessageBox.Show(pubResult.Summary, pubResult.IsUncertainResult ? "投稿結果不明（二重投稿防止ロック）" : "自動投稿エラー", MessageBoxButton.OK, icon);
        }

        RefreshScheduleAndHistoryCollections();
    }

    // -------------------------------------------------------------------------
    // Schedule & Re-schedule (with Tag Finalization, Duplicate Check, Account Capture)
    // -------------------------------------------------------------------------
    private async Task ScheduleCurrentArticleAsync()
    {
        if (SelectedArticle is null) return;
        if (!TryParseScheduleDateTime(ScheduleDate, ScheduleTimeText, out var scheduledAt, out var parseErr))
        {
            MessageBox.Show(parseErr, "予定日時の入力確認", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        await ScheduleOrRescheduleInternalAsync(
            SelectedArticle,
            scheduledAt,
            AutoPublishTargetMode,
            AutoPublishTagMode,
            customTags: null,
            rescheduleJobId: null);
    }

    private async Task RescheduleSelectedJobAsync()
    {
        if (SelectedScheduleJob is null) return;
        var article = AllArticles.FirstOrDefault(a => string.Equals(a.Id, SelectedScheduleJob.ArticleId, StringComparison.OrdinalIgnoreCase));
        if (article is null)
        {
            MessageBox.Show("対象の記事がローカルに見つからないため再予約できません。", "再予約エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!TryParseScheduleDateTime(EditJobDate, EditJobTimeText, out var scheduledAt, out var parseErr))
        {
            MessageBox.Show(parseErr, "予定日時の入力確認", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var customTags = PublishedArticleRecord.NormalizeTags(EditJobTagsText, 10);

        await ScheduleOrRescheduleInternalAsync(
            article,
            scheduledAt,
            PublishTargetMode.Publish,
            TagSelectionMode.UserSpecified,
            customTags,
            rescheduleJobId: SelectedScheduleJob.JobId,
            noteDraftUrl: SelectedScheduleJob.NoteDraftUrl ?? article.PublishedNoteUrl);
    }

    private async Task ScheduleOrRescheduleInternalAsync(
        BlogArticle article,
        DateTimeOffset scheduledAt,
        PublishTargetMode publishMode,
        TagSelectionMode tagMode,
        List<string>? customTags,
        string? rescheduleJobId,
        string? noteDraftUrl = null)
    {
        if (!InstanceLock.IsAcquired)
        {
            MessageBox.Show(InstanceLock.ConflictMessage ?? "多重起動中のため予約できません。", "タイマー予約", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (scheduledAt <= DateTimeOffset.Now.AddSeconds(-30))
        {
            var res = MessageBox.Show(
                $"指定された予定日時（{scheduledAt:yyyy/MM/dd HH:mm}）は現在時刻より前です。このまま登録すると直ちに実行対象になります。続行しますか？",
                "予定日時の確認",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (res != MessageBoxResult.Yes) return;
        }

        if (SelectedArticle?.Id == article.Id)
        {
            SaveCurrentArticle(showStatus: false);
        }

        var existingLock = PublishCoordinator.GetLockForArticle(article.Id);
        if (existingLock is not null)
        {
            MessageBox.Show(
                "この記事は結果不明または実行中のロックがかかっているため予約できません。「5. 予約・投稿管理」で状態を確認してください。",
                "二重投稿防止ロック",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var isDraftBasedPublish = publishMode == PublishTargetMode.Publish &&
                                  !string.IsNullOrWhiteSpace(noteDraftUrl) &&
                                  IsNoteDraftEditUrl(noteDraftUrl);

        if (!isDraftBasedPublish)
        {
            var preCheck = MarkdownService.BuildNoteExpectedVerificationModel(article);
            if (preCheck.MissingAssetErrors.Count > 0)
            {
                MessageBox.Show(
                    "予約登録する前に、以下の不足・不備を修正してください:\n\n・" + string.Join("\n・", preCheck.MissingAssetErrors),
                    "予約前チェック",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }
        }

        List<string> finalizedTags = [];
        DuplicateCheckResult? dupResult = null;
        NoteAccountInfo? account = null;

        await RunBusyAsync("タグの確定・類似記事チェック・noteログインアカウント確認を実行しています...", async ct =>
        {
            // 1. Finalize tags AT SCHEDULE TIME (zero AI calls at execution time!)
            finalizedTags = await ResolveTagsForDecisionAsync(article, tagMode, customTags, ct);

            // Sync finalized tags into article so content hash remains consistent
            if (finalizedTags.Count > 0 || customTags is not null)
            {
                _suppressScheduleEditInvalidation = true;
                try
                {
                    article.Tags = [.. finalizedTags];
                    if (SelectedArticle?.Id == article.Id)
                    {
                        OnPropertyChanged(nameof(ArticleTagsText));
                    }
                    var series = SeriesList.FirstOrDefault(s => s.Id == article.SeriesId);
                    Repository.SaveArticle(article, series, Settings.AutoExportMarkdownOnSave);
                }
                finally
                {
                    _suppressScheduleEditInvalidation = false;
                }
            }

            // 2. Duplicate check at schedule / re-schedule time (published + other scheduled jobs)
            dupResult = await DuplicateChecker.CheckAsync(
                article,
                AllPublishedRecords.ToList(),
                SchedulerService.GetAllJobs(),
                Settings,
                ct);

            // 3. Capture current note login account for execution-time mismatch guard
            account = await NoteBrowserAutomation.GetCurrentAccountAsync(Settings.NoteDraftsUrl, ct);
        });

        if (dupResult is null || account is null)
        {
            return;
        }

        if (!account.IsLoggedIn)
        {
            MessageBox.Show(
                "note.com にログインしていないため予約登録できません。内蔵ブラウザで note.com にログインしてから再度予約してください。",
                "noteログイン確認",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var actionName = string.IsNullOrWhiteSpace(rescheduleJobId) ? "投稿予約の登録" : "投稿予約の再登録";
        if (dupResult.HasWarning && !ConfirmDuplicateWarningDialog(dupResult, actionName))
        {
            StatusMessage = $"重複警告を確認し、{actionName}を中止しました。";
            return;
        }

        var job = SchedulerService.ScheduleArticle(
            article,
            scheduledAt,
            publishMode,
            tagMode,
            finalizedTags,
            account,
            rescheduleJobId,
            noteDraftUrl);

        RefreshScheduleAndHistoryCollections();
        SelectedScheduleJob = ScheduleJobs.FirstOrDefault(j => j.JobId == job.JobId);
        StatusMessage = $"記事「{article.DisplayTitle}」を {scheduledAt:yyyy/MM/dd HH:mm} に公開予約しました（アカウント: @{account.AccountId} / タグ確定済み）。";
        MessageBox.Show(
            $"タイマー公開予約を登録しました。\n\n記事: {article.DisplayTitle}\n予定日時: {scheduledAt:yyyy/MM/dd HH:mm}\n確定タグ: {job.ResolvedTagsText}\n対象アカウント: @{account.AccountId}\n対象下書き: {job.NoteDraftUrl ?? "(新規)"}\n\n※ 予定時刻になると保存済みの下書きを開き、設定済みタグを付けて公開します。",
            "タイマー公開予約完了",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private async Task<List<string>> ResolveTagsForDecisionAsync(
        BlogArticle article,
        TagSelectionMode tagMode,
        List<string>? customTags,
        CancellationToken ct)
    {
        var maxTags = Math.Clamp(Settings.MaxAutoTags, 1, 10);
        if (tagMode == TagSelectionMode.AiAuto)
        {
            var series = SeriesList.FirstOrDefault(s => s.Id == article.SeriesId);
            var suggested = await TextAiService.SuggestTagsAsync(article, series, maxTags, Settings, ct);
            return PublishedArticleRecord.NormalizeTags(suggested.Tags, maxTags);
        }

        var source = customTags ?? article.Tags;
        return PublishedArticleRecord.NormalizeTags(source, maxTags);
    }

    private static bool ConfirmDuplicateWarningDialog(DuplicateCheckResult dupResult, string actionLabel)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"【類似記事の重複警告】{dupResult.Summary}");
        if (!string.IsNullOrWhiteSpace(dupResult.FallbackNotice))
        {
            sb.AppendLine(dupResult.FallbackNotice);
        }
        sb.AppendLine();

        foreach (var match in dupResult.Matches.Take(5))
        {
            sb.AppendLine($"■ [{match.SourceKindDisplayName} / 類似度: {match.LevelDisplayName}] {match.Title}");
            sb.AppendLine($"  {match.TimestampLabel}");
            if (!string.IsNullOrWhiteSpace(match.ArticleUrl))
            {
                sb.AppendLine($"  URL: {match.ArticleUrl}");
            }
            sb.AppendLine($"  理由: {match.Reason}");
            sb.AppendLine();
        }

        sb.Append($"このまま「{actionLabel}」を続行しますか？");
        var res = MessageBox.Show(
            sb.ToString(),
            "類似記事の重複警告",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        return res == MessageBoxResult.Yes;
    }

    // -------------------------------------------------------------------------
    // Schedule Queue Actions
    // -------------------------------------------------------------------------
    private void LoadSelectedScheduleJobIntoForm()
    {
        SelectedScheduleJobLogs.Clear();
        if (SelectedScheduleJob is null)
        {
            return;
        }

        EditJobDate = SelectedScheduleJob.ScheduledAt.Date;
        EditJobTimeText = SelectedScheduleJob.ScheduledAt.ToString("HH:mm");
        EditJobPublishMode = SelectedScheduleJob.PublishMode;
        EditJobTagMode = SelectedScheduleJob.TagMode;
        EditJobTagsText = string.Join(", ", SelectedScheduleJob.ResolvedTags);
        UncertainConfirmUrlText = SelectedScheduleJob.PublishedNoteUrl ?? SelectedScheduleJob.NoteDraftUrl ?? string.Empty;

        foreach (var log in SelectedScheduleJob.Logs)
        {
            SelectedScheduleJobLogs.Add(log);
        }
    }

    private void CancelSelectedScheduleJob()
    {
        if (SelectedScheduleJob is null) return;
        if (SchedulerService.CancelJob(SelectedScheduleJob.JobId))
        {
            StatusMessage = $"予約「{SelectedScheduleJob.ArticleTitleSnapshot}」を取り消しました。";
        }
    }

    private async Task RunSelectedScheduleJobNowAsync()
    {
        if (SelectedScheduleJob is null) return;
        var jobId = SelectedScheduleJob.JobId;
        var title = SelectedScheduleJob.ArticleTitleSnapshot;

        AutoPublishResult? res = null;
        await RunBusyAsync($"予約「{title}」を今すぐ実行しています...", async ct =>
        {
            res = await SchedulerService.RunJobNowAsync(jobId, null, ct);
        });

        if (res is not null)
        {
            RefreshScheduleAndHistoryCollections();
            MessageBox.Show(res.Summary, res.Success ? "予約実行完了" : "予約実行結果", MessageBoxButton.OK, res.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
    }

    private void DeleteSelectedScheduleJob()
    {
        if (SelectedScheduleJob is null) return;
        if (SchedulerService.DeleteFinishedJob(SelectedScheduleJob.JobId))
        {
            StatusMessage = "予約履歴を削除しました。";
        }
    }

    private void ResolveUncertainJobAsPublished()
    {
        if (SelectedScheduleJob is null) return;
        var url = UncertainConfirmUrlText.Trim();
        var confirm = MessageBox.Show(
            $"note側で既に投稿済みであることを目視確認し、この予約を「成功」として確定・ロック解除しますか？\nURL: {(string.IsNullOrWhiteSpace(url) ? "(未入力)" : url)}",
            "投稿済みとして確定",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes) return;

        var record = SchedulerService.ResolveUncertainJobAsPublished(SelectedScheduleJob.JobId, url);
        if (record is not null)
        {
            AddOrUpdatePublishedRecordInternal(record);
        }
        StatusMessage = "結果不明ロックを「投稿済み」として確定・解除しました。";
    }

    private void UnlockUncertainJobAsNotPublished()
    {
        if (SelectedScheduleJob is null) return;
        var confirm = MessageBox.Show(
            "note側の公開記事一覧・下書き一覧を目視確認し、対象記事が未投稿であることを確認しましたか？\nロックを解除すると再予約・再実行が可能になります。",
            "未投稿確認・ロック解除",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes) return;

        if (SchedulerService.UnlockUncertainJobAsNotPublished(SelectedScheduleJob.JobId))
        {
            StatusMessage = "未投稿確認により再実行ロックを解除しました。";
        }
    }

    private void ResolveSelectedLockAsPublished()
    {
        if (SelectedPublishLock is null) return;
        var lk = SelectedPublishLock;
        var url = UncertainConfirmUrlText.Trim();
        var confirm = MessageBox.Show(
            $"記事「{lk.ArticleTitleSnapshot}」が note 側で投稿済みであることを目視確認し、二重投稿防止ロックを解除しますか？",
            "投稿済みとして確定",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes) return;

        var art = AllArticles.FirstOrDefault(a => string.Equals(a.Id, lk.ArticleId, StringComparison.OrdinalIgnoreCase));
        if (lk.TargetMode == PublishTargetMode.Publish)
        {
            AddOrUpdatePublishedRecordInternal(new PublishedArticleRecord
            {
                SourceArticleId = lk.ArticleId,
                SeriesId = art?.SeriesId,
                Title = art?.DisplayTitle ?? lk.ArticleTitleSnapshot,
                Summary = art is not null ? DuplicateCheckService.BuildComparableExcerpt(art) : string.Empty,
                Tags = art is not null ? PublishedArticleRecord.NormalizeTags(art.Tags) : [],
                PublishedAt = DateTimeOffset.Now,
                ArticleUrl = url
            });
        }

        if (!string.IsNullOrWhiteSpace(lk.JobId))
        {
            _ = SchedulerService.ResolveUncertainJobAsPublished(lk.JobId, url);
        }
        else
        {
            PublishCoordinator.ReleaseLock(lk.ArticleId);
        }

        RefreshScheduleAndHistoryCollections();
        StatusMessage = $"記事「{lk.ArticleTitleSnapshot}」の結果不明ロックを確定・解除しました。";
    }

    private void UnlockSelectedLockAsNotPublished()
    {
        if (SelectedPublishLock is null) return;
        var lk = SelectedPublishLock;
        var confirm = MessageBox.Show(
            $"記事「{lk.ArticleTitleSnapshot}」が note 側に未投稿であることを目視確認しましたか？\nロックを解除すると再実行が可能になります。",
            "未投稿確認・ロック解除",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes) return;

        if (!string.IsNullOrWhiteSpace(lk.JobId))
        {
            _ = SchedulerService.UnlockUncertainJobAsNotPublished(lk.JobId);
        }
        else
        {
            PublishCoordinator.ReleaseLock(lk.ArticleId);
        }

        RefreshScheduleAndHistoryCollections();
        StatusMessage = $"記事「{lk.ArticleTitleSnapshot}」の再実行ロックを解除しました。";
    }

    private void OpenSelectedJobUrl()
    {
        var url = SelectedScheduleJob?.PublishedNoteUrl ?? SelectedScheduleJob?.NoteDraftUrl;
        OpenUrlInDefaultBrowser(url);
    }

    // -------------------------------------------------------------------------
    // Published Article Ledger (Metadata Only: Title, Summary, Tags, Date, URL)
    // -------------------------------------------------------------------------
    private void RecordCurrentArticleAsPublished()
    {
        if (SelectedArticle is null) return;
        SaveCurrentArticle(showStatus: false);

        var url = NoteBrowserUrl?.Trim() ?? string.Empty;
        var record = new PublishedArticleRecord
        {
            SourceArticleId = SelectedArticle.Id,
            SeriesId = SelectedArticle.SeriesId,
            Title = SelectedArticle.DisplayTitle,
            Summary = DuplicateCheckService.BuildComparableExcerpt(SelectedArticle),
            Tags = PublishedArticleRecord.NormalizeTags(SelectedArticle.Tags),
            PublishedAt = DateTimeOffset.Now,
            ArticleUrl = url
        };

        AddOrUpdatePublishedRecordInternal(record);
        _suppressScheduleEditInvalidation = true;
        try
        {
            SelectedArticle.Status = ArticleStatus.PublishedToNote;
            if (!string.IsNullOrWhiteSpace(url))
            {
                SelectedArticle.PublishedNoteUrl = url;
            }
            var series = SeriesList.FirstOrDefault(s => s.Id == SelectedArticle.SeriesId);
            Repository.SaveArticle(SelectedArticle, series, Settings.AutoExportMarkdownOnSave);
            OnPropertyChanged(nameof(FilteredArticles));
        }
        finally
        {
            _suppressScheduleEditInvalidation = false;
        }

        StatusMessage = $"記事「{record.Title}」を投稿済み記事台帳へ記録しました。";
        MessageBox.Show(
            $"投稿済み記事台帳へ記録しました。\nURLが下書き画面のままであれば「5. 予約・投稿管理」の台帳タブから記事URLを編集できます。",
            "台帳へ記録完了",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private void AddOrUpdatePublishedRecordInternal(PublishedArticleRecord record)
    {
        var existing = AllPublishedRecords.FirstOrDefault(r =>
            (!string.IsNullOrWhiteSpace(record.ArticleUrl) &&
             string.Equals(r.ArticleUrl, record.ArticleUrl, StringComparison.OrdinalIgnoreCase)) ||
            string.Equals(r.RecordId, record.RecordId, StringComparison.OrdinalIgnoreCase));

        if (existing is not null)
        {
            existing.Title = record.Title;
            existing.Summary = record.Summary;
            existing.Tags = PublishedArticleRecord.NormalizeTags(record.Tags);
            existing.PublishedAt = record.PublishedAt;
            existing.ArticleUrl = record.ArticleUrl;
            existing.SeriesId = record.SeriesId;
        }
        else
        {
            AllPublishedRecords.Insert(0, record);
        }

        Repository.SavePublishedRecords(AllPublishedRecords);
        ApplyPublishedRecordFilter();
    }

    private void ApplyPublishedRecordFilter()
    {
        var prevId = SelectedPublishedRecord?.RecordId;
        var q = (PublishedSearchQuery ?? string.Empty).Trim();

        FilteredPublishedRecords.Clear();
        foreach (var rec in AllPublishedRecords.OrderByDescending(r => r.PublishedAt))
        {
            if (string.IsNullOrWhiteSpace(q) ||
                rec.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                rec.Summary.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                rec.ArticleUrl.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                rec.Tags.Any(t => t.Contains(q, StringComparison.OrdinalIgnoreCase)))
            {
                FilteredPublishedRecords.Add(rec);
            }
        }

        SelectedPublishedRecord = !string.IsNullOrWhiteSpace(prevId)
            ? FilteredPublishedRecords.FirstOrDefault(r => r.RecordId == prevId) ?? FilteredPublishedRecords.FirstOrDefault()
            : FilteredPublishedRecords.FirstOrDefault();
    }

    private void LoadSelectedPublishedRecordIntoEditor()
    {
        if (SelectedPublishedRecord is null)
        {
            PubEditTitle = string.Empty;
            PubEditSummary = string.Empty;
            PubEditTagsText = string.Empty;
            PubEditUrl = string.Empty;
            PubEditPublishedAtText = string.Empty;
            return;
        }

        PubEditTitle = SelectedPublishedRecord.Title;
        PubEditSummary = SelectedPublishedRecord.Summary;
        PubEditTagsText = SelectedPublishedRecord.TagsText;
        PubEditUrl = SelectedPublishedRecord.ArticleUrl;
        PubEditPublishedAtText = SelectedPublishedRecord.PublishedAt.ToString("yyyy-MM-dd HH:mm");
    }

    private void AddNewPublishedRecord()
    {
        var rec = new PublishedArticleRecord
        {
            Title = "投稿済み記事（手動追加）",
            Summary = string.Empty,
            Tags = [],
            PublishedAt = DateTimeOffset.Now,
            ArticleUrl = "https://note.com/"
        };
        AllPublishedRecords.Insert(0, rec);
        Repository.SavePublishedRecords(AllPublishedRecords);
        ApplyPublishedRecordFilter();
        SelectedPublishedRecord = rec;
        StatusMessage = "投稿済み記事台帳に新規レコードを追加しました。右欄で編集して保存してください。";
    }

    private void SaveSelectedPublishedRecord()
    {
        if (SelectedPublishedRecord is null) return;
        SelectedPublishedRecord.Title = PubEditTitle.Trim();
        SelectedPublishedRecord.Summary = PubEditSummary.Trim();
        SelectedPublishedRecord.Tags = PublishedArticleRecord.NormalizeTags(PubEditTagsText);
        SelectedPublishedRecord.ArticleUrl = PubEditUrl.Trim();
        if (DateTimeOffset.TryParse(PubEditPublishedAtText, CultureInfo.CurrentCulture, DateTimeStyles.AssumeLocal, out var parsedDt))
        {
            SelectedPublishedRecord.PublishedAt = parsedDt;
        }

        Repository.SavePublishedRecords(AllPublishedRecords);
        ApplyPublishedRecordFilter();
        StatusMessage = $"投稿済み台帳「{SelectedPublishedRecord.Title}」を保存しました。";
    }

    private void DeleteSelectedPublishedRecord()
    {
        if (SelectedPublishedRecord is null) return;
        var res = MessageBox.Show(
            $"台帳から「{SelectedPublishedRecord.Title}」を削除しますか？\n（note.com 上の記事本体は削除されません）",
            "台帳レコードの削除",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (res != MessageBoxResult.Yes) return;

        AllPublishedRecords.Remove(SelectedPublishedRecord);
        Repository.SavePublishedRecords(AllPublishedRecords);
        ApplyPublishedRecordFilter();
        StatusMessage = "投稿済み台帳からレコードを削除しました。";
    }

    private void OpenSelectedPublishedRecordUrl() => OpenUrlInDefaultBrowser(SelectedPublishedRecord?.ArticleUrl);

    private static bool TryParseScheduleDateTime(DateTime date, string timeText, out DateTimeOffset result, out string error)
    {
        result = default;
        error = string.Empty;
        if (!TimeSpan.TryParseExact(
                (timeText ?? string.Empty).Trim(),
                [@"h\:mm", @"hh\:mm", @"h\:mm\:ss", @"hh\:mm\:ss"],
                CultureInfo.InvariantCulture,
                out var time))
        {
            error = "時刻は HH:mm 形式（例: 19:00）で入力してください。";
            return false;
        }

        var localDt = date.Date.Add(time);
        result = new DateTimeOffset(localDt, TimeZoneInfo.Local.GetUtcOffset(localDt));
        return true;
    }

    private static void OpenUrlInDefaultBrowser(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
             !url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
    }

    private static void RunOnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            dispatcher.Invoke(action);
        }
    }
}
