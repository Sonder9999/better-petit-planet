using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using BetterPetitPlanet.Core;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Localization;
using BetterPetitPlanet.Integrations.Update;
using Microsoft.Win32;

namespace BetterPetitPlanet.Updater;

public partial class MainWindow : Wpf.Ui.Controls.FluentWindow, IDisposable
{
    private readonly AppPathResolver _paths;
    private readonly UpdaterArguments _arguments;
    private readonly UpdateConfig _settings;
    private readonly ILocalizationService _localization;
    private readonly HttpClient _client;
    private readonly ManifestClient _manifests;
    private readonly WindowsInstallation _windows = new();
    private FetchedManifest? _release;
    private AppPathResolver? _launchTarget;
    private CancellationTokenSource? _work;
    private bool _closeAfterWork;
    private bool _uninstallCompleted;

    public MainWindow(AppPathResolver paths, UpdaterArguments arguments, UpdateConfig settings,
        ILocalizationService localization, HttpClient client)
    {
        InitializeComponent();
        _paths = paths;
        _arguments = arguments;
        _settings = settings;
        _localization = localization;
        _client = client;
        _manifests = new(paths, client);
        Language = System.Windows.Markup.XmlLanguage.GetLanguage(localization.UICulture.IetfLanguageTag);

        LoadTextResources();
        TargetBox.Text = arguments.TargetDirectory;

        if (arguments.IsUninstallMode)
        {
            Title = Text("Updater.Uninstall.Title");
            Heading.Text = Text("Updater.Uninstall.Heading");
            SubtitleText.Text = Text("Updater.Uninstall.Subtitle");
            FooterHintText.Text = Text("Updater.Uninstall.FooterHint");
            VersionBadge.Visibility = TargetBrowse.Visibility = Visibility.Collapsed;
            OptionsCard.Visibility = NotesCard.Visibility = Visibility.Collapsed;
            UninstallCard.Visibility = Visibility.Visible;
            TargetBox.IsReadOnly = true;
            TargetBox.ToolTip = arguments.TargetDirectory;
            StatusText.Text = Text("Updater.Ready");
            ApplyButton.Icon = new Wpf.Ui.Controls.SymbolIcon(Wpf.Ui.Controls.SymbolRegular.Delete24);
            UpdateControls();
            return;
        }

        Heading.SetResourceReference(System.Windows.Controls.TextBlock.TextProperty,
            arguments.IsUpdateMode ? "Updater.ModeUpdate" : "Updater.ModeInstall");
        if (arguments.IsUpdateMode)
        {
            DesktopShortcutBox.IsChecked = false;
            StartMenuShortcutBox.IsChecked = false;
        }

        ManifestBox.Text = arguments.ManifestSource ?? settings.ManifestSource ??
            (File.Exists(paths.AppPath("manifest.json")) ? paths.AppPath("manifest.json") : "");
        MirrorBox.IsChecked = arguments.UseMirrors ?? settings.UseMirrors;
        TargetBox.TextChanged += (_, _) => InvalidateRelease();
        ManifestBox.TextChanged += (_, _) => InvalidateRelease();
        MirrorBox.Checked += (_, _) => InvalidateRelease();
        MirrorBox.Unchecked += (_, _) => InvalidateRelease();
        UpdateControls();
        Loaded += async (_, _) =>
        {
            if (_arguments.IsUpdateMode || _arguments.HotDataOnly)
                await ApplyAsync(checkFirst: true);
            else
                await CheckAsync();
        };
    }

    private void LoadTextResources()
    {
        string[] keys =
        [
            "Updater.Title", "Updater.ModeInstall", "Updater.ModeUpdate", "Updater.DownloadHint",
            "Updater.TargetFolder", "Updater.TargetPlaceholder", "Updater.Browse",
            "Updater.ComponentsAndSource", "Updater.LocalManifestTooltip", "Updater.Check",
            "Updater.ManifestSource", "Updater.IncludeSongs", "Updater.IncludeMusicSkins", "Updater.UseMirrors",
            "Updater.CreateDesktopShortcut", "Updater.CreateStartMenuShortcut",
            "Updater.Uninstall.RemoveUserData", "Updater.Uninstall.KeepDataHint",
            "Updater.ReleaseNotes", "Updater.WaitingToStart", "Updater.KeepDataHint", "Updater.Close", "Updater.Apply"
        ];

        foreach (string key in keys)
            Resources[key] = Text(key);
    }

    private string Text(string key, IReadOnlyDictionary<string, object?>? values = null) =>
        _localization.GetString(key, values);

    private void InvalidateRelease()
    {
        _release = null;
        _launchTarget = null;
        VersionText.Text = NotesBox.Text = "";
        ProgressBar.Value = 0;
        StatusText.Text = Text("Updater.ReadyToCheck");
        UpdateControls();
    }

