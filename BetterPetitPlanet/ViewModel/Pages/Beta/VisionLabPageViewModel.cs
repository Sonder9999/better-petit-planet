using System;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using System.Windows;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public partial class LabModuleToggleRowViewModel : ObservableObject
{
    private readonly IVisionLabService _service;
    private readonly Action _onToggled;

    public string Id { get; }
    public string GroupTag { get; }
    public string Title { get; }
    public string Description { get; }

    [ObservableProperty] private bool _isEnabled;

    public LabModuleToggleRowViewModel(LabModuleToggleItem item, IVisionLabService service, Action onToggled)
    {
        _service = service;
        _onToggled = onToggled;
        Id = item.Id;
        GroupTag = item.GroupTag;
        Title = item.Title;
        Description = item.Description;
        _isEnabled = item.IsEnabled;
    }

    partial void OnIsEnabledChanged(bool value)
    {
        _service.SetModuleEnabled(Id, value);
        _onToggled();
    }
}

public partial class VisionLabPageViewModel : ObservableObject
{
    private readonly IVisionLabService _service;

    public ObservableCollection<LabModuleToggleRowViewModel> Modules { get; } = [];
    public ObservableCollection<LabModuleToggleRowViewModel> YoloModules { get; } = [];
    public ObservableCollection<LabModuleToggleRowViewModel> BaseModules { get; } = [];

    [ObservableProperty] private bool _showRoiOverlay;
    [ObservableProperty] private bool _autoSaveAnomalySnapshots;
    [ObservableProperty] private string _statusMessage;
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private VisionPreviewSnapshot _preview;

    [ObservableProperty] private double _moveGridCount = 5.0;
    [ObservableProperty] private int _selectedMoveModeIndex = 1; // 0=慢走(Ctrl), 1=步行, 2=疾跑(Shift)
    [ObservableProperty] private double _moveNetOffsetMs = 80.0;
    [ObservableProperty] private bool _isMovementTestRunning;
    [ObservableProperty] private string _movementTestStatusText;
    [ObservableProperty] private string _targetPlayerName = string.Empty;
    [ObservableProperty] private bool _isPlayerLocateRunning;
    [ObservableProperty] private string _playerLocateStatusText;

    // NavLab (Phase 1-3: L0 Pose + L1 Primitives + L2 Coastal Patrol)
    [ObservableProperty] private double _navTargetYawDeg = 0.0;
    [ObservableProperty] private double _navWalkGrids = 10.0;
    [ObservableProperty] private double _navJumpStepCount = 2.0;
    [ObservableProperty] private double _navCoastTotalStops = 28.0;
    [ObservableProperty] private double _navCoastMaxRunStops = 6.0;
    [ObservableProperty] private int _navMoveModeIndex = 1; // 0=慢走, 1=步行, 2=疾跑
    [ObservableProperty] private bool _isNavLabRunning;
    [ObservableProperty] private string _navLabStatusText;
    [ObservableProperty] private string _navLabTelemetryText;
    [ObservableProperty] private string _navLabDiagnosticDirText;

    public LabMoveMode SelectedNavMoveMode => NavMoveModeIndex switch
    {
        0 => LabMoveMode.SlowWalk,
        2 => LabMoveMode.Sprint,
        _ => LabMoveMode.Walk
    };

    public string RegressionSummaryText => _service.RegressionSummaryText;
    public string AvgFrameLatencyText => _service.AvgFrameLatencyText;

    public LabMoveMode SelectedMoveMode => SelectedMoveModeIndex switch
    {
        0 => LabMoveMode.SlowWalk,
        2 => LabMoveMode.Sprint,
        _ => LabMoveMode.Walk
    };

