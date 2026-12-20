using System.Diagnostics;
using System.IO;
using System.Windows;
using BetterPetitPlanet.UpdateCore;
using Microsoft.Win32;
using Wpf.Ui.Controls;

namespace BetterPetitPlanet.Updater;

public partial class MainWindow : FluentWindow
{
    private readonly UpdaterArguments _args;
    private readonly ManifestClient _manifestClient = new();
    private readonly InstallApplier _installApplier = new();
    private readonly WindowsInstallation _windows = new();

    private string? _manifestSource;
    private ReleaseManifest? _loadedManifest;
    private string? _manifestBaseDirectory;
    private CancellationTokenSource? _workCts;
    private bool _isBusy;
    private bool _isCompleted;

    public MainWindow(UpdaterArguments args)
    {
        _args = args;
        InitializeComponent();

        TargetDirTextBox.Text = args.TargetDirectory;
        MirrorCheckBox.IsChecked = args.UseMirror;

        if (args.IsUninstallMode)
        {
            Title = "BetterPetitPlanet 卸载程序";
            ModeTitleText.Text = "卸载 BetterPetitPlanet";
            SubtitleText.Text = "将移除应用程序、快捷方式和 Windows 卸载记录";
            VersionBadge.Visibility = BrowseDirButton.Visibility = Visibility.Collapsed;
            OptionsCard.Visibility = ReleaseNotesCard.Visibility = Visibility.Collapsed;
            UninstallCard.Visibility = Visibility.Visible;
            TargetDirTextBox.IsReadOnly = true;
            TargetDirTextBox.TextWrapping = TextWrapping.Wrap;
            TargetDirTextBox.TextAlignment = TextAlignment.Left;
            TargetDirTextBox.ToolTip = args.TargetDirectory;
            FooterHintText.Text = "请先退出 BetterPetitPlanet";
            CancelButton.Content = "取消";
            ActionButton.Content = "确认卸载";
            ActionButton.Icon = new SymbolIcon(SymbolRegular.Delete24);
            ActionButton.IsEnabled = true;
            Closing += (_, e) =>
            {
                if (!_isBusy) return;
                e.Cancel = true;
                _workCts?.Cancel();
            };
            return;
        }

        _manifestSource = ResolveInitialManifestSource(args.ManifestSource);
        if (args.IsUpdateMode)
        {
            ModeTitleText.Text = "正在更新 BetterPetitPlanet";
            SubtitleText.Text = "等待主程序退出后自动覆盖更新，保留 config 配置与自定义曲谱";
            TargetDirTextBox.IsEnabled = false;
            BrowseDirButton.IsEnabled = false;
            ShortcutCheckBox.IsChecked = false;
            StartMenuShortcutCheckBox.IsChecked = false;
            OptionsCard.Visibility = Visibility.Collapsed;
            ActionButton.Content = "立即更新";
        }

        Loaded += MainWindow_Loaded;
    }

    private static string? ResolveInitialManifestSource(string? explicitSource)
    {
        if (!string.IsNullOrWhiteSpace(explicitSource))
        {
            return explicitSource;
        }

        // If a sibling manifest.json exists next to BetterPetitPlanet-Installer.exe, use it automatically.
        var exeDir = AppContext.BaseDirectory;
        if (!string.IsNullOrWhiteSpace(exeDir))
        {
            var siblingManifest = Path.Combine(exeDir, "manifest.json");
            if (File.Exists(siblingManifest))
            {
                return siblingManifest;
            }
        }

        return null;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        await LoadManifestAsync();
        if (_args.IsUpdateMode && _loadedManifest is not null)
        {
            await RunInstallOrUpdateAsync();
        }
    }

