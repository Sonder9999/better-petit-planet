using System.Collections.Generic;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Beta;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public partial class BeachcombingPageViewModel : ObservableObject
{
    private readonly IBeachcombingService _service;

    public IReadOnlyList<string> PatrolRoutes { get; } = ["全海滩循环巡逻", "东海岸沙滩段", "西侧礁石海滩"];
    public IReadOnlyList<string> TargetFilters { get; } = ["全部赶海生物", "仅鳌龙虾 / 寄居蟹", "仅贝壳拾取"];

    [ObservableProperty] private bool _forceWalkApproachEnabled;
    [ObservableProperty] private bool _alertExclamationStopEnabled;
    [ObservableProperty] private string _patrolRoute;
    [ObservableProperty] private string _targetFilter;
    [ObservableProperty] private bool _showRoiOverlay;
    [ObservableProperty] private string _statusMessage;
    [ObservableProperty] private bool _isRunning;

    public int HarvestedCount => _service.HarvestedCount;
    public int AlertStopCount => _service.AlertStopCount;
    public int SpookedCount => _service.SpookedCount;
    public VisionPreviewSnapshot Preview => _service.GetPreviewSnapshot();

    public BeachcombingPageViewModel(IBeachcombingService service)
    {
        _service = service;
        _forceWalkApproachEnabled = service.ForceWalkApproachEnabled;
        _alertExclamationStopEnabled = service.AlertExclamationStopEnabled;
        _patrolRoute = service.PatrolRoute;
        _targetFilter = service.TargetFilter;
        _showRoiOverlay = service.ShowRoiOverlay;
        _statusMessage = service.StatusText;
        _isRunning = service.IsRunning;
    }

    partial void OnForceWalkApproachEnabledChanged(bool value) => _service.ForceWalkApproachEnabled = value;
    partial void OnAlertExclamationStopEnabledChanged(bool value) => _service.AlertExclamationStopEnabled = value;
    partial void OnPatrolRouteChanged(string value) => _service.PatrolRoute = value;
    partial void OnTargetFilterChanged(string value) => _service.TargetFilter = value;
    partial void OnShowRoiOverlayChanged(bool value) => _service.ShowRoiOverlay = value;

    [RelayCommand]
    private async Task StartBeachcombingAsync()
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
