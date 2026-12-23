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
using BetterPetitPlanet.Automation.Primitives;
using BetterPetitPlanet.Core.Config;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol;

public sealed partial class FishingPatrolCoordinator
{
    internal Func<Mat, Func<double, double, bool>?, MoveScanResult>? MoveScanOverride { get; set; }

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
        onProgress?.Invoke(new FishingPatrolProgress(FishingPatrolPhase.Initializing, 0, 0, 0, 0));

        await using var session = await navigation.CreateSessionAsync(new NavigationSessionOptions
        {
            OwnerId = "fishing.patrol",
            AnchorIntervalMeters = isCoast ? navigationConfig.AnchorDistanceCoastM : navigationConfig.AnchorDistanceInlandM,
            ResetNorthOnStart = true,
            LockPitchOnStart = true,
            LocalizeOnStart = true
        }, ct).ConfigureAwait(false);

        var routePlanner = new RoutePreRehearsalPlanner(session.Profile);
        var blacklistStore = paths is not null
            ? new SpotBlacklistStore(paths, _clock)
            : new SpotBlacklistStore(path: null, _clock);
        var tourPlanner = new FishingTourPlanner(tourConfig, session.Profile, routePlanner, blacklistStore,
            navigationConfig, () => session.Grid.Metadata.Key);

        var (tour, snapped) = await PlanTourWithDockRescueAsync(session, tourPlanner, isCoast, ct).ConfigureAwait(false);

        if (tour.Nodes.IsEmpty)
        {
            double coverage = tour.Coverage.IsEmpty
                ? 0
                : tour.Coverage.Sum(b => b.Covered) / Math.Max(1.0, tour.Coverage.Sum(b => b.Total));
            string reason = tour.Unreachable.FirstOrDefault()?.Code ??
                (tour.Blacklisted.IsEmpty
                    ? tour.Coverage.SelectMany(c => c.Reasons).FirstOrDefault() ?? "EmptyFishingTour"
                    : "AllSpotsBlacklisted");
            onProgress?.Invoke(new FishingPatrolProgress(FishingPatrolPhase.Completed, 0, 0, 0, 0, reason));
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
                var intent = preferEntrance ? RescueIntent.ChainToEntrance : RescueIntent.NorthOnly;
                var rescue = await session.RecoverAsync(intent, token).ConfigureAwait(false);
                if (rescue.Reason != GuardStopReason.None || !rescue.Confirmed || !rescue.HUDRestored)
                    return false;
                var fix = await session.LocalizeAsync(FixReason.Recovery, null, token).ConfigureAwait(false);
                return fix.Score > 0;
            },
            isPaused: () => session.IsPausedForFocus);

        var cooldown = new EmptyCooldownTracker(tourConfig.EmptyCooldownSec,
            () => (long)(_clock.GetTimestamp() * 1000.0 / _clock.TimestampFrequency));
        var scanner = new FishingMoveScanner(
            models,
            () => config?.Config.AutoFishing.GetShadowPreference() ?? FishingShadowPreference.GoldenFirst,
            tourConfig,
            isInland: !isCoast,
            hotspots: hotspots,
            clockMs: () => (long)(_clock.GetTimestamp() * 1000.0 / _clock.TimestampFrequency),
            quickScanOverride: MoveScanOverride);

        telemetry.Prepare(isCoast ? "Coast" : "Inland", tour.Stops);
        void PublishTourRadar() => PublishSpotTourRadar(session, tour, telemetry, snapped);
        telemetry.Updated = PublishTourRadar;
        PublishTourRadar();

        var executor = new FishingTourExecutor(
            tourPlanner,
            strategy,
            session,
            tour,
            telemetry,
            cooldown,
            watchdog,
            scanner,
            checkStaminaAsync,
            fishStopAsync,
            onProgress,
            hotspots,
            _clock);

        return await executor.RunAsync(continuousLoop, ct).ConfigureAwait(false);
    }

    private static async Task<(FishingTour Tour, TwinFrame Snapped)> PlanTourWithDockRescueAsync(
        INavigationSession session,
        FishingTourPlanner tourPlanner,
        bool isCoast,
        CancellationToken ct)
    {
        var obstacles = session.Overlay.Snapshot(Environment.TickCount64);
        var snapped = PositionFixSupport.SnapStartFrameToSupported(session.Grid, obstacles, session.Twin.Current);
        try
        {
            var tour = tourPlanner.Plan(session.Grid, obstacles, snapped with { OverlayVersion = obstacles.Version },
                isCoast, session.Profile.Id, ct);
            return (tour, snapped);
        }
        catch (NavPlanException ex) when (ex.Code == "DockExitMissing")
        {
            Trace.TraceWarning("StartupDockExitMissing Target={0}; invoking entrance rescue.", ex.Target);
            var rescue = await session.RecoverAsync(RescueIntent.ChainToEntrance, ct).ConfigureAwait(false);
            if (rescue.Reason != GuardStopReason.None || !rescue.Confirmed || !rescue.HUDRestored)
                throw;
            await session.LocalizeAsync(FixReason.Recovery, null, ct).ConfigureAwait(false);
            obstacles = session.Overlay.Snapshot(Environment.TickCount64);
            snapped = PositionFixSupport.SnapStartFrameToSupported(session.Grid, obstacles, session.Twin.Current);
            var tour = tourPlanner.Plan(session.Grid, obstacles, snapped with { OverlayVersion = obstacles.Version },
                isCoast, session.Profile.Id, ct);
            return (tour, snapped);
        }
    }

    private static void PublishSpotTourRadar(
        INavigationSession session,
        FishingTour tour,
        FishingRunTelemetry telemetry,
        TwinFrame snapped)
    {
        var prog = telemetry.Progress;
        var radarNodes = ImmutableArray.CreateBuilder<RadarTourNode>(
            tour.Nodes.Length + tour.Unreachable.Length + tour.Blacklisted.Length);
        var radarPath = ImmutableArray.CreateBuilder<GridPoint>(tour.Nodes.Length * 4 + 2);
        if (!tour.Nodes.IsEmpty)
        {
            radarPath.Add(new GridPoint(snapped.State.Col, snapped.State.Row));
            for (int i = 0; i < tour.Nodes.Length; i++)
            {
                var node = tour.Nodes[i];
                var pt = new GridPoint(node.Stand.Col, node.Stand.Row);
                if (!node.Path.IsDefaultOrEmpty && node.Path.Length > 1)
                {
                    foreach (var cell in node.Path)
                        radarPath.Add(new GridPoint(cell.Col, cell.Row));
                }
                else
                {
                    radarPath.Add(pt);
                }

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
