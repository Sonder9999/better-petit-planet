using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Numerics;
using System.Threading;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Automation.Navigation.Planning;
using BetterPetitPlanet.Automation.Navigation.Twin;
using BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol;
using BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol.Sites;
using BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol.Execution;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol.Planning;

internal sealed record RemainingTour(ImmutableArray<FishingSpot> Nodes, ImmutableArray<UnreachableSpot> Unreachable);

internal sealed class FishingTourPlanner(FishingTourConfig config, MotionProfile profile, IRoutePlanner routes,
    SpotBlacklistStore? blacklist = null, NavigationConfig? navigation = null, Func<MapKey?>? currentMap = null)
{
    internal FishingTourConfig Settings => config;
    internal SpotBlacklistStore? Blacklist => blacklist;
    internal Func<MapKey?>? CurrentMap => currentMap;
    private readonly NavigationConfig _navigation = navigation ?? new();
    internal double AnchorDistance(bool coast) => coast ? _navigation.AnchorDistanceCoastM : _navigation.AnchorDistanceInlandM;

    internal FishingTour Plan(INavGridProvider grid, ObstacleView obstacles, TwinFrame initial,
        bool coast, string profileId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var start = CoastPatrolSurvey.StartCell(grid, initial.State);
        if (obstacles.Map != grid.Metadata.Key || obstacles.Version != initial.OverlayVersion || profile.Id != profileId)
            throw new NavPlanException("StaleRequest", start, profileId);
        if (config.BodyCoverageTarget is <= 0 or > 1 || config.SmallPondSingleSpotTarget is <= 0 or > 1 ||
            config.StopOverheadSec <= 0 || config.BankRadiusCells <= 0 || config.SweepMinLengthCells < 2 ||
            config.TransferWaypointCells < 1 || config.SelectorTimeLimitMs < 0 || config.CoastFootprintCells <= 0 ||
            !(config.CoastScanStrideCells > 0) || !GridEdgeBuilder.NonNegative(config.CoastResumeRadiusCells) ||
            config.CoastSimplifyCells < 0 || config.CoastMinStopSpacingCells < 0 || config.MaxCastDropM < 0 ||
            config.CastReachM <= 0 || config.SidestepReachCells < 0 || !GridEdgeBuilder.NonNegative(config.EmptyCooldownSec) ||
            !GridEdgeBuilder.NonNegative(config.PointArriveToleranceCells))
            throw new ArgumentOutOfRangeException(nameof(config));

        var routing = config.CoastRouting;
        if (!GridEdgeBuilder.NonNegative(routing.TurnPenaltySec) || !GridEdgeBuilder.NonNegative(routing.TightClearanceM) ||
            !GridEdgeBuilder.NonNegative(routing.ReefPenaltySec) || !GridEdgeBuilder.NonNegative(routing.SecondRowPenaltySec) ||
            !GridEdgeBuilder.NonNegative(routing.ThirdRowPenaltySec) || !GridEdgeBuilder.NonNegative(routing.InlandPenaltySec) ||
            !GridEdgeBuilder.NonNegative(routing.StraightSprintCells) || !GridEdgeBuilder.NonNegative(config.SprintMinDistanceCells))
            throw new ArgumentOutOfRangeException(nameof(config));
        var limits = config.Watchdog;
        if (!double.IsFinite(config.NoProgressSec) || config.NoProgressSec <= 0 ||
            config.NoProgressSec * 1000 > uint.MaxValue - 1 || !GridEdgeBuilder.NonNegative(config.ReplanDriftCells) ||
            limits.SpotFailureLimit < 1 || limits.ConsecutiveSkipLimit < 1 || limits.RegionalNoPathLimit < 1 ||
            !GridEdgeBuilder.NonNegative(limits.NoPathRadiusCells) || limits.MissingWaterFrames < 1 ||
            !(limits.MissingCoastEdgeY is > 0 and <= 1) || !(limits.MissingTopOceanFraction is > 0 and <= 1) ||
            !(limits.MinimumWaterFraction is > 0 and <= 1) || limits.WaterColorContrast is < 0 or > 255 ||
            !(limits.AlignedWaterEdgeY is > 0 and <= 1) || !(limits.WaterSampleHalfWidth is > 0 and <= .5) ||
            !(limits.WaterSampleNear >= 0 && limits.WaterSampleNear < limits.WaterSampleFar && limits.WaterSampleFar <= .5))
            throw new ArgumentOutOfRangeException(nameof(config));

        var shore = coast ? new CoastSiteGenerator(config, profile).Generate(grid, obstacles, start, ct) : null;
        var policy = (shore?.Policy ?? CoastPatrolSurvey.InlandPolicy) with
        {
            KeepViewOnStep = true, AllowMapFixInView = true, AnchorDistanceM = AnchorDistance(coast)
        };
        var compiler = new FishingTourCompiler(grid, obstacles, initial, routes, profileId, config, ct);
        var departure = compiler.LeaveDock(shore?.Departure, policy);
        start = shore?.Departure.Exit ?? start;
        var graph = new FishingTravelGraph(grid, obstacles, policy, profile, ct);
        var row = graph.Travel(start, ct);
        double scale = grid.Metadata.Spec.MetersPerCell;
        var selector = new SpotSelector(config, profile, scale);
        var sites = shore is null ? new FishingSiteGenerator(config, profile).Generate(grid, obstacles, start, ct, row.Reachable())
            : new FishingSites(shore.Spots, [], []);
        var excluded = Blacklist?.Load(grid.Metadata.Key).Keys.ToHashSet() ?? [];
        var blacklisted = sites.Candidates.Where(s => excluded.Contains(s.Id)).ToImmutableArray();
        sites = SpotSelector.Filter(sites, excluded);
        var selection = coast ? new SpotSelection(sites.Candidates, [], false) : selector.Select(sites, ct);
        var matrix = new TourCostMatrix(graph, selection.Spots, config, profile, scale, ct, coast);
        var nodes = ImmutableArray.CreateBuilder<FishingSpot>();
        var failed = ImmutableArray.CreateBuilder<UnreachableSpot>();
        var legs = ImmutableArray.CreateBuilder<FishingLeg>();
        var stops = ImmutableArray.CreateBuilder<PatrolStop>();
        double yaw = initial.State.CameraYawDeg, estimate = 0;
        int turns = 0;
        var pending = Enumerable.Range(0, matrix.Nodes.Length).ToList();
        while (pending.Count != 0)
        {
            var order = coast ? CoastOrder(matrix, pending, start)
                : Order(matrix, pending, row, start, yaw, ct, closedCycle: nodes.Count == 0);
            foreach (int i in order)
            {
                ct.ThrowIfCancellationRequested();
                var node = matrix.Nodes[i];
                pending.Remove(i);
                double leg = matrix.Leg(row, start, yaw, node);
                try
                {
                    if (!double.IsFinite(leg)) throw new NavPlanException("NoPath", node.Stand, $"from={start}");
                    var transfer = matrix.Sprint(start, node.Stand) ? policy with { Mode = TravelMode.Sprint } : policy;
                    legs.Add(compiler.Visit(node, row, transfer, policy, matrix));
                }
                catch (NavPlanException ex) when (ex.Code is "NoPath" or "ArrivalTolerance" or "UnsafeEndpoint" or "UnsafeSweep")
                {
                    ct.ThrowIfCancellationRequested();
                    failed.Add(new(node, ex.Code, ex.Target));
                    if (coast) continue;
                    break; // Keep the compiled prefix. Reorder the suffix from its actual endpoint.
                }
                if (TimeCostSearch.Changed(yaw, node.ViewYawDeg)) turns++;
                estimate += leg + node.StopOverheadSec + node.PenaltySec;
                for (int j = 1; j < node.Path.Length; j++)
                {
                    bool sprint = coast && legs[^1].Sweep[j - 1].TravelPolicy?.Mode == TravelMode.Sprint;
                    estimate += FishingSpot.Distance(node.Path[j - 1], node.Path[j]) * scale / (sprint ? profile.Sprint : profile.Walk);
                }
                nodes.Add(node);
                var covered = ImmutableHashSet.CreateBuilder<CellId>();
                for (var bits = node.Covered; !bits.IsZero; bits &= bits - 1)
                    covered.Add(sites.Targets[(int)BigInteger.TrailingZeroCount(bits)]);
                stops.Add(new(legs[^1].Transfer[^1], node.BodyYawDeg, node.WaterBodyIds.IsEmpty ? null : node.WaterBodyIds[0],
                    covered.ToImmutable(), ViewYawDeg: node.ViewYawDeg));
                start = node.End;
                row = matrix.After(i);
                yaw = node.ViewYawDeg;
            }
        }
        var result = nodes.ToImmutable();
        var plan = compiler.Finish();
        // The route compiler adds its own reversible camera turns for step jumps.
        turns += plan.Segments.Count(s => s.Kind is SegmentKind.Turn or SegmentKind.Restore);
        estimate += plan.Segments.Where(s => s.Kind is SegmentKind.Turn or SegmentKind.Restore).Sum(s => s.ExpectedSeconds);
        var coverage = failed.Count == 0 ? selection.Coverage : selector.Report(sites.Bodies, result, selection.TimedOut,
            failed.Aggregate(BigInteger.Zero, (a, x) => a | x.Spot.Covered));
        if (departure is not null) estimate += FishingSpot.Distance(departure.Goals[0].Cell,
            CoastPatrolSurvey.StartCell(grid, initial.State)) * scale / profile.Walk;
        foreach (var failure in failed)
            System.Diagnostics.Trace.TraceWarning("SpotTour skipped {0} at {1} reason={2}", failure.Spot.Id, failure.Target, failure.Code);
        foreach (var body in coverage.Where(b => b.Ratio < config.BodyCoverageTarget))
            System.Diagnostics.Trace.TraceInformation("SpotTour body={0} coverage={1:P1} reasons={2}", body.BodyId, body.Ratio, string.Join(",", body.Reasons));
        return new(result, plan, failed.ToImmutable(), coverage, estimate, turns, matrix, legs.ToImmutable(),
            policy, departure, stops.ToImmutable()) { Blacklisted = blacklisted };
    }

    internal bool Drifted(TwinState pose, CellId expected) => pose.Layer != expected.Layer ||
        NavMath.Distance(pose.Col - expected.Col, pose.Row - expected.Row) > config.ReplanDriftCells;

    internal RemainingTour ReplanRemaining(TourCostMatrix matrix, IEnumerable<FishingSpot> remaining,
        CellId current, double viewYaw, CancellationToken ct, string? interruptedSweep = null)
    {
        ct.ThrowIfCancellationRequested();
        var byId = Enumerable.Range(0, matrix.Nodes.Length).ToDictionary(i => matrix.Nodes[i].Id);
        var indices = new List<int>();
        foreach (var spot in remaining)
        {
            if (!byId.Remove(spot.Id, out int index)) throw new ArgumentException("Unknown or repeated spot.", nameof(remaining));
            indices.Add(index);
        }
        if (!matrix.IsCoast) indices.Sort();
        var row = matrix.From(current, ct);
        var order = matrix.IsCoast ? CoastOrder(matrix, indices, current, true, interruptedSweep)
            : Order(matrix, indices, row, current, viewYaw, ct);
        var nodes = ImmutableArray.CreateBuilder<FishingSpot>();
        var failed = ImmutableArray.CreateBuilder<UnreachableSpot>();
        foreach (int index in order)
        {
            var spot = matrix.Nodes[index];
            int offset = matrix.IsCoast && nodes.Count == 0 ? ResumeIndex(spot, current) : 0;
            if (double.IsFinite(row[offset == 0 ? spot.Stand : spot.Path[offset]]))
            {
                nodes.Add(spot);
                row = matrix.After(index);
            }
            else failed.Add(new(spot, "NoPath", spot.Stand));
        }
        return new(nodes.ToImmutable(), failed.ToImmutable());
    }

    // Only the initial tour is a ring. Recovery receives an ordered suffix that may cross matrix index zero.
    private int[] CoastOrder(TourCostMatrix matrix, List<int> indices, CellId origin, bool resume = false,
        string? interruptedSweep = null)
    {
        if (indices.Count < 2) return [.. indices];
        if (resume)
        {
            var head = matrix.Nodes[indices[0]];
            var next = matrix.Nodes[indices[1]];
            // Advance only past a missed Point when the corrected pose is already on its outgoing sweep
            // or at the next stand. Never discard an interrupted sweep or rotate passed stops to the tail.
            if (head.Kind == SpotKind.Point && head.Id != interruptedSweep && head.Stand.Layer == origin.Layer &&
                next.Stand.Layer == origin.Layer && FishingSpot.Distance(origin, head.Stand) > config.ReplanDriftCells &&
                (next.Stand == head.Stand && ResumeIndex(next, origin) > 0 ||
                 FishingSpot.Distance(origin, next.Stand) <= config.PointArriveToleranceCells))
                return [.. indices.Skip(1)];
            return [.. indices];
        }
        int first = indices.MinBy(i => FishingSpot.Distance(origin, matrix.Nodes[i].Stand));
        int pivot = indices.IndexOf(first);
        return [.. indices.Skip(pivot), .. indices.Take(pivot)];
    }

    // Project onto the polyline and resume at the forward end of the nearest segment.
    internal int ResumeIndex(FishingSpot spot, CellId current)
    {
        if (spot.Kind != SpotKind.Sweep || current.Layer != spot.Stand.Layer) return 0;
        double best = double.PositiveInfinity;
        int offset = 0;
        for (int i = 1; i < spot.Path.Length; i++)
        {
            var a = spot.Path[i - 1];
            var b = spot.Path[i];
            double dx = b.Col - a.Col, dy = b.Row - a.Row;
            double x = current.Col - a.Col, y = current.Row - a.Row;
            double length2 = dx * dx + dy * dy;
            if (length2 == 0) continue;
            double t = Math.Clamp((x * dx + y * dy) / length2, 0, 1);
            double distance = NavMath.Distance(x - t * dx, y - t * dy);
            if (distance >= best) continue;
            best = distance;
            offset = t == 0 ? i - 1 : i;
        }
        return offset > 0 && best <= config.CoastResumeRadiusCells &&
            best + config.PointArriveToleranceCells < FishingSpot.Distance(current, spot.Stand)
            ? offset : 0;
    }

    private sealed record Cluster(int Layer, double View, double X, double Y, List<int> Members);

    private int[] Order(TourCostMatrix matrix, List<int> indices, FishingTravelGraph.Row row,
        CellId start, double yaw, CancellationToken ct, bool closedCycle = false)
    {
        ct.ThrowIfCancellationRequested();
        if (indices.Count < 2) return [.. indices];
        var nodes = matrix.Nodes;
        var first = new double[nodes.Length];
        foreach (int i in indices) first[i] = matrix.Leg(row, start, yaw, nodes[i]);
        double Cost(int a, int b) => a < 0 ? first[b] : matrix[a, b];

        // 1. Cluster-guided seed (groups by Layer & ViewYawDeg, solves exact inter-cluster order via Held-Karp,
        //    and picks the best intra-cluster seed via nearest-neighbor + converged local search).
        var groups = indices.GroupBy(i => (nodes[i].Stand.Layer, nodes[i].ViewYawDeg))
            .Select(g => new Cluster(g.Key.Layer, g.Key.ViewYawDeg, g.Average(i => nodes[i].Stand.Col),
                g.Average(i => nodes[i].Stand.Row), [.. g])).ToArray();
        var origin = new Cluster(start.Layer, yaw, start.Col, start.Row, []);
        double Between(int i, int j)
        {
            var a = i < 0 ? origin : groups[i];
            var b = groups[j];
            return NavMath.Distance(a.X - b.X, a.Y - b.Y) * matrix.Scale / profile.Walk +
                matrix.Transition(a.Layer, a.View, b.Layer, b.View);
        }
        var clusterSeed = new List<int>(indices.Count);
        foreach (int g in ClusterPath(groups.Length, Between, ct))
        {
            int previous = clusterSeed.Count == 0 ? -1 : clusterSeed[^1];
            clusterSeed.AddRange(BuildBestGroupOrder(groups[g].Members, previous, Cost, ct));
        }

        if (!closedCycle)
            return Improve(clusterSeed.ToArray(), -1, Cost, ct, closed: false);

        // 2. For full multi-loop tours, optimize the directed CLOSED CYCLE across all spots using
        //    multi-start seeds (cluster seed, nearest-neighbor from diverse starts, and cheapest insertion)
        //    followed by converged 2-opt + Or-opt (including block reversal), then rotate to enter at the
        //    cheapest reachable spot from the starting pose.
        var seeds = new List<int[]> { Improve(clusterSeed.ToArray(), -1, Cost, ct, closed: true) };
        int n = indices.Count;
        int nnSeeds = Math.Min(n, 12);
        for (int s = 0; s < nnSeeds; s++)
        {
            ct.ThrowIfCancellationRequested();
            int seedIdx = indices[(int)((long)s * n / nnSeeds)];
            var nn = NearestNeighbor(indices, seedIdx, Cost, ct);
            seeds.Add(Improve(nn, -1, Cost, ct, closed: true));
        }
        if (n <= 40)
        {
            var ci = CheapestInsertionCycle(indices, Cost, ct);
            seeds.Add(Improve(ci, -1, Cost, ct, closed: true));
        }

        int[] bestCycle = seeds[0];
        var bestScore = CycleScore(bestCycle, Cost);
        for (int s = 1; s < seeds.Count; s++)
        {
            var score = CycleScore(seeds[s], Cost);
            if (score.BetterThan(bestScore))
            {
                bestScore = score;
                bestCycle = seeds[s];
            }
        }

        // Also optimize the reversed orientation (directed A* stairs/turns can be slightly asymmetric),
        // then pick the (orientation, entry cut) that minimizes Loop-1 total cost
        // CycleCost + first[entry] - cutEdge(prev -> entry) while keeping the optimal closed cycle for subsequent loops.
        var revSeed = (int[])bestCycle.Clone();
        Array.Reverse(revSeed);
        var revCycle = Improve(revSeed, -1, Cost, ct, closed: true);
        var revScore = CycleScore(revCycle, Cost);

        int[] chosenCycle = bestCycle;
        int bestEntry = 0;
        CostDelta bestLoop1 = new(int.MaxValue, double.PositiveInfinity);
        var orientations = revScore.Gaps <= bestScore.Gaps && revScore.Seconds <= bestScore.Seconds + 5.0
            ? new[] { (bestCycle, bestScore), (revCycle, revScore) }
            : new[] { (bestCycle, bestScore) };

        foreach (var (cycle, cycleScore) in orientations)
        {
            for (int k = 0; k < cycle.Length; k++)
            {
                int prev = cycle[(k - 1 + cycle.Length) % cycle.Length];
                var loop1 = cycleScore + EntryScore(cycle[k], first) - DirectedEdge(prev, cycle[k], Cost);
                if (loop1.BetterThan(bestLoop1))
                {
                    bestLoop1 = loop1;
                    chosenCycle = cycle;
                    bestEntry = k;
                }
            }
        }

        if (bestEntry == 0) return chosenCycle;
        var rotated = new int[chosenCycle.Length];
        Array.Copy(chosenCycle, bestEntry, rotated, 0, chosenCycle.Length - bestEntry);
        Array.Copy(chosenCycle, 0, rotated, chosenCycle.Length - bestEntry, bestEntry);
        return rotated;
    }

    private static CostDelta DirectedEdge(int a, int b, Func<int, int, double> cost)
    {
        double s = cost(a, b);
        return double.IsFinite(s) ? new(0, s) : new(1, 0);
    }

    private static CostDelta EntryScore(int node, double[] first)
    {
        double s = first[node];
        return double.IsFinite(s) ? new(0, s) : new(1, 0);
    }

    private static CostDelta CycleScore(int[] order, Func<int, int, double> cost)
    {
        CostDelta total = default;
        for (int i = 0; i < order.Length; i++)
        {
            double s = cost(order[i], order[(i + 1) % order.Length]);
            total += double.IsFinite(s) ? new(0, s) : new(1, 0);
        }
        return total;
    }

    private int[] BuildBestGroupOrder(List<int> members, int previous, Func<int, int, double> cost, CancellationToken ct)
    {
        if (members.Count < 2) return [.. members];
        int[] best = Improve(NearestNeighborFromPrevious(members, previous, cost, ct), previous, cost, ct, closed: false);
        var bestScore = OpenScore(best, previous, cost);
        int tries = Math.Min(members.Count, 8);
        for (int t = 0; t < tries; t++)
        {
            ct.ThrowIfCancellationRequested();
            int firstNode = members[(int)((long)t * members.Count / tries)];
            var candidate = Improve(NearestNeighbor(members, firstNode, cost, ct), previous, cost, ct, closed: false);
            var score = OpenScore(candidate, previous, cost);
            if (score.BetterThan(bestScore))
            {
                bestScore = score;
                best = candidate;
            }
        }
        return best;
    }

    private static CostDelta OpenScore(int[] order, int previous, Func<int, int, double> cost)
    {
        CostDelta total = default;
        for (int i = 0; i < order.Length; i++)
        {
            double s = cost(i == 0 ? previous : order[i - 1], order[i]);
            total += double.IsFinite(s) ? new(0, s) : new(1, 0);
        }
        return total;
    }

    private static int[] NearestNeighborFromPrevious(List<int> members, int previous, Func<int, int, double> cost, CancellationToken ct)
    {
        var pending = new List<int>(members);
        var local = new List<int>(members.Count);
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            int from = local.Count == 0 ? previous : local[^1];
            int next = pending.MinBy(i => cost(from, i));
            local.Add(next);
            pending.Remove(next);
        }
        return local.ToArray();
    }

    private static int[] NearestNeighbor(List<int> members, int firstNode, Func<int, int, double> cost, CancellationToken ct)
    {
        var pending = new List<int>(members);
        var local = new List<int>(members.Count) { firstNode };
        pending.Remove(firstNode);
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            int from = local[^1];
            int next = pending.MinBy(i => cost(from, i));
            local.Add(next);
            pending.Remove(next);
        }
        return local.ToArray();
    }

    private static int[] CheapestInsertionCycle(List<int> indices, Func<int, int, double> cost, CancellationToken ct)
    {
        if (indices.Count <= 2) return [.. indices];
        // Start with the farthest finite pair so the initial subtour spans the island hull.
        int a = indices[0], b = indices[1];
        double farthest = -1;
        for (int i = 0; i < indices.Count; i++)
        for (int j = i + 1; j < indices.Count; j++)
        {
            double c1 = cost(indices[i], indices[j]), c2 = cost(indices[j], indices[i]);
            if (!double.IsFinite(c1) || !double.IsFinite(c2)) continue;
            double d = c1 + c2;
            if (d > farthest) (farthest, a, b) = (d, indices[i], indices[j]);
        }
        var tour = new List<int>(indices.Count) { a, b };
        var remaining = new List<int>(indices);
        remaining.Remove(a);
        remaining.Remove(b);
        while (remaining.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            int bestNode = remaining[0], bestPos = 0;
            CostDelta bestDelta = new(int.MaxValue, double.PositiveInfinity);
            foreach (int node in remaining)
            {
                for (int pos = 0; pos < tour.Count; pos++)
                {
                    int u = tour[pos], v = tour[(pos + 1) % tour.Count];
                    CostDelta delta = EdgeDelta(cost, u, node) + EdgeDelta(cost, node, v) - EdgeDelta(cost, u, v);
                    if (delta.BetterThan(bestDelta))
                        (bestDelta, bestNode, bestPos) = (delta, node, pos + 1);
                }
            }
            tour.Insert(bestPos, bestNode);
            remaining.Remove(bestNode);
        }
        return tour.ToArray();

        static CostDelta EdgeDelta(Func<int, int, double> cost, int u, int v)
        {
            double s = cost(u, v);
            return double.IsFinite(s) ? new(0, s) : new(1, 0);
        }
    }

    private int[] ClusterPath(int count, Func<int, int, double> cost, CancellationToken ct)
    {
        // Held-Karp for the open tour. Bound exponential storage on highly fragmented maps.
        if (count > config.ExactClusterLimit || count >= 8 * sizeof(int) - 1)
        {
            var rest = Enumerable.Range(0, count).ToList();
            var path = new List<int>();
            while (rest.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                int next = rest.MinBy(j => cost(path.Count == 0 ? -1 : path[^1], j));
                path.Add(next);
                rest.Remove(next);
            }
            return Improve(path.ToArray(), -1, cost, ct);
        }
        int full = (1 << count) - 1;
        var dp = new double[full + 1, count];
        var parent = new int[full + 1, count];
        for (int mask = 1; mask <= full; mask++)
        {
            ct.ThrowIfCancellationRequested();
            for (int end = 0; end < count; end++)
            {
                if ((mask & (1 << end)) == 0) continue;
                int prior = mask ^ (1 << end);
                dp[mask, end] = prior == 0 ? cost(-1, end) : double.PositiveInfinity;
                for (int j = 0; j < count; j++)
                {
                    if ((prior & (1 << j)) == 0) continue;
                    double value = dp[prior, j] + cost(j, end);
                    if (value >= dp[mask, end]) continue;
                    dp[mask, end] = value;
                    parent[mask, end] = j;
                }
            }
        }
        var result = new int[count];
        int last = Enumerable.Range(0, count).MinBy(i => dp[full, i]);
        for (int k = count - 1; k >= 0; k--)
        {
            result[k] = last;
            last = parent[full, last];
            full ^= 1 << result[k];
        }
        return result;
    }

    // Keep an explicit count of broken arcs: subtracting two infinities would otherwise give NaN.
    private readonly record struct CostDelta(int Gaps, double Seconds)
    {
        public static CostDelta operator +(CostDelta a, CostDelta b) => new(a.Gaps + b.Gaps, a.Seconds + b.Seconds);
        public static CostDelta operator -(CostDelta a, CostDelta b) => new(a.Gaps - b.Gaps, a.Seconds - b.Seconds);
        internal bool BetterThan(CostDelta other) => Gaps < other.Gaps || Gaps == other.Gaps && Seconds < other.Seconds;
    }

    private int[] Improve(int[] order, int previous, Func<int, int, double> cost, CancellationToken ct, bool closed = false)
    {
        int n = order.Length;
        if (n < 2) return order;
        CostDelta Edge(int a, int b)
        {
            if (b < 0) return default; // Open tour, no return edge.
            double seconds = cost(a, b);
            return double.IsFinite(seconds) ? new(0, seconds) : new(1, 0);
        }

        int maxPasses = Math.Max(config.TourImprovementPasses * 6, n * 4);
        var reversal = new CostDelta[n];
        for (int pass = 0; pass < maxPasses; pass++)
        {
            // Prefix sums include the asymmetric cost of reversing all internal arcs in a 2-opt move.
            reversal[0] = default;
            for (int k = 1; k < n; k++)
                reversal[k] = reversal[k - 1] + Edge(order[k], order[k - 1]) - Edge(order[k - 1], order[k]);
            CostDelta best = new(0, -1e-9);
            int left = -1, right = -1, split = -1;
            bool reverseRight = false;
            for (int i = 0; i < n - 1; i++)
            {
                ct.ThrowIfCancellationRequested();
                int before = i == 0 ? (closed ? order[n - 1] : previous) : order[i - 1];
                for (int j = i + 1; j < n; j++)
                {
                    if (closed && i == 0 && j == n - 1) continue; // Reversing the entire cycle is degenerate.
                    int after = j + 1 == n ? (closed ? order[0] : -1) : order[j + 1];
                    var removed = Edge(before, order[i]) + Edge(order[j], after);
                    var reverse = Edge(before, order[j]) + Edge(order[i], after) - removed + (reversal[j] - reversal[i]);
                    if (reverse.BetterThan(best)) (best, left, right, split, reverseRight) = (reverse, i, j, -1, false);
                    // Or-opt swaps adjacent blocks, relocating chains of 1..4 nodes in either direction (forward or reversed).
                    for (int len = 1; len <= 4 && len <= j - i; len++)
                    {
                        Rotate(i + len);
                        if (j + 1 - len != i + len) Rotate(j + 1 - len);
                    }

                    void Rotate(int mid)
                    {
                        var removedMid = removed + Edge(order[mid - 1], order[mid]);
                        // Move [mid..j] before [i..mid-1] preserving direction.
                        var delta = Edge(before, order[mid]) + Edge(order[j], order[i]) + Edge(order[mid - 1], after) - removedMid;
                        if (delta.BetterThan(best)) (best, left, right, split, reverseRight) = (delta, i, j, mid, false);
                        // Move [mid..j] reversed before [i..mid-1] (untangles diagonal Z-jumps into clean S-curves).
                        if (j > mid)
                        {
                            var revDelta = Edge(before, order[j]) + Edge(order[mid], order[i]) + Edge(order[mid - 1], after)
                                - removedMid + (reversal[j] - reversal[mid]);
                            if (revDelta.BetterThan(best)) (best, left, right, split, reverseRight) = (revDelta, i, j, mid, true);
                        }
                    }
                }
            }
            if (left < 0) break;
            if (split >= 0)
            {
                Array.Reverse(order, left, split - left);
                if (!reverseRight) Array.Reverse(order, split, right - split + 1);
            }
            Array.Reverse(order, left, right - left + 1);
        }
        return order;
    }
}
