using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.Patrol.Coast;

namespace BetterPetitPlanet.GameTask.Patrol.Fishing;

public sealed record FishingPatrolSummary(int CompletedLoops, int VisitedStops, int CaughtCount,
    int NoFishCount, int RejectedCount, int SkippedStops, bool StoppedOutOfFood,
    double ModelCoverageRatio, string? FailureCode);

public sealed class FishingPatrolRunner(ILakeCoveragePlanner lakePlanner, ICoastPatrolPlanner coastPlanner,
    INavigationSession session, IObstacleOverlay overlay, IFishingStopRunner? fishingRunner = null)
{
    internal static RoutePolicy InlandPolicy { get; } =
        new(true, TravelMode.Walk, [], ImmutableDictionary<CellId, double>.Empty)
        {
            TurnPenaltySeconds = 0.25,
            PreserveDriftUntilFix = true,
            AllowMapFixInView = true
        };

    internal static RoutePolicy InlandSprintPolicy { get; } =
        InlandPolicy with { Mode = TravelMode.Sprint };

    public Task<FishingPatrolSummary> RunInlandAsync(CastSector sector, int maxLoops, CancellationToken ct) =>
        RunLakeAsync(sector, maxLoops, true, ct);

    public Task<FishingPatrolSummary> RunLakeCoverOnlyAsync(CastSector sector, int maxLoops, CancellationToken ct) =>
        RunLakeAsync(sector, maxLoops, false, ct);

    private async Task<FishingPatrolSummary> RunLakeAsync(CastSector sector, int maxLoops, bool fish, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLoops, 1);
        var stats = new Counts();
        long patrolStartTs = System.Diagnostics.Stopwatch.GetTimestamp();
        var obstacles = overlay.Snapshot(Environment.TickCount64);
        var snapped = PositionFixSupport.SnapStartFrameToSupported(session.Grid, obstacles, session.Current);
        var start = CoastSweepRunner.StartCell(session.Grid, snapped.State);
        var plan = lakePlanner.Solve(session.Grid, obstacles, start, sector, ct);
        stats.Coverage = plan.ModelCoverageRatio;
        Serilog.Log.Information("Fishing inland planned stops={Stops} lakes={Lakes} coverage={Coverage:P1} gaps={Gaps}",
            plan.Stops.Length, plan.WaterBodyIds.Length, plan.ModelCoverageRatio, plan.Uncovered.Count);
        if (plan.Stops.IsDefaultOrEmpty) return stats.Summary("EmptyLakeTour");

        void LogInlandStats(StopResult res)
        {
            if (res == StopResult.Caught || stats.Visited % 5 == 0)
            {
                double elapsedMin = Math.Max(0.01, System.Diagnostics.Stopwatch.GetElapsedTime(patrolStartTs).TotalMinutes);
                var snap = stats.Summary();
                double ratePerHour = snap.CaughtCount / (elapsedMin / 60.0);
                Serilog.Log.Information(
                    "[FishInlandStats] elapsedMin={Elapsed:F2} loops={Loops} stops={Stops} catches={Catches} ratePerHour={Rate:F1} noFish={NoFish} rejected={Rejected} skipped={Skipped}",
                    elapsedMin, snap.CompletedLoops, snap.VisitedStops, snap.CaughtCount, ratePerHour,
                    snap.NoFishCount, snap.RejectedCount, snap.SkippedStops);
            }
        }

        int consecutive = 0;
        int reanchorIdx = -1;
        bool forceKeyTargetNext = false;
        Arrival? arrival = null;
        bool useContinuousCardinal = sector.IsCalibrated && session.SupportsViewTravel;
        if (useContinuousCardinal)
        {
            for (; stats.Loops < maxLoops; stats.Loops++)
            {
                for (int idx = 0; idx < plan.Stops.Length;)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        await session.WithContinuousViewAsync(async (faceViewAsync, token) =>
                        {
                            while (idx < plan.Stops.Length)
                            {
                                token.ThrowIfCancellationRequested();
                                var raw = plan.Stops[idx];
                                bool needAnchor = forceKeyTargetNext;
                                forceKeyTargetNext = false;
                                var firstStop = (fish ? FaceCoastCardinal(raw) : raw) with
                                {
                                    Goal = raw.Goal with { KeyTarget = needAnchor }
                                };

                                if (arrival?.Goal.Cell != firstStop.Goal.Cell)
                                {
                                    try
                                    {
                                        arrival = await session.NavigateAsync(firstStop.Goal, InlandPolicy, token).ConfigureAwait(false);
                                        if (!arrival.IsSafeStand)
                                            throw new NavPlanException("UnsafeStand", firstStop.Goal.Cell, "lake");
                                    }
                                    catch (InvalidOperationException ex) when (ex.Message == "RouteExecutionFailed:RestoreView")
                                    {
                                        // Exit continuous view to recover with North localization, then retry this stand.
                                        return;
                                    }
                                    catch (InvalidOperationException ex) when (
                                        (ex.Message is "RouteExecutionFailed:UnsafeEndpoint" or "Unsupported position.") &&
                                        reanchorIdx != idx)
                                    {
                                        // After a partial step-jump or edge drift, exit continuous view and force a map fix before retrying.
                                        reanchorIdx = idx;
                                        forceKeyTargetNext = true;
                                        arrival = null;
                                        Serilog.Log.Warning("FishInland re-anchoring after {Reason} at stop index={Idx} goal={Goal}",
                                            ex.Message, idx, firstStop.Goal.Cell);
                                        return;
                                    }
                                    catch (InvalidOperationException ex) when (CoastSweepRunner.CanSkip(ex))
                                    {
                                        token.ThrowIfCancellationRequested();
                                        arrival = null;
                                        stats.Skipped++;
                                        idx++;
                                        if (++consecutive > 5) throw;
                                        continue;
                                    }
                                }

                                consecutive = 0;
                                reanchorIdx = -1;
                                var standCell = firstStop.Goal.Cell;
                                var group = new System.Collections.Generic.List<PatrolStop>();
                                var seenYaws = new System.Collections.Generic.HashSet<double>();
                                while (idx < plan.Stops.Length && plan.Stops[idx].Goal.Cell == standCell)
                                {
                                    var p = plan.Stops[idx++];
                                    var shaped = (fish ? FaceCoastCardinal(p) : p) with { Goal = p.Goal with { KeyTarget = false } };
                                    double yKey = shaped.ViewYawDeg ?? 0;
                                    if (seenYaws.Add(yKey)) group.Add(shaped);
                                }

                                // Order headings at this stand to minimize camera rotation from current CameraYawDeg.
                                double curYaw = session.Current.State.CameraYawDeg;
                                group.Sort((a, b) =>
                                    Math.Abs(NavMath.Wrap180((a.ViewYawDeg ?? 0) - curYaw))
                                        .CompareTo(Math.Abs(NavMath.Wrap180((b.ViewYawDeg ?? 0) - curYaw))));

                                foreach (var stop in group)
                                {
                                    token.ThrowIfCancellationRequested();
                                    if (stop.ViewYawDeg is double yaw)
                                        await faceViewAsync(yaw, token).ConfigureAwait(false);
                                    stats.Visited++;
                                    var stand = arrival! with { Goal = stop.Goal, Pose = session.Current };
                                    if (fish)
                                    {
                                        var stopRes = await FishAsync(stand, stop, token).ConfigureAwait(false);
                                        stats.Record(stopRes, fishingRunner);
                                        LogInlandStats(stopRes);
                                    }
                                    token.ThrowIfCancellationRequested();
                                    if (stats.Terminal == StopResult.Interrupted) throw new OperationCanceledException();
                                    if (stats.Terminal is not null) return;
                                }
                            }
                        }, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (stats.Terminal == StopResult.Interrupted && !ct.IsCancellationRequested)
                    {
                        return stats.Summary();
                    }
                    if (stats.Terminal is not null) return stats.Summary();
                }
            }
            return stats.Summary(stats.Visited == 0 ? "NoLakeStopsVisited" : null);
        }

        for (; stats.Loops < maxLoops; stats.Loops++)
        {
            for (int idx = 0; idx < plan.Stops.Length;)
            {
                ct.ThrowIfCancellationRequested();
                var raw = plan.Stops[idx];
                var firstStop = fish ? FaceWater(raw) : raw;

                if (arrival?.Goal.Cell != firstStop.Goal.Cell)
                {
                    try
                    {
                        arrival = await session.NavigateAsync(firstStop.Goal, InlandPolicy, ct).ConfigureAwait(false);
                        if (!arrival.IsSafeStand)
                            throw new NavPlanException("UnsafeStand", firstStop.Goal.Cell, "lake");
                    }
                    catch (InvalidOperationException ex) when (CoastSweepRunner.CanSkip(ex))
                    {
                        ct.ThrowIfCancellationRequested();
                        arrival = null;
                        stats.Skipped++;
                        idx++;
                        if (++consecutive > 5) throw;
                        continue;
                    }
                }

                consecutive = 0;
                idx++;
                stats.Visited++;
                var singleStand = arrival with { Goal = firstStop.Goal, Pose = session.Current };
                async Task Observe(CancellationToken token)
                {
                    token.ThrowIfCancellationRequested();
                    if (fish)
                    {
                        var stopRes = await FishAsync(singleStand, firstStop, token).ConfigureAwait(false);
                        stats.Record(stopRes, fishingRunner);
                        LogInlandStats(stopRes);
                    }
                    token.ThrowIfCancellationRequested();
                    if (stats.Terminal == StopResult.Interrupted) throw new OperationCanceledException();
                }

                try
                {
                    if (firstStop.ViewYawDeg is double yaw && NavMath.Wrap180(yaw) != 0)
                        await session.WithViewAsync(yaw, Observe, ct).ConfigureAwait(false);
                    else
                        await Observe(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stats.Terminal == StopResult.Interrupted && !ct.IsCancellationRequested)
                {
                    return stats.Summary();
                }
                if (stats.Terminal is not null) return stats.Summary();
            }
        }
        return stats.Summary(stats.Visited == 0 ? "NoLakeStopsVisited" : null);
    }

    public async Task<FishingPatrolSummary> RunCoastAsync(CoastMode mode, bool clockwise, int maxLoops,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLoops, 1);
        var stats = new Counts();
        long patrolStartTs = System.Diagnostics.Stopwatch.GetTimestamp();
        using var sweep = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var progress = new CoastProgress(coastPlanner);
        void LogCoastStats(StopResult res)
        {
            if (res == StopResult.Caught || stats.Visited % 10 == 0)
            {
                double elapsedMin = Math.Max(0.01, System.Diagnostics.Stopwatch.GetElapsedTime(patrolStartTs).TotalMinutes);
                var snap = stats.Summary();
                double ratePerHour = snap.CaughtCount / (elapsedMin / 60.0);
                Serilog.Log.Information(
                    "[FishCoastStats] elapsedMin={Elapsed:F2} loops={Loops} stops={Stops} catches={Catches} ratePerHour={Rate:F1} noFish={NoFish} rejected={Rejected} skipped={Skipped}",
                    elapsedMin, snap.CompletedLoops, snap.VisitedStops, snap.CaughtCount, ratePerHour,
                    snap.NoFishCount, snap.RejectedCount, snap.SkippedStops);
            }
        }
        if (fishingRunner is LiveFishingStopRunner oppLive)
        {
            oppLive.OnOpportunisticStop = (res, _) =>
            {
                stats.Visited++;
                stats.Record(res, oppLive);
                LogCoastStats(res);
                if (stats.Terminal is not null) sweep.Cancel();
            };
        }
        var runner = new CoastSweepRunner(progress, session, overlay, onStop: async (arrival, stop, token) =>
        {
            token.ThrowIfCancellationRequested();
            progress.Arrive(stop, stats);
            stats.Visited++;
            var state = session.Current.State;
            Serilog.Log.Information("Coast arrival index={Index} goal={Goal} pose=({Col:F2},{Row:F2},{Layer}) safe={Safe}",
                stats.Visited, stop.Goal.Cell, state.Col, state.Row, state.Layer, arrival.IsSafeStand);
            var stopRes = await FishAsync(arrival, stop, token).ConfigureAwait(false);
            stats.Record(stopRes, fishingRunner);
            LogCoastStats(stopRes);
            if (stats.Terminal is not null) sweep.Cancel();
            token.ThrowIfCancellationRequested();
        }, needsView: fishingRunner is LiveFishingStopRunner live ? live.CanFishFrom : null, keepNorthView: false);
        try
        {
            var tour = await runner.RunAsync(mode, clockwise, maxLoops, sweep.Token).ConfigureAwait(false);
            Serilog.Log.Information("Coast closure errorCells={Error:F3} skipped={Skipped}", tour.ClosureErrorCells, tour.SkippedStops);
            stats.Loops = tour.CompletedLoops;
            stats.Skipped = tour.SkippedStops;
            if (tour.VisitedStops == 0) return stats.Summary("NoCoastStopsVisited");
        }
        catch (OperationCanceledException) when (stats.Terminal is not null && !ct.IsCancellationRequested)
        {
            // Only the local sweep was stopped. Caller cancellation must propagate.
        }
        finally
        {
            if (fishingRunner is LiveFishingStopRunner oppCleanup)
                oppCleanup.OnOpportunisticStop = null;
        }
        return stats.Summary();
    }

    // A cancelled sweep cannot return its summary. Track the callback cursor in the exact tour
    // supplied to the sweep so a partial lap retains skipped stops and already completed laps.
    private sealed class CoastProgress(ICoastPatrolPlanner planner) : ICoastPatrolPlanner
    {
        private ImmutableArray<PatrolStop> _stops;
        private int _next;

        public CoastTour Plan(INavGridProvider grid, ObstacleView obstacles, CellId start, CoastMode mode,
            bool clockwise, CancellationToken ct)
        {
            var tour = planner.Plan(grid, obstacles, start, mode, clockwise, ct);
            _stops = SmoothCardinalCoastViews(tour.Stops.Select(FaceCoastCardinal).ToImmutableArray())
                .Select(s => s with { Goal = s.Goal with { KeyTarget = false } })
                .ToImmutableArray();
            if (_stops.Length > 1 && _stops[0].Goal.Cell == _stops[^1].Goal.Cell)
                _stops = _stops.RemoveAt(_stops.Length - 1);
            Serilog.Log.Information("Fishing coast planned stops={Stops} arcM={Arc:F1}", _stops.Length, tour.TotalArcMeters);
            return tour with { Stops = _stops, Policy = tour.Policy with { Mode = TravelMode.Walk, TurnPenaltySeconds = 0.25, PreserveDriftUntilFix = true, AllowMapFixInView = true } };
        }

        // Remove isolated shoreline notch flips and merge any short (<4 stop) corner glitch runs
        // so each of the 4 island sides keeps one clean, continuous sea-facing view with zero flip-flops.
        internal static ImmutableArray<PatrolStop> SmoothCardinalCoastViews(ImmutableArray<PatrolStop> stops)
        {
            int n = stops.Length;
            if (n < 9) return stops;
            var yaws = new double[n];
            for (int i = 0; i < n; i++)
            {
                double cur = stops[i].ViewYawDeg ?? 0;
                var counts = new System.Collections.Generic.Dictionary<double, int>();
                for (int d = -4; d <= 4; d++)
                {
                    double y = stops[(i + d + n) % n].ViewYawDeg ?? 0;
                    counts[y] = counts.TryGetValue(y, out int c) ? c + 1 : 1;
                }
                double best = cur;
                int bestCount = counts.TryGetValue(cur, out int cc) ? cc : 0;
                foreach (var kv in counts)
                {
                    if (kv.Value > bestCount) { best = kv.Key; bestCount = kv.Value; }
                }
                yaws[i] = best;
            }

            // Iteratively absorb any short run (<4 consecutive stops) into its longer neighboring run.
            for (int iter = 0; iter < n; iter++)
            {
                var runs = new System.Collections.Generic.List<(int Start, int Length, double Yaw)>();
                int idx = 0;
                while (idx < n)
                {
                    int start = idx;
                    double y = yaws[idx];
                    while (idx < n && yaws[idx] == y) idx++;
                    runs.Add((start, idx - start, y));
                }
                if (runs.Count <= 1) break;
                // Merge circular wrap-around if first and last runs share the same yaw.
                if (runs.Count > 1 && runs[0].Yaw == runs[^1].Yaw)
                {
                    runs[0] = (runs[^1].Start, runs[^1].Length + runs[0].Length, runs[0].Yaw);
                    runs.RemoveAt(runs.Count - 1);
                }
                int shortestIdx = -1;
                int shortestLen = int.MaxValue;
                for (int r = 0; r < runs.Count; r++)
                {
                    if (runs[r].Length < 4 && runs[r].Length < shortestLen)
                    {
                        shortestLen = runs[r].Length;
                        shortestIdx = r;
                    }
                }
                if (shortestIdx < 0) break;
                var prevRun = runs[(shortestIdx - 1 + runs.Count) % runs.Count];
                var nextRun = runs[(shortestIdx + 1) % runs.Count];
                double replacement = prevRun.Length >= nextRun.Length ? prevRun.Yaw : nextRun.Yaw;
                var target = runs[shortestIdx];
                for (int k = 0; k < target.Length; k++)
                    yaws[(target.Start + k) % n] = replacement;
            }

            var smoothed = new PatrolStop[n];
            for (int i = 0; i < n; i++)
                smoothed[i] = stops[i] with { ViewYawDeg = yaws[i] };
            return [.. smoothed];
        }

        public void Arrive(PatrolStop stop, Counts stats)
        {
            for (int i = 0; i < _stops.Length; i++)
            {
                if (_next == _stops.Length) { stats.Loops++; _next = 0; }
                if (ReferenceEquals(_stops[_next++], stop)) return;
                stats.Skipped++;
            }
            throw new InvalidOperationException("UnexpectedCoastStop");
        }
    }

    // Keep preliminary inland lake fishing centered in the eight-direction sector of the water bearing.
    private static PatrolStop FaceWater(PatrolStop stop) => stop with
    {
        ViewYawDeg = NavMath.Wrap180(45 * Math.Round(stop.WaterYawDeg / 45))
    };

    // Quantize coast view to the 4 cardinal sea-facing directions (0, 90, 180, -90)
    // so each beach side turns the camera once toward the ocean and strafes sideways without turning.
    private static PatrolStop FaceCoastCardinal(PatrolStop stop)
    {
        double yaw = NavMath.Wrap180(90 * Math.Round(stop.WaterYawDeg / 90));
        if (yaw == -180) yaw = 180;
        return stop with { ViewYawDeg = yaw };
    }

    private Task<StopResult> FishAsync(Arrival arrival, PatrolStop stop, CancellationToken ct) =>
        !arrival.IsSafeStand ? Task.FromResult(StopResult.Rejected) :
        fishingRunner?.FishAsync(arrival, stop, ct) ?? Task.FromResult(StopResult.Unknown);

    private sealed class Counts
    {
        public int Loops, Visited, Skipped;
        public double Coverage;
        public StopResult? Terminal { get; private set; }
        private int _caught, _empty, _rejected;

        public void Record(StopResult result, IFishingStopRunner? runner)
        {
            int caught = runner?.LastCaughtCount ?? 0;
            switch (result)
            {
                case StopResult.Caught: _caught += Math.Max(1, caught); break;
                case StopResult.NoFish: _empty++; break;
                case StopResult.Rejected: _rejected++; break;
                case StopResult.Interrupted:
                case StopResult.OutOfFood: _caught += caught; Terminal = result; break;
            }
        }

        public FishingPatrolSummary Summary(string? failure = null) =>
            new(Loops, Visited, _caught, _empty, _rejected, Skipped, Terminal == StopResult.OutOfFood,
                Coverage, Terminal?.ToString() ?? failure);
    }
}