    private void UpdateControls()
    {
        bool idle = _work is null;
        if (_arguments.IsUninstallMode)
        {
            RemoveUserDataBox.IsEnabled = idle && !_uninstallCompleted;
            CancelButton.IsEnabled = idle || _work is not null;
            CancelButton.Content = Text(idle ? (_uninstallCompleted ? "Updater.Close" : "Updater.Cancel") : "Updater.Cancel");
            ApplyButton.Visibility = _uninstallCompleted ? Visibility.Collapsed : Visibility.Visible;
            ApplyButton.IsEnabled = idle && !_uninstallCompleted;
            ApplyButton.Content = Text("Updater.Uninstall.Confirm");
            return;
        }

        TargetBox.IsEnabled = TargetBrowse.IsEnabled = idle && !_arguments.IsUpdateMode;
        ManifestBox.IsEnabled = ManifestBrowse.IsEnabled = MirrorBox.IsEnabled = CheckButton.IsEnabled = idle;
        SongsBox.IsEnabled = SkinsBox.IsEnabled = idle && !_arguments.HotDataOnly;
        DesktopShortcutBox.IsEnabled = StartMenuShortcutBox.IsEnabled = idle && !_arguments.IsUpdateMode && !_arguments.HotDataOnly;
        CancelButton.Content = Text(idle ? "Updater.Close" : "Updater.Cancel");
        ApplyButton.IsEnabled = idle && (_release is not null || _launchTarget is not null);
        ApplyButton.Content = Text(_launchTarget is not null ? "Updater.Launch" :
            _arguments.HotDataOnly ? "Updater.ApplyDataPack" : "Updater.Apply");
    }

