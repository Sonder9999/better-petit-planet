using System.Collections.Immutable;
using System.Diagnostics;
using BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol.Execution;
using BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol.Planning;
using BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol.Sites;
using BetterPetitPlanet.Automation.Modules.AutoFishing.Telemetry;
using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Automation.Navigation.Localization;
using BetterPetitPlanet.Automation.Navigation.Planning;
using BetterPetitPlanet.Automation.Navigation.Runtime;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol;

public sealed partial class FishingPatrolCoordinator
{
    private async Task<FishingPatrolSummary> RunSpotTourAsync(
        IFishingPatrolStrategy strategy,
        bool continuousLoop,
        Func<CancellationToken, Task<StaminaOutcome>> checkStaminaAsync,
        Func<INavigationSession, PatrolStop, Arrival, Func<double, double, bool>?, CancellationToken, Task<PatrolStopExecutionResult>> fishStopAsync,
        Action<FishingPatrolProgress>? onProgress,
        FishingTourConfig tourConfig,
        NavigationConfig navigationConfig,
        CancellationToken ct)
    {
        bool isCoast = !strategy.IsInland;
        int completedLoops = 0, visited = 0, caught = 0, noFish = 0, rejected = 0, skipped = 0;
        double coverage = 0;
        int totalStops = 0;

        void Report(FishingPatrolPhase phase, int loop, int stopIdx, string? code = null) =>
            onProgress?.Invoke(new FishingPatrolProgress(phase, loop, stopIdx, totalStops, caught, code));

        Report(FishingPatrolPhase.Initializing, 0, 0);

        await using var session = await navigation.CreateSessionAsync(new NavigationSessionOptions
        {
            OwnerId = "fishing.patrol",
            AnchorIntervalMeters = isCoast ? navigationConfig.AnchorDistanceCoastM : navigationConfig.AnchorDistanceInlandM,
            ResetNorthOnStart = true,
            LockPitchOnStart = true,
            LocalizeOnStart = true
        }, ct).ConfigureAwait(false);

        var obstacles = session.Overlay.Snapshot(Environment.TickCount64);
        var snapped = PositionFixSupport.SnapStartFrameToSupported(session.Grid, obstacles, session.Twin.Current);
        var routePlanner = new RoutePreRehearsalPlanner(session.Profile);
        var blacklistStore = paths is not null
            ? new SpotBlacklistStore(paths, _clock)
            : new SpotBlacklistStore(path: null, _clock);
        var tourPlanner = new FishingTourPlanner(tourConfig, session.Profile, routePlanner, blacklistStore,
            navigationConfig, () => session.Grid.Metadata.Key);
        var tour = tourPlanner.Plan(session.Grid, obstacles, snapped, isCoast, session.Profile.Id, ct);

        if (!tour.Coverage.IsEmpty)
            coverage = tour.Coverage.Sum(b => b.Covered) / Math.Max(1.0, tour.Coverage.Sum(b => b.Total));

        totalStops = tour.Nodes.Length;
        if (tour.Nodes.IsEmpty)
        {
            string reason = tour.Unreachable.FirstOrDefault()?.Code ??
                (tour.Blacklisted.IsEmpty ? "EmptyFishingTour" : "AllSpotsBlacklisted");
            Report(FishingPatrolPhase.Completed, 0, 0, reason);
            return new FishingPatrolSummary(strategy.Mode, 0, 0, 0, 0, 0, 0, false, coverage, reason);
        }

        var telemetry = new FishingRunTelemetry(dataDirectory: paths?.DataDirectory, clock: _clock);
        var watchdog = new FishingWatchdog(
            tourConfig,
            tour.FullPlan.Map,
            blacklistStore,
            () => session.Grid.Metadata.Key,
            locate: async token =>
            {
                var fix = await session.LocalizeAsync(FixReason.Recovery, null, token).ConfigureAwait(false);
                return fix.Score > 0;
            },
            timeProvider: _clock,
            unstuckWithPreference: async (preferEntrance, token) =>
            {
                var intent = preferEntrance
                    ? BetterPetitPlanet.Automation.Primitives.RescueIntent.ChainToEntrance
                    : BetterPetitPlanet.Automation.Primitives.RescueIntent.NorthOnly;
                var rescue = await session.RecoverAsync(intent, token).ConfigureAwait(false);
                return rescue.Reason == GuardStopReason.None && rescue.Confirmed;
            });
        var cooldown = new EmptyCooldownTracker(tourConfig.EmptyCooldownSec,
            () => (long)(_clock.GetTimestamp() * 1000.0 / _clock.TimestampFrequency));
        telemetry.Prepare(isCoast ? "Coast" : "Inland", tour.Stops);

        void PublishTourRadar()
        {
            var prog = telemetry.Progress;
            var radarNodes = ImmutableArray.CreateBuilder<RadarTourNode>(tour.Nodes.Length + tour.Unreachable.Length + tour.Blacklisted.Length);
            var radarPath = ImmutableArray.CreateBuilder<GridPoint>(tour.Nodes.Length + 2);
            if (!tour.Nodes.IsEmpty)
            {
                var startPt = new GridPoint(snapped.State.Col, snapped.State.Row);
                radarPath.Add(startPt);
                for (int i = 0; i < tour.Nodes.Length; i++)
                {
                    var node = tour.Nodes[i];
                    var pt = new GridPoint(node.Stand.Col, node.Stand.Row);
                    radarPath.Add(pt);
                    var st = i < prog.States.Length ? MapState(prog.States[i]) : RadarTourNodeState.Pending;
                    GridPoint? sweepEnd = node.Path.Length > 1 ? new GridPoint(node.End.Col, node.End.Row) : null;
                    radarNodes.Add(new RadarTourNode(i + 1, pt, node.ViewYawDeg, st, sweepEnd));
                }
                if (tour.Nodes.Length > 1)
                    radarPath.Add(new GridPoint(tour.Nodes[0].Stand.Col, tour.Nodes[0].Stand.Row));
            }
            foreach (var u in tour.Unreachable)
                radarNodes.Add(new RadarTourNode(radarNodes.Count + 1, new(u.Spot.Stand.Col, u.Spot.Stand.Row),
                    u.Spot.ViewYawDeg, RadarTourNodeState.Unreachable));
            foreach (var b in tour.Blacklisted)
                radarNodes.Add(new RadarTourNode(radarNodes.Count + 1, new(b.Stand.Col, b.Stand.Row),
                    b.ViewYawDeg, RadarTourNodeState.Blacklisted));

            var summary = new RadarTourSummary(Math.Max(1, prog.Loop), tour.EstimatedLoopSec, prog.ElapsedSeconds, prog.RatePerHour);
            session.SetTourOverlay(radarNodes.ToImmutable(), radarPath.ToImmutable(), summary);
        }

        telemetry.Updated = PublishTourRadar;
        PublishTourRadar();

        if (tour.Departure is { } dock)
        {
            Report(FishingPatrolPhase.Moving, 1, 0);
            await session.NavigateToAsync(dock.Goals[0], dock.Policy, ct: ct).ConfigureAwait(false);
        }

        int maxLoops = continuousLoop ? 0 : 1;
        for (int loop = 1; maxLoops == 0 || completedLoops < maxLoops; loop++)
        {
            ct.ThrowIfCancellationRequested();
            using var lap = telemetry.BeginLoop(loop);
            bool pausedOutOfFood = false;
            string? terminalCode = null;

            await session.WithContinuousViewAsync(async (faceViewAsync, token) =>
            {
                for (int i = 0; i < tour.Nodes.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var node = tour.Nodes[i];
                    var stop = tour.Stops[i];
                    var leg = tour.Legs[i];

                    if (watchdog.IsBlacklisted(node.Id))
                    {
                        telemetry.Blacklist(i);
                        continue;
                    }

                    if (cooldown.ShouldSkip(node.Id, reordered: true))
                    {
                        skipped++;
                        telemetry.BeginNode(i, stop, node.Kind == SpotKind.Sweep ? "Sweep" : "Point", node.Id);
                        telemetry.Skip(unreachable: false);
                        continue;
                    }

                    Report(FishingPatrolPhase.WaitingStamina, loop, i + 1);
                    var staminaOutcome = await checkStaminaAsync(token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (staminaOutcome is not (StaminaOutcome.Ready or StaminaOutcome.Replenished or StaminaOutcome.Disabled))
                    {
                        pausedOutOfFood = true;
                        terminalCode = staminaOutcome.ToString();
                        return;
                    }

                    telemetry.BeginNode(i, stop, node.Kind == SpotKind.Sweep ? "Sweep" : "Point", node.Id);
                    Report(FishingPatrolPhase.Moving, loop, i + 1);

                    RouteExecutionResult navResult;
                    using (telemetry.Measure(FishingActivity.Walk))
                    {
                        navResult = await session.NavigateRouteAsync(leg.Transfer, leg.Policy, ct: token).ConfigureAwait(false);
                    }

                    if (!navResult.Succeeded || navResult.Arrivals.IsDefaultOrEmpty)
                    {
                        skipped++;
                        bool unreachable = navResult.FailureCode is "NoPath" or "UnsafeEndpoint" or "UnsafeSweep";
                        telemetry.Skip(unreachable);
                        if (unreachable) watchdog.NoPath(node.Stand);
                        watchdog.Skipped(node.Stand, navResult.FailureCode ?? "Skipped");
                        if (watchdog.Failure is not null)
                        {
                            terminalCode = watchdog.Failure;
                            return;
                        }
                        continue;
                    }

                    watchdog.Visited();
                    var arrival = navResult.Arrivals[^1];
                    telemetry.RecordArrival(arrival);
                    visited++;

                    await faceViewAsync(node.ViewYawDeg, token).ConfigureAwait(false);
                    await session.AlignHeadingAsync(node.BodyYawDeg, token).ConfigureAwait(false);

                    Report(FishingPatrolPhase.FishingStop, loop, i + 1);
                    var filter = strategy.CreateTargetFilter(session.Grid, stop, session.Twin.Current.State);
                    long stopStarted = _clock.GetTimestamp();
                    PatrolStopExecutionResult stopResult;
                    using (telemetry.Measure(FishingActivity.Fish))
                    {
                        stopResult = await fishStopAsync(session, stop, arrival, filter, token).ConfigureAwait(false);
                    }

                    caught += stopResult.CaughtCount;
                    telemetry.CompleteNode(stopResult.Outcome, stopResult.CaughtCount);

                    if (stopResult.Outcome == FishingStopOutcome.NoFish)
                    {
                        noFish++;
                        cooldown.RecordEmpty(node.Id);
                    }
                    else if (stopResult.Outcome is FishingStopOutcome.CastEntryRejected or FishingStopOutcome.AimFailed)
                    {
                        rejected++;
                        if (watchdog.Observe(node.Id, stopResult.Outcome))
                            telemetry.Blacklist(i);
                        if (watchdog.FixRequired)
                            session.RequestPositionCheck();
                    }
                    else if (stopResult.Outcome == FishingStopOutcome.Caught)
                    {
                        cooldown.Clear(node.Id);
                        session.RecordWaterline(node.BodyYawDeg);
                        var endState = session.Twin.Current.State;
                        hotspots?.RecordCatch(
                            session.Grid.Metadata.Key.ToString(),
                            endState.Col, endState.Row, endState.Layer,
                            stop.WaterYawDeg, endState.CameraYawDeg,
                            stopResult.CaughtCount,
                            _clock.GetElapsedTime(stopStarted).TotalMilliseconds,
                            strategy.Mode.ToString());
                    }

                    if (!watchdog.CheckMap())
                    {
                        terminalCode = watchdog.Failure;
                        return;
                    }
                }
            }, ct).ConfigureAwait(false);

            if (pausedOutOfFood)
            {
                Report(FishingPatrolPhase.PausedOutOfFood, loop, totalStops, terminalCode);
                return new FishingPatrolSummary(strategy.Mode, completedLoops, visited, caught, noFish,
                    rejected, skipped, PausedOutOfFood: true, coverage, terminalCode);
            }
            if (terminalCode is not null)
            {
                Report(FishingPatrolPhase.Completed, loop, totalStops, terminalCode);
                return new FishingPatrolSummary(strategy.Mode, completedLoops, visited, caught, noFish,
                    rejected, skipped, PausedOutOfFood: false, coverage, terminalCode);
            }

            completedLoops++;
        }

        Report(FishingPatrolPhase.Completed, completedLoops, totalStops);
        return new FishingPatrolSummary(strategy.Mode, completedLoops, visited, caught, noFish,
            rejected, skipped, PausedOutOfFood: false, coverage, null);
    }

    private static RadarTourNodeState MapState(TourNodeState state) => state switch
    {
        TourNodeState.Current => RadarTourNodeState.Current,
        TourNodeState.Visited => RadarTourNodeState.Visited,
        TourNodeState.Skipped => RadarTourNodeState.Skipped,
        TourNodeState.Blacklisted => RadarTourNodeState.Blacklisted,
        TourNodeState.Unreachable => RadarTourNodeState.Unreachable,
        _ => RadarTourNodeState.Pending
    };
}
