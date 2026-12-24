using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace AIBlogGarden.Services;

/// <summary>
/// Resolves all application paths strictly relative to the application's base directory,
/// ensuring 100% portability even when the application folder is moved or renamed.
/// </summary>
public sealed partial class PortablePathService
{
    public string AppBaseDirectory { get; }
    public string DataDirectory { get; }
    public string ConfigDirectory { get; }
    public string AssetsDirectory { get; }
    public string AssetImagesDirectory { get; }
    public string SeriesDirectory { get; }
    public string ArticlesDirectory { get; }
    public string WebView2UserDataDirectory { get; }
    public string LogsDirectory { get; }
    public string TempDirectory { get; }
    public string CliWorkspaceDirectory { get; }
    public string PublishDirectory { get; }

    public string SettingsFilePath => Path.Combine(ConfigDirectory, "settings.json");
    public string SecretsFilePath => Path.Combine(ConfigDirectory, "secrets.dat");
    public string AssetsIndexFilePath => Path.Combine(AssetsDirectory, "assets.json");
    public string ScheduleFilePath => Path.Combine(PublishDirectory, "schedule.json");
    public string PublishLocksFilePath => Path.Combine(PublishDirectory, "publish-locks.json");
    public string PublishedIndexFilePath => Path.Combine(PublishDirectory, "published-index.json");
    public string SchedulerLockFilePath => Path.Combine(PublishDirectory, "scheduler.lock");

    public PortablePathService(string? appBaseDirectory = null, bool readOnly = false)
    {
        AppBaseDirectory = Path.GetFullPath(
            string.IsNullOrWhiteSpace(appBaseDirectory)
                ? AppContext.BaseDirectory
                : appBaseDirectory);

        DataDirectory = Path.Combine(AppBaseDirectory, "data");
        ConfigDirectory = Path.Combine(DataDirectory, "config");
        AssetsDirectory = Path.Combine(DataDirectory, "assets");
        AssetImagesDirectory = Path.Combine(AssetsDirectory, "images");
        SeriesDirectory = Path.Combine(DataDirectory, "series");
        ArticlesDirectory = Path.Combine(DataDirectory, "articles");
        WebView2UserDataDirectory = Path.Combine(DataDirectory, "webview2");
        LogsDirectory = Path.Combine(DataDirectory, "logs");
        TempDirectory = Path.Combine(DataDirectory, "temp");
        CliWorkspaceDirectory = Path.Combine(DataDirectory, "cli-workspace");
        PublishDirectory = Path.Combine(DataDirectory, "publish");

        if (!readOnly)
        {
            EnsureDirectories();
        }
    }

    public void EnsureDirectories()
    {
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(ConfigDirectory);
        Directory.CreateDirectory(AssetsDirectory);
        Directory.CreateDirectory(AssetImagesDirectory);
        Directory.CreateDirectory(SeriesDirectory);
        Directory.CreateDirectory(ArticlesDirectory);
        Directory.CreateDirectory(WebView2UserDataDirectory);
        Directory.CreateDirectory(LogsDirectory);
        Directory.CreateDirectory(TempDirectory);
        Directory.CreateDirectory(CliWorkspaceDirectory);
        Directory.CreateDirectory(PublishDirectory);
    }

    /// <summary>
    /// Creates an isolated per-invocation working directory strictly inside data/cli-workspace/.
    /// </summary>
    public string CreateIsolatedCliJobDirectory(string prefix)
    {
        EnsureDirectories();
        var safePrefix = SanitizePathSegment(prefix, "job");
        var dir = Path.GetFullPath(Path.Combine(CliWorkspaceDirectory, $"{safePrefix}_{Guid.NewGuid():N}"));
        EnsureUnderDirectory(CliWorkspaceDirectory, dir);
        Directory.CreateDirectory(dir);
        return dir;
    }

    public string GetArticleDirectory(string folderName)
    {
        var safeFolder = SanitizePathSegment(folderName, "article");
        var dir = Path.GetFullPath(Path.Combine(ArticlesDirectory, safeFolder));
        EnsureUnderDirectory(ArticlesDirectory, dir);
        return dir;
    }

    public string GetArticleImagesDirectory(string folderName) =>
        Path.Combine(GetArticleDirectory(folderName), "images");

    public string GetSeriesDirectory(string slug)
    {
        var safeSlug = SanitizePathSegment(slug, "series");
        var dir = Path.GetFullPath(Path.Combine(SeriesDirectory, safeSlug));
        EnsureUnderDirectory(SeriesDirectory, dir);
        return dir;
    }

    /// <summary>
    /// Converts a stored path relative to the data directory into a full path safely.
    /// </summary>
    public string ResolveDataRelativePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return string.Empty;
        }

        var normalized = relativePath.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
        var fullPath = Path.GetFullPath(Path.Combine(DataDirectory, normalized));
        EnsureUnderDirectory(DataDirectory, fullPath);
        return fullPath;
    }

    /// <summary>
    /// Converts a stored path relative to an article folder into a full path safely.
    /// </summary>
    public string ResolveArticleRelativePath(string articleFolderName, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return string.Empty;
        }

        var articleDir = GetArticleDirectory(articleFolderName);
        var normalized = relativePath.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
        var fullPath = Path.GetFullPath(Path.Combine(articleDir, normalized));
        EnsureUnderDirectory(articleDir, fullPath);
        return fullPath;
    }

    public string ToPortableRelativePath(string baseDirectory, string fullPath)
    {
        var relative = Path.GetRelativePath(baseDirectory, fullPath);
        return relative.Replace('\\', '/');
    }

    public static string SanitizePathSegment(string raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw.Trim())
        {
            if (invalid.Contains(ch) || ch is '/' or '\\' or ':')
            {
                sb.Append('_');
            }
            else if (char.IsWhiteSpace(ch))
            {
                sb.Append('-');
            }
            else
            {
                sb.Append(ch);
            }
        }

        var cleaned = MultiDashRegex().Replace(sb.ToString(), "-").Trim('-', '.', ' ');
        if (string.IsNullOrWhiteSpace(cleaned) || cleaned is "." or "..")
        {
            return fallback;
        }

        return cleaned.Length > 60 ? cleaned[..60].TrimEnd('-', '.') : cleaned;
    }

    private static void EnsureUnderDirectory(string rootDir, string candidateFullPath)
    {
        var root = Path.GetFullPath(rootDir);
        if (!root.EndsWith(Path.DirectorySeparatorChar))
        {
            root += Path.DirectorySeparatorChar;
        }

        if (!candidateFullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(candidateFullPath.TrimEnd(Path.DirectorySeparatorChar), root.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Path escapes portable root directory: {candidateFullPath}");
        }
    }

    [GeneratedRegex("-{2,}")]
    private static partial Regex MultiDashRegex();
}
