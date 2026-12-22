using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;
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

    private void BeginLoop(string mode, int completed)
    {
        Serilog.Log.Information("[{Mode}] loops={Loops} started", mode, completed + 1);
        fishingRunner?.BeginLoop(completed + 1);
    }

    private async Task<FishingPatrolSummary> RunLakeAsync(CastSector sector, int maxLoops, bool fish, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLoops, fish ? 0 : 1);
        var stats = new Counts();
        long patrolStartTs = System.Diagnostics.Stopwatch.GetTimestamp();
        var obstacles = overlay.Snapshot(Environment.TickCount64);
        var snapped = PositionFixSupport.SnapStartFrameToSupported(session.Grid, obstacles, session.Current);
        var start = CoastSweepRunner.StartCell(session.Grid, snapped.State);
        var plan = lakePlanner.Solve(session.Grid, obstacles, start, sector, ct);
        stats.Coverage = plan.ModelCoverageRatio;
        Serilog.Log.Information("Fishing inland planned stops={Stops} lakes={Lakes} coverage={Coverage:P1} gaps={Gaps}",
            plan.Stops.Length, plan.WaterBodyIds.Length, plan.ModelCoverageRatio, plan.Uncovered.Count);
        if (fish)
        {
            var missing = plan.WaterBodyIds.Except(plan.Stops.Select(s => s.WaterBodyId ?? -1)).ToArray();
            if (missing.Length > 0)
                Serilog.Log.Warning("FishInland no castable stand for lakes={Lakes} unreachableBanks={Unreachable} unknownWater={Unknown}",
                    missing, plan.UnreachableBanks, plan.UnknownWaterCells);
        }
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
                    elapsedMin, snap.CompletedLoops + 1, snap.VisitedStops, snap.CaughtCount, ratePerHour,
                    snap.NoFishCount, snap.RejectedCount, snap.SkippedStops);
            }
        }

        int consecutive = 0;
        int reanchorIdx = -1;
        bool forceKeyTargetNext = false;
        Arrival? arrival = null;
        bool useContinuousView = sector.IsCalibrated && session.SupportsViewTravel;
        if (useContinuousView)
        {
            for (; maxLoops == 0 || stats.Loops < maxLoops; stats.Loops++)
            {
                ct.ThrowIfCancellationRequested();
                if (fish) BeginLoop("FishInland", stats.Loops);
                arrival = null;
                reanchorIdx = -1;
                var stops = plan.Stops.ToArray();
                int bankRetry = -1;
                for (int idx = 0; idx < stops.Length;)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        await session.WithContinuousViewAsync(async (faceViewAsync, token) =>
                        {
                            bool turnedInScope = false;
                            while (idx < stops.Length)
                            {
                                token.ThrowIfCancellationRequested();
                                // Visit the nearest remaining heading on a shared dike first.
                                int closest = idx;
                                double curYaw = session.Current.State.CameraYawDeg;
                                for (int j = idx + 1; j < stops.Length && stops[j].Goal.Cell == stops[idx].Goal.Cell; j++)
                                    if (Math.Abs(NavMath.Wrap180(stops[j].WaterYawDeg - curYaw)) <
                                        Math.Abs(NavMath.Wrap180(stops[closest].WaterYawDeg - curYaw))) closest = j;
                                if (idx != bankRetry) (stops[idx], stops[closest]) = (stops[closest], stops[idx]);
                                var raw = stops[idx];
                                bool needAnchor = forceKeyTargetNext;
                                forceKeyTargetNext = false;
                                var firstStop = (fish ? FaceWater(raw) : raw) with
                                {
                                    Goal = raw.Goal with { KeyTarget = needAnchor }
                                };

                                if (arrival?.Goal.Cell != firstStop.Goal.Cell)
                                {
                                    // Layer transitions require stairs/steps which cannot execute under a rotated continuous view.
                                    // Only exit if this scope actually rotated the camera (prevents spinning on sub-degree restore residuals).
                                    if (turnedInScope && session.Current.State.Layer != firstStop.Goal.Cell.Layer &&
                                        Math.Abs(NavMath.Wrap180(session.Current.State.CameraYawDeg)) > MotionProfile.TurnToleranceDeg)
                                    {
                                        arrival = null;
                                        return;
                                    }
                                    try
                                    {
                                        var curState = session.Current.State;
                                        double legDist = NavMath.Distance(firstStop.Goal.Cell.Col - curState.Col, firstStop.Goal.Cell.Row - curState.Row);
                                        var legPolicy = (curState.Layer == firstStop.Goal.Cell.Layer && legDist > 10.0)
                                            ? InlandSprintPolicy
                                            : InlandPolicy;
                                        arrival = await session.NavigateAsync(firstStop.Goal, legPolicy, token).ConfigureAwait(false);
                                        if (!arrival.IsSafeStand)
                                            throw new NavPlanException("UnsafeStand", firstStop.Goal.Cell, "lake");
                                    }
                                    catch (InvalidOperationException ex) when (
                                        (ex.Message is "RouteExecutionFailed:RestoreView" or
                                            "RouteExecutionFailed:UnsafeEndpoint" or
                                            "RouteExecutionFailed:NoPath" or
                                            "RouteExecutionFailed:SecondPromptNotAppeared" or
                                            "Unsupported position.") &&
                                        reanchorIdx != idx)
                                    {
                                        // After a partial step-jump, stale pose, or edge drift, exit continuous view and force a map fix before retrying.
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
                                        Serilog.Log.Warning("FishInland skipped lake={Lake} goal={Goal} reason={Reason}",
                                            raw.WaterBodyId, raw.Goal.Cell, ex.Message);
                                        idx++;
                                        if (++consecutive > 5) throw;
                                        continue;
                                    }
                                }

                                consecutive = 0;
                                reanchorIdx = -1;
                                var stop = firstStop with { Goal = firstStop.Goal with { KeyTarget = false } };
                                if (stop.ViewYawDeg is double yaw)
                                {
                                    await faceViewAsync(yaw, token).ConfigureAwait(false);
                                    if (Math.Abs(NavMath.Wrap180(yaw)) > MotionProfile.TurnToleranceDeg)
                                        turnedInScope = true;
                                }
                                var stopRes = StopResult.Unknown;
                                if (fish)
                                {
                                    var stand = arrival! with { Goal = stop.Goal, Pose = session.Current };
                                    stopRes = await FishAsync(stand, stop, token).ConfigureAwait(false);
                                    if (stopRes == StopResult.BankTooFar && bankRetry != idx)
                                    {
                                        // Leave the camera transaction and localize before walking again.
                                        bankRetry = idx;
                                        arrival = null;
                                        return;
                                    }
                                    stats.Record(stopRes, fishingRunner);
                                }
                                stats.Visited++;
                                idx++;
                                if (fish) LogInlandStats(stopRes);
                                token.ThrowIfCancellationRequested();
                                if (stats.Terminal is not null) throw new OperationCanceledException();
                            }
                        }, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (stats.Terminal is not null && !ct.IsCancellationRequested)
                    {
                        return stats.Summary();
                    }
                    if (stats.Terminal is not null) return stats.Summary();
                }
            }
            return stats.Summary(stats.Visited == 0 ? "NoLakeStopsVisited" : null);
        }

        for (; maxLoops == 0 || stats.Loops < maxLoops; stats.Loops++)
        {
            ct.ThrowIfCancellationRequested();
            if (fish) BeginLoop("FishInland", stats.Loops);
            arrival = null;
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
                    if (stats.Terminal is not null) throw new OperationCanceledException();
                }

                try
                {
                    if (firstStop.ViewYawDeg is double yaw && NavMath.Wrap180(yaw) != 0)
                        await session.WithViewAsync(yaw, Observe, ct).ConfigureAwait(false);
                    else
                        await Observe(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stats.Terminal is not null && !ct.IsCancellationRequested)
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
        ArgumentOutOfRangeException.ThrowIfNegative(maxLoops);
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
                    elapsedMin, snap.CompletedLoops + 1, snap.VisitedStops, snap.CaughtCount, ratePerHour,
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
        }, needsView: fishingRunner is LiveFishingStopRunner live ? live.CanFishFrom : null, keepNorthView: false,
        onLoopStarted: (completed, skipped) =>
        {
            stats.Loops = completed;
            stats.Skipped = skipped;
            progress.ResetCursor();
            BeginLoop("FishCoast", completed);
        });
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

        public void ResetCursor() => _next = 0;

        public void Arrive(PatrolStop stop, Counts stats)
        {
            while (_next < _stops.Length)
            {
                if (ReferenceEquals(_stops[_next++], stop)) return;
                stats.Skipped++;
            }
            throw new InvalidOperationException("UnexpectedCoastStop");
        }
    }

    // Center the planned cast sector in the camera so edge shadows remain within drag range.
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
                case StopResult.BankTooFar:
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
