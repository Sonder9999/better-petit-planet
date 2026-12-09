using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.GameTask.AutoFishing;
using BetterPetitPlanet.GameTask.AutoFishing.Algorithms;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public partial class AutoFishingPageViewModel : ObservableObject
{
    private readonly IAutoFishingService _service;
    private readonly IAutoFishingPatrolService? _patrolService;

    public IReadOnlyList<string> FishingModes { get; } = FishingReelAlgorithmRegistry.DisplayNames;
    public IReadOnlyList<string> ShadowFilters { get; } = ["金色优先 + 全钓", "仅金色鱼影", "五条小鱼群优先"];
    public IReadOnlyList<string> PatrolModes { get; } = ["定点", "海岸巡逻", "白线巡线"];
    public IReadOnlyList<string> PatrolDirections { get; } = ["自动", "向左", "向右"];

    [ObservableProperty] private string _fishingMode;
    [ObservableProperty] private string _targetShadowFilter;
    [ObservableProperty] private string _selectedPatrolMode;
    [ObservableProperty] private string _selectedPatrolDirection;
    [ObservableProperty] private bool _autoCastEnabled;
    [ObservableProperty] private bool _autoHookOnBiteEnabled;
    [ObservableProperty] private bool _enableLineRegionLock;
    [ObservableProperty] private bool _enableShadowDetection;
    [ObservableProperty] private bool _showRoiOverlay;
    [ObservableProperty] private string _statusMessage;
    [ObservableProperty] private bool _isRunning;

    public bool IsPatrolDirectionEnabled => SelectedPatrolMode != "定点";
    public string StateMachineStage => _service.StateMachineStage;
    public string TensionStatusText => _service.TensionStatusText;
    public string DetectedToolText => _service.DetectedToolText;
    public string ShadowStatusText => _service.ShadowStatusText;
    public string PatrolStatusText => _patrolService?.PatrolStatusText ?? "定点模式";
    public string CatchStatsSummaryText => _patrolService?.CatchStatsSummaryText ?? "共 0 (普 0 / 紫 0 / 金 0 / 焕彩 0)";
    public int CaughtCount => _service.CaughtCount;
    public int GoldenShadowCount => _service.GoldenShadowCount;
    public string AvgLatencyText => $"{_service.AvgFrameLatencyMs:0.0}ms";
    public VisionPreviewSnapshot Preview => _service.GetPreviewSnapshot();

    public AutoFishingPageViewModel(IAutoFishingService service)
    {
        _service = service;
        _patrolService = service as IAutoFishingPatrolService;
        _fishingMode = service.FishingMode;
        _targetShadowFilter = service.TargetShadowFilter;
        _selectedPatrolMode = FormatPatrolMode(_patrolService?.PatrolMode ?? FishingPatrolMode.FixedSpot);
        _selectedPatrolDirection = FormatPatrolDirection(_patrolService?.PatrolDirection ?? FishingPatrolDirection.Auto);
        _autoCastEnabled = service.AutoCastEnabled;
        _autoHookOnBiteEnabled = service.AutoHookOnBiteEnabled;
        _enableLineRegionLock = service.EnableLineRegionLock;
        _enableShadowDetection = service.EnableShadowDetection;
        _showRoiOverlay = service.ShowRoiOverlay;
        _statusMessage = service.StatusText;
        _isRunning = service.IsRunning;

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
        OnPropertyChanged(nameof(StateMachineStage));
        OnPropertyChanged(nameof(TensionStatusText));
        OnPropertyChanged(nameof(DetectedToolText));
        OnPropertyChanged(nameof(ShadowStatusText));
        OnPropertyChanged(nameof(PatrolStatusText));
        OnPropertyChanged(nameof(CatchStatsSummaryText));
        OnPropertyChanged(nameof(CaughtCount));
        OnPropertyChanged(nameof(GoldenShadowCount));
        OnPropertyChanged(nameof(AvgLatencyText));
        OnPropertyChanged(nameof(Preview));
    }

    partial void OnFishingModeChanged(string value) => _service.FishingMode = value;
    partial void OnTargetShadowFilterChanged(string value) => _service.TargetShadowFilter = value;
    partial void OnSelectedPatrolModeChanged(string value)
    {
        if (_patrolService is not null)
            _patrolService.PatrolMode = ParsePatrolMode(value);
        OnPropertyChanged(nameof(IsPatrolDirectionEnabled));
        OnPropertyChanged(nameof(PatrolStatusText));
    }
    partial void OnSelectedPatrolDirectionChanged(string value)
    {
        if (_patrolService is not null)
            _patrolService.PatrolDirection = ParsePatrolDirection(value);
    }
    partial void OnAutoCastEnabledChanged(bool value) => _service.AutoCastEnabled = value;
    partial void OnAutoHookOnBiteEnabledChanged(bool value) => _service.AutoHookOnBiteEnabled = value;
    partial void OnEnableLineRegionLockChanged(bool value) => _service.EnableLineRegionLock = value;
    partial void OnEnableShadowDetectionChanged(bool value) => _service.EnableShadowDetection = value;
    partial void OnShowRoiOverlayChanged(bool value) => _service.ShowRoiOverlay = value;

    private static string FormatPatrolMode(FishingPatrolMode mode) => mode switch
    {
        FishingPatrolMode.CoastlinePatrol => "海岸巡逻",
        FishingPatrolMode.WhiteLinePatrol => "白线巡线",
        _ => "定点"
    };

    private static FishingPatrolMode ParsePatrolMode(string text) => text switch
    {
        "海岸巡逻" => FishingPatrolMode.CoastlinePatrol,
        "白线巡线" => FishingPatrolMode.WhiteLinePatrol,
        _ => FishingPatrolMode.FixedSpot
    };

    private static string FormatPatrolDirection(FishingPatrolDirection dir) => dir switch
    {
        FishingPatrolDirection.Left => "向左",
        FishingPatrolDirection.Right => "向右",
        _ => "自动"
    };

    private static FishingPatrolDirection ParsePatrolDirection(string text) => text switch
    {
        "向左" => FishingPatrolDirection.Left,
        "向右" => FishingPatrolDirection.Right,
        _ => FishingPatrolDirection.Auto
    };

    [RelayCommand]
    private async Task StartFishingAsync()
    {
        StatusMessage = await _service.StartAsync();
        RefreshFromService();
    }

    [RelayCommand]
    private async Task EmergencyStopAsync()
    {
        StatusMessage = await _service.StopAsync();
        RefreshFromService();
    }

    [RelayCommand]
    private async Task CaptureSnapshotAsync() => StatusMessage = await _service.CaptureSnapshotAsync();
}
