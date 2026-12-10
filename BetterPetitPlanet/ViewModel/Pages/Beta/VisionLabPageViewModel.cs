using System;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using System.Windows;
using BetterPetitPlanet.Core.Beta;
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

    public VisionLabPageViewModel(IVisionLabService service)
    {
        _service = service;
        _showRoiOverlay = service.ShowRoiOverlay;
        _autoSaveAnomalySnapshots = service.AutoSaveAnomalySnapshots;
        _statusMessage = service.StatusText;
        _isRunning = service.IsRunning;
        _isMovementTestRunning = service.IsMovementTestRunning;
        _movementTestStatusText = service.MovementTestStatusText;
        _isPlayerLocateRunning = service.IsPlayerLocateRunning;
        _playerLocateStatusText = service.PlayerLocateStatusText;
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
        StatusMessage = _service.StatusText;
        MovementTestStatusText = _service.MovementTestStatusText;
        PlayerLocateStatusText = _service.PlayerLocateStatusText;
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
