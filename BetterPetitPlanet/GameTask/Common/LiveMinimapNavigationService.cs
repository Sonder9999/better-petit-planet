using System;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.GameTask.Navigation.V2.Diagnostics;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Common;

/// <summary>
/// Live IMinimapNavigationService backed by Navigation V2's NavRunCoordinator and MinimapRenderer.
/// Replaces StubMinimapNavigationService and exposes real snapshot telemetry &amp; bitmap rendering.
/// </summary>
public sealed class LiveMinimapNavigationService : IMinimapNavigationService
{
    private readonly NavRunCoordinator _coordinator;
    private readonly MinimapRenderer _renderer;
    private readonly object _sync = new();
    private MinimapSnapshot? _latestSnapshot;

    public event EventHandler? StateChanged;
    public event Action<MinimapSnapshot>? SnapshotUpdated;

    public BetaModuleDescriptor Descriptor { get; } = new(
        "minimap-nav",
        "小地图与分层寻路",
        "Beta · 玩法与地图",
        "Navigation V2",
        "V2 Minimap + A*",
        true);

    public bool IsRunning => _coordinator.CurrentSnapshot.State is not (
        NavCoordinatorState.Idle or NavCoordinatorState.Completed or
        NavCoordinatorState.Cancelled or NavCoordinatorState.Failed or NavCoordinatorState.ReleaseFault);

    public string StatusText
    {
        get
        {
            var snap = _coordinator.CurrentSnapshot;
            var mm = LatestSnapshot;
            if (mm is null)
                return $"Navigation V2 就绪 · 状态: {snap.State} · 暂无地图快照";
            return $"地图 {mm.Map.Id} · L{mm.DisplayLayer} · Seq {mm.Seq} · 漂移 {mm.Pose.State.EstimatedDriftCells:F2} 格 · 开图 {mm.MapOpens}";
        }
    }

    public bool MinimapOverlayEnabled { get; set; }
    public bool LayeredAStarEnabled { get; set; } = true;
    public int MinimapSizePx { get; set; } = 260;
    public int MinimapOpacityPercent { get; set; } = 88;

    public int FishingSpotsCount => LatestSnapshot?.ObservedFixes.Length ?? 0;
    public int BeachZonesCount => LatestSnapshot?.PlannedPath.Length ?? 0;
    public int TreesAndOresCount => LatestSnapshot?.HardObstacles.Count ?? 0;
    public int FarmAndFlowerTilesCount => LatestSnapshot?.StepCells.Length ?? 0;

    public MinimapSnapshot? LatestSnapshot
    {
        get { lock (_sync) return _latestSnapshot ?? _coordinator.LatestMinimap; }
    }

    public LiveMinimapNavigationService(NavRunCoordinator coordinator, MinimapRenderer renderer)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
        _coordinator.MinimapUpdated += OnMinimapUpdated;
    }

    public Mat? RenderLatestBitmap(int? sizePx = null)
    {
        var snap = LatestSnapshot;
        if (snap is null) return null;
        int dim = Math.Clamp(sizePx ?? MinimapSizePx, 128, 1024);
        return _renderer.Render(snap, grid: null, atlasBgr: null, width: dim, height: dim);
    }

    public System.Threading.Tasks.Task<string> StartAsync(System.Threading.CancellationToken cancellationToken = default)
    {
        MinimapOverlayEnabled = true;
        StateChanged?.Invoke(this, EventArgs.Empty);
        return System.Threading.Tasks.Task.FromResult(StatusText);
    }

    public System.Threading.Tasks.Task<string> StopAsync(System.Threading.CancellationToken cancellationToken = default)
    {
        MinimapOverlayEnabled = false;
        var activeRun = _coordinator.CurrentSnapshot.RunId;
        if (activeRun != Guid.Empty) _coordinator.RequestStop(activeRun);
        StateChanged?.Invoke(this, EventArgs.Empty);
        return System.Threading.Tasks.Task.FromResult(StatusText);
    }

    private void OnMinimapUpdated(MinimapSnapshot snapshot)
    {
        lock (_sync) _latestSnapshot = snapshot;
        SnapshotUpdated?.Invoke(snapshot);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }
}
