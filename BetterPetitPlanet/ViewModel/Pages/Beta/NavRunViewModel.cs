using System;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.Common;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Diagnostics;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;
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

    private readonly IIslandCacheSessionService? _cache;
    private readonly INavRunCoordinator _coordinator;
    private readonly IMinimapNavigationService? _minimap;
    private readonly MinimapOverlayCoordinator? _hudOverlay;
    private readonly Action<Action> _dispatch;
    private Guid _activeRunId;
    private NavRunRequest? _overrideRequest;
    private bool _syncingRadarOptions;

    public sealed record Option<T>(T Value, string Label);
    public Option<NavCase>[] AvailableCases { get; } =
    [
        new(NavCase.Locate, "角色定位"), new(NavCase.NorthReset, "朝北复位"), new(NavCase.EntranceReset, "入口复位"),
        new(NavCase.ReversibleTurn, "转向复原"), new(NavCase.PointToPoint, "定点行走"), new(NavCase.JumpChain, "连续跳跃"),
        new(NavCase.Recovery, "脱困"), new(NavCase.CoastV1, "沿岸巡逻"), new(NavCase.CoastV2, "贴岸巡逻"),
        new(NavCase.LakeCover, "湖岸巡逻"), new(NavCase.FishInland, "内陆钓鱼"), new(NavCase.FishCoast, "沿岸钓鱼"),
        new(NavCase.DiscoverTrees, "寻找树木"), new(NavCase.HarvestTrees, "自动伐木")
    ];
    public Option<RunMode>[] AvailableModes { get; } =
        [new(RunMode.Rehearse, "预演"), new(RunMode.Live, "执行")];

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
    private string _profileId = new GameTask.Navigation.V2.Twin.MotionProfile().Id;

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
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Summary))] private string _stateText = nameof(NavCoordinatorState.Idle);
    [ObservableProperty] private string _progressText = "就绪";
    [ObservableProperty] private string _resultJson = string.Empty;
    [ObservableProperty] private string _failureText = string.Empty;
    [ObservableProperty] private int _ownedKeys;
    [ObservableProperty] private int _mapOpens;
    [ObservableProperty] private string _diagnosticDir = string.Empty;
    [ObservableProperty] private long _lastFrameAgeMs;
    [ObservableProperty] private string _gateReason = string.Empty;
    [ObservableProperty] private NavRunResult? _lastResult;
    [ObservableProperty] private MinimapSnapshot? _latestMinimap;
    [ObservableProperty] private NavRunSnapshot? _latestRunSnapshot;
    [ObservableProperty] private BitmapSource? _radarBaseMap;
    [ObservableProperty] private string _radarBaseMapLabel = "缓存层";
    [ObservableProperty] private bool _enableInGameRadarOverlay;
    [ObservableProperty] private bool _followPlayerZoom = true;

    partial void OnEnableInGameRadarOverlayChanged(bool value)
    {
        if (_syncingRadarOptions) return;
        if (_minimap is not null) _minimap.ShowFloatingHud = value;
        _hudOverlay?.SetEnabled(value);
    }

    partial void OnFollowPlayerZoomChanged(bool value)
    {
        if (_syncingRadarOptions) return;
        if (_minimap is not null)
            _minimap.ViewMode = value ? MinimapViewMode.FollowPlayer : MinimapViewMode.FullIsland;
    }

    public string Summary => StateText switch
    {
        nameof(NavCoordinatorState.Idle) => "待机",
        nameof(NavCoordinatorState.Completed) => "已完成",
        nameof(NavCoordinatorState.Failed) or nameof(NavCoordinatorState.ReleaseFault) => "导航失败",
        nameof(NavCoordinatorState.Cancelled) => "已停止",
        _ => "导航中"
    };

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

    public NavRunViewModel(INavRunCoordinator coordinator, Action<Action>? dispatch = null,
        IIslandCacheSessionService? cache = null, IMinimapNavigationService? minimap = null,
        MinimapOverlayCoordinator? hudOverlay = null)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _dispatch = dispatch ?? DefaultDispatch;
        _cache = cache;
        _minimap = minimap;
        _hudOverlay = hudOverlay;

        SyncRadarOptionsFromService();
        if (_minimap is not null)
            _minimap.OptionsChanged += () => _dispatch(() =>
            {
                SyncRadarOptionsFromService();
                RefreshRadarBaseMap();
            });

        if (cache is not null)
        {
            cache.Changed += () => _dispatch(() =>
            {
                UpdateGateReason();
                RunCommand.NotifyCanExecuteChanged();
                RefreshRadarBaseMap();
            });
            RefreshRadarBaseMap();
        }

        if (_coordinator is NavRunCoordinator concrete)
        {
            concrete.SnapshotChanged += OnCoordinatorSnapshotChanged;
            concrete.MinimapUpdated += OnCoordinatorMinimapUpdated;
            _latestRunSnapshot = concrete.CurrentSnapshot;
            _latestMinimap = concrete.LatestMinimap;
        }

        UpdateGateReason();
    }

    private void SyncRadarOptionsFromService()
    {
        if (_minimap is null) return;
        _syncingRadarOptions = true;
        try
        {
            EnableInGameRadarOverlay = _minimap.ShowFloatingHud;
            FollowPlayerZoom = _minimap.ViewMode == MinimapViewMode.FollowPlayer;
        }
        finally { _syncingRadarOptions = false; }
    }

    private bool CanRun()
    {
        if (IsRunning) return false;
        if (_overrideRequest is not null)
        {
            bool allowed = Prepare(_overrideRequest, out _, out var issue);
            GateReason = issue ?? string.Empty;
            return allowed;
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
            if (!Prepare(_overrideRequest, out req, out var issue))
            {
                GateReason = issue ?? string.Empty;
                return;
            }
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
            error = "请填写地图编号";
            return false;
        }
        if (string.IsNullOrWhiteSpace(ProfileId))
        {
            error = "请选择配置";
            return false;
        }
        if (MaxLoops < 1 || MaxLoops > 100)
        {
            error = "轮次范围为 1 至 100";
            return false;
        }
        if (!double.IsFinite(TimeoutSeconds) || TimeoutSeconds < 1 || TimeoutSeconds > 1800)
        {
            error = "超时范围为 1 至 1800 秒";
            return false;
        }
        if (!double.IsFinite(TurnDeg) || Math.Abs(TurnDeg) > 360)
        {
            error = "转角范围为正负 360 度";
            return false;
        }
        if (StepCount is < 1 or > 2)
        {
            error = "仅支持一级或二级连跳";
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
            error = "请填写目标格的列、行和层号";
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
        if (Prepare(request, out var ready, out error))
        {
            request = ready;
            return true;
        }
        request = null;
        return false;
    }

    private bool Prepare(NavRunRequest request, out NavRunRequest prepared, out string? issue)
    {
        prepared = request;
        issue = null;
        return _cache is null || IslandMap.TryPrepare(request, _cache.State, out prepared, out issue);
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
                error = "请填写有效的目标格";
                return false;
            }
            int layer = 0;
            if (parts.Length == 3 && !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out layer))
            {
                error = "请填写有效的层号";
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
            LatestRunSnapshot = snap;
            if (snap.RunId != Guid.Empty) RunIdText = snap.RunId.ToString("D");
            StateText = snap.State.ToString();
            ProgressText = snap.ProgressText;
            FailureText = snap.FailureCode ?? string.Empty;
            OwnedKeys = snap.OwnedKeys;
            MapOpens = snap.MapOpens;
            DiagnosticDir = snap.EvidenceDir;
            LastFrameAgeMs = snap.LastFrameAgeMs;
            if (snap.LastResult?.RunId == snap.RunId)
                ApplyFinalResult(snap.LastResult);
        });
    }

    private void OnCoordinatorMinimapUpdated(MinimapSnapshot map)
    {
        _dispatch(() => LatestMinimap = map);
    }

    private void RefreshRadarBaseMap()
    {
        if (_cache is null || !_cache.State.CacheLoaded)
        {
            RadarBaseMap = null;
            RadarBaseMapLabel = string.Empty;
            return;
        }

        var layer = _minimap?.BaseLayer ?? MinimapBaseLayer.Cache;
        _ = Task.Run(() =>
        {
            try
            {
                bool usedScan = false;
                using var mat = _cache is IslandCacheSessionService session
                    ? session.RenderRadarBaseMap(layer, 640, out usedScan)
                    : _cache.Render(new IslandPreview(Size: 640, BaseLayer: layer, Trail: false));
                if (mat is null || mat.Empty()) return;
                var bmp = AutomationFrameHelper.ToPreviewBitmapSource(mat);
                string label = layer == MinimapBaseLayer.ScanAtlas && usedScan ? "扫描层" : "缓存层";
                _dispatch(() =>
                {
                    RadarBaseMap = bmp;
                    RadarBaseMapLabel = label;
                });
            }
            catch { }
        });
    }

    private void ApplyFinalResult(NavRunResult result)
    {
        LastResult = result;
        StateText = result.Outcome switch
        {
            "Busy" => nameof(NavCoordinatorState.Idle),
            "Completed" or "Cancelled" or "ReleaseFault" => result.Outcome,
            _ => nameof(NavCoordinatorState.Failed)
        };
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
