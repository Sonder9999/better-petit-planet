using System.Collections.Generic;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Beta;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public partial class ModelingPreviewPageViewModel : ObservableObject
{
    private readonly IModelingPreviewService _service;

    public IReadOnlyList<string> ViewModes { get; } = ["2.5D 高程预览", "2D 俯视", "3D 网格 (WebView2)"];
    public IReadOnlyList<string> IslandTemplates { get; } = ["PetitMaker v3", "Hexia (early game)", "custom-fd95819a"];

    [ObservableProperty] private string _activeViewMode;
    [ObservableProperty] private bool _showElevationLayers;
    [ObservableProperty] private bool _showCoastlineBoundary;
    [ObservableProperty] private bool _showObstaclesAndPier;
    [ObservableProperty] private bool _showIslandPois;
    [ObservableProperty] private string _targetIslandTemplate;
    [ObservableProperty] private string _statusMessage;

    public ModelingPreviewPageViewModel(IModelingPreviewService service)
    {
        _service = service;
        _activeViewMode = service.ActiveViewMode;
        _showElevationLayers = service.ShowElevationLayers;
        _showCoastlineBoundary = service.ShowCoastlineBoundary;
        _showObstaclesAndPier = service.ShowObstaclesAndPier;
        _showIslandPois = service.ShowIslandPois;
        _targetIslandTemplate = service.TargetIslandTemplate;
        _statusMessage = service.StatusText;
    }

    partial void OnActiveViewModeChanged(string value) => _service.ActiveViewMode = value;
    partial void OnShowElevationLayersChanged(bool value) => _service.ShowElevationLayers = value;
    partial void OnShowCoastlineBoundaryChanged(bool value) => _service.ShowCoastlineBoundary = value;
    partial void OnShowObstaclesAndPierChanged(bool value) => _service.ShowObstaclesAndPier = value;
    partial void OnShowIslandPoisChanged(bool value) => _service.ShowIslandPois = value;
    partial void OnTargetIslandTemplateChanged(string value) => _service.TargetIslandTemplate = value;

    [RelayCommand]
    private void SelectViewMode(string mode) => ActiveViewMode = mode;

    [RelayCommand]
    private async Task RebuildModelAsync() => StatusMessage = await _service.RebuildTerrainModelAsync();

    [RelayCommand]
    private async Task OpenLocalPetitMakerAsync() => StatusMessage = await _service.OpenLocalPetitMakerAsync();

    [RelayCommand]
    private async Task ExportJsonAsync() => StatusMessage = await _service.ExportPetitMakerJsonAsync();
}
