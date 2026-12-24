using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using AIBlogGarden.Update;

namespace AIBlogGarden;

public partial class MainWindow
{
    private bool _checkingUpdate;

    private async Task CheckForAppUpdateAsync(bool automatic)
    {
        if (_checkingUpdate || App.IsProbe)
        {
            return;
        }

        if (App.Installation is not { } installation || App.ReleaseProfile is not { } profile)
        {
            if (!automatic)
            {
                MessageBox.Show(
                    this,
                    $"現在のバージョン: {App.Version}\n\n自動アップデートは署名付きポータブル配布版をトップフォルダの AIBlogGarden.exe から起動した場合に利用できます。",
                    "アプリの更新",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            return;
        }

        _checkingUpdate = true;
        _viewModel.IsCheckingUpdate = true;
        _viewModel.UpdateStatusMessage = "GitHub Releases で新しいバージョンを確認しています...";
        bool approved = false;
        var token = _windowLifetime.Token;

        try
        {
            using var updates = new GitHubUpdates(profile);
            var candidate = await updates.CheckAsync(Version.Parse(App.Version), token);
            if (candidate is null)
            {
                _viewModel.UpdateStatusMessage = $"最新バージョンです ({App.Version})";
                if (!automatic)
                {
                    await WaitForIdleAsync(token);
                    MessageBox.Show(
                        this,
                        $"お使いの AIBlogGarden ({App.Version}) は最新です。",
                        "アプリの更新",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                }
                return;
            }

            await WaitForIdleAsync(token);
            string notesSection = string.IsNullOrWhiteSpace(candidate.Notes)
                ? string.Empty
                : $"\n\n--- リリースノート ---\n{candidate.Notes}";

            approved = MessageBox.Show(
                this,
                $"AIBlogGarden の新しいバージョンが公開されています。\n\n現在: {App.Version}\n最新: {candidate.Version}{notesSection}\n\n更新をダウンロードして適用しますか？（既存の記事・イラスト・設定・認証情報・WebView2データは保持されます）",
                "アプリの更新",
                MessageBoxButton.OKCancel,
                MessageBoxImage.Question,
                MessageBoxResult.Cancel) == MessageBoxResult.OK;

            if (!approved)
            {
                _viewModel.UpdateStatusMessage = $"{candidate.Version} の更新をスキップしました。";
                return;
            }

            _viewModel.UpdateStatusMessage = $"{candidate.Version} をダウンロード・署名検証しています...";
            ValidateUpdateDataBoundary(installation);
            await Task.Run(() => updates.StageAsync(candidate, installation, token), token);

            _viewModel.UpdateStatusMessage = "進行中の処理が完了するのを待っています...";
            await WaitForIdleAsync(token);

            IsEnabled = false;
            try
            {
                ValidateUpdateDataBoundary(installation);
            }
            finally
            {
                IsEnabled = true;
            }

            token.ThrowIfCancellationRequested();
            _viewModel.UpdateStatusMessage = $"{candidate.Version} を適用するため再起動します...";
            App.ExitForUpdate = true;
            Close();

            if (!_windowLifetime.IsCancellationRequested)
            {
                App.ExitForUpdate = false;
                MessageBox.Show(
                    this,
                    "設定や原稿の保存を完了できなかったため更新の適用を中止しました。ファイルの状態を確認してから再試行してください。",
                    "アプリの更新",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception error) when (IsUpdateOperationError(error))
        {
            string message = error is OperationCanceledException
                ? "更新サーバーへの接続がタイムアウトしました。"
                : error.Message;
            _viewModel.UpdateStatusMessage = $"更新エラー: {message}";

            if (IsLoaded && (!automatic || approved))
            {
                try
                {
                    await WaitForIdleAsync(token);
                    MessageBox.Show(
                        this,
                        $"アプリの更新を完了できませんでした。\n\n{message}",
                        "アプリの更新エラー",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                }
            }
        }
        finally
        {
            _checkingUpdate = false;
            _viewModel.IsCheckingUpdate = false;
        }
    }

    private void ValidateUpdateDataBoundary(AIBlogGarden.Update.UpdateLayout installation)
    {
        if (AIBlogGarden.Update.UpdateLayout.PathsOverlap(_viewModel.Paths.DataDirectory, installation.AppDirectory))
        {
            throw new IOException($"更新管理フォルダ ({installation.AppDirectory}) とユーザーデータフォルダ ({_viewModel.Paths.DataDirectory}) が重複しているため更新を中止しました。");
        }
    }

    private bool CanPresentUpdate() =>
        IsLoaded &&
        IsEnabled &&
        !_viewModel.IsBusy &&
        !_viewModel.IsAutoPublishOrScheduleRunning &&
        !OwnedWindows.OfType<Window>().Any(w => w.IsVisible) &&
        IsWindowEnabled(new WindowInteropHelper(this).Handle);

    private async Task WaitForIdleAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        while (!CanPresentUpdate())
        {
            await Task.Delay(300, token);
        }
    }

    private static bool IsUpdateOperationError(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidDataException or
            ArgumentException or System.ComponentModel.Win32Exception or JsonException or
            InvalidOperationException or HttpRequestException or OperationCanceledException or KeyNotFoundException;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowEnabled(IntPtr window);
}
