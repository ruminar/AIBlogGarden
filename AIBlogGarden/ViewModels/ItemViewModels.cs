using System.Collections.ObjectModel;
using AIBlogGarden.Infrastructure;
using AIBlogGarden.Models;
using AIBlogGarden.Services;

namespace AIBlogGarden.ViewModels;

public sealed class ReferenceAssetItemViewModel : ObservableObject
{
    private readonly PortablePathService _paths;
    public ReferenceAsset Model { get; }

    public ReferenceAssetItemViewModel(ReferenceAsset model, PortablePathService paths)
    {
        Model = model;
        _paths = paths;
    }

    public string Id => Model.Id;

    public string Name
    {
        get => Model.Name;
        set
        {
            if (Model.Name != value)
            {
                Model.Name = value;
                Model.UpdatedAt = DateTimeOffset.Now;
                OnPropertyChanged();
            }
        }
    }

    public ReferenceAssetCategory Category
    {
        get => Model.Category;
        set
        {
            if (Model.Category != value)
            {
                Model.Category = value;
                Model.UpdatedAt = DateTimeOffset.Now;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CategoryDisplayName));
            }
        }
    }

    public string CategoryDisplayName => Model.CategoryDisplayName;

    public string Description
    {
        get => Model.Description;
        set
        {
            if (Model.Description != value)
            {
                Model.Description = value;
                Model.UpdatedAt = DateTimeOffset.Now;
                OnPropertyChanged();
            }
        }
    }

    public string PromptHint
    {
        get => Model.PromptHint;
        set
        {
            if (Model.PromptHint != value)
            {
                Model.PromptHint = value;
                Model.UpdatedAt = DateTimeOffset.Now;
                OnPropertyChanged();
            }
        }
    }

    public string TagsText
    {
        get => Model.TagsText;
        set
        {
            if (Model.TagsText != value)
            {
                Model.TagsText = value;
                Model.UpdatedAt = DateTimeOffset.Now;
                OnPropertyChanged();
            }
        }
    }

    public string? SeriesId
    {
        get => Model.SeriesId;
        set
        {
            if (Model.SeriesId != value)
            {
                Model.SeriesId = string.IsNullOrWhiteSpace(value) ? null : value;
                Model.UpdatedAt = DateTimeOffset.Now;
                OnPropertyChanged();
            }
        }
    }

    public string AbsoluteImagePath => _paths.ResolveDataRelativePath(Model.RelativeImagePath);
}

public sealed class SelectableReferenceAssetItem : ObservableObject
{
    private bool _isSelected;
    private readonly Action<string, bool>? _onSelectionChanged;

    public ReferenceAsset Asset { get; }
    public string AbsoluteImagePath { get; }

    public SelectableReferenceAssetItem(ReferenceAsset asset, string absoluteImagePath, bool isSelected, Action<string, bool>? onSelectionChanged = null)
    {
        Asset = asset;
        AbsoluteImagePath = absoluteImagePath;
        _isSelected = isSelected;
        _onSelectionChanged = onSelectionChanged;
    }

    public string Id => Asset.Id;
    public string Name => Asset.Name;
    public string CategoryDisplayName => Asset.CategoryDisplayName;
    public string PromptHint => Asset.PromptHint;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                _onSelectionChanged?.Invoke(Asset.Id, value);
            }
        }
    }
}

public sealed class IllustrationVersionItemViewModel : ObservableObject
{
    public IllustrationVersion Model { get; }
    public string AbsoluteImagePath { get; }
    public int Index { get; }

    private bool _isCurrent;
    public bool IsCurrent
    {
        get => _isCurrent;
        set => SetProperty(ref _isCurrent, value);
    }

    public string Label => $"v{Index} ({Model.Source})";
    public string TimestampText => Model.CreatedAt.ToString("MM/dd HH:mm");

    public IllustrationVersionItemViewModel(IllustrationVersion model, string absoluteImagePath, int index, bool isCurrent)
    {
        Model = model;
        AbsoluteImagePath = absoluteImagePath;
        Index = index;
        _isCurrent = isCurrent;
    }
}

public sealed class IllustrationSlotViewModel : ObservableObject
{
    private readonly PortablePathService _paths;
    private readonly string _articleFolderName;

    public IllustrationSlot Model { get; }
    public ObservableCollection<IllustrationVersionItemViewModel> Versions { get; } = [];

    public IllustrationSlotViewModel(IllustrationSlot model, string articleFolderName, PortablePathService paths)
    {
        Model = model;
        _articleFolderName = articleFolderName;
        _paths = paths;
        RebuildVersions();
    }

    public string Id => Model.Id;
    public string MarkerToken => Model.MarkerToken;

