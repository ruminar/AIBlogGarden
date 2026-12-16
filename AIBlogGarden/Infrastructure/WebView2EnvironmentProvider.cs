using System.IO;
using Microsoft.Web.WebView2.Core;

namespace AIBlogGarden.Infrastructure;

/// <summary>
/// Provides a single shared CoreWebView2Environment backed by the portable data/webview2 folder,
/// avoiding concurrent environment creation races across PreviewView and NotePublishView.
/// </summary>
public static class WebView2EnvironmentProvider
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static CoreWebView2Environment? _cachedEnvironment;
    private static string? _cachedUserDataFolder;

    public static async Task<CoreWebView2Environment> GetOrCreateAsync(string userDataFolder)
    {
        var normalized = Path.GetFullPath(userDataFolder);
        if (_cachedEnvironment is not null &&
            string.Equals(_cachedUserDataFolder, normalized, StringComparison.OrdinalIgnoreCase))
        {
            return _cachedEnvironment;
        }

        await Gate.WaitAsync();
        try
        {
            if (_cachedEnvironment is not null &&
                string.Equals(_cachedUserDataFolder, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return _cachedEnvironment;
            }

            Directory.CreateDirectory(normalized);
            _cachedEnvironment = await CoreWebView2Environment.CreateAsync(userDataFolder: normalized);
            _cachedUserDataFolder = normalized;
            return _cachedEnvironment;
        }
        finally
        {
            Gate.Release();
        }
    }
}
