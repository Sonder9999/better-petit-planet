using System.Threading.Tasks;
using System.Windows;
using BetterPetitPlanet.Core.Beta;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public partial class MinimapNavigationPageViewModel : ObservableObject
{
    private readonly IMinimapNavigationService _service;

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
        _isEditMode = service.IsEditMode;
        _isOverviewMode = service.IsOverviewMode;
        _isWindowedMode = service.IsWindowedMode;
        _allowScreenCapture = service.AllowScreenCapture;
        _statusMessage = service.StatusText;
        _loadedMapName = service.LoadedMapName;
        _poseSummaryText = service.PoseSummaryText;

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
        OnPropertyChanged(nameof(FishingSpotsCount));
        OnPropertyChanged(nameof(BeachZonesCount));
        OnPropertyChanged(nameof(TreesAndOresCount));
        OnPropertyChanged(nameof(FarmAndFlowerTilesCount));
    }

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
}
