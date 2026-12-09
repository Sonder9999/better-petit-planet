using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using BetterPetitPlanet.Core.Beta;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public sealed record WoodcuttingModeOption(string Key, string Label);

public partial class AutoTreePageViewModel : ObservableObject
{
    private readonly IAutoTreeService _service;

    [ObservableProperty] private bool _showRoiOverlay;
    [ObservableProperty] private string _executionMode;
    [ObservableProperty] private bool _shakeBeforeChop;
    [ObservableProperty] private bool _enablePickupSweep;
    [ObservableProperty] private bool _autoEatEnabled;
    [ObservableProperty] private string _statusMessage;
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private VisionPreviewSnapshot _preview;

    public IReadOnlyList<WoodcuttingModeOption> ModeOptions { get; } =
    [
        new("PreviewOnly", "仅视觉预览（无键鼠输入）"),
        new("ChopAndShake", "自动摇果 + 砍树（全链路）"),
        new("ChopOnly", "仅自动砍树"),
        new("ShakeOnly", "仅自动摇果")
    ];

    public string ModelBadge => _service.ModelBadge;
    public string StageText => _service.StageText;
    public int DetectedTreeCount => _service.DetectedTreeCount;
    public string ProgressText => $"{_service.CompletedTreeCount} / {_service.TotalTargetCount} 棵";
    public string AvgLatencyText => _service.AvgFrameLatencyMs > 0 ? $"{_service.AvgFrameLatencyMs:0.0} ms" : "待机";

    public AutoTreePageViewModel(IAutoTreeService service)
    {
        _service = service;
        _showRoiOverlay = service.ShowRoiOverlay;
        _executionMode = service.ExecutionMode;
        _shakeBeforeChop = service.ShakeBeforeChop;
        _enablePickupSweep = service.EnablePickupSweep;
        _autoEatEnabled = service.AutoEatEnabled;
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
        OnPropertyChanged(nameof(StageText));
        OnPropertyChanged(nameof(DetectedTreeCount));
        OnPropertyChanged(nameof(ProgressText));
        OnPropertyChanged(nameof(AvgLatencyText));
    }

    partial void OnShowRoiOverlayChanged(bool value) => _service.ShowRoiOverlay = value;
    partial void OnExecutionModeChanged(string value) => _service.ExecutionMode = value;
    partial void OnShakeBeforeChopChanged(bool value) => _service.ShakeBeforeChop = value;
    partial void OnEnablePickupSweepChanged(bool value) => _service.EnablePickupSweep = value;
    partial void OnAutoEatEnabledChanged(bool value) => _service.AutoEatEnabled = value;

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

    [RelayCommand]
    private async Task ResetDailyProgressAsync()
    {
        StatusMessage = await _service.ResetDailyProgressAsync();
        RefreshFromService();
    }
}
