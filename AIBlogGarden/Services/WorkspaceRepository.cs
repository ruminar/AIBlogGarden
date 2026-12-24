using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AIBlogGarden.Models;

namespace AIBlogGarden.Services;

/// <summary>
/// Persists all settings, reference assets, series, articles, and local Markdown/HTML exports
/// strictly inside <AppDir>/data/ using portable relative paths.
/// </summary>
public sealed class WorkspaceRepository
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true
    };

    private readonly PortablePathService _paths;
    private readonly ArticleMarkdownService _markdownService;

    public WorkspaceRepository(PortablePathService paths, ArticleMarkdownService markdownService)
    {
        _paths = paths;
        _markdownService = markdownService;
    }

    public AppSettings LoadSettings(bool readOnly = false)
    {
        if (!File.Exists(_paths.SettingsFilePath))
        {
            var defaults = new AppSettings();
            if (!readOnly)
            {
                SaveSettings(defaults);
            }
            return defaults;
        }

        if (readOnly)
        {
            var raw = File.ReadAllText(_paths.SettingsFilePath);
            return JsonSerializer.Deserialize<AppSettings>(raw, JsonOptions)
                   ?? throw new InvalidDataException("設定ファイル (settings.json) の形式が不正です。");
        }

        try
        {
            var json = File.ReadAllText(_paths.SettingsFilePath);
            return JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
        }
        catch
        {
            return new AppSettings();
        }
    }

    public void SaveSettings(AppSettings settings)
    {
        _paths.EnsureDirectories();
        var json = JsonSerializer.Serialize(settings, JsonOptions);
        File.WriteAllText(_paths.SettingsFilePath, json);
    }

    public List<ReferenceAsset> LoadReferenceAssets()
    {
        if (!File.Exists(_paths.AssetsIndexFilePath))
        {
            return [];
        }

        try
        {
            var json = File.ReadAllText(_paths.AssetsIndexFilePath);
            return JsonSerializer.Deserialize<List<ReferenceAsset>>(json, JsonOptions) ?? [];
        }
        catch
        {
            return [];
        }
    }

    public void SaveReferenceAssets(IEnumerable<ReferenceAsset> assets)
    {
        _paths.EnsureDirectories();
        var json = JsonSerializer.Serialize(assets.ToList(), JsonOptions);
        File.WriteAllText(_paths.AssetsIndexFilePath, json);
    }

    /// <summary>
    /// Copies a user-selected image into the portable data/assets/images/ directory and returns its relative path.
    /// </summary>
    public ReferenceAsset ImportReferenceAsset(
        string sourceFilePath,
        string name,
        ReferenceAssetCategory category,
        string description = "",
        string promptHint = "",
        string? seriesId = null)
    {
        _paths.EnsureDirectories();
        var id = Guid.NewGuid().ToString("N")[..12];
        var ext = Path.GetExtension(sourceFilePath);
        if (string.IsNullOrWhiteSpace(ext))
        {
            ext = ".png";
        }

        var safeName = PortablePathService.SanitizePathSegment(name, "ref");
        var destFileName = $"ref_{id}_{safeName}{ext.ToLowerInvariant()}";
        var destFullPath = Path.Combine(_paths.AssetImagesDirectory, destFileName);
        File.Copy(sourceFilePath, destFullPath, overwrite: true);

        return new ReferenceAsset
        {
            Id = id,
            Name = string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(sourceFilePath) : name.Trim(),
            Category = category,
            RelativeImagePath = _paths.ToPortableRelativePath(_paths.DataDirectory, destFullPath),
            Description = description,
            PromptHint = promptHint,
            SeriesId = seriesId,
            CreatedAt = DateTimeOffset.Now,
            UpdatedAt = DateTimeOffset.Now
        };
    }

    public void DeleteReferenceAssetFileIfExists(ReferenceAsset asset)
    {
        if (string.IsNullOrWhiteSpace(asset.RelativeImagePath))
        {
            return;
        }

        try
        {
            var fullPath = _paths.ResolveDataRelativePath(asset.RelativeImagePath);
            if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
            }
        }
        catch
        {
            // Ignore file delete errors
        }
    }

    public List<SeriesProject> LoadAllSeries(bool readOnly = false)
    {
        if (!readOnly)
        {
            _paths.EnsureDirectories();
        }
        if (!Directory.Exists(_paths.SeriesDirectory))
        {
            return [];
        }
        var result = new List<SeriesProject>();

        foreach (var dir in Directory.GetDirectories(_paths.SeriesDirectory))
        {
            var metaPath = Path.Combine(dir, "series.json");
            if (!File.Exists(metaPath))
            {
                continue;
            }

            try
            {
                var json = File.ReadAllText(metaPath);
                var series = JsonSerializer.Deserialize<SeriesProject>(json, JsonOptions);
                if (series is not null)
                {
                    if (string.IsNullOrWhiteSpace(series.Slug))
                    {
                        series.Slug = Path.GetFileName(dir);
                    }
                    result.Add(series);
                }
            }
            catch
            {
                // Skip malformed entry
            }
        }

        return result.OrderByDescending(s => s.UpdatedAt).ToList();
    }

    public void SaveSeries(SeriesProject series)
    {
        _paths.EnsureDirectories();
        if (string.IsNullOrWhiteSpace(series.Slug))
        {
            var baseSlug = PortablePathService.SanitizePathSegment(series.Title, "series");
            series.Slug = $"{baseSlug}_{series.Id[..6]}";
        }

        series.UpdatedAt = DateTimeOffset.Now;
        var dir = _paths.GetSeriesDirectory(series.Slug);
        Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(series, JsonOptions);
        File.WriteAllText(Path.Combine(dir, "series.json"), json);
    }

    public void DeleteSeries(SeriesProject series)
    {
        if (string.IsNullOrWhiteSpace(series.Slug))
        {
            return;
        }

        var dir = _paths.GetSeriesDirectory(series.Slug);
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    public List<BlogArticle> LoadAllArticles(bool readOnly = false)
    {
        if (!readOnly)
        {
            _paths.EnsureDirectories();
        }
        if (!Directory.Exists(_paths.ArticlesDirectory))
        {
            return [];
        }
        var result = new List<BlogArticle>();

        foreach (var dir in Directory.GetDirectories(_paths.ArticlesDirectory))
        {
            var metaPath = Path.Combine(dir, "article.json");
            if (!File.Exists(metaPath))
            {
                continue;
            }

            try
            {
                var json = File.ReadAllText(metaPath);
                var article = JsonSerializer.Deserialize<BlogArticle>(json, JsonOptions);
                if (article is not null)
                {
                    article.FolderName = Path.GetFileName(dir);
                    result.Add(article);
                }
            }
            catch
            {
                // Skip malformed entry
            }
        }

        return result.OrderByDescending(a => a.UpdatedAt).ToList();
    }

    public void SaveArticle(BlogArticle article, SeriesProject? series = null, bool exportStandaloneFiles = true, bool isDarkPreview = false)
    {
        _paths.EnsureDirectories();
        if (string.IsNullOrWhiteSpace(article.FolderName))
        {
            var slug = PortablePathService.SanitizePathSegment(article.Title, "article");
            var idSuffix = article.Id.Length >= 6 ? article.Id[..6] : article.Id;
            article.FolderName = $"{DateTime.Now:yyyyMMdd}_{slug}_{idSuffix}";
        }

        article.UpdatedAt = DateTimeOffset.Now;
        var articleDir = _paths.GetArticleDirectory(article.FolderName);
        var imagesDir = _paths.GetArticleImagesDirectory(article.FolderName);
        Directory.CreateDirectory(articleDir);
        Directory.CreateDirectory(imagesDir);

        var json = JsonSerializer.Serialize(article, JsonOptions);
        File.WriteAllText(Path.Combine(articleDir, "article.json"), json);

        if (exportStandaloneFiles)
        {
            ExportArticleStandaloneFiles(article, series, isDarkPreview);
        }
    }

    public void ExportArticleStandaloneFiles(BlogArticle article, SeriesProject? series = null, bool isDarkPreview = false)
    {
        var articleDir = _paths.GetArticleDirectory(article.FolderName);
        Directory.CreateDirectory(articleDir);

        var standaloneMd = _markdownService.BuildStandaloneMarkdown(article, series);
        File.WriteAllText(Path.Combine(articleDir, "article.md"), standaloneMd);

        var standaloneHtml = _markdownService.BuildPreviewHtml(article, series, embedImagesAsDataUri: false, isDarkTheme: isDarkPreview);
        File.WriteAllText(Path.Combine(articleDir, "preview.html"), standaloneHtml);
    }

    public void DeleteArticle(BlogArticle article)
    {
        if (string.IsNullOrWhiteSpace(article.FolderName))
        {
            return;
        }

        var dir = _paths.GetArticleDirectory(article.FolderName);
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>
    /// Replaces a slot's illustration with a local image file, copying it into the article's portable images/ folder.
    /// </summary>
    public IllustrationVersion ImportLocalImageForSlot(BlogArticle article, IllustrationSlot slot, string sourceFilePath)
    {
        var imagesDir = _paths.GetArticleImagesDirectory(article.FolderName);
        Directory.CreateDirectory(imagesDir);

        var ext = Path.GetExtension(sourceFilePath);
        if (string.IsNullOrWhiteSpace(ext))
        {
            ext = ".png";
        }

        var versionNumber = slot.Versions.Count + 1;
        var fileName = $"{PortablePathService.SanitizePathSegment(slot.Id, "ill")}_v{versionNumber}{ext.ToLowerInvariant()}";
        var destFullPath = Path.Combine(imagesDir, fileName);
        File.Copy(sourceFilePath, destFullPath, overwrite: true);

        var articleDir = _paths.GetArticleDirectory(article.FolderName);
        var relPath = _paths.ToPortableRelativePath(articleDir, destFullPath);

        var version = new IllustrationVersion
        {
            RelativeImagePath = relPath,
            PromptUsed = slot.Prompt,
            Source = "ローカル差し替え",
            CreatedAt = DateTimeOffset.Now
        };

        slot.Versions.Add(version);
        slot.SelectedImageRelativePath = relPath;
        slot.Status = IllustrationStatus.Generated;
        slot.LastError = null;
        return version;
    }

    public List<ScheduledPublishJob> LoadScheduleJobs(bool readOnly = false)
    {
        if (!File.Exists(_paths.ScheduleFilePath))
        {
            return [];
        }

        if (readOnly)
        {
            var raw = File.ReadAllText(_paths.ScheduleFilePath);
            var doc = JsonSerializer.Deserialize<ScheduleStoreDocument>(raw, JsonOptions);
            return doc?.Jobs ?? [];
        }

        try
        {
            var raw = File.ReadAllText(_paths.ScheduleFilePath);
            var doc = JsonSerializer.Deserialize<ScheduleStoreDocument>(raw, JsonOptions);
            return doc?.Jobs ?? [];
        }
        catch
        {
            return [];
        }
    }

    public void SaveScheduleJobs(IEnumerable<ScheduledPublishJob> jobs)
    {
        _paths.EnsureDirectories();
        var doc = new ScheduleStoreDocument { Jobs = jobs.ToList() };
        var json = JsonSerializer.Serialize(doc, JsonOptions);
        WriteTextAtomic(_paths.ScheduleFilePath, json);
    }

    public List<ArticlePublishLock> LoadPublishLocks(bool readOnly = false)
    {
        if (!File.Exists(_paths.PublishLocksFilePath))
        {
            return [];
        }

        if (readOnly)
        {
            var raw = File.ReadAllText(_paths.PublishLocksFilePath);
            var doc = JsonSerializer.Deserialize<PublishLockStoreDocument>(raw, JsonOptions);
            return doc?.Locks ?? [];
        }

        try
        {
            var raw = File.ReadAllText(_paths.PublishLocksFilePath);
            var doc = JsonSerializer.Deserialize<PublishLockStoreDocument>(raw, JsonOptions);
            return doc?.Locks ?? [];
        }
        catch
        {
            return [];
        }
    }

    public void SavePublishLocks(IEnumerable<ArticlePublishLock> locks)
    {
        _paths.EnsureDirectories();
        var doc = new PublishLockStoreDocument { Locks = locks.ToList() };
        var json = JsonSerializer.Serialize(doc, JsonOptions);
        WriteTextAtomic(_paths.PublishLocksFilePath, json);
    }

    public List<PublishedArticleRecord> LoadPublishedRecords(bool readOnly = false)
    {
        if (!File.Exists(_paths.PublishedIndexFilePath))
        {
            return [];
        }

        if (readOnly)
        {
            var raw = File.ReadAllText(_paths.PublishedIndexFilePath);
            var doc = JsonSerializer.Deserialize<PublishedIndexDocument>(raw, JsonOptions);
            return doc?.Records ?? [];
        }

        try
        {
            var raw = File.ReadAllText(_paths.PublishedIndexFilePath);
            var doc = JsonSerializer.Deserialize<PublishedIndexDocument>(raw, JsonOptions);
            return doc?.Records ?? [];
        }
        catch
        {
            return [];
        }
    }

    public void SavePublishedRecords(IEnumerable<PublishedArticleRecord> records)
    {
        _paths.EnsureDirectories();
        var doc = new PublishedIndexDocument
        {
            Records = records
                .OrderByDescending(r => r.PublishedAt)
                .ToList()
        };
        var json = JsonSerializer.Serialize(doc, JsonOptions);
        WriteTextAtomic(_paths.PublishedIndexFilePath, json);
    }

    /// <summary>
    /// Computes a deterministic SHA-256 fingerprint of all publish-relevant article content
    /// (title, body, summary, tags, illustration order/captions/eyecatch/image bytes) to detect
    /// any edit made after scheduling.
    /// </summary>
    public string ComputeArticleContentHash(BlogArticle article)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        void AppendField(string key, string? value)
        {
            var line = $"{key}:{value ?? string.Empty}\n";
            sha.AppendData(Encoding.UTF8.GetBytes(line));
        }

        AppendField("title", (article.Title ?? string.Empty).Trim());
        AppendField("body", (article.BodyMarkdown ?? string.Empty).Replace("\r\n", "\n"));
        AppendField("summary", (article.Summary ?? string.Empty).Trim());
        var normalizedTags = PublishedArticleRecord.NormalizeTags(article.Tags);
        AppendField("tags", string.Join("|", normalizedTags));

        foreach (var slot in article.Illustrations.OrderBy(i => i.Order).ThenBy(i => i.Id, StringComparer.OrdinalIgnoreCase))
        {
            AppendField("slot.id", slot.Id);
            AppendField("slot.order", slot.Order.ToString());
            AppendField("slot.eyecatch", slot.IsEyecatch ? "1" : "0");
            AppendField("slot.caption", (slot.Caption ?? string.Empty).Trim());
            AppendField("slot.path", slot.SelectedImageRelativePath ?? string.Empty);

            if (!string.IsNullOrWhiteSpace(article.FolderName) && !string.IsNullOrWhiteSpace(slot.SelectedImageRelativePath))
            {
                try
                {
                    var abs = _paths.ResolveArticleRelativePath(article.FolderName, slot.SelectedImageRelativePath);
                    if (File.Exists(abs))
                    {
                        var info = new FileInfo(abs);
                        AppendField("slot.fileLen", info.Length.ToString());
                        using var fs = File.OpenRead(abs);
                        var fileHash = Convert.ToHexString(SHA256.HashData(fs));
                        AppendField("slot.fileSha256", fileHash);
                    }
                    else
                    {
                        AppendField("slot.fileMissing", "1");
                    }
                }
                catch
                {
                    AppendField("slot.fileInvalid", "1");
                }
            }
        }

        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    private static void WriteTextAtomic(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tmpPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                writer.Write(content);
                writer.Flush();
                fs.Flush(flushToDisk: true);
            }

            if (File.Exists(path))
            {
                File.Replace(tmpPath, path, destinationBackupFileName: null);
            }
            else
            {
                File.Move(tmpPath, path);
            }
        }
        finally
        {
            if (File.Exists(tmpPath))
            {
                try { File.Delete(tmpPath); } catch { }
            }
        }
    }
}
