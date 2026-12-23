using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Linq;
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

    public sealed record ReelOption(string Label, string Value);
    public IReadOnlyList<ReelOption> FishingModes { get; } = FishingReelAlgorithmRegistry.All
        .Select(d => new ReelOption(d.Id switch
        {
            FishingReelAlgorithm.AdaptiveRound => "轮次自适应",
            FishingReelAlgorithm.LongGraceYellowResume => "黄线复按",
            _ => d.DisplayName.Split('·')[0]
        }, d.DisplayName)).ToArray();
    public IReadOnlyList<string> ShadowFilters { get; } = ["金色优先 + 全钓", "仅金色鱼影", "五条小鱼群优先"];
    private static readonly FishingPatrolMode[] Modes =
        [FishingPatrolMode.Stationary, FishingPatrolMode.Coastal, FishingPatrolMode.Inland];

    public IReadOnlyList<string> PatrolModes { get; } = Array.ConvertAll(Modes, mode => mode.DisplayName());
    public override bool RequiresIsland => SelectedPatrolModeIndex > 0;
    public override bool CanChangePatrol => !IsRunning && !IsStarting;
    public bool CanChangeModel => !IsRunning && !IsStarting && AvailableModels.Count > 0;
    [ObservableProperty] private int _selectedPatrolModeIndex;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanChangeModel))]
    private IReadOnlyList<string> _availableModels = Array.Empty<string>();
    [ObservableProperty] private string _selectedModel = string.Empty;

    [ObservableProperty] private string _fishingMode;
    [ObservableProperty] private string _targetShadowFilter;
    [ObservableProperty] private bool _autoCastEnabled;
    [ObservableProperty] private bool _autoHookOnBiteEnabled;
    [ObservableProperty] private bool _enableLineRegionLock;
    [ObservableProperty] private bool _enableShadowDetection;
    [ObservableProperty] private bool _showRoiOverlay;
    public string Activity => DisplayStatus(StatusMessage, IsRunning, "钓鱼中");
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Activity))] private string _statusMessage;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanChangePatrol), nameof(CanChangeModel), nameof(CanStart), nameof(CanReadCache), nameof(Activity))]
    private bool _isRunning;

    public string StateMachineStage => IsRunning ? (RequiresIsland ? _service.StateMachineStage :
        _service.StateMachineStage.Split('·')[0].Trim()) : Activity;
    public string TensionStatusText => IsRunning ? _service.TensionStatusText.Split('·')[0].Trim() : "—";
    public string DetectedToolText => IsRunning ? _service.DetectedToolText.Split('(')[0].Trim() : "—";
    public string ShadowStatusText => IsRunning ? _service.ShadowStatusText.Split('(')[0].Trim() : "—";
    public int CaughtCount => _service.CaughtCount;
    public int GoldenShadowCount => _service.GoldenShadowCount;
    public VisionPreviewSnapshot Preview => _service.GetPreviewSnapshot();

    public AutoFishingPageViewModel(IAutoFishingService service, IIslandCacheSessionService cache) : base(cache)
    {
        _service = service;
        _selectedPatrolModeIndex = Array.IndexOf(Modes, service.PatrolMode);
        _availableModels = service.AvailableModels;
        _selectedModel = service.SelectedModel;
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
        var models = _service.AvailableModels;
        if (!AvailableModels.SequenceEqual(models, StringComparer.OrdinalIgnoreCase))
            AvailableModels = models;
        if (!string.Equals(SelectedModel, _service.SelectedModel, StringComparison.OrdinalIgnoreCase))
            SelectedModel = _service.SelectedModel;
        StatusMessage = _service.StatusText;
        OnPropertyChanged(nameof(StateMachineStage));
        OnPropertyChanged(nameof(TensionStatusText));
        OnPropertyChanged(nameof(DetectedToolText));
        OnPropertyChanged(nameof(ShadowStatusText));
        OnPropertyChanged(nameof(CaughtCount));
        OnPropertyChanged(nameof(GoldenShadowCount));
        OnPropertyChanged(nameof(Preview));
    }

    partial void OnSelectedModelChanged(string value)
    {
        if (!CanChangeModel || string.IsNullOrWhiteSpace(value)) return;
        if (string.Equals(_service.SelectedModel, value, StringComparison.OrdinalIgnoreCase)) return;
        _service.SelectedModel = value;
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
        StatusMessage = _service.StatusText;
    }

    [RelayCommand]
    private async Task StartFishingAsync()
    {
        if (!CanStart)
        {
            if (NeedsCache)
            {
                StatusMessage = CacheState.Hint ?? (CacheState.CacheLoaded
                    ? "缓存已读取，实机巡逻需先完成地图扫描（完成后自动对齐）"
                    : "请先读取本地缓存");
            }
            return;
        }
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

    [RelayCommand]
    private void RefreshModels()
    {
        _service.RefreshAvailableModels();
        RefreshFromService();
    }

    [RelayCommand]
    private void OpenModelsFolder()
    {
        string dir = _service.ModelsDirectoryPath;
        if (string.IsNullOrWhiteSpace(dir)) return;
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
    }
}
