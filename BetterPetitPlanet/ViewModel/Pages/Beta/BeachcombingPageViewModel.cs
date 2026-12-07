using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using BetterPetitPlanet.Core.Beta;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public partial class BeachcombingPageViewModel : ObservableObject
{
    private readonly IBeachcombingService _service;

    public IReadOnlyList<string> PatrolRoutes { get; } = ["手动跑图 + 高亮标瞬发 (一期)", "全海滩循环巡逻 (后续规划)"];
    public IReadOnlyList<string> TargetFilters { get; } = ["全部赶海生物高亮标"];

    [ObservableProperty] private bool _autoSwitchClampEnabled;
    [ObservableProperty] private bool _forceWalkApproachEnabled;
    [ObservableProperty] private bool _alertExclamationStopEnabled;
    [ObservableProperty] private string _patrolRoute;
    [ObservableProperty] private string _targetFilter;
    [ObservableProperty] private bool _showRoiOverlay;
    [ObservableProperty] private string _statusMessage;
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private VisionPreviewSnapshot _preview;

    public int HarvestedCount => _service.HarvestedCount;
    public int AlertStopCount => _service.AlertStopCount;
    public int SpookedCount => _service.SpookedCount;

    public BeachcombingPageViewModel(IBeachcombingService service)
    {
        _service = service;
        _autoSwitchClampEnabled = service.AutoSwitchClampEnabled;
        _forceWalkApproachEnabled = service.ForceWalkApproachEnabled;
        _alertExclamationStopEnabled = service.AlertExclamationStopEnabled;
        _patrolRoute = service.PatrolRoute;
        _targetFilter = service.TargetFilter;
        _showRoiOverlay = service.ShowRoiOverlay;
        _statusMessage = service.StatusText;
        _isRunning = service.IsRunning;
        _preview = service.GetPreviewSnapshot();

        _service.StateChanged += OnServiceStateChanged;
    }

    private void OnServiceStateChanged(object? sender, EventArgs e)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(RefreshFromService);
            return;
        }
        RefreshFromService();
    }

    private void RefreshFromService()
    {
        IsRunning = _service.IsRunning;
        StatusMessage = _service.StatusText;
        Preview = _service.GetPreviewSnapshot();
        OnPropertyChanged(nameof(HarvestedCount));
        OnPropertyChanged(nameof(AlertStopCount));
        OnPropertyChanged(nameof(SpookedCount));
    }

    partial void OnAutoSwitchClampEnabledChanged(bool value) => _service.AutoSwitchClampEnabled = value;
    partial void OnForceWalkApproachEnabledChanged(bool value) => _service.ForceWalkApproachEnabled = value;
    partial void OnAlertExclamationStopEnabledChanged(bool value) => _service.AlertExclamationStopEnabled = value;
    partial void OnPatrolRouteChanged(string value) => _service.PatrolRoute = value;
    partial void OnTargetFilterChanged(string value) => _service.TargetFilter = value;
    partial void OnShowRoiOverlayChanged(bool value) => _service.ShowRoiOverlay = value;

    [RelayCommand]
    private async Task StartBeachcombingAsync()
    {
        StatusMessage = await _service.StartAsync();
        RefreshFromService();
    }

    [RelayCommand]
    private async Task EmergencyStopAsync()
    {
        StatusMessage = await _service.StopAsync();
        RefreshFromService();
    }

    [RelayCommand]
    private async Task CaptureSnapshotAsync() => StatusMessage = await _service.CaptureSnapshotAsync();
}
