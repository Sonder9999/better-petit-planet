using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Diagnostics;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using BetterPetitPlanet.GameTask.Navigation.V2.Localization;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Recovery;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;
using BetterPetitPlanet.GameTask.Patrol.Coast;
using BetterPetitPlanet.GameTask.Patrol.Fishing;
using BetterPetitPlanet.GameTask.Patrol.Trees;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Runtime;

/// <summary>
/// Singleton Navigation V2 run coordinator (Sections 3.1 &amp; 7.1).
/// Enforces cross-process mutex + single-run gate, state machine progression, duplicate/stale stop semantics,
/// offline Rehearse/Replay vs Live execution, and strict release verification (OWNED_KEYS==0).
/// </summary>
public sealed class NavRunCoordinator : INavRunCoordinator
{
    private readonly INavMapSource _mapSource;
    private readonly IRoutePlanner _planner;
    private readonly ICoastPatrolPlanner _coastPlanner;
    private readonly ILakeCoveragePlanner _lakePlanner;
    private readonly IObjectAnchorSource _treeAnchors;
    private readonly ITreeDiscovery _treeDiscovery;
    private readonly TreeStandPlanner _treePlanner;
    private readonly EmergencyStop _emergencyStop;
    private readonly INavLiveRuntimeFactory? _liveFactory;
    private readonly NavRunCoordinatorOptions _options;
    private readonly Func<long> _clockMs;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<Guid, NavRunResult> _completedCache = new();

    private Guid? _activeRunId;
    private CancellationTokenSource? _activeCts;
    private Task<NavRunResult>? _activeTask;
    private bool _releaseFaultLatched;
    private NavRunSnapshot _snapshot;
    private MinimapSnapshot? _latestMinimap;

    public event Action<NavRunSnapshot>? SnapshotChanged;
    public event Action<MinimapSnapshot>? MinimapUpdated;
    public NavRunSnapshot CurrentSnapshot { get { lock (_gate) return _snapshot; } }
    public MinimapSnapshot? LatestMinimap { get { lock (_gate) return _latestMinimap; } }
    public Task Completion { get { lock (_gate) return _activeTask ?? Task.CompletedTask; } }

    public NavRunCoordinator(
        INavMapSource mapSource, IRoutePlanner? planner = null, EmergencyStop? emergencyStop = null,
        INavLiveRuntimeFactory? liveFactory = null, NavRunCoordinatorOptions? options = null,
        Func<long>? clockMs = null, Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        ICoastPatrolPlanner? coastPlanner = null, ILakeCoveragePlanner? lakePlanner = null,
        IObjectAnchorSource? treeAnchors = null, ITreeDiscovery? treeDiscovery = null, TreeStandPlanner? treePlanner = null)
    {
        _mapSource = mapSource ?? throw new ArgumentNullException(nameof(mapSource));
        _options = options ?? new NavRunCoordinatorOptions();
        _planner = planner ?? new RoutePreRehearsalPlanner(_options.MotionProfile ?? new MotionProfile());
        _emergencyStop = emergencyStop ?? new EmergencyStop();
        _liveFactory = liveFactory;
        _coastPlanner = coastPlanner ?? new CoastPatrolPlanner();
        _lakePlanner = lakePlanner ?? new LakeCoveragePlanner();
        _treeAnchors = treeAnchors ?? new Sources.Island.IslandObjectAnchorSource();
        _treeDiscovery = treeDiscovery ?? new AtlasCanopyFilter();
        _treePlanner = treePlanner ?? new TreeStandPlanner();
        _clockMs = clockMs ?? (() => Environment.TickCount64);
        _delayAsync = delayAsync ?? Task.Delay;
        _snapshot = new NavRunSnapshot(Guid.Empty, NavCase.PointToPoint, RunMode.Rehearse,
            NavCoordinatorState.Idle, "Idle", null, 0, 0, 0, 0, string.Empty, 0, null);
    }

    public Task<NavRunResult> RunAsync(NavRunRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.RunId == Guid.Empty)
            return Task.FromResult(FailImmediate(request, "InvalidRunId"));
        if (!request.IsContinuousFishing && (request.Timeout <= TimeSpan.Zero ||
            request.Timeout.TotalMilliseconds > uint.MaxValue - 1 || request.MaxLoops is < 1 or > 100))
            return Task.FromResult(FailImmediate(request, "InvalidParameters"));