    public string EstimatedMoveDurationText
    {
        get
        {
            var cal = GameTask.Common.StepCalibrationProfile.Default;
            var mode = SelectedMoveMode;
            double grids = double.IsFinite(MoveGridCount) ? Math.Clamp(MoveGridCount, 0.25, 50.0) : 5.0;
            int offset = double.IsFinite(MoveNetOffsetMs) ? (int)Math.Round(Math.Clamp(MoveNetOffsetMs, -500, 500)) : cal.GetDefaultNetOffsetMs(mode);
            int perGrid = cal.GetMsPerGrid(mode);
            int totalMs = cal.ComputeDurationMs(grids, mode, offset);
            string modeName = GameTask.Common.GridMovementController.ModeLabel(mode);
            string sign = offset >= 0 ? "+" : "";
            return $"{modeName} {perGrid}ms/格 ({sign}{offset}ms偏移) ≈ {totalMs}ms";
        }
    }

    public NavRunViewModel? NavRun { get; }

    private readonly IIslandCacheSessionService? _cache;
    public bool CanPatrol => _cache?.State.Ready == true;

    public VisionLabPageViewModel(IVisionLabService service, NavRunViewModel? navRun = null,
        IIslandCacheSessionService? cache = null)
    {
        _cache = cache;
        if (cache is not null) cache.Changed += NotifyPatrolGate;
        _service = service;
        NavRun = navRun;
        _showRoiOverlay = service.ShowRoiOverlay;
        _autoSaveAnomalySnapshots = service.AutoSaveAnomalySnapshots;
        _statusMessage = service.StatusText;
        _isRunning = service.IsRunning;
        _isMovementTestRunning = service.IsMovementTestRunning;
        _movementTestStatusText = service.MovementTestStatusText;
        _isPlayerLocateRunning = service.IsPlayerLocateRunning;
        _playerLocateStatusText = service.PlayerLocateStatusText;
        _isNavLabRunning = service.IsNavLabRunning;
        _navLabStatusText = service.NavLabStatusText;
        _navLabTelemetryText = service.NavLabTelemetryText;
        _navLabDiagnosticDirText = FormatDiagDir(service.NavLabDiagnosticDir);
        _preview = service.GetPreviewSnapshot();

        foreach (var module in service.GetModules())
        {
            var row = new LabModuleToggleRowViewModel(module, service, RefreshFromService);
            Modules.Add(row);
            if (module.GroupTag == "YOLO 模型")
                YoloModules.Add(row);
            else
                BaseModules.Add(row);
        }

        _service.StateChanged += OnServiceStateChanged;
    }

