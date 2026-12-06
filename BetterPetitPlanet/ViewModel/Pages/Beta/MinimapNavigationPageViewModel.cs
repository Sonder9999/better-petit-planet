using BetterPetitPlanet.Core.Beta;
using CommunityToolkit.Mvvm.ComponentModel;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public partial class MinimapNavigationPageViewModel : ObservableObject
{
    private readonly IMinimapNavigationService _service;

    [ObservableProperty] private bool _minimapOverlayEnabled;
    [ObservableProperty] private bool _layeredAStarEnabled;
    [ObservableProperty] private int _minimapSizePx;
    [ObservableProperty] private int _minimapOpacityPercent;
    [ObservableProperty] private string _statusMessage;

    public int FishingSpotsCount => _service.FishingSpotsCount;
    public int BeachZonesCount => _service.BeachZonesCount;
    public int TreesAndOresCount => _service.TreesAndOresCount;
    public int FarmAndFlowerTilesCount => _service.FarmAndFlowerTilesCount;

    public MinimapNavigationPageViewModel(IMinimapNavigationService service)
    {
        _service = service;
        _minimapOverlayEnabled = service.MinimapOverlayEnabled;
        _layeredAStarEnabled = service.LayeredAStarEnabled;
        _minimapSizePx = service.MinimapSizePx;
        _minimapOpacityPercent = service.MinimapOpacityPercent;
        _statusMessage = service.StatusText;
    }

    partial void OnMinimapOverlayEnabledChanged(bool value) => _service.MinimapOverlayEnabled = value;
    partial void OnLayeredAStarEnabledChanged(bool value) => _service.LayeredAStarEnabled = value;
    partial void OnMinimapSizePxChanged(int value) => _service.MinimapSizePx = value;
    partial void OnMinimapOpacityPercentChanged(int value) => _service.MinimapOpacityPercent = value;
}
