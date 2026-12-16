using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AIBlogGarden.Services;

public static class SecretKeys
{
    public const string GeminiApiKey = "gemini_api_key";
    public const string NanoBananaApiKey = "nanobanana_api_key";
}

public interface ISecretStore
{
    string? GetSecret(string key);
    bool HasSecret(string key);
    void SetSecret(string key, string value);
    void RemoveSecret(string key);
    string? LastLoadWarning { get; }
}

/// <summary>
/// Stores external AI credentials encrypted at rest using Windows DPAPI (CurrentUser scope)
/// inside the portable app directory (<AppDir>/data/config/secrets.dat).
/// Moving the folder on the same Windows account keeps credentials intact; moving to another
/// user/PC safely prevents unauthorized decryption.
/// </summary>
public sealed class DpapiSecretStore : ISecretStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("AIBlogGarden.DPAPI.Entropy.v1");
    private readonly string _secretsFilePath;
    private readonly object _sync = new();
    private Dictionary<string, string>? _cache;

    public string? LastLoadWarning { get; private set; }

    public DpapiSecretStore(string secretsFilePath)
    {
        _secretsFilePath = secretsFilePath;
    }

    public string? GetSecret(string key)
    {
        lock (_sync)
        {
            var dict = LoadLocked();
            return dict.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val)
                ? val
                : null;
        }
    }

    public bool HasSecret(string key) => !string.IsNullOrWhiteSpace(GetSecret(key));

    public void SetSecret(string key, string value)
    {
        lock (_sync)
        {
            var dict = LoadLocked();
            if (string.IsNullOrWhiteSpace(value))
            {
                dict.Remove(key);
            }
            else
            {
                dict[key] = value.Trim();
            }

            SaveLocked(dict);
            LastLoadWarning = null;
        }
    }

    public void RemoveSecret(string key)
    {
        lock (_sync)
        {
            var dict = LoadLocked();
            if (dict.Remove(key))
            {
                SaveLocked(dict);
            }
        }
    }

    private Dictionary<string, string> LoadLocked()
    {
        if (_cache is not null)
        {
            return _cache;
        }

        if (!File.Exists(_secretsFilePath))
        {
            _cache = new Dictionary<string, string>(StringComparer.Ordinal);
            return _cache;
        }

        try
        {
            var protectedBytes = File.ReadAllBytes(_secretsFilePath);
            if (protectedBytes.Length == 0)
            {
                _cache = new Dictionary<string, string>(StringComparer.Ordinal);
                return _cache;
            }

            var plainBytes = ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.CurrentUser);
            var json = Encoding.UTF8.GetString(plainBytes);
            _cache = JsonSerializer.Deserialize<Dictionary<string, string>>(json)
                     ?? new Dictionary<string, string>(StringComparer.Ordinal);
            LastLoadWarning = null;
        }
        catch (CryptographicException)
        {
            // Expected if portable folder was moved to a different Windows user or PC.
            _cache = new Dictionary<string, string>(StringComparer.Ordinal);
            LastLoadWarning = "別のWindowsアカウントまたはPCで暗号化された認証情報ファイルのため復号できませんでした。必要に応じて設定画面から再入力してください。";
        }
        catch (Exception ex)
        {
            _cache = new Dictionary<string, string>(StringComparer.Ordinal);
            LastLoadWarning = $"認証情報ファイルの読み込みに失敗しました: {ex.Message}";
        }

        return _cache;
    }

    private void SaveLocked(Dictionary<string, string> dict)
    {
        var dir = Path.GetDirectoryName(_secretsFilePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        if (dict.Count == 0)
        {
            if (File.Exists(_secretsFilePath))
            {
                File.Delete(_secretsFilePath);
            }
            return;
        }

        var json = JsonSerializer.Serialize(dict);
        var plainBytes = Encoding.UTF8.GetBytes(json);
        var protectedBytes = ProtectedData.Protect(plainBytes, Entropy, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(_secretsFilePath, protectedBytes);
    }
}
