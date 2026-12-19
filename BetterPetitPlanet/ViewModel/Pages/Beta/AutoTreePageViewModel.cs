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
    private bool _lastMode;

    [ObservableProperty] private bool _showRoiOverlay;
    public string Activity => DisplayStatus(StatusMessage, IsRunning, AutoHarvest ? "伐木巡逻中" : "识别中");
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Activity))] private string _statusMessage;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Activity))] private bool _isRunning;
    [ObservableProperty] private VisionPreviewSnapshot _preview;

    public override bool CanChangePatrol => !IsRunning && !IsStarting;
    public override bool RequiresIsland => AutoHarvest;
    public int ModeIndex
    {
        get => AutoHarvest ? 1 : 0;
        set { if (value is 0 or 1) AutoHarvest = value == 1; }
    }

    public bool AutoHarvest
    {
        get => _service.AutoHarvest;
        set
        {
            if (!CanChangePatrol) return;
            _service.AutoHarvest = value;
        }
    }
    partial void OnIsRunningChanged(bool value) => RefreshGate();
    protected override void OnCacheSummaryChanged() => OnPropertyChanged(nameof(TreeSummary));
    public string TreeSummary => CacheState.Summary is { } s ? $"候选树木 {s.TreeAnchors} 棵" : "等待岛屿缓存";
    public int DetectedTreeCount => _service.DetectedTreeCount;

    public AutoTreePageViewModel(IAutoTreeService service, IIslandCacheSessionService cache) : base(cache)
    {
        _service = service;
        _lastMode = service.AutoHarvest;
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
        if (_lastMode != AutoHarvest)
        {
            _lastMode = AutoHarvest;
            OnPropertyChanged(nameof(AutoHarvest));
            OnPropertyChanged(nameof(ModeIndex));
            RefreshGate();
        }
        StatusMessage = _service.StatusText;
        Preview = _service.GetPreviewSnapshot();
        OnPropertyChanged(nameof(DetectedTreeCount));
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