        lock (_gate)
        {
            if (_activeRunId == request.RunId && _activeTask is not null)
                return _activeTask;
            if (_completedCache.TryGetValue(request.RunId, out var cached))
                return Task.FromResult(cached);
            if (_releaseFaultLatched && request.Mode == RunMode.Live)
                return Task.FromResult(new NavRunResult(request.RunId, "ReleaseFault", "ReleaseFaultLatched", string.Empty, 0, 0, 0, 0, null, 0));
            if (_activeRunId.HasValue)
                return Task.FromResult(new NavRunResult(request.RunId, "Busy", "Busy", string.Empty, 0, 0, 0, 0, null, 0));

            if (_options.Cache is { } cache &&
                !Sources.Island.IslandMap.TryPrepare(request, cache.State, out request, out _))
                return Task.FromResult(FailImmediate(request, "IslandCacheRequired"));
            var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (!request.IsContinuousFishing) cts.CancelAfter(request.Timeout);
            _activeRunId = request.RunId;
            _activeCts = cts;
            _activeTask = ExecuteRunCoreAsync(request, cts);
            return _activeTask;
        }
    }

    public void RequestStop(Guid runId)
    {
        CancellationTokenSource? cts = null;
        lock (_gate) cts = _activeRunId == runId ? _activeCts : null;
        if (cts is null) return;
        _emergencyStop.RequestStop(runId);
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    private async Task<NavRunResult> ExecuteRunCoreAsync(NavRunRequest request, CancellationTokenSource cts)
    {
        using var runCts = cts;
        using var writer = new NavEventWriter(request.RunId.ToString("N"), _options.DiagnosticsRoot);
        CrossProcessRunMutex? crossLock = null;
        NavLiveRuntimeContext? liveCtx = null;
        AnchorPolicy? anchorPolicy = null;

        int mapOpens = 0, completedGoals = 0;
        double? arrivalError = null;
        string outcome = "Failed";
        string? failureCode = null;
        long stopAtMs = _clockMs();

        try
        {
            PublishState(request, NavCoordinatorState.Preflight, "Preflight", null, writer.EvidenceDir, mapOpens);

            if (_options.UseCrossProcessMutex)
            {
                crossLock = CrossProcessRunMutex.TryAcquire(_options.CrossProcessMutexName);
                if (crossLock is null)
                    return FinalizeAndCache(request, writer, "Busy", failureCode = "CrossProcessBusy",
                        0, 0, 0, 0, null, 0, NavCoordinatorState.Idle);
            }

            if (request.Mode == RunMode.Live && !_emergencyStop.IsReady)
                return FinalizeAndCache(request, writer, "Failed", "F12Unavailable", 0, 0, 0, 0, null, 0, NavCoordinatorState.Failed);

            var grid = await (request.PreparedSource ?? _mapSource).LoadAsync(request.MapId, runCts.Token).ConfigureAwait(false);
            PublishState(request, NavCoordinatorState.Acquired, $"MapLoaded:{grid.Metadata.Key.Id}", null, writer.EvidenceDir, mapOpens);
            writer.WriteManifest(new NavRunManifest(
                request.RunId.ToString("N"), request.Case.ToString(), request.Mode.ToString(),
                grid.Metadata.Key.Id, grid.Metadata.Key.Revision, request.ProfileId,
                ScreenMetricProfile.Cn2K.BaseWidth, ScreenMetricProfile.Cn2K.BaseHeight, ScreenMetricProfile.Cn2K.BaseDpi,
                DateTime.UtcNow.ToString("O")));

            if (request.Mode == RunMode.Rehearse)
            {
                (outcome, failureCode, completedGoals, arrivalError, mapOpens) =
                    ExecuteRehearse(request, grid, writer, runCts.Token);
            }
            else
            {
                if (_liveFactory is null)
                    return FinalizeAndCache(request, writer, "Failed", "RuntimeFactoryUnavailable", 0, 0, 0, 0, null, 0, NavCoordinatorState.Failed);

                liveCtx = await _liveFactory.CreateAsync(request, grid, runCts.Token).ConfigureAwait(false);
                var liveVp = liveCtx.Input.Viewport;
                if (liveVp.IsValid)
                {
                    writer.WriteManifest(new NavRunManifest(
                        request.RunId.ToString("N"), request.Case.ToString(), request.Mode.ToString(),
                        grid.Metadata.Key.Id, grid.Metadata.Key.Revision, liveCtx.Input.Profile.Id,
                        liveVp.Width, liveVp.Height, liveVp.Dpi,
                        DateTime.UtcNow.ToString("O")));
                }
                double anchorMeters = (_options.MotionProfile ?? new MotionProfile()).AnchorMeters;
                if (request.Case == NavCase.FishCoast)
                    anchorMeters = Math.Max(anchorMeters, 155.0);
                else if (request.Case == NavCase.FishInland)
                    anchorMeters = Math.Min(anchorMeters, 24.0);
                anchorPolicy = new AnchorPolicy(grid.Metadata.SupportsMapUi, anchorMeters, anchored: false);
                (outcome, failureCode, completedGoals, arrivalError, mapOpens) =
                    await ExecuteLiveOrReplayAsync(request, grid, liveCtx, anchorPolicy, writer, runCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            outcome = "Cancelled";
            failureCode = "Cancelled";
        }
        catch (NavPlanException ex)
        {
            outcome = "Failed";
            failureCode = ex.Code;
        }
        catch (LocalizationException ex)
        {
            outcome = "Failed";
            failureCode = $"Localization:{ex.Failure}";
        }
        catch (Exception ex)
        {
            outcome = "Failed";
            failureCode = $"{ex.GetType().Name}:{ex.Message}";
        }
        finally
        {
            stopAtMs = _clockMs();
            // The policy counts permits before M is sent. Prefer completed key taps, even on exceptions.
            mapOpens = (liveCtx?.Localizer as TwoStageMapLocalizer)?.MapOpenCount ?? anchorPolicy?.MapOpens ?? mapOpens;
            PublishState(request, NavCoordinatorState.Draining, "Draining", failureCode, writer.EvidenceDir, mapOpens);

            if (liveCtx is not null)
            {
                try { await liveCtx.Input.ReleaseAsync().ConfigureAwait(false); } catch { }
                if (liveCtx.SessionLifetime is not null)
                    try { await liveCtx.SessionLifetime.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            crossLock?.Dispose();
        }

        var (ownedKeys, ownedButtons, inFlight, releaseFault) = liveCtx is not null ? liveCtx.ReadOwnership() : (0, 0, 0, false);
        if (releaseFault || ownedKeys != 0 || ownedButtons != 0 || inFlight != 0)
        {
            lock (_gate) _releaseFaultLatched = true;
            outcome = "ReleaseFault";
            failureCode = $"ReleaseFault:keys={ownedKeys},buttons={ownedButtons},inFlight={inFlight}";
        }
        writer.WriteStopped(0, stopAtMs, _clockMs(), ownedKeys, ownedButtons, inFlight, failureCode ?? outcome);
        var finalState = outcome switch { "Completed" => NavCoordinatorState.Completed, "Cancelled" => NavCoordinatorState.Cancelled, "ReleaseFault" => NavCoordinatorState.ReleaseFault, _ => NavCoordinatorState.Failed };
        return FinalizeAndCache(request, writer, outcome, failureCode, mapOpens, ownedKeys, ownedButtons, inFlight, arrivalError, completedGoals, finalState);
    }

    private (string Outcome, string? Failure, int Goals, double? Error, int MapOpens) ExecuteRehearse(
        NavRunRequest request, INavGridProvider grid, NavEventWriter writer, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var profile = _options.MotionProfile ?? new MotionProfile();
        var overlay = new SessionObstacleOverlay(grid);
        var initialPose = BuildInitialTwinFrame(grid, overlay.Snapshot(_clockMs()).Version);
        var twin = new NavigationDigitalTwin(grid, profile, initialPose);
        PublishState(request, NavCoordinatorState.Anchored, "OfflineAnchorReady", null, writer.EvidenceDir, 0);

        if (request.Case is NavCase.Locate or NavCase.NorthReset or NavCase.EntranceReset)
        {
            if (request.Case == NavCase.EntranceReset && (!grid.Metadata.SupportsRescue || grid.Metadata.Entrance is null))
                return ("Failed", "EntranceUnsupported", 0, null, 0);
            if (request.Case == NavCase.NorthReset && !grid.Metadata.SupportsRescue)
                return ("Failed", "RescueUnsupported", 0, null, 0);
            UpdateMinimap(grid, null, twin.Current, overlay.Snapshot(_clockMs()), [], [], 0, "None", $"Rehearse:{request.Case}");
            return ("Completed", null, 0, 0.0, 0);
        }

        if (request.Case == NavCase.ReversibleTurn)
        {
            double deg = request.TurnDeg ?? 90.0;
            var vp = new NormalizedViewport(0, 0, ScreenMetricProfile.Cn2K.BaseWidth, ScreenMetricProfile.Cn2K.BaseHeight, ScreenMetricProfile.Cn2K.BaseDpi, 1);
            var steps = ReversibleCamera.PlanSteps(deg, vp, ScreenMetricProfile.Cn2K);
            writer.WriteTurn(1, _clockMs(), new CameraReceipt(1, 0, steps, request.ProfileId, deg, true), ScreenMetricProfile.Cn2K.YawIntervalMs, "RehearseTurn");
            var rev = steps.Reverse().Select(x => -x).ToImmutableArray();
            writer.WriteTurn(2, _clockMs(), new CameraReceipt(2, deg, rev, request.ProfileId, -deg, true), ScreenMetricProfile.Cn2K.YawIntervalMs, "RehearseRestore");
            UpdateMinimap(grid, null, twin.Current, overlay.Snapshot(_clockMs()), [], [], 0, "None", $"RehearseTurn:{deg:F1}deg");
            return ("Completed", null, 0, 0.0, 0);
        }

        void PatrolComplete(RoutePlan route, TwinFrame end, ImmutableArray<GridPoint> points)
        {
            PublishState(request, NavCoordinatorState.Rehearsed, $"Rehearsed:{route.Segments.Length}segs", null, writer.EvidenceDir, 0);
            UpdateMinimap(grid, route, end, overlay.Snapshot(_clockMs()), points, [], 0, "None", $"Rehearse:{request.Case}");
            string status = request.Case is NavCase.CoastV1 or NavCase.CoastV2 ? "CoastCompleted" : $"{request.Case}Completed";
            PublishState(request, NavCoordinatorState.AtGoal, status, null, writer.EvidenceDir, 0);
        }

        if (request.Case is NavCase.DiscoverTrees or NavCase.HarvestTrees)
            return TreeRunHelper.ExecuteRehearse(request, grid, initialPose, overlay,
                request.PreparedSource as IObjectAnchorSource ?? _treeAnchors,
                _treeDiscovery, _treePlanner, _planner, writer, _clockMs, PatrolComplete, ct);
        if (request.Case is NavCase.LakeCover or NavCase.FishInland or NavCase.FishCoast)
            return FishingRunHelper.ExecuteRehearse(request, grid, initialPose, overlay, _lakePlanner,
                _coastPlanner, _planner, writer, _clockMs, PatrolComplete, ct);
        if (request.Case is NavCase.CoastV1 or NavCase.CoastV2)
            return CoastRunHelper.ExecuteRehearse(request, grid, initialPose, overlay, _coastPlanner,
                _planner, writer, _clockMs, PatrolComplete, ct);

        var goals = request.Goals.IsDefaultOrEmpty ? InferDefaultGoal(grid, initialPose) : request.Goals;
        if (goals.IsDefaultOrEmpty)
            return ("Failed", "NoGoalsProvided", 0, null, 0);

        var policy = new RoutePolicy(AllowDiagonal: true, TravelMode.Walk, ImmutableHashSet<CellId>.Empty, ImmutableDictionary<CellId, double>.Empty);
        var routeReq = new RouteRequest(initialPose, goals, policy, request.ProfileId);
        var plan = _planner.Rehearse(grid, overlay.Snapshot(_clockMs()), routeReq, ct);
        writer.WritePlan(plan);
        PublishState(request, NavCoordinatorState.Rehearsed, $"Rehearsed:{plan.Segments.Length}segs", null, writer.EvidenceDir, 0);

        var trail = plan.Trajectory.Select(t => new GridPoint(t.Pose.Col, t.Pose.Row)).ToImmutableArray();
        var endPose = plan.Segments.IsEmpty ? initialPose.State : plan.Segments[^1].ExpectedEnd;
        var endFrame = initialPose with { Seq = plan.Segments.Length, State = endPose };
        for (int i = 0; i < plan.Segments.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var seg = plan.Segments[i];
            writer.WriteSegmentDone(i + 1, _clockMs(), i, seg.Kind, seg.Edges.Sum(e => e.LengthM), endFrame with { State = seg.ExpectedEnd }, 0);
        }

        var lastGoal = goals[^1];
        double err = NavMath.Distance(endPose.Col - lastGoal.Cell.Col, endPose.Row - lastGoal.Cell.Row);
        UpdateMinimap(grid, plan, endFrame, overlay.Snapshot(_clockMs()), trail, [], 0, "None", "RehearseCompleted");
        PublishState(request, NavCoordinatorState.AtGoal, $"AtGoal:{goals.Length}", null, writer.EvidenceDir, 0);
        return ("Completed", null, goals.Length, err, 0);
    }

    private async Task<(string Outcome, string? Failure, int Goals, double? Error, int MapOpens)> ExecuteLiveOrReplayAsync(
        NavRunRequest request, INavGridProvider grid, NavLiveRuntimeContext ctx, AnchorPolicy anchorPolicy, NavEventWriter writer, CancellationToken ct)
    {
        var profile = _options.MotionProfile ?? new MotionProfile();
        string? obstaclePath = null;
        if (request.Mode == RunMode.Live)
        {
            string revTag = grid.Metadata.Key.Revision.Length > 12 ? grid.Metadata.Key.Revision[..12] : grid.Metadata.Key.Revision;
            obstaclePath = System.IO.Path.Combine(AppPathResolver.InstallRoot, "data", "navigation", $"obstacles_{grid.Metadata.Key.Id}_{revTag}.json");
        }
        var overlay = new SessionObstacleOverlay(grid, persistencePath: obstaclePath);
        var twin = new NavigationDigitalTwin(grid, profile, BuildUnanchoredFrame(overlay.Snapshot(_clockMs()).Version));
        var camera = new ReversibleCamera(ctx.Input, twin, clockMs: _clockMs);

        if (request.Case is NavCase.NorthReset or NavCase.EntranceReset)
        {
            if (ctx.Unstuck is null) return ("Failed", "UnstuckUnavailable", 0, null, 0);
            var intent = request.Case == NavCase.EntranceReset ? RescueIntent.ChainToEntrance : RescueIntent.NorthOnly;
            var res = await ctx.Unstuck.UnstuckAsync(intent, ct).ConfigureAwait(false);
            if (!res.Confirmed || !res.HudReady || res.Text == RescueText.Cooling ||
                (request.Case == NavCase.EntranceReset && res.Text != RescueText.Entrance))
            {
                string code = res.Text == RescueText.Cooling
                    ? $"RescueCooling:{res.EvidenceId}"
                    : $"RescueFailed:{res.Text}:{res.EvidenceId}";
                return ("Failed", code, 0, null, 0);
            }
            PublishState(request, NavCoordinatorState.NorthReady, $"Rescue:{res.Text}", null, writer.EvidenceDir, 0);
            if (request.Case == NavCase.NorthReset) return ("Completed", null, 1, 0.0, 0);
        }

        // Standalone Locate case does not force 3D pitch-lock or rescue; verify HUD and run two-stage map fix directly.
        if (request.Case == NavCase.Locate)
        {
            var locateFix = await TryAcquireInitialAnchorAsync(grid, ctx, anchorPolicy, overlay, writer, ct).ConfigureAwait(false);
            if (locateFix is null) return ("Failed", "AnchorUnavailable", 0, null, anchorPolicy.MapOpens);
            var locateOverlay = overlay.Snapshot(_clockMs());
            var locateFrame = BuildAnchoredFrame(grid, locateFix, locateOverlay.Version);
            _options.ObservePose?.Invoke(request, locateFrame);
            UpdateMinimap(grid, null, locateFrame, locateOverlay,
                [locateFix.Point],
                [new ObservedFixMarker(locateFrame.Seq, null, locateFix.Point, locateFrame.State.Layer, locateFix.ErrorCells, FixReason.Start)],
                anchorPolicy.MapOpens, "None", $"Anchored:({locateFix.Point.Col:F1},{locateFix.Point.Row:F1})");
            PublishState(request, NavCoordinatorState.Anchored, $"Anchored:({locateFix.Point.Col:F1},{locateFix.Point.Row:F1})", null, writer.EvidenceDir, anchorPolicy.MapOpens);
            return ("Completed", null, 1, locateFix.ErrorCells, anchorPolicy.MapOpens);
        }

        // Ensure live patrol tasks always start with a True-North (0 deg) camera, even if a prior run
        // was interrupted mid-turn or left the camera rotated away from north.
        if (request.Mode == RunMode.Live &&
            request.Case is NavCase.FishCoast or NavCase.FishInland or NavCase.HarvestTrees or NavCase.DiscoverTrees
                or NavCase.PointToPoint or NavCase.JumpChain or NavCase.CoastV1 or NavCase.CoastV2 or NavCase.LakeCover &&
            grid.Metadata.SupportsRescue &&
            ctx.Unstuck is not null)
        {
            var northRes = await ctx.Unstuck.UnstuckAsync(RescueIntent.NorthOnly, ct).ConfigureAwait(false);
            if (northRes.Confirmed && northRes.HudReady && northRes.Text != RescueText.Cooling)
            {
                Serilog.Log.Information("Startup NorthReset succeeded before {Case}: {Text}", request.Case, northRes.Text);
                PublishState(request, NavCoordinatorState.NorthReady, $"StartupNorth:{northRes.Text}", null, writer.EvidenceDir, 0);
            }
            else
            {
                Serilog.Log.Warning("Startup NorthReset skipped/unconfirmed before {Case}: text={Text} confirmed={Confirmed} hudReady={HudReady}",
                    request.Case, northRes.Text, northRes.Confirmed, northRes.HudReady);
            }
        }

        // Default startup sequence for live navigation: pitch lock + reversible turn or anchored route execution.
        var pitchLock = new PitchLock(ctx.Input, ctx.Frames, delayAsync: _delayAsync);
        var pitchRes = await pitchLock.LockAsync(ct).ConfigureAwait(false);
        if (!pitchRes.Verified)
            return ("Failed", pitchRes.FailureReason ?? "PitchUnverified", 0, null, anchorPolicy.MapOpens);
        PublishState(request, NavCoordinatorState.PitchLocked, $"PitchLocked:{pitchRes.TotalStepsSent}steps", null, writer.EvidenceDir, anchorPolicy.MapOpens);
        if (request.Case == NavCase.EntranceReset) return ("Completed", null, 1, 0.0, 0);

        if (request.Case == NavCase.ReversibleTurn)
        {
            double deg = request.TurnDeg ?? 90.0;
            var t = await camera.TurnAsync(deg, ct).ConfigureAwait(false);
            writer.WriteTurn(twin.Current.Seq, _clockMs(), t, ctx.Input.Profile.YawIntervalMs, "LiveTurn");
            var r = await camera.RestoreAsync(t, ct).ConfigureAwait(false);
            writer.WriteTurn(twin.Current.Seq, _clockMs(), r, ctx.Input.Profile.YawIntervalMs, "LiveRestore");
            return (t.NetDx + r.NetDx == 0 ? "Completed" : "Failed", t.NetDx + r.NetDx == 0 ? null : "NonZeroNetDx", 1, 0.0, 0);
        }

        PositionFix? startFix = null;
        for (int anchorAttempt = 0; anchorAttempt < 3; anchorAttempt++)
        {
            try
            {
                startFix = await TryAcquireInitialAnchorAsync(grid, ctx, anchorPolicy, overlay, writer, ct).ConfigureAwait(false);
                break;
            }
            catch (LocalizationException ex) when (anchorAttempt < 2 &&
                request.Mode == RunMode.Live &&
                request.Case is NavCase.FishCoast or NavCase.FishInland &&
                ex.Failure is LocalizationFailure.NameplateNotFound or LocalizationFailure.WeakTexture)
            {
                // When starting at an extreme shoreline/ocean edge, the map nameplate can clip against the top HUD
                // or the zoomed map window can be dominated by uniform ocean (WeakTexture).
                // Step briefly inland and retry initial localization.
                Serilog.Log.Warning("Initial anchor attempt {Attempt} failed ({Failure}); stepping inland and retrying localization.",
                    anchorAttempt + 1, ex.Failure);
                ctx.Input.Mode = InputMode.World;
                await ctx.Input.HoldAsync(KeyMask.S, TimeSpan.FromMilliseconds(1500), ct).ConfigureAwait(false);
                await _delayAsync(TimeSpan.FromMilliseconds(350), ct).ConfigureAwait(false);
            }
        }
        if (startFix is null) return ("Failed", "AnchorUnavailable", 0, null, anchorPolicy.MapOpens);
        var anchored = BuildAnchoredFrame(grid, startFix, overlay.Snapshot(_clockMs()).Version);
        twin = new NavigationDigitalTwin(grid, profile, anchored);
        _options.ObservePose?.Invoke(request, anchored);
        camera = new ReversibleCamera(ctx.Input, twin, clockMs: _clockMs);
        PublishState(request, NavCoordinatorState.Anchored, $"Anchored:({startFix.Point.Col:F1},{startFix.Point.Row:F1})", null, writer.EvidenceDir, anchorPolicy.MapOpens);

        var liveSync = new object();
        var liveTrail = new List<GridPoint> { startFix.Point };
        var liveFixes = new List<ObservedFixMarker>
        {
            new(anchored.Seq, null, startFix.Point, anchored.State.Layer, startFix.ErrorCells, FixReason.Start)
        };
        RoutePlan? livePlan = null;
        string liveStatus = $"Anchored:({startFix.Point.Col:F1},{startFix.Point.Row:F1})";
        int liveOpens = anchorPolicy.MapOpens;

        void PushLiveMinimap(TwinFrame frame, RoutePlan? plan, PositionFix? fix, int opens, string status)
        {
            ImmutableArray<GridPoint> trailSnap;
            ImmutableArray<ObservedFixMarker> fixSnap;
            RoutePlan? planSnap;
            string statusSnap;
            int opensSnap;
            lock (liveSync)
            {
                if (plan is not null) livePlan = plan;
                planSnap = livePlan;
                liveOpens = Math.Max(liveOpens, opens);
                opensSnap = liveOpens;
                if (!string.IsNullOrWhiteSpace(status)) liveStatus = status;
                statusSnap = liveStatus;

                if (frame.PositionValid && double.IsFinite(frame.State.Col) && double.IsFinite(frame.State.Row))
                {
                    var pt = new GridPoint(frame.State.Col, frame.State.Row);
                    if (liveTrail.Count == 0 || NavMath.Distance(liveTrail[^1].Col - pt.Col, liveTrail[^1].Row - pt.Row) >= 0.25)
                    {
                        liveTrail.Add(pt);
                        if (liveTrail.Count > 600) liveTrail.RemoveAt(0);
                    }
                }

                if (fix is not null && (liveFixes.Count == 0 || liveFixes[^1].Seq != frame.Seq ||
                    NavMath.Distance(liveFixes[^1].Observed.Col - fix.Point.Col, liveFixes[^1].Observed.Row - fix.Point.Row) > 0.05))
                {
                    GridPoint? prev = liveTrail.Count >= 2 ? liveTrail[^2] : null;
                    liveFixes.Add(new ObservedFixMarker(frame.Seq, prev, fix.Point,
                        fix.Layer ?? frame.State.Layer, fix.ErrorCells, FixReason.LongDistance));
                    if (liveFixes.Count > 40) liveFixes.RemoveAt(0);
                }

                trailSnap = [.. liveTrail];
                fixSnap = [.. liveFixes];
            }
            UpdateMinimap(grid, planSnap, frame, overlay.Snapshot(_clockMs()), trailSnap, fixSnap, opensSnap, "Live", statusSnap);
        }

        PushLiveMinimap(anchored, null, null, anchorPolicy.MapOpens, liveStatus);

        using var watchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var watchTask = Task.Run(async () =>
        {
            long lastPushMs = 0;
            try
            {
                await foreach (var frame in twin.WatchAsync(watchCts.Token).ConfigureAwait(false))
                {
                    long now = _clockMs();
                    if (now - lastPushMs < 100 && frame.Phase == MotionPhase.Moving) continue;
                    lastPushMs = now;
                    _options.ObservePose?.Invoke(request, frame);
                    PushLiveMinimap(frame, null, null, anchorPolicy.MapOpens, liveStatus);
                }
            }
            catch (OperationCanceledException) { }
        }, CancellationToken.None);

        try
        {
            // A short dike traversal needs faster wall detection than open coastal sprints,
            // without triggering false stops on normal acceleration frames.
            var bankCollision = request.Case == NavCase.FishInland
                ? new CollisionClassifier(new() { StartupGraceSeconds = .26, MinLowFlowSamples = 3 })
                : null;
            var ground = new GroundMotion(ctx.Input, twin, ctx.Frames, classifier: bankCollision, clockMs: _clockMs);
            var stepExec = ctx.SpaceDetector is not null ? new StepSequenceExecutor(ctx.Input, ctx.Frames, ctx.SpaceDetector, twin, clockMs: _clockMs) : null;
            var executor = new RouteExecutor(grid, _planner, overlay, twin, ground, camera, anchorPolicy,
                stepExec, ctx.Localizer, new RecoveryPolicy(), ctx.Unstuck, writer, _clockMs,
                (pose, plan, fix, opens, status) =>
                {
                    PublishState(request, NavCoordinatorState.Travelling, status, null, writer.EvidenceDir, opens);
                    _options.ObservePose?.Invoke(request, pose);
                    PushLiveMinimap(pose, plan, fix, opens, status);
                },
                relockPitchAsync: async token => (await pitchLock.LockAsync(token).ConfigureAwait(false)).Verified);

            if (request.Case is NavCase.DiscoverTrees or NavCase.HarvestTrees)
                return await TreeRunHelper.ExecuteLiveAsync(request, grid, ctx, twin, ground, executor, camera,
                    overlay, request.PreparedSource as IObjectAnchorSource ?? _treeAnchors, _treeDiscovery, _treePlanner, ct).ConfigureAwait(false);
            if (request.Case is NavCase.LakeCover or NavCase.FishInland or NavCase.FishCoast)
                return await FishingRunHelper.ExecuteLiveAsync(request, grid, ctx, twin, ground, executor, camera,
                    overlay, _lakePlanner, _coastPlanner, ct).ConfigureAwait(false);
            if (request.Case is NavCase.CoastV1 or NavCase.CoastV2)
                return await CoastRunHelper.ExecuteLiveAsync(request, grid, ctx.Input, twin, executor, camera, overlay,
                    _coastPlanner, ct).ConfigureAwait(false);

            var policy = new RoutePolicy(AllowDiagonal: true, TravelMode.Walk, ImmutableHashSet<CellId>.Empty, ImmutableDictionary<CellId, double>.Empty);
            var routeReq = new RouteRequest(twin.Current, request.Goals, policy, request.ProfileId);
            var execRes = await executor.ExecuteAsync(routeReq, null, ct).ConfigureAwait(false);
            return (execRes.Succeeded ? "Completed" : "Failed", execRes.FailureCode, execRes.CompletedGoals, execRes.ArrivalErrorCells, execRes.MapOpens);
        }
        finally
        {
            watchCts.Cancel();
            try { await watchTask.ConfigureAwait(false); } catch { }
        }
    }

    private async Task<PositionFix?> TryAcquireInitialAnchorAsync(
        INavGridProvider grid, NavLiveRuntimeContext ctx, AnchorPolicy anchorPolicy,
        SessionObstacleOverlay overlay, NavEventWriter writer, CancellationToken ct)
    {
        if (ctx.Localizer is null) return null;
        var permit = anchorPolicy.Evaluate(0, safeStop: true, northAndPitchReady: true);
        if (permit is null) return null;
        bool ok = false;
        try
        {
            if (permit.UsesMap) anchorPolicy.MapOpened(permit);
            var fix = await ctx.Localizer.LocateAsync(grid, permit.Reason, null, ct).ConfigureAwait(false);
            fix = PositionFixSupport.SnapToSupportedCell(grid, fix);
            var anchored = BuildAnchoredFrame(grid, fix, overlay.Snapshot(_clockMs()).Version);
            ok = true;
            writer.WriteFixApplied(grid.Metadata.Key, anchored, fix, permit.Reason, grid.Metadata.Spec.MetersPerCell, anchorPolicy.MapOpens, 0);
            return fix;
        }
        finally { anchorPolicy.Complete(permit, ok); }
    }

    private NavRunResult FinalizeAndCache(
        NavRunRequest req, NavEventWriter writer, string outcome, string? failure,
        int mapOpens, int ownedKeys, int ownedButtons, int inFlight, double? error, int goals, NavCoordinatorState state)
    {
        var result = new NavRunResult(req.RunId, outcome, failure, writer.EvidenceDir, mapOpens, ownedKeys, ownedButtons, inFlight, error, goals);
        writer.WriteSummary(result);
        _completedCache[req.RunId] = result;
        NavRunSnapshot snap;
        lock (_gate)
        {
            if (_activeRunId == req.RunId)
            {
                _activeRunId = null;
                _activeCts = null;
            }
            snap = _snapshot = new NavRunSnapshot(req.RunId, req.Case, req.Mode, state,
                failure ?? outcome, failure, ownedKeys, ownedButtons, inFlight, mapOpens, writer.EvidenceDir, 0, result);
        }
        SnapshotChanged?.Invoke(snap);
        return result;
    }

    private void PublishState(NavRunRequest req, NavCoordinatorState state, string progress, string? failure, string dir, int mapOpens)
    {
        NavRunSnapshot snap;
        lock (_gate)
        {
            snap = _snapshot = new NavRunSnapshot(req.RunId, req.Case, req.Mode, state, progress, failure, 0, 0, 0, mapOpens, dir, 0, _snapshot.LastResult);
        }
        SnapshotChanged?.Invoke(snap);
    }

    private void UpdateMinimap(INavGridProvider grid, RoutePlan? plan, TwinFrame pose, ObstacleView overlay,
        ImmutableArray<GridPoint> trail, ImmutableArray<ObservedFixMarker> fixes, int opens, string nextReason, string status)
    {
        var snap = MinimapRenderer.FromPlan(grid, plan, pose, overlay, trail, fixes, opens, nextReason, status);
        lock (_gate) _latestMinimap = snap;
        MinimapUpdated?.Invoke(snap);
    }

    internal static TwinFrame BuildInitialTwinFrame(INavGridProvider grid, long overlayVersion)
    {
        if (grid.Metadata.Entrance is { } ent &&
            grid.TryGet(NavMath.Round(ent.Point, ent.Layer, grid.Metadata.Spec), out var entCell) &&
            entCell.ElevationM is double eh)
        {
            // Rehearsal starts exactly at the declared point. Live fixes retain their measured error.
            return new TwinFrame(0, 0, new TwinState(ent.Point.Col, ent.Point.Row, ent.Layer, eh,
                ent.CameraYawDeg ?? 0, ent.BodyYawDeg ?? 0, 0, KeyMask.None, 0, ent.CameraYawDeg ?? 0),
                MotionPhase.Idle, true, true, true, true, overlayVersion);
        }

        var first = grid.Cells.First(c => c.Surface is Surface.Clear or Surface.Buffer && c.ElevationM.HasValue && !c.Narrow && !c.StepSeam);
        return new TwinFrame(0, 0, new TwinState(first.Id.Col, first.Id.Row, first.Id.Layer, first.ElevationM!.Value,
            0, 0, 0, KeyMask.None, 0.0, 0),
            MotionPhase.Idle, true, true, true, true, overlayVersion);
    }

    private static TwinFrame BuildUnanchoredFrame(long overlayVersion) =>
        new(0, 0, new TwinState(double.NaN, double.NaN, 0, double.NaN, 0, 0, 0, KeyMask.None, 0, 0),
            MotionPhase.Idle, false, false, true, false, overlayVersion);

    private static TwinFrame BuildAnchoredFrame(INavGridProvider grid, PositionFix fix, long overlayVersion)
    {
        int layer = fix.Layer ?? 0;
        var id = NavMath.Round(fix.Point, layer, grid.Metadata.Spec);
        double elev = fix.ElevationM ?? (grid.TryGet(id, out var c) && c.ElevationM.HasValue ? c.ElevationM.Value : 0);
        return new TwinFrame(0, fix.CapturedMs, new TwinState(fix.Point.Col, fix.Point.Row, layer, elev,
            0, fix.BodyYawDeg ?? 0, 0, KeyMask.None, fix.ErrorCells, 0),
            MotionPhase.Idle, true, true, true, true, overlayVersion);
    }

    private static ImmutableArray<NavGoal> InferDefaultGoal(INavGridProvider grid, TwinFrame start)
    {
        var startId = NavMath.Round(new GridPoint(start.State.Col, start.State.Row), start.State.Layer, grid.Metadata.Spec);
        var candidate = grid.Cells.LastOrDefault(c => c.Id != startId && c.Surface is Surface.Clear or Surface.Buffer && c.ElevationM.HasValue && !c.Narrow && !c.StepSeam);
        return candidate.ElevationM.HasValue
            ? ImmutableArray.Create(new NavGoal(candidate.Id, 0.5, true, null))
            : ImmutableArray<NavGoal>.Empty;
    }

    private static NavRunResult FailImmediate(NavRunRequest req, string code) =>
        new(req.RunId, "Failed", code, string.Empty, 0, 0, 0, 0, null, 0);
}
