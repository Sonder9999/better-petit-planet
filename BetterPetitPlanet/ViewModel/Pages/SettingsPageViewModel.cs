using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Services;
using BetterPetitPlanet.GameTask.Common;
using BetterPetitPlanet.UpdateCore;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages;

public partial class SettingsPageViewModel : ObservableObject
{
    private readonly IConfigService _configService;
    private readonly IThemeService _themeService;
    private readonly UpdateService _updateService;
    private readonly MainWindowViewModel _mainWindowViewModel;
    private readonly HomePageViewModel _homePageViewModel;
    private readonly VisionOverlayCoordinator? _visionOverlayCoordinator;
    private bool _isInitializing;

    public IReadOnlyList<string> ThemeModeOptions { get; } = ["暖色浅色", "深可可暗色", "跟随系统 (Auto)"];
    public IReadOnlyList<string> BackdropOptions { get; } = ["None", "Mica", "Acrylic"];
    public IReadOnlyList<string> LogLevelOptions { get; } =
    [
        "仅错误 (Error)",
        "仅警告 (Warning)",
        "普通 (Information)",
        "调试 (Debug)",
        "极详细 (Verbose)"
    ];

    [ObservableProperty]
    private string _processName = "PetitPlanet.exe";

    [ObservableProperty]
    private string _selectedThemeMode = "暖色浅色";

    [ObservableProperty]
    private bool _autoSwitchThemeByTime;

    [ObservableProperty]
    private string _selectedBackdrop = "None";

    [ObservableProperty]
    private bool _compactWindowMode;

    [ObservableProperty]
    private bool _showBetaFeatures = true;

    [ObservableProperty]
    private bool _enableHomeDynamicBackground = false;

    [ObservableProperty]
    private bool _enableScreenVisionOverlay = false;

    [ObservableProperty]
    private bool _staminaGuardEnabled;

    [ObservableProperty]
    private int _autoEatDelayMs = 3000;

    [ObservableProperty]
    private string _selectedLogLevel = "普通 (Information)";

    [ObservableProperty]
    private bool _enableDiagnosticArtifacts = false;

    [ObservableProperty]
    private bool _keepScanCaptureImages = true;

    [ObservableProperty]
    private bool _autoCheckUpdates = true;

    [ObservableProperty]
    private bool _useUpdateMirror = true;

    [ObservableProperty]
    private string _customManifestUrl = string.Empty;

    [ObservableProperty]
    private string _updateStatusText = "点击检查更新获取最新版本";

    [ObservableProperty]
    private string _uninstallStatusText = "卸载时默认保留个人配置、曲谱与登录态";

    [ObservableProperty]
    private bool _isCheckingUpdate;

    [ObservableProperty]
    private bool _canApplyUpdate;

    public string CurrentVersionLabel => $"当前版本 v{_updateService.CurrentVersion.TrimStart('v', 'V')}";

    public string CurrentThemePreviewLabel => _themeService.EffectiveThemeDisplayLabel;

