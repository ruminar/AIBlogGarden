using System.Text;
using System.Text.Json;

namespace AIBlogGarden.Update;

public sealed record InstallationState(string Current, string? Previous = null, string[]? Obsolete = null);
public sealed record PendingUpdate(string Version, string WorkDirectory);

public sealed class UpdateLayout
{
    public const int ApplyExitCode = 73;

    public string Root { get; }
    public string AppDirectory => Path.Combine(Root, "app");
    public string Data => Path.Combine(Root, "data");
    public string Versions => Path.Combine(AppDirectory, "versions");
    public string UpdateDirectory => Path.Combine(AppDirectory, "update");
    public string Launcher => Path.Combine(Root, "AIBlogGarden.exe");
    public string LauncherBackup => Path.Combine(UpdateDirectory, "previous-launcher.exe");
    public string StatePath => Path.Combine(UpdateDirectory, "installation.json");
    public string PendingPath => Path.Combine(UpdateDirectory, "pending.json");
    public string AttemptPath => Path.Combine(UpdateDirectory, "attempt.json");

    public UpdateLayout(string root) => Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));

    public string VersionDirectory(string version)
    {
        if (UpdatePackage.ParseVersion(version) is null)
        {
            throw new InvalidDataException("バージョンフォルダ名が不正です。");
        }
        return Path.Combine(Versions, version);
    }

    public string ApplicationPath(string version) => Path.Combine(VersionDirectory(version), "AIBlogGarden.exe");

    public void EnsureUpdateDirectories()
    {
        RequireDirectory(Root);
        RequireDirectory(AppDirectory);
        RequireDirectory(Versions);
        EnsureDirectory(UpdateDirectory);
    }

    public string NewWorkDirectory()
    {
        EnsureUpdateDirectories();
        string path = Path.Combine(UpdateDirectory, $"stage-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        RequireDirectory(path);
        File.WriteAllText(Path.Combine(path, ".update-work"), Path.GetFileName(path));
        return path;
    }

    public string WorkDirectory(string name)
    {
        if (name.Length != 38 ||
            !name.StartsWith("stage-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(name[6..], "N", out _))
        {
            throw new InvalidDataException("更新作業フォルダ名が不正です。");
        }
        return Path.Combine(UpdateDirectory, name);
    }

    public void DeleteWorkDirectory(string path)
    {
        if (!PathEquals(path, WorkDirectory(Path.GetFileName(path))))
        {
            throw new InvalidDataException("許可された更新作業領域外のフォルダは削除できません。");
        }

        if (!Exists(path))
        {
            return;
        }

        RequireDirectory(path);
        if (!Encoding.UTF8.GetString(ReadSmallFile(Path.Combine(path, ".update-work")))
            .Equals(Path.GetFileName(path), StringComparison.Ordinal))
        {
            throw new IOException($"アップデータが作成した作業フォルダではありません: {path}");
        }

        DeleteOwnedTree(path);
    }

    public void WriteState(InstallationState state) => WriteAtomic(StatePath, state);

    public void WritePending(PendingUpdate pending)
    {
        if (Exists(AttemptPath))
        {
            throw new IOException("前回の更新の後処理が完了していません。アプリを再起動してからお試しください。");
        }

        var old = Read<PendingUpdate>(PendingPath);
        WriteAtomic(PendingPath, pending);
        if (old is { WorkDirectory: not null } && old.WorkDirectory != pending.WorkDirectory)
        {
            try { DeleteWorkDirectory(WorkDirectory(old.WorkDirectory)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { }
        }
    }

    public static bool PathEquals(string first, string second) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(first))
            .Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)), StringComparison.OrdinalIgnoreCase);

    public static bool PathsOverlap(string first, string second)
    {
        string a = Path.TrimEndingDirectorySeparator(Path.GetFullPath(first));
        string b = Path.TrimEndingDirectorySeparator(Path.GetFullPath(second));
        return a.Equals(b, StringComparison.OrdinalIgnoreCase) ||
               a.StartsWith(b + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
               b.StartsWith(a + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    public static void RequireDirectory(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
        {
            throw new IOException($"通常のフォルダが必要です（シンボリックリンク等は不可）: {path}");
        }
    }

    public static void RequireFile(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
        {
            throw new IOException($"通常のファイルが必要です（シンボリックリンク等は不可）: {path}");
        }
    }

    public static void EnsureDirectory(string path)
    {
        Directory.CreateDirectory(path);
        RequireDirectory(path);
    }

    public static T? Read<T>(string path)
    {
        if (!Exists(path))
        {
            return default;
        }
        return JsonSerializer.Deserialize<T>(ReadSmallFile(path), UpdatePackage.Json)
               ?? throw new InvalidDataException($"更新状態ファイルを読み取れませんでした: {path}");
    }

    public static byte[] ReadSmallFile(string path)
    {
        RequireFile(path);
        using var stream = File.OpenRead(path);
        if (stream.Length > 1024 * 1024)
        {
            throw new InvalidDataException($"更新状態ファイルのサイズが大きすぎます: {path}");
        }
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    public static void WriteAtomic<T>(string path, T data)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, data, UpdatePackage.Json);
                stream.Flush(flushToDisk: true);
            }

            if (Exists(path))
            {
                RequireFile(path);
                File.Replace(temporary, path, null);
            }
            else
            {
                File.Move(temporary, path);
            }
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public static bool Exists(string path)
    {
        try
        {
            File.GetAttributes(path);
            return true;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    public static void DeleteOwnedTree(string path)
    {
        if (!Exists(path))
        {
            return;
        }

        RequireDirectory(path);
        foreach (string child in Directory.EnumerateFileSystemEntries(path))
        {
            var attributes = File.GetAttributes(child);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException($"リンクを含む更新作業フォルダは削除できません: {child}");
            }

            if ((attributes & FileAttributes.Directory) != 0)
            {
                DeleteOwnedTree(child);
            }
            else
            {
                File.Delete(child);
            }
        }

        Directory.Delete(path, recursive: false);
    }
}