    private async Task LoadManifestAsync()
    {
        if (_isBusy) return;
        SetBusy(true, "正在检查更新清单...");
        _loadedManifest = null;
        _manifestBaseDirectory = null;

        try
        {
            var source = string.IsNullOrWhiteSpace(_manifestSource)
                ? ManifestClient.DefaultManifestUrl
                : _manifestSource;
            var useMirror = MirrorCheckBox.IsChecked == true;

            var (manifest, resolvedSource, notFound) = await _manifestClient.FetchManifestAsync(
                source, useMirror, _args.CustomMirror);

            if (notFound || manifest is null)
            {
                VersionBadgeText.Text = "未找到清单";
                ReleaseNotesText.Text =
                    "远端最新 Release 尚未包含 manifest.json。你可以等待新版发布，或点击上方「本地清单」选择本地生成的 manifest.json 进行测试。";
                ProgressStageText.Text = "等待可用的更新清单";
                ActionButton.IsEnabled = false;
                return;
            }

            _loadedManifest = manifest;
            if (ManifestClient.TryResolveLocalPath(resolvedSource, out var localPath))
            {
                _manifestBaseDirectory = Path.GetDirectoryName(localPath);
            }

            var cleanVer = manifest.Version.TrimStart('v', 'V');
            VersionBadgeText.Text = $"v{cleanVer}";
            ReleaseNotesText.Text = string.IsNullOrWhiteSpace(manifest.ReleaseNotes)
                ? $"已获取到 BetterPetitPlanet v{cleanVer}（来源：{resolvedSource}）"
                : manifest.ReleaseNotes;

            var isExistingInstall = File.Exists(Path.Combine(TargetDirTextBox.Text.Trim(), "BetterPetitPlanet.exe"));
            ActionButton.Content = _args.IsUpdateMode || isExistingInstall ? "开始更新" : "开始安装";
            ActionButton.IsEnabled = true;
            ProgressStageText.Text = "准备就绪";
            ProgressDetailText.Text = $"目标版本 v{cleanVer}";
        }
        catch (Exception ex)
        {
            VersionBadgeText.Text = "检查失败";
            ReleaseNotesText.Text = $"无法获取更新清单：{ex.Message}";
            ProgressStageText.Text = "检查失败";
            ActionButton.IsEnabled = false;
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task RunInstallOrUpdateAsync()
    {
        if (_isBusy || _loadedManifest is null) return;

        var targetDir = TargetDirTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(targetDir))
        {
            ReleaseNotesText.Text = "请先指定有效的安装目录。";
            return;
        }

        _workCts = new CancellationTokenSource();
        SetBusy(true, "正在准备...");
        _isCompleted = false;

        try
        {
            if (_args.WaitPid > 0)
            {
                ProgressStageText.Text = "等待主程序退出...";
                ProgressDetailText.Text = $"PID {_args.WaitPid}";
                await InstallApplier.WaitForProcessExitAsync(
                    _args.WaitPid, TimeSpan.FromSeconds(15), _workCts.Token);
            }

            var installOptions = new InstallOptions(
                TargetDirectory: targetDir,
                InstallOcrModels: OcrCheckBox.IsChecked == true,
                InstallSongs: SongsCheckBox.IsChecked == true,
                InstallMusicSkins: SkinsCheckBox.IsChecked == true,
                CreateDesktopShortcut: ShortcutCheckBox.IsChecked == true,
                UseMirror: MirrorCheckBox.IsChecked == true,
                CustomMirror: _args.CustomMirror,
                CreateStartMenuShortcut: !_args.IsUpdateMode && StartMenuShortcutCheckBox.IsChecked == true);

            var progress = new Progress<InstallProgress>(p =>
            {
                ProgressStageText.Text = p.Stage;
                ProgressDetailText.Text = p.Detail;
                InstallProgressBar.Value = p.OverallPercent;
            });

            await _installApplier.ApplyManifestAsync(
                _loadedManifest,
                installOptions,
                _manifestBaseDirectory,
                progress,
                _workCts.Token);

            var installedDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDir));
            DeployUninstallerBinary(installedDirectory);
            _windows.Register(installedDirectory, _loadedManifest.Version, updateOnly: _args.IsUpdateMode);

            _isCompleted = true;
            ActionButton.Content = "立即启动";
            ActionButton.Icon = new SymbolIcon(SymbolRegular.Play24);
            ActionButton.IsEnabled = true;
            FooterHintText.Text = $"已部署至 {targetDir}";

            if (_args.IsUpdateMode && _args.LaunchAfterComplete)
            {
                LaunchMainAppAndClose(targetDir);
            }
        }
        catch (OperationCanceledException)
        {
            ProgressStageText.Text = "已取消";
            ProgressDetailText.Text = string.Empty;
            ActionButton.IsEnabled = _loadedManifest is not null;
        }
        catch (Exception ex)
        {
            ProgressStageText.Text = "安装/更新失败";
            ProgressDetailText.Text = string.Empty;
            ReleaseNotesText.Text = $"执行失败：{ex.Message}";
            ActionButton.IsEnabled = _loadedManifest is not null;
        }
        finally
        {
            _workCts?.Dispose();
            _workCts = null;
            SetBusy(false);
        }
    }

    private void LaunchMainAppAndClose(string targetDir)
    {
        var exePath = Path.Combine(targetDir, "BetterPetitPlanet.exe");
        if (File.Exists(exePath))
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                WorkingDirectory = targetDir,
                UseShellExecute = true
            });
        }

        Close();
    }

    private void SetBusy(bool busy, string? stageText = null)
    {
        _isBusy = busy;
        if (!string.IsNullOrWhiteSpace(stageText))
        {
            ProgressStageText.Text = stageText;
        }

        if (!_args.IsUpdateMode)
        {
            TargetDirTextBox.IsEnabled = !busy;
            BrowseDirButton.IsEnabled = !busy;
            PickLocalManifestButton.IsEnabled = !busy;
            RefreshManifestButton.IsEnabled = !busy;
            OcrCheckBox.IsEnabled = !busy;
            SongsCheckBox.IsEnabled = !busy;
            SkinsCheckBox.IsEnabled = !busy;
            ShortcutCheckBox.IsEnabled = !busy;
            StartMenuShortcutCheckBox.IsEnabled = !busy;
            MirrorCheckBox.IsEnabled = !busy;
        }

        CancelButton.Content = busy ? "取消" : "关闭";
        if (busy)
        {
            ActionButton.IsEnabled = false;
        }
    }

    private static void DeployUninstallerBinary(string installedDirectory)
    {
        try
        {
            var currentExe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(currentExe)) return;

            var dest = Path.Combine(installedDirectory, "Uninstall.exe");
            if (!string.Equals(Path.GetFullPath(currentExe), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(currentExe, dest, overwrite: true);
            }

            var legacyUpdater = Path.Combine(installedDirectory, "BetterPetitPlanet.Updater.exe");
            if (File.Exists(legacyUpdater) &&
                !string.Equals(Path.GetFullPath(currentExe), Path.GetFullPath(legacyUpdater), StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(legacyUpdater);
            }
        }
        catch
        {
            // Ignore self-copy errors (e.g. locked file); existing Uninstall.exe remains usable.
        }
    }

    private void BrowseDirButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择 BetterPetitPlanet 安装目录",
            InitialDirectory = Directory.Exists(TargetDirTextBox.Text) ? TargetDirTextBox.Text : null
        };
        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            TargetDirTextBox.Text = dialog.FolderName;
        }
    }

    private async void PickLocalManifestButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择本地 manifest.json",
            Filter = "更新清单 (manifest.json)|manifest.json|JSON 文件 (*.json)|*.json"
        };
        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FileName))
        {
            _manifestSource = dialog.FileName;
            await LoadManifestAsync();
        }
    }

    private async void RefreshManifestButton_Click(object sender, RoutedEventArgs e)
    {
        await LoadManifestAsync();
    }

    private async void ActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_args.IsUninstallMode)
        {
            await RunUninstallAsync();
            return;
        }

        if (_isCompleted)
        {
            LaunchMainAppAndClose(TargetDirTextBox.Text.Trim());
            return;
        }

        await RunInstallOrUpdateAsync();
    }

    private async Task RunUninstallAsync()
    {
        if (_isBusy) return;
        _isBusy = true;
        ActionButton.IsEnabled = RemoveUserDataCheckBox.IsEnabled = false;
        InstallProgressBar.IsIndeterminate = true;
        ProgressStageText.Text = "正在检查安装目录，等待主程序退出…";
        using var cancellation = new CancellationTokenSource();
        _workCts = cancellation;
        try
        {
            var plan = new UninstallPlan(_args.TargetDirectory, RemoveUserDataCheckBox.IsChecked == true);
            TargetDirTextBox.Text = plan.TargetDirectory;
            await plan.WaitForExitAsync(_args.WaitPid, TimeSpan.FromSeconds(30), cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();

            // Once removal starts, closing the window must not interrupt it halfway.
            _workCts = null;
            CancelButton.IsEnabled = false;
            ProgressStageText.Text = "正在卸载…";
            await Task.Run(() => _windows.Uninstall(plan));

            InstallProgressBar.Value = 100;
            ProgressStageText.Text = "卸载完成";
            FooterHintText.Text = "关闭窗口后将移除卸载程序";
            UninstallMessage.Text = plan.RemoveUserData
                ? "已删除个人配置与本地数据。"
                : "已保留安装目录中的 config 和 data 文件夹。";
            RemoveUserDataCheckBox.Visibility = ActionButton.Visibility = Visibility.Collapsed;
            CancelButton.Content = "关闭";
        }
        catch (OperationCanceledException)
        {
            ProgressStageText.Text = "已取消，未删除文件";
        }
        catch (Exception ex)
        {
            ProgressStageText.Text = "卸载未完成";
            UninstallMessage.Text = ex.Message;
        }
        finally
        {
            _isBusy = false;
            _workCts = null;
            InstallProgressBar.IsIndeterminate = false;
            CancelButton.IsEnabled = ActionButton.IsEnabled = RemoveUserDataCheckBox.IsEnabled = true;
        }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
        {
            _workCts?.Cancel();
        }
        else
        {
            Close();
        }
    }
}
