using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.GameTask.Common;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public partial class BeachcombingPageViewModel : IslandAwareViewModel
{
    private readonly IBeachcombingService _service;

    public IReadOnlyList<string> PatrolRoutes { get; } = BeachcombingPatrolRoutes.AllLabels;
    public IReadOnlyList<string> TargetFilters { get; } = ["全部赶海生物高亮标"];

    [ObservableProperty] private bool _autoSwitchClampEnabled;
    [ObservableProperty] private bool _forceWalkApproachEnabled;
    [ObservableProperty] private bool _alertExclamationStopEnabled;
    [ObservableProperty] private string _patrolRoute;
    [ObservableProperty] private string _targetFilter;
    [ObservableProperty] private bool _showRoiOverlay;
    public string Activity => DisplayStatus(StatusMessage, IsRunning, IsCoastalPatrolSelected ? "沿岸巡逻中" : "辅助中");
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Activity))] private string _statusMessage;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Activity))] private bool _isRunning;
    [ObservableProperty] private VisionPreviewSnapshot _preview;

    public override bool CanChangePatrol => !IsRunning && !IsStarting;
    public override bool RequiresIsland => IsCoastalPatrolSelected;
    public bool IsCoastalPatrolSelected => BeachcombingPatrolRoutes.ParseMode(PatrolRoute) == BeachcombingPatrolMode.CoastalLoop;
    public int ModeIndex
    {
        get => IsCoastalPatrolSelected ? 1 : 0;
        set { if (CanChangePatrol && value is 0 or 1) PatrolRoute = PatrolRoutes[value]; }
    }

    public int HarvestedCount => _service.HarvestedCount;
    public int AlertStopCount => _service.AlertStopCount;
    public int SpookedCount => _service.SpookedCount;

    public BeachcombingPageViewModel(IBeachcombingService service, IIslandCacheSessionService cache) : base(cache)
    {
        _service = service;
        _autoSwitchClampEnabled = service.AutoSwitchClampEnabled;
        _forceWalkApproachEnabled = service.ForceWalkApproachEnabled;
        _alertExclamationStopEnabled = service.AlertExclamationStopEnabled;
        _patrolRoute = BeachcombingPatrolRoutes.NormalizeLabel(service.PatrolRoute);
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
        PatrolRoute = BeachcombingPatrolRoutes.NormalizeLabel(_service.PatrolRoute);
        StatusMessage = _service.StatusText;
        Preview = _service.GetPreviewSnapshot();
        OnPropertyChanged(nameof(CanChangePatrol));
        OnPropertyChanged(nameof(HarvestedCount));
        OnPropertyChanged(nameof(AlertStopCount));
        OnPropertyChanged(nameof(SpookedCount));
    }

    partial void OnIsRunningChanged(bool value) => RefreshGate();
    partial void OnAutoSwitchClampEnabledChanged(bool value) => _service.AutoSwitchClampEnabled = value;
    partial void OnForceWalkApproachEnabledChanged(bool value) => _service.ForceWalkApproachEnabled = value;
    partial void OnAlertExclamationStopEnabledChanged(bool value) => _service.AlertExclamationStopEnabled = value;
    partial void OnPatrolRouteChanged(string value)
    {
        if (_service.PatrolRoute != value) _service.PatrolRoute = value;
        RefreshGate();
        OnPropertyChanged(nameof(IsCoastalPatrolSelected));
        OnPropertyChanged(nameof(ModeIndex));
    }
    partial void OnTargetFilterChanged(string value) => _service.TargetFilter = value;
    partial void OnShowRoiOverlayChanged(bool value) => _service.ShowRoiOverlay = value;

    [RelayCommand]
    private async Task StartBeachcombingAsync()
    {
        if (!CanStart) return;
        IsStarting = true;
        try { StatusMessage = await _service.StartAsync(); }
        finally { IsStarting = false; }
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
