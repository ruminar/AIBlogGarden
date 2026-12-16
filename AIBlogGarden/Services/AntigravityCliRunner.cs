using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AIBlogGarden.Models;

namespace AIBlogGarden.Services;

public sealed class AntigravityRunOptions
{
    public string? ModelOverride { get; set; }
    public string? EffortOverride { get; set; }
    public string? JsonSchemaContent { get; set; }
    public string? IsolatedWorkingDirectory { get; set; }
    public bool TextOnlyStrictMode { get; set; } = true;
    public bool AllowImageGenerationTools { get; set; }
    public int? TimeoutSecondsOverride { get; set; }
}

public sealed class AntigravityCliResult
{
    public bool Success { get; set; }
    public string Status { get; set; } = string.Empty;
    public string ConversationId { get; set; } = string.Empty;
    public string ResponseText { get; set; } = string.Empty;
    public string? StructuredOutputJson { get; set; }
    public double DurationSeconds { get; set; }
    public int TotalTokens { get; set; }
    public string RawStdOut { get; set; } = string.Empty;
    public string RawStdErr { get; set; } = string.Empty;
    public int ExitCode { get; set; }
    public string? ErrorMessage { get; set; }
}

/// <summary>
/// Invokes the locally installed Antigravity CLI (`agy`) non-interactively using official headless
/// `--input-format stream-json --output-format stream-json` mode on the user's Google AI Pro
/// subscription quota, strictly scoped to an isolated dedicated CLI working directory.
/// </summary>
public sealed class AntigravityCliRunner
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly PortablePathService _paths;

    public AntigravityCliRunner(PortablePathService paths)
    {
        _paths = paths;
    }

    public string? ResolveExecutable(string configuredExecutable)
    {
        var candidate = string.IsNullOrWhiteSpace(configuredExecutable) ? "agy" : configuredExecutable.Trim();

        if (Path.IsPathRooted(candidate))
        {
            return File.Exists(candidate) ? candidate : null;
        }

        var searchDirs = new List<string>();

        // 1. Official Windows default install path: %LOCALAPPDATA%\agy\bin\agy.exe
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            searchDirs.Add(Path.Combine(localAppData, "agy", "bin"));
        }

        // 2. PATH directories
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        searchDirs.AddRange(pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        // 3. Common user local bin fallback
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            searchDirs.Add(Path.Combine(userProfile, ".local", "bin"));
        }

        var namesToCheck = Path.HasExtension(candidate)
            ? new[] { candidate }
            : new[] { $"{candidate}.exe", $"{candidate}.cmd", $"{candidate}.bat", candidate };

        foreach (var dir in searchDirs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            {
                continue;
            }

            foreach (var name in namesToCheck)
            {
                var full = Path.Combine(dir, name);
                if (File.Exists(full))
                {
                    return full;
                }
            }
        }

        return null;
    }

    public async Task<CliDiagnosticResult> DiagnoseAsync(AppSettings settings, CancellationToken ct = default)
    {
        _paths.EnsureDirectories();
        var resolved = ResolveExecutable(settings.AntigravityCliExecutable);
        if (string.IsNullOrWhiteSpace(resolved))
        {
            return new CliDiagnosticResult
            {
                IsAvailable = false,
                IsAuthenticated = false,
                Message = $"Antigravity CLI ('{settings.AntigravityCliExecutable}') が見つかりませんでした。\n" +
                          $"既定のインストール先 (%LOCALAPPDATA%\\agy\\bin\\agy.exe) または PATH を確認してください。\n" +
                          $"導入コマンド: irm https://antigravity.google/cli/install.ps1 | iex"
            };
        }

        var workDir = _paths.CliWorkspaceDirectory;

        // 1. Version
        var versionRes = await RunRawProcessAsync(resolved, ["--version"], null, workDir, 20, stripApiKeys: true, ct);
        var versionText = !string.IsNullOrWhiteSpace(versionRes.RawStdOut)
            ? versionRes.RawStdOut.Trim()
            : versionRes.RawStdErr.Trim();

        if (versionRes.ExitCode != 0 && string.IsNullOrWhiteSpace(versionText))
        {
            return new CliDiagnosticResult
            {
                IsAvailable = false,
                ResolvedExecutable = resolved,
                Message = $"Antigravity CLI の起動に失敗しました (終了コード {versionRes.ExitCode}): {versionRes.RawStdErr.Trim()}"
            };
        }

        // 2. Authentication status (`agy login --status` exits 0 if signed in, 1 otherwise)
        var loginRes = await RunRawProcessAsync(resolved, ["login", "--status"], null, workDir, 20, stripApiKeys: true, ct);
        var isAuthenticated = loginRes.ExitCode == 0;
        var loginDetail = !string.IsNullOrWhiteSpace(loginRes.RawStdOut)
            ? loginRes.RawStdOut.Trim()
            : loginRes.RawStdErr.Trim();

        // 3. Usage / quota summary (`agy usage`)
        var usageSummary = string.Empty;
        var models = new List<string>();
        if (isAuthenticated)
        {
            var usageRes = await RunRawProcessAsync(resolved, ["usage"], null, workDir, 25, stripApiKeys: true, ct);
            if (usageRes.ExitCode == 0 && !string.IsNullOrWhiteSpace(usageRes.RawStdOut))
            {
                usageSummary = usageRes.RawStdOut.Trim();
            }

            var modelsRes = await RunRawProcessAsync(resolved, ["models"], null, workDir, 25, stripApiKeys: true, ct);
            if (modelsRes.ExitCode == 0 && !string.IsNullOrWhiteSpace(modelsRes.RawStdOut))
            {
                models = ParseModelsList(modelsRes.RawStdOut);
            }
        }

        var msg = new StringBuilder();
        msg.AppendLine($"Antigravity CLI を検出しました: v{versionText} ({resolved})");
        if (isAuthenticated)
        {
            msg.AppendLine($"ログイン状態: サインイン済み（Google AI サブスクリプション枠利用可能）");
            if (!string.IsNullOrWhiteSpace(usageSummary))
            {
                msg.AppendLine("クォータ残量:");
                msg.AppendLine(usageSummary);
            }
            if (models.Count > 0)
            {
                msg.AppendLine($"利用可能モデル数: {models.Count}件");
            }
        }
        else
        {
            msg.AppendLine($"ログイン状態: 未サインイン ({loginDetail})");
            msg.AppendLine("PowerShell等で `agy login` を実行して Google AI Pro アカウントでログインしてください。");
        }

        return new CliDiagnosticResult
        {
            IsAvailable = true,
            IsAuthenticated = isAuthenticated,
            ResolvedExecutable = resolved,
            VersionInfo = versionText,
            UsageSummary = usageSummary,
            AvailableModels = models,
            Message = msg.ToString().Trim()
        };
    }

    /// <summary>
    /// Runs a single headless prompt via Antigravity CLI stream-json protocol inside an isolated
    /// directory under data/cli-workspace/. Never injects or falls back to pay-as-you-go API keys.
    /// </summary>
    public async Task<AntigravityCliResult> RunPromptAsync(
        AppSettings settings,
        string prompt,
        AntigravityRunOptions? options = null,
        CancellationToken ct = default)
    {
        options ??= new AntigravityRunOptions();
        var resolved = ResolveExecutable(settings.AntigravityCliExecutable);
        if (string.IsNullOrWhiteSpace(resolved))
        {
            return new AntigravityCliResult
            {
                Success = false,
                Status = "ERROR",
                ExitCode = -1,
                ErrorMessage = $"Antigravity CLI ('{settings.AntigravityCliExecutable}') が見つかりません。設定画面でパスを確認するか、Antigravity CLI をインストールしてください（無断で従量課金APIへは切り替えません）。"
            };
        }

        var ownsJobDir = string.IsNullOrWhiteSpace(options.IsolatedWorkingDirectory);
        var workDir = ownsJobDir
            ? _paths.CreateIsolatedCliJobDirectory(options.AllowImageGenerationTools ? "image" : "text")
            : options.IsolatedWorkingDirectory!;

        Directory.CreateDirectory(workDir);

        try
        {
            var timeoutSeconds = Math.Max(30, options.TimeoutSecondsOverride ?? settings.AiTimeoutSeconds);

            var args = new List<string>
            {
                "--input-format", "stream-json",
                "--output-format", "stream-json",
                "--disable-slash-commands",
                "--print-timeout", $"{timeoutSeconds}s"
            };

            var model = !string.IsNullOrWhiteSpace(options.ModelOverride)
                ? options.ModelOverride.Trim()
                : settings.AntigravityCliModel.Trim();
            if (!string.IsNullOrWhiteSpace(model))
            {
                args.Add("--model");
                args.Add(model);
            }

            var effort = !string.IsNullOrWhiteSpace(options.EffortOverride)
                ? options.EffortOverride.Trim()
                : settings.AntigravityCliEffort.Trim();
            if (!string.IsNullOrWhiteSpace(effort))
            {
                args.Add("--effort");
                args.Add(effort);
            }

            // Optional JSON schema file for guaranteed structured output
            if (!string.IsNullOrWhiteSpace(options.JsonSchemaContent))
            {
                var schemaPath = Path.Combine(workDir, "_schema.json");
                await File.WriteAllTextAsync(schemaPath, options.JsonSchemaContent, Utf8NoBom, ct);
                args.Add("--json-schema");
                args.Add(schemaPath);
            }

            // Session-only settings file restricting workspace access cleanly
            if (options.TextOnlyStrictMode && !options.AllowImageGenerationTools)
            {
                var sessionSettingsPath = Path.Combine(workDir, "_session_settings.json");
                await File.WriteAllTextAsync(
                    sessionSettingsPath,
                    """{"allowNonWorkspaceAccess":false,"toolPermission":"strict"}""",
                    Utf8NoBom,
                    ct);
                args.Add("--settings");
                args.Add(sessionSettingsPath);
                args.Add("--sandbox");
            }
            else if (options.AllowImageGenerationTools)
            {
                // Built-in image-generator subagent & writing output inside the isolated job directory
                // require non-interactive tool approval in headless print mode.
                args.Add("--dangerously-skip-permissions");
            }

            if (!string.IsNullOrWhiteSpace(settings.AntigravityCliExtraArgs))
            {
                args.AddRange(SplitArguments(settings.AntigravityCliExtraArgs));
            }

            var ndjsonLine = BuildStreamJsonUserMessage(prompt) + "\n";

            var raw = await RunRawProcessAsync(
                resolved,
                args,
                stdinText: ndjsonLine,
                workingDirectory: workDir,
                timeoutSeconds: timeoutSeconds + 15,
                stripApiKeys: true,
                ct: ct);

            var parsed = ParseHeadlessOutput(raw.RawStdOut, raw.RawStdErr, raw.ExitCode);
            return parsed;
        }
        finally
        {
            if (ownsJobDir)
            {
                try
                {
                    if (Directory.Exists(workDir))
                    {
                        Directory.Delete(workDir, recursive: true);
                    }
                }
                catch
                {
                    // Best-effort cleanup of isolated job directory
                }
            }
        }
    }

    public static string BuildStreamJsonUserMessage(string prompt)
    {
        var envelope = new
        {
            @event = "user",
            message = new
            {
                content = prompt
            }
        };
        return JsonSerializer.Serialize(envelope, CompactJsonOptions);
    }

    /// <summary>
    /// Parses both Antigravity CLI `--output-format stream-json` (NDJSON lines ending with `event: "result"`)
    /// and `--output-format json` (single JSON envelope).
    /// </summary>
    public static AntigravityCliResult ParseHeadlessOutput(string stdout, string stderr, int exitCode)
    {
        var result = new AntigravityCliResult
        {
            RawStdOut = stdout,
            RawStdErr = stderr,
            ExitCode = exitCode
        };

        if (!string.IsNullOrWhiteSpace(stdout))
        {
            var lines = stdout.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            // Scan from the bottom to find the terminal `result` event or single json envelope
            for (var i = lines.Length - 1; i >= 0; i--)
            {
                var line = lines[i];
                if (!line.StartsWith('{'))
                {
                    continue;
                }

                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    // stream-json terminal event: {"event":"result","result":{...}}
                    if (root.TryGetProperty("event", out var evProp) &&
                        string.Equals(evProp.GetString(), "result", StringComparison.OrdinalIgnoreCase) &&
                        root.TryGetProperty("result", out var resObj) &&
                        resObj.ValueKind == JsonValueKind.Object)
                    {
                        PopulateFromResultElement(resObj, result);
                        return FinalizeParsedResult(result);
                    }

                    // Single json envelope: {"conversation_id":"...","status":"SUCCESS","response":"..."}
                    if (root.TryGetProperty("status", out _) &&
                        (root.TryGetProperty("response", out _) || root.TryGetProperty("error", out _)))
                    {
                        PopulateFromResultElement(root, result);
                        return FinalizeParsedResult(result);
                    }
                }
                catch
                {
                    // Skip non-JSON diagnostic lines
                }
            }
        }

        // Fallback if output wasn't structured JSON
        if (exitCode == 0 && !string.IsNullOrWhiteSpace(stdout))
        {
            result.Success = true;
            result.Status = "SUCCESS";
            result.ResponseText = stdout.Trim();
            return result;
        }

        result.Success = false;
        result.Status = "ERROR";
        result.ErrorMessage = FormatFriendlyCliError(stderr, stdout, exitCode);
        return result;
    }

    private static void PopulateFromResultElement(JsonElement el, AntigravityCliResult target)
    {
        if (el.TryGetProperty("conversation_id", out var cid) && cid.ValueKind == JsonValueKind.String)
        {
            target.ConversationId = cid.GetString() ?? string.Empty;
        }

        if (el.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String)
        {
            target.Status = st.GetString() ?? string.Empty;
        }

        if (el.TryGetProperty("response", out var resp) && resp.ValueKind == JsonValueKind.String)
        {
            target.ResponseText = resp.GetString() ?? string.Empty;
        }

        if (el.TryGetProperty("structured_output", out var structured) &&
            structured.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined)
        {
            target.StructuredOutputJson = structured.GetRawText();
        }

        if (el.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String)
        {
            target.ErrorMessage = err.GetString();
        }

        if (el.TryGetProperty("duration_seconds", out var dur) && dur.TryGetDouble(out var d))
        {
            target.DurationSeconds = d;
        }

        if (el.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object &&
            usage.TryGetProperty("total_tokens", out var total) && total.TryGetInt32(out var t))
        {
            target.TotalTokens = t;
        }
    }

    private static AntigravityCliResult FinalizeParsedResult(AntigravityCliResult parsed)
    {
        var isSuccessStatus = string.Equals(parsed.Status, "SUCCESS", StringComparison.OrdinalIgnoreCase);
        if (isSuccessStatus && parsed.ExitCode == 0)
        {
            parsed.Success = true;
            return parsed;
        }

        parsed.Success = false;
        var rawErr = !string.IsNullOrWhiteSpace(parsed.ErrorMessage)
            ? parsed.ErrorMessage
            : parsed.RawStdErr;
        parsed.ErrorMessage = FormatFriendlyCliError(rawErr, parsed.ResponseText, parsed.ExitCode);
        return parsed;
    }

    private static string FormatFriendlyCliError(string? errText, string? fallbackOut, int exitCode)
    {
        var combined = $"{errText}\n{fallbackOut}".Trim();
        if (combined.Contains("authentication required", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("not logged in", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("unauthenticated", StringComparison.OrdinalIgnoreCase))
        {
            return "Antigravity CLI がサインインされていません。ターミナルで `agy login` を実行し、Google AI Pro アカウントでログインしてから再試行してください（無断で従量課金APIへは切り替えません）。";
        }

        if (combined.Contains("quota", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("resource_exhausted", StringComparison.OrdinalIgnoreCase))
        {
            return $"Google AI Pro サブスクリプション枠のクォータ上限またはレート制限に達しています。`agy usage` で残り枠とリセット時刻を確認してください（無断で従量課金APIへは切り替えません）。\n詳細: {Truncate(combined, 320)}";
        }

        if (combined.Contains("invalid model", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("not recognized as a known model", StringComparison.OrdinalIgnoreCase))
        {
            return $"指定された Antigravity CLI モデル名が無効です。設定画面のモデル指定を空欄にするか、`agy models` に表示されるモデルスラッグを指定してください。\n詳細: {Truncate(combined, 320)}";
        }

        return $"Antigravity CLI 実行エラー (終了コード {exitCode}): {Truncate(string.IsNullOrWhiteSpace(combined) ? "応答を取得できませんでした。" : combined, 400)}";
    }

    public static List<string> ParseModelsList(string modelsStdout)
    {
        var list = new List<string>();
        foreach (var rawLine in modelsStdout.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(line) ||
                line.StartsWith("Fetching", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("Available", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var tabIdx = line.IndexOf('\t');
            var slug = tabIdx > 0 ? line[..tabIdx].Trim() : line.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(slug) && !slug.Contains(' '))
            {
                list.Add(slug);
            }
        }
        return list;
    }

    public async Task<AntigravityCliResult> RunRawProcessAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        string? stdinText,
        string workingDirectory,
        int timeoutSeconds,
        bool stripApiKeys,
        CancellationToken ct)
    {
        Directory.CreateDirectory(workingDirectory);

        var isBatchScript = executablePath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
                            executablePath.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);

        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory,
            StandardInputEncoding = Utf8NoBom,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom
        };

        if (isBatchScript)
        {
            psi.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            psi.ArgumentList.Add("/d");
            psi.ArgumentList.Add("/s");
            psi.ArgumentList.Add("/c");
            var joinedArgs = string.Join(" ", arguments.Select(QuoteCmdArg));
            psi.ArgumentList.Add($"\"{executablePath}\" {joinedArgs}".Trim());
        }
        else
        {
            psi.FileName = executablePath;
            foreach (var arg in arguments)
            {
                psi.ArgumentList.Add(arg);
            }
        }

        psi.Environment["NO_COLOR"] = "1";
        psi.Environment["PYTHONIOENCODING"] = "utf-8";

        if (stripApiKeys)
        {
            // Prevent accidental pay-as-you-go API key pickup when running subscription CLI
            psi.Environment.Remove("GEMINI_API_KEY");
            psi.Environment.Remove("GOOGLE_API_KEY");
            psi.Environment.Remove("NANOBANANA_API_KEY");
        }

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            return new AntigravityCliResult
            {
                Success = false,
                Status = "ERROR",
                ExitCode = -1,
                ErrorMessage = $"Antigravity CLI プロセスの起動に失敗しました: {ex.Message}"
            };
        }

        if (stdinText is not null)
        {
            // Write raw UTF-8 bytes without BOM directly to BaseStream to avoid any BOM injection
            var bytes = Utf8NoBom.GetBytes(stdinText);
            await process.StandardInput.BaseStream.WriteAsync(bytes, ct);
            await process.StandardInput.BaseStream.FlushAsync(ct);
        }
        process.StandardInput.Close();

        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Ignore kill errors
            }

            return new AntigravityCliResult
            {
                Success = false,
                Status = ct.IsCancellationRequested ? "CANCELED" : "TIMEOUT",
                ExitCode = -1,
                ErrorMessage = ct.IsCancellationRequested
                    ? "処理がキャンセルされました。"
                    : $"Antigravity CLI の処理がタイムアウトしました（{timeoutSeconds}秒）。設定画面でタイムアウト時間を延長できます。"
            };
        }

        return new AntigravityCliResult
        {
            Success = process.ExitCode == 0,
            Status = process.ExitCode == 0 ? "SUCCESS" : "ERROR",
            ExitCode = process.ExitCode,
            RawStdOut = await stdoutTask,
            RawStdErr = await stderrTask
        };
    }

    private static string QuoteCmdArg(string arg)
    {
        if (string.IsNullOrEmpty(arg)) return "\"\"";
        if (!arg.Any(c => char.IsWhiteSpace(c) || c is '"' or '&' or '|' or '<' or '>' or '^')) return arg;
        return $"\"{arg.Replace("\"", "\\\"")}\"";
    }

    public static IEnumerable<string> SplitArguments(string raw)
    {
        var args = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;

        foreach (var ch in raw)
        {
            if (ch == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    args.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(ch);
            }
        }

        if (current.Length > 0)
        {
            args.Add(current.ToString());
        }

        return args;
    }

    private static string Truncate(string s, int max) =>
        string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..max] + "...";
}
