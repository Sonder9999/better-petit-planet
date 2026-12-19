using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;
using System;
using System.Threading.Tasks;
using System.Windows;
using BetterPetitPlanet.Core.Beta;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public partial class AutoTreePageViewModel : IslandAwareViewModel
{
    private readonly IAutoTreeService _service;

    [ObservableProperty] private bool _showRoiOverlay;
    [ObservableProperty] private string _statusMessage;
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private VisionPreviewSnapshot _preview;

    public override bool CanChangePatrol => !IsRunning && !IsStarting;
    public override bool RequiresIsland => AutoHarvest;
    public bool AutoHarvest
    {
        get => _service.AutoHarvest;
        set
        {
            if (!CanChangePatrol) return;
            _service.AutoHarvest = value;
            OnPropertyChanged();
            RefreshGate();
        }
    }
    partial void OnIsRunningChanged(bool value) => RefreshGate();
    public string ModelBadge => _service.ModelBadge;
    public int DetectedTreeCount => _service.DetectedTreeCount;
    public string AvgLatencyText => _service.AvgFrameLatencyMs > 0 ? $"{_service.AvgFrameLatencyMs:0.0} ms" : "待机";

    public AutoTreePageViewModel(IAutoTreeService service, IIslandCacheSessionService cache) : base(cache)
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
        OnPropertyChanged(nameof(ModelBadge));
        OnPropertyChanged(nameof(DetectedTreeCount));
        OnPropertyChanged(nameof(AvgLatencyText));
    }

    partial void OnShowRoiOverlayChanged(bool value) => _service.ShowRoiOverlay = value;

    [RelayCommand]
    private async Task StartPreviewAsync()
    {
        if (!CanStart) return;
        IsStarting = true;
        try { StatusMessage = await _service.StartAsync(); }
        finally { IsStarting = false; }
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
