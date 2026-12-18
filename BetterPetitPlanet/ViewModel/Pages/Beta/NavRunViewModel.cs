using System;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

/// <summary>
/// Programmatic and UI-bound ViewModel for Navigation V2 direct control (Section 7.1).
/// Embedded in VisionLabPage via NavRunPanel with stable AutomationIds, input validation,
/// parameter locking while running, and independent StopCommand.
/// </summary>
public partial class NavRunViewModel : ObservableObject
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly INavRunCoordinator _coordinator;
    private readonly Action<Action> _dispatch;
    private Guid _activeRunId;
    private NavRunRequest? _overrideRequest;

    public NavCase[] AvailableCases { get; } = Enum.GetValues<NavCase>();
    public RunMode[] AvailableModes { get; } = Enum.GetValues<RunMode>();

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunCommand))]
    private NavCase _selectedCase = NavCase.PointToPoint;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunCommand))]
    private RunMode _selectedMode = RunMode.Rehearse;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunCommand))]
    private string _mapId = "auto";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunCommand))]
    private string _profileId = "CN-0.2";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunCommand))]
    private string _goalsText = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunCommand))]
    private double _turnDeg = 90.0;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunCommand))]
    private int _stepCount = 2;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunCommand))]
    private int _maxLoops = 1;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunCommand))]
    private double _timeoutSeconds = 60.0;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    [NotifyPropertyChangedFor(nameof(CanEditParameters))]
    private bool _isRunning;

    [ObservableProperty] private string _runIdText = string.Empty;
    [ObservableProperty] private string _stateText = nameof(NavCoordinatorState.Idle);
    [ObservableProperty] private string _progressText = "就绪";
    [ObservableProperty] private string _resultJson = string.Empty;
    [ObservableProperty] private string _failureText = string.Empty;
    [ObservableProperty] private int _ownedKeys;
    [ObservableProperty] private int _mapOpens;
    [ObservableProperty] private string _diagnosticDir = string.Empty;
    [ObservableProperty] private long _lastFrameAgeMs;
    [ObservableProperty] private string _gateReason = string.Empty;
    [ObservableProperty] private NavRunResult? _lastResult;

    public bool CanEditParameters => !IsRunning;

    public NavRunRequest? Request
    {
        get => _overrideRequest ?? (TryBuildRequest(out var req, out _) ? req : null);
        set
        {
            _overrideRequest = value;
            if (value is not null)
            {
                SelectedCase = value.Case;
                SelectedMode = value.Mode;
                MapId = value.MapId;
                ProfileId = value.ProfileId;
                MaxLoops = value.MaxLoops;
                TimeoutSeconds = Math.Max(1, value.Timeout.TotalSeconds);
                if (value.TurnDeg.HasValue) TurnDeg = value.TurnDeg.Value;
                if (value.StepCount.HasValue) StepCount = value.StepCount.Value;
                if (!value.Goals.IsDefaultOrEmpty)
                    GoalsText = string.Join("; ", value.Goals.Select(g => $"{g.Cell.Col},{g.Cell.Row},{g.Cell.Layer}"));
                RunIdText = value.RunId.ToString("D");
            }
            UpdateGateReason();
            RunCommand.NotifyCanExecuteChanged();
        }
    }

    public NavRunViewModel(INavRunCoordinator coordinator, Action<Action>? dispatch = null)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _dispatch = dispatch ?? DefaultDispatch;

        if (_coordinator is NavRunCoordinator concrete)
            concrete.SnapshotChanged += OnCoordinatorSnapshotChanged;

        UpdateGateReason();
    }

    private bool CanRun()
    {
        if (IsRunning) return false;
        if (_overrideRequest is not null)
        {
            GateReason = string.Empty;
            return true;
        }
        bool ok = TryBuildRequest(out _, out string? reason);
        GateReason = ok ? string.Empty : (reason ?? "参数无效");
        return ok;
    }

    private bool CanStop() => IsRunning && _activeRunId != Guid.Empty;

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task RunAsync(CancellationToken ct)
    {
        NavRunRequest req;
        if (_overrideRequest is not null)
        {
            req = _overrideRequest;
            _overrideRequest = null;
        }
        else if (!TryBuildRequest(out req!, out string? reason))
        {
            GateReason = reason ?? "参数无效";
            return;
        }

        _activeRunId = req.RunId;
        IsRunning = true;
        RunIdText = req.RunId.ToString("D");
        StateText = nameof(NavCoordinatorState.Preflight);
        FailureText = string.Empty;
        ProgressText = "运行中...";

        try
        {
            var result = await _coordinator.RunAsync(req, ct).ConfigureAwait(false);
            _dispatch(() => ApplyFinalResult(result));
        }
        catch (Exception ex)
        {
            var fallback = new NavRunResult(req.RunId, "Failed", ex.Message, DiagnosticDir, MapOpens, OwnedKeys, 0, 0, null, 0);
            _dispatch(() => ApplyFinalResult(fallback));
        }
        finally
        {
            _dispatch(() =>
            {
                IsRunning = false;
                _activeRunId = Guid.Empty;
                UpdateGateReason();
            });
        }
    }

    [RelayCommand(CanExecute = nameof(CanStop))]
    private void Stop()
    {
        if (_activeRunId != Guid.Empty)
            _coordinator.RequestStop(_activeRunId);
    }

    public bool TryBuildRequest(out NavRunRequest? request, out string? error)
    {
        request = null;
        error = null;

        if (string.IsNullOrWhiteSpace(MapId))
        {
            error = "MapId 不能为空";
            return false;
        }
        if (string.IsNullOrWhiteSpace(ProfileId))
        {
            error = "ProfileId 不能为空";
            return false;
        }
        if (MaxLoops < 1 || MaxLoops > 100)
        {
            error = "MaxLoops 须在 1-100 之间";
            return false;
        }
        if (!double.IsFinite(TimeoutSeconds) || TimeoutSeconds < 1 || TimeoutSeconds > 1800)
        {
            error = "Timeout 须在 1-1800 秒之间";
            return false;
        }
        if (!double.IsFinite(TurnDeg) || Math.Abs(TurnDeg) > 360)
        {
            error = "TurnDeg 须在 [-360, 360]";
            return false;
        }
        if (StepCount is < 1 or > 2)
        {
            error = "StepCount 仅支持 1 或 2";
            return false;
        }

        var goals = ImmutableArray<NavGoal>.Empty;
        bool requiresGoals = SelectedCase is NavCase.PointToPoint or NavCase.JumpChain or NavCase.Recovery;
        if (!string.IsNullOrWhiteSpace(GoalsText))
        {
            if (!TryParseGoals(GoalsText, out goals, out error))
                return false;
        }
        else if (requiresGoals)
        {
            error = "当前用例需要至少一个目标 (Col,Row,Layer)";
            return false;
        }

        request = new NavRunRequest(
            Guid.NewGuid(),
            SelectedCase,
            SelectedMode,
            MapId.Trim(),
            ProfileId.Trim(),
            goals,
            MaxLoops,
            TimeSpan.FromSeconds(TimeoutSeconds),
            TurnDeg,
            StepCount);
        return true;
    }

    public static bool TryParseGoals(string text, out ImmutableArray<NavGoal> goals, out string? error)
    {
        goals = ImmutableArray<NavGoal>.Empty;
        error = null;
        var builder = ImmutableArray.CreateBuilder<NavGoal>();
        var items = text.Split([';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string item in items)
        {
            var parts = item.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length < 2 || parts.Length > 3 ||
                !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int col) ||
                !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int row))
            {
                error = $"目标格式无效: '{item}' (应为 Col,Row 或 Col,Row,Layer)";
                return false;
            }
            int layer = 0;
            if (parts.Length == 3 && !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out layer))
            {
                error = $"层号无效: '{item}'";
                return false;
            }
            builder.Add(new NavGoal(new CellId(col, row, layer), ToleranceCells: 0.5, KeyTarget: true, FacingDeg: null));
        }

        if (builder.Count == 0)
        {
            error = "未解析到有效目标";
            return false;
        }
        goals = builder.ToImmutable();
        return true;
    }

    private void OnCoordinatorSnapshotChanged(NavRunSnapshot snap)
    {
        _dispatch(() =>
        {
            if (snap.RunId != Guid.Empty) RunIdText = snap.RunId.ToString("D");
            StateText = snap.State.ToString();
            ProgressText = snap.ProgressText;
            FailureText = snap.FailureCode ?? string.Empty;
            OwnedKeys = snap.OwnedKeys;
            MapOpens = snap.MapOpens;
            DiagnosticDir = snap.EvidenceDir;
            LastFrameAgeMs = snap.LastFrameAgeMs;
            if (snap.LastResult is not null)
                ApplyFinalResult(snap.LastResult);
        });
    }

    private void ApplyFinalResult(NavRunResult result)
    {
        LastResult = result;
        RunIdText = result.RunId.ToString("D");
        FailureText = result.FailureCode ?? string.Empty;
        OwnedKeys = result.OwnedKeys;
        MapOpens = result.MapOpens;
        DiagnosticDir = result.EvidenceDir;
        ProgressText = result.Outcome;
        ResultJson = JsonSerializer.Serialize(result, JsonOptions);
    }

    private void UpdateGateReason()
    {
        if (IsRunning) { GateReason = "任务运行中"; return; }
        GateReason = TryBuildRequest(out _, out string? err) ? string.Empty : (err ?? string.Empty);
    }

    private static void DefaultDispatch(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            action();
        else
            dispatcher.BeginInvoke(action);
    }
}
