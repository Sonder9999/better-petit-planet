using System;
using System.Threading.Tasks;
using System.Windows;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.GameTask.Navigation;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public partial class MinimapNavigationPageViewModel : ObservableObject
{
    private readonly IMinimapNavigationService _service;
    private readonly LiveMinimapNavigationService? _liveService;

    [ObservableProperty] private bool _minimapOverlayEnabled;
    [ObservableProperty] private bool _layeredAStarEnabled;
    [ObservableProperty] private int _minimapSizePx;
    [ObservableProperty] private int _minimapOpacityPercent;
    [ObservableProperty] private bool _isEditMode;
    [ObservableProperty] private bool _isOverviewMode;
    [ObservableProperty] private bool _isWindowedMode;
    [ObservableProperty] private bool _allowScreenCapture;
    [ObservableProperty] private string _statusMessage;
    [ObservableProperty] private string _loadedMapName;
    [ObservableProperty] private string _poseSummaryText;

    // 3D Beacon Navigation & Big-Map Return-to-Coast controls
    [ObservableProperty] private bool _isAutoNavRunning;
    [ObservableProperty] private string _autoNavStatusText = "待命";
    [ObservableProperty] private string _beaconTargetName = string.Empty;
    [ObservableProperty] private bool _beaconAutoSprint = true;
    [ObservableProperty] private bool _beaconAutoJump = true;
    [ObservableProperty] private int _beaconTimeoutSec = 90;
    [ObservableProperty] private string _playerNickname = string.Empty;
    [ObservableProperty] private int _returnCoastTimeoutSec = 60;

    public bool CanStartAutoNav => !IsAutoNavRunning;

    public int FishingSpotsCount => _service.FishingSpotsCount;
    public int BeachZonesCount => _service.BeachZonesCount;
    public int TreesAndOresCount => _service.TreesAndOresCount;
    public int FarmAndFlowerTilesCount => _service.FarmAndFlowerTilesCount;

    public MinimapNavigationPageViewModel(IMinimapNavigationService service)
    {
        _service = service;
        _liveService = service as LiveMinimapNavigationService;
        _minimapOverlayEnabled = service.MinimapOverlayEnabled;
        _layeredAStarEnabled = service.LayeredAStarEnabled;
        _minimapSizePx = service.MinimapSizePx;
        _minimapOpacityPercent = service.MinimapOpacityPercent;
        _isEditMode = service.IsEditMode;
        _isOverviewMode = service.IsOverviewMode;
        _isWindowedMode = service.IsWindowedMode;
        _allowScreenCapture = service.AllowScreenCapture;
        _statusMessage = service.StatusText;
        _loadedMapName = service.LoadedMapName;
        _poseSummaryText = service.PoseSummaryText;

        if (_liveService is not null)
        {
            _isAutoNavRunning = _liveService.IsAutoNavRunning;
            _autoNavStatusText = _liveService.AutoNavStatusText;
        }

        _service.StateChanged += (_, _) =>
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is not null && !dispatcher.CheckAccess())
                dispatcher.BeginInvoke(SyncFromService);
            else
                SyncFromService();
        };
    }

    private void SyncFromService()
    {
        StatusMessage = _service.StatusText;
        LoadedMapName = _service.LoadedMapName;
        PoseSummaryText = _service.PoseSummaryText;
        if (_liveService is not null)
        {
            IsAutoNavRunning = _liveService.IsAutoNavRunning;
            AutoNavStatusText = _liveService.AutoNavStatusText;
        }
        OnPropertyChanged(nameof(CanStartAutoNav));
        OnPropertyChanged(nameof(FishingSpotsCount));
        OnPropertyChanged(nameof(BeachZonesCount));
        OnPropertyChanged(nameof(TreesAndOresCount));
        OnPropertyChanged(nameof(FarmAndFlowerTilesCount));
    }

    partial void OnIsAutoNavRunningChanged(bool value) => OnPropertyChanged(nameof(CanStartAutoNav));

    partial void OnMinimapOverlayEnabledChanged(bool value) => _service.MinimapOverlayEnabled = value;
    partial void OnLayeredAStarEnabledChanged(bool value) => _service.LayeredAStarEnabled = value;
    partial void OnMinimapSizePxChanged(int value) => _service.MinimapSizePx = value;
    partial void OnMinimapOpacityPercentChanged(int value) => _service.MinimapOpacityPercent = value;
    partial void OnIsEditModeChanged(bool value) => _service.IsEditMode = value;
    partial void OnIsOverviewModeChanged(bool value) => _service.IsOverviewMode = value;
    partial void OnIsWindowedModeChanged(bool value) => _service.IsWindowedMode = value;
    partial void OnAllowScreenCaptureChanged(bool value) => _service.AllowScreenCapture = value;

    [RelayCommand]
    private async Task ReloadLatestMapAsync()
    {
        StatusMessage = await _service.ReloadLatestMapAsync();
        SyncFromService();
    }

    [RelayCommand]
    private async Task LoadFromGameCacheAsync()
    {
        StatusMessage = await _service.LoadFromGameCacheAsync();
        SyncFromService();
    }

    [RelayCommand]
    private async Task PlanRouteAsync()
    {
        StatusMessage = await _service.PlanRouteAsync();
        SyncFromService();
    }

    [RelayCommand]
    private async Task SaveScreenshotAsync()
    {
        StatusMessage = await _service.SaveMinimapScreenshotAsync();
        SyncFromService();
    }

    [RelayCommand]
    private void ClearExcludedPois()
    {
        _service.ClearExcludedPois();
        SyncFromService();
    }

    [RelayCommand]
    private async Task StartBeaconNavigationAsync()
    {
        if (_liveService is null)
        {
            AutoNavStatusText = "当前导航服务未启用 3D 信标寻路";
            return;
        }

        var options = new BeaconNavigationOptions
        {
            ExpectedTargetName = string.IsNullOrWhiteSpace(BeaconTargetName) ? null : BeaconTargetName.Trim(),
            EnableAutoSprint = BeaconAutoSprint,
            EnableAutoJump = BeaconAutoJump,
            MaxDurationSec = Math.Clamp(BeaconTimeoutSec, 15, 300)
        };

        var result = await _liveService.StartBeaconNavigationAsync(options);
        AutoNavStatusText = result.Reason;
        SyncFromService();
    }

    [RelayCommand]
    private async Task StartReturnToCoastAsync()
    {
        if (_liveService is null)
        {
            AutoNavStatusText = "当前导航服务未启用大地图返海";
            return;
        }

        var options = new MapReturnToCoastOptions
        {
            PlayerNickname = string.IsNullOrWhiteSpace(PlayerNickname) ? null : PlayerNickname.Trim(),
            MaxDurationSec = Math.Clamp(ReturnCoastTimeoutSec, 15, 240)
        };

        var result = await _liveService.StartReturnToCoastAsync(options);
        AutoNavStatusText = result.Reason;
        SyncFromService();
    }

    [RelayCommand]
    private void StopAutoNavigation()
    {
        _liveService?.StopAutoNavigation();
        AutoNavStatusText = "已请求停止";
        SyncFromService();
    }
}