    private void BrowseTarget(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = Text("Updater.TargetFolder") };
        if (dialog.ShowDialog(this) == true)
            TargetBox.Text = dialog.FolderName;
    }

    private void BrowseManifest(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = Text("Updater.ManifestSource"),
            Filter = Text("Updater.JSONFiles") + "|*.json",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) == true)
            ManifestBox.Text = dialog.FileName;
    }

    private async void CheckRelease(object sender, RoutedEventArgs e) => await CheckAsync();
    private async void ApplyRelease(object sender, RoutedEventArgs e)
    {
        if (_arguments.IsUninstallMode)
            await UninstallAsync();
        else
            await ApplyAsync();
    }
    private void CancelOperation(object sender, RoutedEventArgs e)
    {
        if (_work is { } work)
            work.Cancel();
        else
            Close();
    }

    private Task CheckAsync() => RunAsync("Updater.Checking", async ct => { await CheckReleaseAsync(ct); });

    private async Task<FetchedManifest?> CheckReleaseAsync(CancellationToken ct)
    {
        StatusText.Text = Text("Updater.Checking");
        _release = null;
        _launchTarget = null;
        VersionText.Text = NotesBox.Text = "";
        string channel = _arguments.Channel ?? _settings.Channel;
        var result = await _manifests.CheckForUpdateAsync("", ManifestBox.Text, channel,
            MirrorBox.IsChecked == true, _arguments.CustomMirror ?? _settings.CustomMirror, ct);
        _release = result.Release;
        if (_release is null)
        {
            StatusText.Text = Text(result.LocalizationKey ?? "Update.ManifestUnavailable");
            return null;
        }
        var manifest = _release.Manifest;
        VersionText.Text = Text("Updater.ReleaseVersion", new Dictionary<string, object?> { ["version"] = manifest.Version });
        NotesBox.Text = manifest.ReleaseNotes;
        StatusText.Text = Text("Updater.Ready");
        return _release;
    }

    private async Task ApplyAsync(bool checkFirst = false)
    {
        if (_launchTarget is { } launchTarget)
        {
            await RunAsync("Updater.Launching", _ =>
            {
                using var process = UpdateStartup.Launch(launchTarget);
                _closeAfterWork = true;
                return Task.CompletedTask;
            });
            return;
        }
        if (_release is null && !checkFirst)
            return;

        await RunAsync("Updater.Preparing", async ct =>
        {
            if (string.IsNullOrWhiteSpace(TargetBox.Text))
                throw new ArgumentException("Updater.InvalidTarget");
            var target = new AppPathResolver(_paths.ResolveConfiguredPath(TargetBox.Text.Trim()));
            var adapter = new InstallApplier(target, new PackageDownloader(target, _client));
            var run = new UpdaterRun(target, _arguments, adapter);

            if (_arguments.WaitPID > 0)
                StatusText.Text = Text("Updater.WaitingForExit");
            var work = _work;
            var progress = new Progress<InstallProgress>(value =>
            {
                if (!ReferenceEquals(work, _work))
                    return;
                ProgressBar.Value = value.Percentage;
                StatusText.Text = Text("Update.Stage." + value.Stage);
                if (value.Package is { } package)
                    StatusText.Text += "  " + Text("Update.Package." + package);
            });

            var result = await run.ExecuteAsync(checkFirst ? CheckReleaseAsync : _ => Task.FromResult(_release),
                () => new(IncludeSongs: SongsBox.IsChecked == true, IncludeMusicSkins: SkinsBox.IsChecked == true,
                    UseMirrors: MirrorBox.IsChecked == true, CustomMirror: _arguments.CustomMirror ?? _settings.CustomMirror),
                progress, ct);
            if (result is null)
                return;
            ProgressBar.Value = 100;
            StatusText.Text = Text(result.AppliedPackages.Count == 0 ? "Updater.UpToDate" : "Update.Stage.Complete");
            if (!_arguments.HotDataOnly)
            {
                DeployUninstallerBinary(target.BaseDirectory);
                if (!_arguments.IsUpdateMode)
                {
                    if (DesktopShortcutBox.IsChecked == true)
                        WindowsInstallation.CreateShortcut(target.BaseDirectory, Environment.SpecialFolder.DesktopDirectory);
                    if (StartMenuShortcutBox.IsChecked == true)
                        WindowsInstallation.CreateShortcut(target.BaseDirectory, Environment.SpecialFolder.Programs);
                }
                string version = _release?.Manifest.Version ?? result.State.AppVersion;
                _windows.Register(target.BaseDirectory, version, updateOnly: _arguments.IsUpdateMode);
            }
            if (_arguments.HotDataOnly || !File.Exists(UpdateStartup.ResolveApplicationPath(target)))
                return;
            _launchTarget = target;
            _closeAfterWork |= run.ApplicationLaunched;
        });
    }

    private async Task UninstallAsync()
    {
        if (_work is not null || _uninstallCompleted) return;
        await RunAsync("Updater.Uninstall.Checking", async ct =>
        {
            ProgressBar.IsIndeterminate = true;
            try
            {
                bool removeUserData = RemoveUserDataBox.IsChecked == true;
                var plan = new UninstallPlan(_arguments.TargetDirectory, removeUserData);
                TargetBox.Text = plan.TargetDirectory;
                await plan.WaitForExitAsync(_arguments.WaitPID, TimeSpan.FromSeconds(30), ct);
                ct.ThrowIfCancellationRequested();

                StatusText.Text = Text("Updater.Uninstall.Removing");
                CancelButton.IsEnabled = false;
                await Task.Run(() => _windows.Uninstall(plan));

                _uninstallCompleted = true;
                ProgressBar.Value = 100;
                StatusText.Text = Text("Updater.Uninstall.Complete");
                FooterHintText.Text = Text("Updater.Uninstall.CleanupHint");
                UninstallMessage.Text = Text(removeUserData
                    ? "Updater.Uninstall.DataRemoved"
                    : "Updater.Uninstall.DataPreserved");
                RemoveUserDataBox.Visibility = Visibility.Collapsed;
            }
            finally
            {
                ProgressBar.IsIndeterminate = false;
            }
        });
    }

    private static void DeployUninstallerBinary(string installedDirectory)
    {
        try
        {
            string? currentExe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(currentExe)) return;

            string dest = Path.Combine(installedDirectory, UninstallPlan.UninstallExe);
            if (!string.Equals(Path.GetFullPath(currentExe), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase))
                File.Copy(currentExe, dest, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Updater.DeployUninstallerFailed ErrorType={0}", ex.GetType().Name);
        }
    }

    private async Task RunAsync(string stage, Func<CancellationToken, Task> action)
    {
        if (_work is not null)
            return;
        using var work = new CancellationTokenSource();
        _work = work;
        StatusText.Text = Text(stage);
        UpdateControls();
        try { await action(work.Token); }
        catch (OperationCanceledException) when (work.IsCancellationRequested)
        {
            StatusText.Text = Text("Updater.Canceled");
        }
        catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or
            UnauthorizedAccessException or InvalidOperationException or Win32Exception or JsonException or NotSupportedException)
        {
            Trace.TraceWarning("Updater.OperationFailed ErrorType={0}", error.GetType().Name);
            string candidate = error.Message;
            string translated = candidate.StartsWith("Update.", StringComparison.Ordinal) ||
                candidate.StartsWith("Updater.", StringComparison.Ordinal) ? Text(candidate) : candidate;
            StatusText.Text = translated == candidate ? Text("Updater.Failed") : translated;
        }
        finally
        {
            _work = null;
            UpdateControls();
            if (_closeAfterWork)
                Close();
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_work is not null)
        {
            e.Cancel = true;
            _closeAfterWork = true;
            _work.Cancel();
        }
        base.OnClosing(e);
    }

    public void Dispose() => _client.Dispose();
}
