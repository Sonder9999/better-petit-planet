using System.Collections.Generic;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Beta;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public partial class AutoFishingPageViewModel : ObservableObject
{
    private readonly IAutoFishingService _service;

    public IReadOnlyList<string> FishingModes { get; } = ["沿岸寻鱼巡航", "定点挂机钓鱼"];
    public IReadOnlyList<string> ShadowFilters { get; } = ["金色优先 + 全钓", "仅金色鱼影", "五条小鱼群优先"];

    [ObservableProperty] private string _fishingMode;
    [ObservableProperty] private string _targetShadowFilter;
    [ObservableProperty] private bool _redLineTapControlEnabled;
    [ObservableProperty] private bool _landMaskStuckGuardEnabled;
    [ObservableProperty] private bool _staminaGuardEnabled;
    [ObservableProperty] private bool _showRoiOverlay;
    [ObservableProperty] private string _statusMessage;
    [ObservableProperty] private bool _isRunning;

    public string StateMachineStage => _service.StateMachineStage;
    public string TensionStatusText => _service.TensionStatusText;
    public int CaughtCount => _service.CaughtCount;
    public int GoldenShadowCount => _service.GoldenShadowCount;
    public string AvgLatencyText => $"{_service.AvgFrameLatencyMs:0.0}ms";
    public VisionPreviewSnapshot Preview => _service.GetPreviewSnapshot();

    public AutoFishingPageViewModel(IAutoFishingService service)
    {
        _service = service;
        _fishingMode = service.FishingMode;
        _targetShadowFilter = service.TargetShadowFilter;
        _redLineTapControlEnabled = service.RedLineTapControlEnabled;
        _landMaskStuckGuardEnabled = service.LandMaskStuckGuardEnabled;
        _staminaGuardEnabled = service.StaminaGuardEnabled;
        _showRoiOverlay = service.ShowRoiOverlay;
        _statusMessage = service.StatusText;
        _isRunning = service.IsRunning;
    }

    partial void OnFishingModeChanged(string value) => _service.FishingMode = value;
    partial void OnTargetShadowFilterChanged(string value) => _service.TargetShadowFilter = value;
    partial void OnRedLineTapControlEnabledChanged(bool value) => _service.RedLineTapControlEnabled = value;
    partial void OnLandMaskStuckGuardEnabledChanged(bool value) => _service.LandMaskStuckGuardEnabled = value;
    partial void OnStaminaGuardEnabledChanged(bool value) => _service.StaminaGuardEnabled = value;
    partial void OnShowRoiOverlayChanged(bool value) => _service.ShowRoiOverlay = value;

    [RelayCommand]
    private async Task StartFishingAsync()
    {
        StatusMessage = await _service.StartAsync();
        IsRunning = _service.IsRunning;
    }

    [RelayCommand]
    private async Task EmergencyStopAsync()
    {
        StatusMessage = await _service.StopAsync();
        IsRunning = _service.IsRunning;
    }

    [RelayCommand]
    private async Task CaptureSnapshotAsync() => StatusMessage = await _service.CaptureSnapshotAsync();
}
