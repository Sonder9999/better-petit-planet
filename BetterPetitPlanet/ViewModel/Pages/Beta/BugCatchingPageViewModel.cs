using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using BetterPetitPlanet.Core.Beta;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public partial class BugCatchingPageViewModel : ObservableObject
{
    private readonly IBugCatchingService _service;

    public IReadOnlyList<string> TimingProfiles { get; } = ["半自动高亮标瞬发 (一期)", "树干静止虫 (后续规划)", "地面/飞虫 (后续规划)"];

    [ObservableProperty] private bool _autoSwitchNetEnabled;
    [ObservableProperty] private bool _forceWalkEnabled;
    [ObservableProperty] private string _bugTimingProfile;
    [ObservableProperty] private bool _autoSkipNewSpeciesPopup;
    [ObservableProperty] private bool _showRoiOverlay;
    [ObservableProperty] private string _statusMessage;
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private VisionPreviewSnapshot _preview;

    public int CaughtCount => _service.CaughtCount;
    public int NewSpeciesCount => _service.NewSpeciesCount;

    public BugCatchingPageViewModel(IBugCatchingService service)
    {
        _service = service;
        _autoSwitchNetEnabled = service.AutoSwitchNetEnabled;
        _forceWalkEnabled = service.ForceWalkEnabled;
        _bugTimingProfile = service.BugTimingProfile;
        _autoSkipNewSpeciesPopup = service.AutoSkipNewSpeciesPopup;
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
        OnPropertyChanged(nameof(CaughtCount));
        OnPropertyChanged(nameof(NewSpeciesCount));
    }

    partial void OnAutoSwitchNetEnabledChanged(bool value) => _service.AutoSwitchNetEnabled = value;
    partial void OnForceWalkEnabledChanged(bool value) => _service.ForceWalkEnabled = value;
    partial void OnBugTimingProfileChanged(string value) => _service.BugTimingProfile = value;
    partial void OnAutoSkipNewSpeciesPopupChanged(bool value) => _service.AutoSkipNewSpeciesPopup = value;
    partial void OnShowRoiOverlayChanged(bool value) => _service.ShowRoiOverlay = value;

    [RelayCommand]
    private async Task StartBugCatchingAsync()
    {
        StatusMessage = await _service.StartAsync();
        RefreshFromService();
    }

    [RelayCommand]
    private async Task SemiAutoSwingAsync()
    {
        StatusMessage = await _service.StopAsync();
        RefreshFromService();
    }

    [RelayCommand]
    private async Task CaptureSnapshotAsync() => StatusMessage = await _service.CaptureSnapshotAsync();
}
