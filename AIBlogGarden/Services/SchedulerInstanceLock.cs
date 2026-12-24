using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace AIBlogGarden.Services;

/// <summary>
/// Prevents multiple instances running against the same portable data/ directory from
/// executing scheduled or automated publish jobs concurrently.
/// Never writes or creates locks in read-only probe mode.
/// </summary>
public sealed class SchedulerInstanceLock : IDisposable
{
    private FileStream? _lockFileStream;
    private Mutex? _namedMutex;
    private bool _ownsMutex;
    private bool _disposed;

    public bool IsAcquired { get; private set; }
    public string? ConflictMessage { get; private set; }

    public static SchedulerInstanceLock TryAcquire(PortablePathService paths, bool readOnlyProbe = false)
    {
        var instance = new SchedulerInstanceLock();
        if (readOnlyProbe)
        {
            return instance;
        }

        try
        {
            paths.EnsureDirectories();
            var normalizedDataPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(paths.DataDirectory))
                .ToLowerInvariant();
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedDataPath))).ToLowerInvariant();
            var mutexName = $"Local\\AIBlogGarden_Scheduler_{hash[..24]}";

            var mutex = new Mutex(initiallyOwned: false, mutexName);
            bool acquiredMutex;
            try
            {
                acquiredMutex = mutex.WaitOne(0, exitContext: false);
            }
            catch (AbandonedMutexException)
            {
                acquiredMutex = true;
            }

            if (!acquiredMutex)
            {
                mutex.Dispose();
                instance.ConflictMessage = "同じデータフォルダの AIBlogGarden がすでに起動中です。多重実行による二重投稿を防ぐため、このウィンドウではタイマー投稿および自動投稿を無効化しています。";
                return instance;
            }

            try
            {
                var stream = new FileStream(
                    paths.SchedulerLockFilePath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None);

                var info = Encoding.UTF8.GetBytes($"pid={Environment.ProcessId};started={DateTimeOffset.Now:O}\n");
                stream.SetLength(0);
                stream.Write(info, 0, info.Length);
                stream.Flush(flushToDisk: true);

                instance._namedMutex = mutex;
                instance._ownsMutex = true;
                instance._lockFileStream = stream;
                instance.IsAcquired = true;
                return instance;
            }
            catch (IOException)
            {
                try { mutex.ReleaseMutex(); } catch { }
                mutex.Dispose();
                instance.ConflictMessage = "同じデータフォルダの AIBlogGarden がすでに起動中です。多重実行による二重投稿を防ぐため、このウィンドウではタイマー投稿および自動投稿を無効化しています。";
                return instance;
            }
        }
        catch (Exception ex)
        {
            instance.ConflictMessage = $"多重起動ロックの取得に失敗したため、安全のためタイマー投稿を無効化しました: {ex.Message}";
            return instance;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        IsAcquired = false;

        try { _lockFileStream?.Dispose(); } catch { }
        _lockFileStream = null;

        if (_namedMutex is not null)
        {
            if (_ownsMutex)
            {
                try { _namedMutex.ReleaseMutex(); } catch { }
                _ownsMutex = false;
            }
            try { _namedMutex.Dispose(); } catch { }
            _namedMutex = null;
        }
    }
}
