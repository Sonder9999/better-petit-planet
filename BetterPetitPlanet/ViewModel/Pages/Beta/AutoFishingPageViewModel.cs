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

    public IReadOnlyList<string> FishingModes { get; } = FishingReelAlgorithmRegistry.DisplayNames;
    public IReadOnlyList<string> ShadowFilters { get; } = ["金色优先 + 全钓", "仅金色鱼影", "五条小鱼群优先"];
    private static readonly FishingPatrolMode[] Modes =
        [FishingPatrolMode.Stationary, FishingPatrolMode.Coastal, FishingPatrolMode.Inland];

    public IReadOnlyList<string> PatrolModes { get; } = Array.ConvertAll(Modes, mode => mode.DisplayName());
    public bool RequiresIsland => SelectedPatrolModeIndex > 0;
    public bool CanChangePatrol => !IsRunning && !IsReadingCache && !IsStarting;
    public bool CanStart => CanChangePatrol && !ShowReadNotice;
    public string IslandCacheStatus => IsReadingCache ? "正在读取…" : _service.IslandCacheStatus;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(RequiresIsland))]
    private int _selectedPatrolModeIndex;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanStart))]
    private bool _showReadNotice;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanChangePatrol), nameof(CanStart), nameof(IslandCacheStatus))]
    private bool _isReadingCache;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanChangePatrol), nameof(CanStart))]
    private bool _isStarting;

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

    public AutoFishingPageViewModel(IAutoFishingService service)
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
        OnPropertyChanged(nameof(IslandCacheStatus));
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
        ShowReadNotice = false;
        if (value < 0 || value >= Modes.Length || !CanChangePatrol) return;
        _service.PatrolMode = Modes[value];
        StatusMessage = RequiresIsland ? "巡视时请保持游戏在前台" : "原地钓鱼无需读取缓存";
    }

    [RelayCommand]
    private void RequestCacheRead() => ShowReadNotice = RequiresIsland && CanChangePatrol;

    [RelayCommand]
    private void CancelCacheRead() => ShowReadNotice = false;

    [RelayCommand]
    private async Task ConfirmCacheReadAsync()
    {
        if (!ShowReadNotice || !RequiresIsland || !CanChangePatrol) return;
        IsReadingCache = true;
        ShowReadNotice = false;
        try { await _service.ReadIslandCacheAsync(); }
        finally
        {
            IsReadingCache = false;
            RefreshFromService();
        }
    }

    [RelayCommand]
    private async Task StartFishingAsync()
    {
        if (!CanStart) return;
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
