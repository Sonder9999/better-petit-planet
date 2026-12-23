using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Patrol.Fishing.Telemetry;
using BetterPetitPlanet.GameTask.Patrol.Fishing.Planning;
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

public sealed partial class NavRunCoordinator
{
    private async Task<(string Outcome, string? Failure, int Goals, double? Error, int MapOpens)> ExecuteLiveOrReplayAsync(
        NavRunRequest request, INavGridProvider grid, NavLiveRuntimeContext ctx, AnchorPolicy anchorPolicy, NavEventWriter writer, CancellationToken ct,
        FishingTourPlanner? spotPlanner)
    {
        var profile = _options.MotionProfile ?? new MotionProfile();
        string? obstaclePath = null;
        if (request.Mode == RunMode.Live && spotPlanner is not null) obstaclePath = LearnedPath;
        else if (request.Mode == RunMode.Live)
        {
            string revTag = grid.Metadata.Key.Revision.Length > 12 ? grid.Metadata.Key.Revision[..12] : grid.Metadata.Key.Revision;
            obstaclePath = System.IO.Path.Combine(AppPathResolver.InstallRoot, "data", "navigation", $"obstacles_{grid.Metadata.Key.Id}_{revTag}.json");
        }
        var nav = _options.Nav?.Invoke() ?? new NavigationConfig();
        var overlay = new SessionObstacleOverlay(grid, persistencePath: obstaclePath, versioned: spotPlanner is not null,
            confirmationCount: nav.ObstacleConfirmationCount);
        var twin = new NavigationDigitalTwin(grid, profile, BuildUnanchoredFrame(overlay.Snapshot(_clockMs()).Version));
        var settle = TimeSpan.FromMilliseconds(Math.Max(0, nav.CameraSettleMaxMs));
        var camera = new ReversibleCamera(ctx.Input, twin, settle, clockMs: _clockMs);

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
        // Use RescueIntent.Any so if Nearby is on short cooldown and the game offers ReturnToEntrance,
        // we confirm ReturnToEntrance automatically to guarantee a verified True-North camera.
        if (request.Mode == RunMode.Live &&
            request.Case is NavCase.FishCoast or NavCase.FishInland or NavCase.HarvestTrees or NavCase.DiscoverTrees
                or NavCase.PointToPoint or NavCase.JumpChain or NavCase.CoastV1 or NavCase.CoastV2 or NavCase.LakeCover &&
            grid.Metadata.SupportsRescue &&
            ctx.Unstuck is not null)
        {
            var northRes = await ctx.Unstuck.UnstuckAsync(RescueIntent.Any, ct).ConfigureAwait(false);
            if (northRes.Confirmed && northRes.HudReady && northRes.Text != RescueText.Cooling)
            {
                Serilog.Log.Information("Startup NorthReset succeeded before {Case}: {Text}", request.Case, northRes.Text);
                PublishState(request, NavCoordinatorState.NorthReady, $"StartupNorth:{northRes.Text}", null, writer.EvidenceDir, 0);
            }
            else
            {
                string code = northRes.Text == RescueText.Cooling
                    ? $"StartupNorthCooling:{northRes.EvidenceId}"
                    : $"StartupNorthFailed:{northRes.Text}:{northRes.EvidenceId}";
                Serilog.Log.Warning("Startup NorthReset unconfirmed before {Case}: text={Text} confirmed={Confirmed} hudReady={HudReady}",
                    request.Case, northRes.Text, northRes.Confirmed, northRes.HudReady);
                return ("Failed", code, 0, null, 0);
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
        var telemetry = request.Case is NavCase.FishInland or NavCase.FishCoast ? new FishingRunTelemetry() : null;
        var tourMap = telemetry is null ? null : new FishingTourMap(anchored, profile.Walk, telemetry);
        var probe = request.Mode == RunMode.Live && spotPlanner is not null
            ? new FrameStabilityProbe(ctx.Frames, nav) : null;
        camera = new ReversibleCamera(ctx.Input, twin, settle, clockMs: _clockMs, telemetry: telemetry, stabilityProbe: probe);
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
                        fix.Layer ?? frame.State.Layer, fix.ErrorCells,
                        status == "MapFix:Recovery" ? FixReason.Recovery :
                        status == "MapFix:KeyTarget" ? FixReason.KeyTarget : FixReason.LongDistance));
                    if (liveFixes.Count > 40) liveFixes.RemoveAt(0);
                }

                trailSnap = [.. liveTrail];
                fixSnap = [.. liveFixes];
            }
            UpdateMinimap(grid, planSnap, frame, overlay.Snapshot(_clockMs()), trailSnap, fixSnap, opensSnap, "Live", statusSnap, tourMap);
        }

        if (telemetry is not null)
        {
            tourMap!.PreviewReady = () => PushLiveMinimap(twin.Current, null, null, anchorPolicy.MapOpens, string.Empty);
            int activeNode = -1;
            telemetry.Updated = () =>
            {
                int next = telemetry.Progress.States.IndexOf(TourNodeState.Current);
                lock (liveSync)
                {
                    if (next != activeNode) livePlan = null;
                    activeNode = next;
                }
                PushLiveMinimap(twin.Current, null, null, anchorPolicy.MapOpens, string.Empty);
            };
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
            catch (OperationCanceledException) when (watchCts.IsCancellationRequested) { }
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
                relockPitchAsync: async token => (await pitchLock.LockAsync(token).ConfigureAwait(false)).Verified,
                telemetry: telemetry);

            if (request.Case is NavCase.DiscoverTrees or NavCase.HarvestTrees)
                return await TreeRunHelper.ExecuteLiveAsync(request, grid, ctx, twin, ground, executor, camera,
                    overlay, request.PreparedSource as IObjectAnchorSource ?? _treeAnchors, _treeDiscovery, _treePlanner, ct).ConfigureAwait(false);
            if (request.Case is NavCase.LakeCover or NavCase.FishInland or NavCase.FishCoast)
                return await FishingRunHelper.ExecuteLiveAsync(request, grid, ctx, twin, ground, executor, camera,
                    overlay, _lakePlanner, _coastPlanner, ct, telemetry, spotPlanner, tourMap).ConfigureAwait(false);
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
            try { await watchTask.ConfigureAwait(false); }
            catch (OperationCanceledException) when (watchCts.IsCancellationRequested) { }
            catch (Exception ex) { Serilog.Log.Warning(ex, "Live minimap observer failed"); }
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
}