    public SettingsPageViewModel(
        IConfigService configService,
        IThemeService themeService,
        UpdateService updateService,
        MainWindowViewModel mainWindowViewModel,
        HomePageViewModel homePageViewModel,
        VisionOverlayCoordinator? visionOverlayCoordinator = null)
    {
        _configService = configService;
        _themeService = themeService;
        _updateService = updateService;
        _mainWindowViewModel = mainWindowViewModel;
        _homePageViewModel = homePageViewModel;
        _visionOverlayCoordinator = visionOverlayCoordinator;

        _isInitializing = true;
        var general = _configService.Config.General;
        _processName = general.ProcessName;
        _selectedThemeMode = MapConfigToDisplayTheme(general.ThemeMode);
        _autoSwitchThemeByTime = general.AutoSwitchThemeByTime;
        _selectedBackdrop = string.IsNullOrWhiteSpace(general.WindowBackdrop) ? "None" : general.WindowBackdrop;
        _compactWindowMode = general.CompactWindowMode;
        _showBetaFeatures = general.ShowBetaFeatures;
        _enableHomeDynamicBackground = general.EnableHomeDynamicBackground;
        _enableScreenVisionOverlay = general.EnableScreenVisionOverlay;
        _staminaGuardEnabled = general.StaminaGuardEnabled;
        _autoEatDelayMs = Math.Clamp(general.AutoEatDelayMs, 0, 30_000);
        _selectedLogLevel = MapConfigToDisplayLogLevel(general.LogLevel);
        _enableDiagnosticArtifacts = general.EnableDiagnosticArtifacts;
        _keepScanCaptureImages = _configService.Config.MapScanner.KeepScanCaptureImages;
        _autoCheckUpdates = general.AutoCheckUpdates;
        _useUpdateMirror = general.UseUpdateMirror;
        _customManifestUrl = general.CustomManifestUrl;
        _isInitializing = false;

        _themeService.ThemeChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(CurrentThemePreviewLabel));
            var syncedDisplay = MapConfigToDisplayTheme(_themeService.CurrentThemeMode);
            if (!string.Equals(SelectedThemeMode, syncedDisplay, StringComparison.Ordinal))
            {
                _isInitializing = true;
                try
                {
                    SelectedThemeMode = syncedDisplay;
                }
                finally
                {
                    _isInitializing = false;
                }
            }
        };
    }

    [RelayCommand]
    private async Task CheckForUpdatesAsync()
    {
        if (IsCheckingUpdate) return;
        IsCheckingUpdate = true;
        CanApplyUpdate = false;
        UpdateStatusText = "正在检查更新...";

        try
        {
            var result = await _updateService.CheckForUpdatesAsync();
            UpdateStatusText = result.Message ?? "检查完成";
            CanApplyUpdate = result.Status == UpdateCheckStatus.UpdateAvailable;
        }
        finally
        {
            IsCheckingUpdate = false;
        }
    }

    [RelayCommand]
    private void Uninstall()
    {
        var directory = Path.TrimEndingDirectorySeparator(AppPathResolver.InstallRoot);
        var uninstallExe = Path.Combine(directory, "Uninstall.exe");
        var updater = File.Exists(uninstallExe) ? uninstallExe : Path.Combine(directory, "BetterPetitPlanet.Updater.exe");
        if (!File.Exists(updater))
        {
            UninstallStatusText = "当前目录缺少 BetterPetitPlanet.Updater.exe，请使用完整安装包修复后再试。";
            return;
        }

        var window = Application.Current.MainWindow;
        if (MessageBox.Show(window, "将退出 BetterPetitPlanet 并打开卸载程序。你可以在下一步选择是否删除个人数据。是否继续？",
                "卸载应用", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK)
            return;

        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = updater,
                WorkingDirectory = directory,
                UseShellExecute = false,
                ArgumentList = { "--uninstall", "--target", directory, "--wait-pid", Environment.ProcessId.ToString() }
            }) ?? throw new IOException("无法创建卸载进程。");
        }
        catch (Exception ex)
        {
            UninstallStatusText = $"无法打开卸载程序：{ex.Message}";
            return;
        }

        window.Close();
    }

    [RelayCommand]
    private void LaunchUpdater()
    {
        if (_updateService.TryLaunchUpdater(out var error))
        {
            Application.Current?.Shutdown();
        }
        else if (!string.IsNullOrWhiteSpace(error))
        {
            UpdateStatusText = error;
        }
    }

    [RelayCommand]
    private void OpenLogDirectory()
    {
        var logDir = Path.Combine(AppPathResolver.InstallRoot, "data", "logs");
        if (!Directory.Exists(logDir))
        {
            Directory.CreateDirectory(logDir);
        }
        System.Diagnostics.Process.Start(new ProcessStartInfo
        {
            FileName = logDir,
            UseShellExecute = true
        });
    }

    partial void OnProcessNameChanged(string value)
    {
        if (_isInitializing) return;
        _configService.Config.General.ProcessName = value;
        _configService.Save();
    }

    partial void OnSelectedThemeModeChanged(string value)
    {
        if (_isInitializing) return;
        ApplyAndSaveTheme();
    }

    partial void OnAutoSwitchThemeByTimeChanged(bool value)
    {
        if (_isInitializing) return;
        ApplyAndSaveTheme();
    }

    partial void OnSelectedBackdropChanged(string value)
    {
        if (_isInitializing) return;
        ApplyAndSaveTheme();
    }

    partial void OnCompactWindowModeChanged(bool value)
    {
        if (_isInitializing) return;
        _mainWindowViewModel.CompactWindowMode = value;
    }

    partial void OnShowBetaFeaturesChanged(bool value)
    {
        if (_isInitializing) return;
        _configService.Config.General.ShowBetaFeatures = value;
        _configService.Save();
        _mainWindowViewModel.ShowBetaFeatures = value;
    }

    partial void OnEnableHomeDynamicBackgroundChanged(bool value)
    {
        if (_isInitializing) return;
        _configService.Config.General.EnableHomeDynamicBackground = value;
        _configService.Save();
        _homePageViewModel.IsDynamicBackgroundEnabled = value;
    }

    partial void OnEnableScreenVisionOverlayChanged(bool value)
    {
        if (_isInitializing) return;
        _configService.Config.General.EnableScreenVisionOverlay = value;
        _configService.Save();
        _visionOverlayCoordinator?.SetEnabled(value);
    }

    partial void OnStaminaGuardEnabledChanged(bool value)
    {
        if (_isInitializing) return;
        _configService.Config.General.StaminaGuardEnabled = value;
        _configService.Save();
    }

    partial void OnAutoEatDelayMsChanged(int value)
    {
        if (_isInitializing) return;
        int clamped = Math.Clamp(value, 0, 30_000);
        if (clamped != value)
        {
            AutoEatDelayMs = clamped;
            return;
        }
        _configService.Config.General.AutoEatDelayMs = clamped;
        _configService.Save();
    }

    partial void OnSelectedLogLevelChanged(string value)
    {
        if (_isInitializing) return;
        _configService.Config.General.LogLevel = MapDisplayToConfigLogLevel(value);
        DiagnosticPolicy.ApplyConfig(_configService.Config.General);
        _configService.Save();
    }

    partial void OnEnableDiagnosticArtifactsChanged(bool value)
    {
        if (_isInitializing) return;
        _configService.Config.General.EnableDiagnosticArtifacts = value;
        DiagnosticPolicy.ApplyConfig(_configService.Config.General);
        _configService.Save();
    }

    partial void OnKeepScanCaptureImagesChanged(bool value)
    {
        if (_isInitializing) return;
        _configService.Config.MapScanner.KeepScanCaptureImages = value;
        _configService.Save();
    }

    partial void OnAutoCheckUpdatesChanged(bool value)
    {
        if (_isInitializing) return;
        _configService.Config.General.AutoCheckUpdates = value;
        _configService.Save();
    }

    partial void OnUseUpdateMirrorChanged(bool value)
    {
        if (_isInitializing) return;
        _configService.Config.General.UseUpdateMirror = value;
        _configService.Save();
    }

    partial void OnCustomManifestUrlChanged(string value)
    {
        if (_isInitializing) return;
        _configService.Config.General.CustomManifestUrl = value?.Trim() ?? string.Empty;
        _configService.Save();
    }

    private void ApplyAndSaveTheme()
    {
        var modeCode = MapDisplayToConfigTheme(SelectedThemeMode);
        _configService.Config.General.ThemeMode = modeCode;
        _configService.Config.General.AutoSwitchThemeByTime = AutoSwitchThemeByTime;
        _configService.Config.General.WindowBackdrop = SelectedBackdrop;
        _configService.Save();

        _themeService.ApplyTheme(modeCode, AutoSwitchThemeByTime, SelectedBackdrop);
        OnPropertyChanged(nameof(CurrentThemePreviewLabel));
    }

    private static string MapConfigToDisplayTheme(string? mode) => mode switch
    {
        "Auto" => "跟随系统 (Auto)",
        "Dark" => "深可可暗色",
        _ => "暖色浅色"
    };

    private static string MapDisplayToConfigTheme(string? display) => display switch
    {
        "跟随系统 (Auto)" => "Auto",
        "深可可暗色" => "Dark",
        _ => "Light"
    };

    private static string MapConfigToDisplayLogLevel(string? level) => level?.Trim().ToLowerInvariant() switch
    {
        "debug" or "dbg" => "调试 (Debug)",
        "verbose" or "trace" or "vrb" => "极详细 (Verbose)",
        "warning" or "warn" or "wrn" => "仅警告 (Warning)",
        "error" or "err" => "仅错误 (Error)",
        _ => "普通 (Information)"
    };

    private static string MapDisplayToConfigLogLevel(string? display) => display switch
    {
        "调试 (Debug)" => "Debug",
        "极详细 (Verbose)" => "Verbose",
        "仅警告 (Warning)" => "Warning",
        "仅错误 (Error)" => "Error",
        _ => "Information"
    };
}
