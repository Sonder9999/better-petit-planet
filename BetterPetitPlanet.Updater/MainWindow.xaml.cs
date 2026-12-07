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

    private string? _manifestSource;
    private ReleaseManifest? _loadedManifest;
    private string? _manifestBaseDirectory;
    private CancellationTokenSource? _workCts;
    private bool _isBusy;
    private bool _isCompleted;

    public MainWindow(UpdaterArguments args)
    {
        _args = args;
        _manifestSource = ResolveInitialManifestSource(args.ManifestSource);
        InitializeComponent();

        TargetDirTextBox.Text = args.TargetDirectory;
        MirrorCheckBox.IsChecked = args.UseMirror;

        if (args.IsUpdateMode)
        {
            ModeTitleText.Text = "正在更新 BetterPetitPlanet";
            SubtitleText.Text = "等待主程序退出后自动覆盖更新，保留 config 配置与自定义曲谱";
            TargetDirTextBox.IsEnabled = false;
            BrowseDirButton.IsEnabled = false;
            ShortcutCheckBox.IsChecked = false;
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
                CustomMirror: _args.CustomMirror);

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
            MirrorCheckBox.IsEnabled = !busy;
        }

        CancelButton.Content = busy ? "取消" : "关闭";
        if (busy)
        {
            ActionButton.IsEnabled = false;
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
        if (_isCompleted)
        {
            LaunchMainAppAndClose(TargetDirTextBox.Text.Trim());
            return;
        }

        await RunInstallOrUpdateAsync();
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
