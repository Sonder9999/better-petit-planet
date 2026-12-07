using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.GameTask.Common;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public partial class TreeFlowerFarmPageViewModel : ObservableObject
{
    private readonly ITreeFlowerFarmService _service;

    public IReadOnlyList<string> SubModes { get; } =
    [
        LiveTreeFlowerFarmService.SubModeTree,
        LiveTreeFlowerFarmService.SubModeMining,
        LiveTreeFlowerFarmService.SubModeFlower,
        LiveTreeFlowerFarmService.SubModeCrop
    ];
    public IReadOnlyList<string> TreeBehaviors { get; } = ["摇果 + 砍树", "仅摇果树", "仅砍树取木", "镐子挖矿"];

    [ObservableProperty] private string _activeSubMode;
    [ObservableProperty] private string _treeBehavior;
    [ObservableProperty] private bool _eightNeighborPickupEnabled;
    [ObservableProperty] private bool _dedupAndEscUnstuckEnabled;
    [ObservableProperty] private bool _flowerBatchWateringEnabled;
    [ObservableProperty] private bool _cropHarvestWhitelistEnabled;
    [ObservableProperty] private bool _showRoiOverlay;
    [ObservableProperty] private string _statusMessage;
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private VisionPreviewSnapshot _preview;

    public string ActiveModelBadge => _service.ActiveModelBadge;
    public string DetectionSummaryText => _service.DetectionSummaryText;

    public TreeFlowerFarmPageViewModel(ITreeFlowerFarmService service)
    {
        _service = service;
        _activeSubMode = service.ActiveSubMode;
        _treeBehavior = service.TreeBehavior;
        _eightNeighborPickupEnabled = service.EightNeighborPickupEnabled;
        _dedupAndEscUnstuckEnabled = service.DedupAndEscUnstuckEnabled;
        _flowerBatchWateringEnabled = service.FlowerBatchWateringEnabled;
        _cropHarvestWhitelistEnabled = service.CropHarvestWhitelistEnabled;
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
        OnPropertyChanged(nameof(ActiveModelBadge));
        OnPropertyChanged(nameof(DetectionSummaryText));
    }

    partial void OnActiveSubModeChanged(string value)
    {
        _service.ActiveSubMode = value;
        RefreshFromService();
    }

    partial void OnTreeBehaviorChanged(string value) => _service.TreeBehavior = value;
    partial void OnEightNeighborPickupEnabledChanged(bool value) => _service.EightNeighborPickupEnabled = value;
    partial void OnDedupAndEscUnstuckEnabledChanged(bool value) => _service.DedupAndEscUnstuckEnabled = value;
    partial void OnFlowerBatchWateringEnabledChanged(bool value) => _service.FlowerBatchWateringEnabled = value;
    partial void OnCropHarvestWhitelistEnabledChanged(bool value) => _service.CropHarvestWhitelistEnabled = value;
    partial void OnShowRoiOverlayChanged(bool value) => _service.ShowRoiOverlay = value;

    [RelayCommand]
    private void SelectSubMode(string mode) => ActiveSubMode = mode;

    [RelayCommand]
    private async Task StartExecutionAsync()
    {
        StatusMessage = await _service.StartAsync();
        RefreshFromService();
    }

    [RelayCommand]
    private async Task StopExecutionAsync()
    {
        StatusMessage = await _service.StopAsync();
        RefreshFromService();
    }

    [RelayCommand]
    private async Task CaptureSnapshotAsync() => StatusMessage = await _service.CaptureSnapshotAsync();
}
