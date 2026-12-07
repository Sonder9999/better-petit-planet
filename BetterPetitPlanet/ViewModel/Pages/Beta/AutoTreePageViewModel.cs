using System;
using System.Threading.Tasks;
using System.Windows;
using BetterPetitPlanet.Core.Beta;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public partial class AutoTreePageViewModel : ObservableObject
{
    private readonly IAutoTreeService _service;

    [ObservableProperty] private bool _showRoiOverlay;
    [ObservableProperty] private string _statusMessage;
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private VisionPreviewSnapshot _preview;

    public string ModelBadge => _service.ModelBadge;
    public int DetectedTreeCount => _service.DetectedTreeCount;
    public string AvgLatencyText => _service.AvgFrameLatencyMs > 0 ? $"{_service.AvgFrameLatencyMs:0.0} ms" : "待机";

    public AutoTreePageViewModel(IAutoTreeService service)
    {
        _service = service;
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
        OnPropertyChanged(nameof(DetectedTreeCount));
        OnPropertyChanged(nameof(AvgLatencyText));
    }

    partial void OnShowRoiOverlayChanged(bool value) => _service.ShowRoiOverlay = value;

    [RelayCommand]
    private async Task StartPreviewAsync()
    {
        StatusMessage = await _service.StartAsync();
        RefreshFromService();
    }

    [RelayCommand]
    private async Task StopPreviewAsync()
    {
        StatusMessage = await _service.StopAsync();
        RefreshFromService();
    }

    [RelayCommand]
    private async Task CaptureSnapshotAsync() => StatusMessage = await _service.CaptureSnapshotAsync();
}
