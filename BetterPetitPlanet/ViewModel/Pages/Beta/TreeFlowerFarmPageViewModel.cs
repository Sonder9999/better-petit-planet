using System.Collections.Generic;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Beta;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public partial class TreeFlowerFarmPageViewModel : ObservableObject
{
    private readonly ITreeFlowerFarmService _service;

    public IReadOnlyList<string> SubModes { get; } = ["砍树 / 摇果", "挖矿 (T11)", "收花与浇水 (petit_tree_flower)", "农田收菜 (3×3 丰硕/奇异)"];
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

    public VisionPreviewSnapshot Preview => _service.GetPreviewSnapshot();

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
    }

    partial void OnActiveSubModeChanged(string value)
    {
        _service.ActiveSubMode = value;
        OnPropertyChanged(nameof(Preview));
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
        IsRunning = _service.IsRunning;
    }

    [RelayCommand]
    private async Task CaptureSnapshotAsync() => StatusMessage = await _service.CaptureSnapshotAsync();
}