    public int Order
    {
        get => Model.Order;
        set
        {
            if (Model.Order != value)
            {
                Model.Order = value;
                OnPropertyChanged();
            }
        }
    }

    public string Title
    {
        get => Model.Title;
        set
        {
            if (Model.Title != value)
            {
                Model.Title = value;
                OnPropertyChanged();
            }
        }
    }

    public string PlacementDescription
    {
        get => Model.PlacementDescription;
        set
        {
            if (Model.PlacementDescription != value)
            {
                Model.PlacementDescription = value;
                OnPropertyChanged();
            }
        }
    }

    public string Purpose
    {
        get => Model.Purpose;
        set
        {
            if (Model.Purpose != value)
            {
                Model.Purpose = value;
                OnPropertyChanged();
            }
        }
    }

    public string Prompt
    {
        get => Model.Prompt;
        set
        {
            if (Model.Prompt != value)
            {
                Model.Prompt = value;
                OnPropertyChanged();
            }
        }
    }

    public string Caption
    {
        get => Model.Caption;
        set
        {
            if (Model.Caption != value)
            {
                Model.Caption = value;
                OnPropertyChanged();
            }
        }
    }

    public string AspectRatio
    {
        get => Model.AspectRatio;
        set
        {
            if (Model.AspectRatio != value)
            {
                Model.AspectRatio = value;
                OnPropertyChanged();
            }
        }
    }

    public bool IsEyecatch
    {
        get => Model.IsEyecatch;
        set
        {
            if (Model.IsEyecatch != value)
            {
                Model.IsEyecatch = value;
                OnPropertyChanged();
            }
        }
    }

    public IllustrationStatus Status
    {
        get => Model.Status;
        set
        {
            if (Model.Status != value)
            {
                Model.Status = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(StatusDisplayName));
                OnPropertyChanged(nameof(IsApproved));
                OnPropertyChanged(nameof(ApproveButtonLabel));
            }
        }
    }

    public string StatusDisplayName => Model.StatusDisplayName;
    public bool IsApproved => Model.IsApproved;
    public string ApproveButtonLabel => IsApproved ? "承認を取り消す" : "✅ 作画指示を承認する";

    public string? LastError
    {
        get => Model.LastError;
        set
        {
            if (Model.LastError != value)
            {
                Model.LastError = value;
                OnPropertyChanged();
            }
        }
    }

    public bool HasImage => Model.HasImage;

    public string? SelectedImageAbsolutePath =>
        string.IsNullOrWhiteSpace(Model.SelectedImageRelativePath)
            ? null
            : _paths.ResolveArticleRelativePath(_articleFolderName, Model.SelectedImageRelativePath);

    public int ReferenceCount => Model.ReferenceAssetIds.Count;

    public void RefreshVisualState()
    {
        RebuildVersions();
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(StatusDisplayName));
        OnPropertyChanged(nameof(IsApproved));
        OnPropertyChanged(nameof(ApproveButtonLabel));
        OnPropertyChanged(nameof(HasImage));
        OnPropertyChanged(nameof(SelectedImageAbsolutePath));
        OnPropertyChanged(nameof(LastError));
        OnPropertyChanged(nameof(ReferenceCount));
    }

    private void RebuildVersions()
    {
        Versions.Clear();
        for (var i = 0; i < Model.Versions.Count; i++)
        {
            var v = Model.Versions[i];
            var abs = _paths.ResolveArticleRelativePath(_articleFolderName, v.RelativeImagePath);
            var isCurrent = string.Equals(v.RelativeImagePath, Model.SelectedImageRelativePath, StringComparison.OrdinalIgnoreCase);
            Versions.Add(new IllustrationVersionItemViewModel(v, abs, i + 1, isCurrent));
        }
    }
}

public sealed class CharacterProfileViewModel : ObservableObject
{
    public CharacterProfile Model { get; }

    public CharacterProfileViewModel(CharacterProfile model)
    {
        Model = model;
    }

    public string Name
    {
        get => Model.Name;
        set { if (Model.Name != value) { Model.Name = value; OnPropertyChanged(); } }
    }

    public string Role
    {
        get => Model.Role;
        set { if (Model.Role != value) { Model.Role = value; OnPropertyChanged(); } }
    }

    public string PersonalityAndSpeech
    {
        get => Model.PersonalityAndSpeech;
        set { if (Model.PersonalityAndSpeech != value) { Model.PersonalityAndSpeech = value; OnPropertyChanged(); } }
    }

    public string VisualAppearance
    {
        get => Model.VisualAppearance;
        set { if (Model.VisualAppearance != value) { Model.VisualAppearance = value; OnPropertyChanged(); } }
    }
}

public sealed class SeriesOptionItem
{
    public string? SeriesId { get; init; }
    public string DisplayName { get; init; } = string.Empty;
    public override string ToString() => DisplayName;
}