    private void NotifyPatrolGate()
    {
        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(NotifyPatrolGate);
            return;
        }
        OnPropertyChanged(nameof(CanPatrol));
        NavPreviewCoastalPatrolCommand.NotifyCanExecuteChanged();
        NavRunCoastalPatrolCommand.NotifyCanExecuteChanged();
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
        IsMovementTestRunning = _service.IsMovementTestRunning;
        IsPlayerLocateRunning = _service.IsPlayerLocateRunning;
        IsNavLabRunning = _service.IsNavLabRunning;
        StatusMessage = _service.StatusText;
        MovementTestStatusText = _service.MovementTestStatusText;
        PlayerLocateStatusText = _service.PlayerLocateStatusText;
        NavLabStatusText = _service.NavLabStatusText;
        NavLabTelemetryText = _service.NavLabTelemetryText;
        NavLabDiagnosticDirText = FormatDiagDir(_service.NavLabDiagnosticDir);
        Preview = _service.GetPreviewSnapshot();
        OnPropertyChanged(nameof(AvgFrameLatencyText));
        OnPropertyChanged(nameof(RegressionSummaryText));
    }

    partial void OnShowRoiOverlayChanged(bool value) => _service.ShowRoiOverlay = value;
    partial void OnAutoSaveAnomalySnapshotsChanged(bool value) => _service.AutoSaveAnomalySnapshots = value;
    partial void OnMoveGridCountChanged(double value) => OnPropertyChanged(nameof(EstimatedMoveDurationText));
    partial void OnMoveNetOffsetMsChanged(double value) => OnPropertyChanged(nameof(EstimatedMoveDurationText));
    partial void OnSelectedMoveModeIndexChanged(int value)
    {
        MoveNetOffsetMs = GameTask.Common.StepCalibrationProfile.Default.GetDefaultNetOffsetMs(SelectedMoveMode);
        OnPropertyChanged(nameof(SelectedMoveMode));
        OnPropertyChanged(nameof(EstimatedMoveDurationText));
    }

    [RelayCommand]
    private async Task StartLivePreviewAsync()
    {
        StatusMessage = await _service.StartAsync();
        RefreshFromService();
    }

    [RelayCommand]
    private async Task StopLivePreviewAsync()
    {
        StatusMessage = await _service.StopAsync();
        RefreshFromService();
    }

    [RelayCommand]
    private async Task CaptureSnapshotAsync() => StatusMessage = await _service.CaptureSnapshotAsync();

    [RelayCommand]
    private async Task LoadTestVideoAsync() => StatusMessage = await _service.LoadTestVideoAsync();

    [RelayCommand]
    private void SetPresetGrids(string? value)
    {
        if (double.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out double grids))
            MoveGridCount = grids;
    }

    [RelayCommand]
    private Task MoveForwardAsync() => RunMoveAsync(LabMoveDirection.Forward);

    [RelayCommand]
    private Task MoveBackwardAsync() => RunMoveAsync(LabMoveDirection.Backward);

    [RelayCommand]
    private Task MoveLeftAsync() => RunMoveAsync(LabMoveDirection.Left);

    [RelayCommand]
    private Task MoveRightAsync() => RunMoveAsync(LabMoveDirection.Right);

    [RelayCommand]
    private void CancelMovementTest()
    {
        _service.CancelMovementTest();
        RefreshFromService();
    }

    [RelayCommand]
    private async Task LocatePlayerOnMapAsync()
    {
        string msg = await _service.RunPlayerLocateAsync(TargetPlayerName);
        PlayerLocateStatusText = msg;
        RefreshFromService();
    }

    [RelayCommand]
    private void CancelPlayerLocate()
    {
        _service.CancelPlayerLocate();
        RefreshFromService();
    }

    [RelayCommand]
    private void SetNavTargetYaw(string? value)
    {
        if (double.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out double yaw))
            NavTargetYawDeg = GameTask.Navigation.NavigationMath.NormalizeDeg360(yaw);
    }

    [RelayCommand]
    private async Task NavLockTopDownPitchAsync()
    {
        NavLabStatusText = await _service.RunNavLockTopDownPitchAsync();
        RefreshFromService();
    }

    [RelayCommand]
    private async Task NavCalibrateYawAsync()
    {
        NavLabStatusText = await _service.RunNavCalibrateYawAsync(TargetPlayerName);
        RefreshFromService();
    }

    [RelayCommand]
    private async Task NavAlignCameraYawAsync()
    {
        double yaw = double.IsFinite(NavTargetYawDeg) ? NavTargetYawDeg : 0.0;
        NavLabStatusText = await _service.RunNavAlignCameraYawAsync(yaw, TargetPlayerName);
        RefreshFromService();
    }

    [RelayCommand]
    private async Task NavWalkWorldYawAsync()
    {
        double yaw = double.IsFinite(NavTargetYawDeg) ? NavTargetYawDeg : 0.0;
        double grids = double.IsFinite(NavWalkGrids) ? Math.Clamp(NavWalkGrids, 1.0, 40.0) : 10.0;
        NavLabStatusText = await _service.RunNavWalkWorldYawAsync(yaw, grids, SelectedNavMoveMode, TargetPlayerName);
        RefreshFromService();
    }

    [RelayCommand]
    private async Task NavFaceWorldYawAsync()
    {
        double yaw = double.IsFinite(NavTargetYawDeg) ? NavTargetYawDeg : 0.0;
        NavLabStatusText = await _service.RunNavFaceWorldYawAsync(yaw, TargetPlayerName);
        RefreshFromService();
    }

    [RelayCommand]
    private async Task NavStepJumpAsync()
    {
        double yaw = double.IsFinite(NavTargetYawDeg) ? NavTargetYawDeg : 0.0;
        NavLabStatusText = await _service.RunNavStepJumpAsync(yaw, TargetPlayerName);
        RefreshFromService();
    }

    [RelayCommand]
    private async Task NavMultiStepClimbAsync()
    {
        double yaw = double.IsFinite(NavTargetYawDeg) ? NavTargetYawDeg : 0.0;
        int steps = double.IsFinite(NavJumpStepCount) ? Math.Clamp((int)Math.Round(NavJumpStepCount), 1, 6) : 2;
        NavLabStatusText = await _service.RunNavMultiStepClimbAsync(yaw, steps, TargetPlayerName);
        RefreshFromService();
    }

    [RelayCommand]
    private async Task NavDynamicDetourAsync()
    {
        double yaw = double.IsFinite(NavTargetYawDeg) ? NavTargetYawDeg : 0.0;
        double grids = double.IsFinite(NavWalkGrids) ? Math.Clamp(NavWalkGrids, 3.0, 35.0) : 10.0;
        NavLabStatusText = await _service.RunNavDynamicDetourAsync(yaw, grids, SelectedNavMoveMode, TargetPlayerName);
        RefreshFromService();
    }

    [RelayCommand(CanExecute = nameof(CanPatrol))]
    private async Task NavPreviewCoastalPatrolAsync()
    {
        if (!CanPatrol) return;
        int total = double.IsFinite(NavCoastTotalStops) ? Math.Clamp((int)Math.Round(NavCoastTotalStops), 4, 48) : 28;
        NavLabStatusText = await _service.RunNavPreviewCoastalPatrolAsync(total, clockwise: false);
        RefreshFromService();
    }

    [RelayCommand(CanExecute = nameof(CanPatrol))]
    private async Task NavRunCoastalPatrolAsync()
    {
        if (!CanPatrol) return;
        int total = double.IsFinite(NavCoastTotalStops) ? Math.Clamp((int)Math.Round(NavCoastTotalStops), 4, 48) : 28;
        int maxRun = double.IsFinite(NavCoastMaxRunStops) ? Math.Clamp((int)Math.Round(NavCoastMaxRunStops), 0, 48) : 6;
        NavLabStatusText = await _service.RunNavCoastalPatrolDryRunAsync(total, maxRun, SelectedNavMoveMode, clockwise: false, TargetPlayerName);
        RefreshFromService();
    }

    [RelayCommand]
    private void NavClearObstacles()
    {
        NavLabStatusText = _service.ClearNavDynamicObstacles();
        RefreshFromService();
    }

    [RelayCommand]
    private void CancelNavLab()
    {
        _service.CancelNavLab();
        RefreshFromService();
    }

    private static string FormatDiagDir(string? dir) =>
        string.IsNullOrWhiteSpace(dir) ? "诊断日志目录：data/navigation/diagnostics/（执行测试后自动生成）" : $"诊断日志：{dir}";

    private async Task RunMoveAsync(LabMoveDirection direction)
    {
        double grids = double.IsFinite(MoveGridCount) ? Math.Clamp(MoveGridCount, 0.25, 50.0) : 5.0;
        int offset = double.IsFinite(MoveNetOffsetMs)
            ? (int)Math.Round(Math.Clamp(MoveNetOffsetMs, -500, 500))
            : GameTask.Common.StepCalibrationProfile.Default.GetDefaultNetOffsetMs(SelectedMoveMode);
        string msg = await _service.RunMovementTestAsync(direction, grids, SelectedMoveMode, offset);
        MovementTestStatusText = msg;
        RefreshFromService();
    }
}
