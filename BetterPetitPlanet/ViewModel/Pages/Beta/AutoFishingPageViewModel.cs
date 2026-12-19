using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;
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

public partial class AutoFishingPageViewModel : IslandAwareViewModel
{
    private readonly IAutoFishingService _service;

    public IReadOnlyList<string> FishingModes { get; } = FishingReelAlgorithmRegistry.DisplayNames;
    public IReadOnlyList<string> ShadowFilters { get; } = ["金色优先 + 全钓", "仅金色鱼影", "五条小鱼群优先"];
    private static readonly FishingPatrolMode[] Modes =
        [FishingPatrolMode.Stationary, FishingPatrolMode.Coastal, FishingPatrolMode.Inland];

    public IReadOnlyList<string> PatrolModes { get; } = Array.ConvertAll(Modes, mode => mode.DisplayName());
    public override bool RequiresIsland => SelectedPatrolModeIndex > 0;
    public override bool CanChangePatrol => !IsRunning && !IsStarting;
    [ObservableProperty] private int _selectedPatrolModeIndex;

    [ObservableProperty] private string _fishingMode;
    [ObservableProperty] private string _targetShadowFilter;
    [ObservableProperty] private bool _autoCastEnabled;
    [ObservableProperty] private bool _autoHookOnBiteEnabled;
    [ObservableProperty] private bool _enableLineRegionLock;
    [ObservableProperty] private bool _enableShadowDetection;
    [ObservableProperty] private bool _showRoiOverlay;
    [ObservableProperty] private string _statusMessage;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanChangePatrol), nameof(CanStart))]
    private bool _isRunning;

    public string StateMachineStage => _service.StateMachineStage;
    public string TensionStatusText => _service.TensionStatusText;
    public string DetectedToolText => _service.DetectedToolText;
    public string ShadowStatusText => _service.ShadowStatusText;
    public int CaughtCount => _service.CaughtCount;
    public int GoldenShadowCount => _service.GoldenShadowCount;
    public string AvgLatencyText => $"{_service.AvgFrameLatencyMs:0.0}ms";
    public VisionPreviewSnapshot Preview => _service.GetPreviewSnapshot();

    public AutoFishingPageViewModel(IAutoFishingService service, IIslandCacheSessionService cache) : base(cache)
    {
        _service = service;
        _selectedPatrolModeIndex = Array.IndexOf(Modes, service.PatrolMode);
        _fishingMode = service.FishingMode;
        _targetShadowFilter = service.TargetShadowFilter;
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
        SelectedPatrolModeIndex = Array.IndexOf(Modes, _service.PatrolMode);
        StatusMessage = _service.StatusText;
        OnPropertyChanged(nameof(StateMachineStage));
        OnPropertyChanged(nameof(TensionStatusText));
        OnPropertyChanged(nameof(DetectedToolText));
        OnPropertyChanged(nameof(ShadowStatusText));
        OnPropertyChanged(nameof(CaughtCount));
        OnPropertyChanged(nameof(GoldenShadowCount));
        OnPropertyChanged(nameof(AvgLatencyText));
        OnPropertyChanged(nameof(Preview));
    }

    partial void OnFishingModeChanged(string value) => _service.FishingMode = value;
    partial void OnTargetShadowFilterChanged(string value) => _service.TargetShadowFilter = value;
    partial void OnAutoCastEnabledChanged(bool value) => _service.AutoCastEnabled = value;
    partial void OnAutoHookOnBiteEnabledChanged(bool value) => _service.AutoHookOnBiteEnabled = value;
    partial void OnEnableLineRegionLockChanged(bool value) => _service.EnableLineRegionLock = value;
    partial void OnEnableShadowDetectionChanged(bool value) => _service.EnableShadowDetection = value;
    partial void OnShowRoiOverlayChanged(bool value) => _service.ShowRoiOverlay = value;

    partial void OnSelectedPatrolModeIndexChanged(int value)
    {
        RefreshGate();
        if (value < 0 || value >= Modes.Length || !CanChangePatrol) return;
        if (_service.PatrolMode == Modes[value]) return;
        _service.PatrolMode = Modes[value];
        StatusMessage = RequiresIsland ? "巡视时请保持游戏在前台" : "原地钓鱼无需读取缓存";
    }

    [RelayCommand]
    private async Task StartFishingAsync()
    {
        if (!CanStart) { if (NeedsCache) StatusMessage = "请先读取本地缓存"; return; }
        IsStarting = true;
        try
        {
            var status = await _service.StartAsync();
            RefreshFromService();
            if (!IsRunning) StatusMessage = status;
        }
        finally { IsStarting = false; }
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
