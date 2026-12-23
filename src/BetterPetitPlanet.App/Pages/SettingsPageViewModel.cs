using System.Text.Json;
using System.Windows;
using BetterPetitPlanet.Automation;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.App.Pages;

public sealed partial class SettingsPageViewModel(UILocalization text, AppLifetime lifetime, IConfigService config,
    AppPathResolver paths, ShellUpdates updates, ICaptureHub capture, IAutomationHost host,
    LiveOverlayCoordinator? overlay = null) : PageViewModel(text, lifetime)
{
    public ShellUpdates Updates { get; } = updates;
    public string Version => Text.Get("UI.Settings.Version", ("version", ShellUpdates.CurrentVersion));
    public IReadOnlyList<LocalizedChoice<string>> Languages { get; } = text.Choices(UILocalization.SupportedLanguages, "UI.Language.");
    public IReadOnlyList<LocalizedChoice<GameClientRegion>> ClientProfiles { get; } = text.Choices(
        Enum.GetValues<GameClientRegion>(), "UI.Client.");
    public IReadOnlyList<LocalizedChoice<CaptureMode>> CaptureModes { get; } = text.Choices(
        Enum.GetValues<CaptureMode>(), "UI.Capture.");
    public IReadOnlyList<LocalizedChoice<string>> Channels { get; } = text.Choices(new[] { "stable", "beta" }, "UI.Update.Channel.");

    public IReadOnlyList<AppLogLevel> LogLevels { get; } = Enum.GetValues<AppLogLevel>();

    public AppLogLevel LogLevel
    {
        get => DiagnosticPolicy.Parse(config.Config.General.LogLevel);
        set
        {
            if (value == LogLevel) return;
            TryChange(() => config.Update(c => c with { General = c.General with { LogLevel = value.ToString() } }));
            OnPropertyChanged();
        }
    }

    public bool EnableDiagnosticArtifacts
    {
        get => config.Config.General.EnableDiagnosticArtifacts;
        set
        {
            if (value == EnableDiagnosticArtifacts) return;
            TryChange(() => config.Update(c => c with { General = c.General with { EnableDiagnosticArtifacts = value } }));
            OnPropertyChanged();
        }
    }

    public bool EnableHomeDynamicBackground
    {
        get => config.Config.General.EnableHomeDynamicBackground;
        set
        {
            if (value == EnableHomeDynamicBackground)
                return;
            TryChange(() => config.Update(current => current with
            {
                General = current.General with { EnableHomeDynamicBackground = value }
            }));
            OnPropertyChanged();
        }
    }

    public bool EnableLiveOverlay
    {
        get => config.Config.General.EnableLiveOverlay;
        set
        {
            if (value == EnableLiveOverlay)
                return;
            TryChange(() => config.Update(current => current with
            {
                General = current.General with { EnableLiveOverlay = value }
            }));
            overlay?.RefreshEnabled();
            OnPropertyChanged();
        }
    }

    public string Language
    {
        get => config.Config.General.UILanguage;
        set
        {
            if (value == Language)
                return;
            if (TryChange(() => config.Update(current => current with
            {
                General = current.General with { UILanguage = value }
            })))
                Text.Refresh();
            OnPropertyChanged();
        }
    }

    public CaptureMode CaptureMode
    {
        get => config.Config.General.CaptureMode;
        set
        {
            if (value == CaptureMode)
                return;
            TryChange(() => config.Update(current => current with
            {
                General = current.General with { CaptureMode = value }
            }));
            OnPropertyChanged();
        }
    }

    public bool HDRToSDR
    {
        get => config.Config.General.EnableHDRToSDR;
        set
        {
            if (value == HDRToSDR)
                return;
            TryChange(() => config.Update(current => current with
            {
                General = current.General with { EnableHDRToSDR = value }
            }));
            OnPropertyChanged();
        }
    }

    public string UpdateChannel
    {
        get => config.Config.Update.Channel;
        set
        {
            if (value == UpdateChannel)
                return;
            if (TryChange(() => config.Update(current => current with
            {
                Update = current.Update with { Channel = value }
            })))
                Updates.ChangeChannel();
            OnPropertyChanged();
        }
    }

    public bool BackgroundChecks
    {
        get => config.Config.Update.BackgroundChecksEnabled;
        set
        {
            if (value == BackgroundChecks)
                return;
            if (TryChange(() => config.Update(current => current with
            {
                Update = current.Update with { BackgroundChecksEnabled = value }
            })))
                Updates.RestartBackground();
            OnPropertyChanged();
        }
    }

    public bool AutoApplyData
    {
        get => config.Config.Update.AutoApplyDataPack;
        set
        {
            if (value == AutoApplyData)
                return;
            TryChange(() => config.Update(current => current with
            {
                Update = current.Update with { AutoApplyDataPack = value }
            }));
            OnPropertyChanged();
        }
    }

    public bool UseMirrors
    {
        get => config.Config.Update.UseMirrors;
        set
        {
            if (value == UseMirrors)
                return;
            TryChange(() => config.Update(current => current with
            {
                Update = current.Update with { UseMirrors = value }
            }));
            OnPropertyChanged();
        }
    }

    public string CustomMirror
    {
        get => config.Config.Update.CustomMirror ?? "";
        set
        {
            if (value == CustomMirror)
                return;
            TryChange(() => config.Update(current => current with
            {
                Update = current.Update with { CustomMirror = string.IsNullOrWhiteSpace(value) ? null : value.Trim() }
            }));
            OnPropertyChanged();
        }
    }

    public string ManifestSource
    {
        get => config.Config.Update.ManifestSource ?? "";
        set
        {
            if (value == ManifestSource)
                return;
            TryChange(() => config.Update(current => current with
            {
                Update = current.Update with { ManifestSource = string.IsNullOrWhiteSpace(value) ? null : value.Trim() }
            }));
            OnPropertyChanged();
        }
    }

    public GameClientRegion ClientRegion
    {
        get => config.Config.ActiveClientRegion;
        set
        {
            if (value == ClientRegion)
                return;
            var before = config.Config.ActiveClientRegion;
            if (TryChange(() =>
            {
                // See the same window, capture generation and bindings for the duration of a run.
                host.StopAll();
                config.Update(current => current with { ActiveClientRegion = value });
            }) && before != config.Config.ActiveClientRegion)
                Text.Refresh();
            OnPropertyChanged();
        }
    }

    [RelayCommand]
    private Task ExportDiagnosticsAsync(CancellationToken token) => RunAsync(async stop =>
    {
        string file = paths.DataPath(Path.Combine("diagnostics", $"diagnostics-{Guid.NewGuid():N}.json"));
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var state = capture.State;
        var settings = config.Config;
        // Select only structured fields. Configuration, logs and market session data may contain secrets.
        var report = new
        {
            Version = ShellUpdates.CurrentVersion,
            Framework = Environment.Version.ToString(),
            OS = Environment.OSVersion.Version.ToString(),
            ClientRegion = settings.ActiveClientRegion.ToString(),
            settings.General.UILanguage,
            Capture = state.Status.ToString(),
            Backend = state.Backend?.ToString(),
            CaptureReason = state.Reason.Code.ToString(),
            Modules = host.GetStatuses().Select(item => new
            {
                item.ModuleId, Status = item.Code.ToString(), Reason = item.Parameters.Reason.ToString()
            }).ToArray(),
            host.PendingInputReleases
        };
        await using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, useAsync: true))
            await JsonSerializer.SerializeAsync(stream, report, new JsonSerializerOptions { WriteIndented = true }, stop);
        SetStatus("UI.Settings.DiagnosticsSaved");
    }, cancellationToken: token);

    [RelayCommand]
    private void OpenDiagnostics() => TryChange(() => ShellLinks.OpenFolder(paths.DataPath("diagnostics")));

    [RelayCommand]
    private void UninstallApplication()
    {
        var confirmation = MessageBox.Show(
            Text.Get("UI.Settings.UninstallConfirmBody"),
            Text.Get("UI.Settings.UninstallApp"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirmation != MessageBoxResult.Yes)
            return;

        if (!TryChange(() =>
        {
            if (!Updates.LaunchUninstaller())
                SetStatus("UI.Settings.UninstallMissing");
        }, "UI.Settings.UninstallFailed"))
            return;
    }

    protected override void RefreshText()
    {
        base.RefreshText();
        OnPropertyChanged(nameof(Version));
    }
}
