using System.Collections.Generic;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.View.Pages.Beta;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Wpf.Ui;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public partial class MapScannerPageViewModel : ObservableObject
{
    private readonly IMapScannerService _service;
    private readonly INavigationService _navigationService;

    public IReadOnlyList<string> ResolutionOptions { get; } = ["1920×1080 (自动)", "2560×1440 (2K)", "1280×720 (720p)"];

    [ObservableProperty] private string _resolutionBaseline;
    [ObservableProperty] private string _stepPulseWidth;
    [ObservableProperty] private bool _bundleAdjustmentEnabled;
    [ObservableProperty] private bool _showRoiOverlay;
    [ObservableProperty] private string _statusMessage;
    [ObservableProperty] private bool _isRunning;

    public double ProgressPercent => _service.ProgressPercent;
    public string TileProgressText => _service.TileProgressText;
    public string CurrentChunkText => _service.CurrentChunkText;
    public string ReprojectionErrorText => _service.ReprojectionErrorText;
    public VisionPreviewSnapshot Preview => _service.GetPreviewSnapshot();

    public MapScannerPageViewModel(IMapScannerService service, INavigationService navigationService)
    {
        _service = service;
        _navigationService = navigationService;
        _resolutionBaseline = service.ResolutionBaseline;
        _stepPulseWidth = service.StepPulseWidth;
        _bundleAdjustmentEnabled = service.BundleAdjustmentEnabled;
        _showRoiOverlay = service.ShowRoiOverlay;
        _statusMessage = service.StatusText;
        _isRunning = service.IsRunning;
    }

    partial void OnResolutionBaselineChanged(string value) => _service.ResolutionBaseline = value;
    partial void OnStepPulseWidthChanged(string value) => _service.StepPulseWidth = value;
    partial void OnBundleAdjustmentEnabledChanged(bool value) => _service.BundleAdjustmentEnabled = value;
    partial void OnShowRoiOverlayChanged(bool value) => _service.ShowRoiOverlay = value;

    [RelayCommand]
    private async Task StartScanAsync()
    {
        StatusMessage = await _service.StartAsync();
        IsRunning = _service.IsRunning;
    }

    [RelayCommand]
    private async Task PauseScanAsync()
    {
        StatusMessage = await _service.StopAsync();
        IsRunning = _service.IsRunning;
    }

    [RelayCommand]
    private async Task CaptureSnapshotAsync() => StatusMessage = await _service.CaptureSnapshotAsync();

    [RelayCommand]
    private void NavigateToModelingPreview() => _navigationService.Navigate(typeof(ModelingPreviewPage));
}
