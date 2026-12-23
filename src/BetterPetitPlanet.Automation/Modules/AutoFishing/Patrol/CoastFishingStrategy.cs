using System.Collections.Immutable;
using System.Diagnostics;
using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Automation.Navigation.Planning;
using BetterPetitPlanet.Core.Config;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol;

/// <summary>
/// Coastal fishing patrol strategy: fine 8-cell / 1.2-cell-chord contour hugging with pier apron
/// avoidance, cardinal sea-view smoothing, visual coast waterline measurement, and water-lip alignment.
/// </summary>
public sealed class CoastFishingStrategy(CoastMode mode = CoastMode.Fine, bool? clockwise = true) : IFishingPatrolStrategy
{
    public FishingPatrolMode Mode => FishingPatrolMode.CoastPatrol;
    public bool IsInland => false;

    public FishingPatrolPlan Plan(INavGridProvider grid, ObstacleView obstacles, CellId start, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var departure = DockDeparture.Find(grid, obstacles, start, ct);
        var coast = new CoastContour(grid, ct);
        bool fine = mode == CoastMode.Fine;

        var dockApron = ImmutableHashSet.CreateBuilder<CellId>();
        foreach (var d in departure.Forbidden)
        {
            dockApron.Add(d);
            if (!fine) continue;
            for (int dx = -4; dx <= 4; dx++)
            for (int dy = -4; dy <= 4; dy++)
            {
                var n = new CellId(d.Col + dx, d.Row + dy, d.Layer);
                if (grid.TryGet(n, out _)) dockApron.Add(n);
            }
        }
        var traceForbidden = dockApron.ToImmutable();
        var points = coast.Trace(grid, obstacles, clockwise ?? true, ct, hugWaterline: fine, forbidden: traceForbidden);

        var waterlineDist = new Dictionary<CellId, int>();
        if (fine && points.Count > 0)
        {
            var bfs = new Queue<(CellId Id, int Dist)>();
            foreach (var p in points)
                if (waterlineDist.TryAdd(p.Cell, 0)) bfs.Enqueue((p.Cell, 0));
            while (bfs.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var (cur, dist) = bfs.Dequeue();
                if (dist >= 2) continue;
                for (int dx = -1; dx <= 1; dx++)
                for (int dy = -1; dy <= 1; dy++)
                {
                    if (dx == 0 && dy == 0) continue;
                    var n = new CellId(cur.Col + dx, cur.Row + dy, cur.Layer);
                    if (grid.TryGet(n, out var nc) && CoastContour.Dry(nc) && (nc.Tags & CoastContour.Band) != 0 && waterlineDist.TryAdd(n, dist + 1))
                        bfs.Enqueue((n, dist + 1));
                }
            }
        }

        var inland = ImmutableDictionary.CreateBuilder<CellId, double>();
        foreach (var cell in grid.Cells)
        {
            ct.ThrowIfCancellationRequested();
            if (!CoastContour.Dry(cell)) continue;
            if (fine)
            {
                if (!waterlineDist.TryGetValue(cell.Id, out int d)) inland[cell.Id] = 2.80;
                else if (d == 2) inland[cell.Id] = 1.20;
                else if (d == 1) inland[cell.Id] = 0.35;
            }
            else if ((cell.Tags & CoastContour.Band) == 0)
            {
                inland[cell.Id] = 0.15;
            }
        }
        if (fine)
        {
            foreach (var n in traceForbidden)
                if (!departure.Forbidden.Contains(n)) inland[n] = 5.0;
        }

        var policy = new RoutePolicy(fine, TravelMode.Walk, departure.Forbidden, inland.ToImmutable())
        {
            TurnPenaltySeconds = 0.25,
            PreserveDriftUntilFix = true,
            AllowMapFixInView = true
        };
        var graph = new WalkGraph(grid, obstacles, policy, ct);
        var reachable = graph.ReachableFromStart(departure.Exit);
        int totalPoints = points.Count;
        points.RemoveAll(p => !reachable.Contains(p.Cell));
        if (points.Count == 0)
            return new FishingPatrolPlan(Mode, [], policy, departure.Path, 0, 0);

        var first = points.MinBy(p => coast.Length(departure.Exit, p.Cell));
        int begin = points.IndexOf(first);
        var stops = ImmutableArray.CreateBuilder<PatrolStop>();
        double arc = 0;
        var covered = ImmutableHashSet.CreateBuilder<CellId>();
        covered.Add(first.Cell);
        Stop(first);

        double spacing = (fine ? 8 : 5) * grid.Metadata.Spec.MetersPerCell;
        // The trace is cyclic even when the accessible beach ends at a cliff. In
        // automatic mode, start down the connected shore before crossing that gap.
        int direction = 1;
        if (clockwise is null && points.Count > 2 && coast.Length(first.Cell, At(1).Cell) > spacing &&
            coast.Length(first.Cell, At(-1).Cell) <= spacing)
            direction = -1;
        double along = 0;
        var previous = first;
        int prevIdx = 0;
        for (int i = 1; i <= points.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var point = At(i);
            along += coast.Length(At(i - 1).Cell, point.Cell);
            if (i < points.Count) covered.Add(point.Cell);
            bool curvedAway = fine && i < points.Count && i - prevIdx >= 2 && MaxChordDeviation(prevIdx, i) >= 1.2;
            if (i < points.Count && along < spacing && !Corner(i) && !curvedAway) continue;

            var path = graph.Connect(previous.Cell, point.Cell);
            for (int j = 0; j < path.Count; j++)
            {
                var edge = path[j];
                arc += edge.LengthM;
                if (fine || j == path.Count - 1) continue;
                var next = path[j + 1];
                if (edge.BearingDeg != next.BearingDeg || arc - stops[^1].ArcLengthM >= spacing)
                    Stop(coast.NearestWater(edge.To));
            }
            Stop(point);
            previous = point;
            prevIdx = i;
            along = 0;
        }

        var smoothed = SmoothCardinalCoastViews(stops.ToImmutable());
        if (smoothed.Length > 1 && smoothed[0].Goal.Cell == smoothed[^1].Goal.Cell)
            smoothed = smoothed.RemoveAt(smoothed.Length - 1);

        double coverage = totalPoints > 0 ? points.Count / (double)totalPoints : 0;
        return new FishingPatrolPlan(Mode, smoothed, policy, departure.Path, coverage, arc);

        CoastContour.Point At(int i) => points[(begin + direction * i + points.Count) % points.Count];

        double MaxChordDeviation(int startI, int endI)
        {
            var a = At(startI).Cell;
            var b = At(endI).Cell;
            double dx = b.Col - a.Col, dy = b.Row - a.Row;
            double len = NavMath.Distance(dx, dy);
            if (len < 1e-6) return 0;
            double maxDev = 0;
            for (int k = startI + 1; k < endI; k++)
            {
                var p = At(k).Cell;
                double dev = Math.Abs((p.Col - a.Col) * dy - (p.Row - a.Row) * dx) / len;
                if (dev > maxDev) maxDev = dev;
            }
            return maxDev;
        }

        bool Corner(int i)
        {
            var a = At(i - 1).Cell;
            var b = At(i).Cell;
            var c = At(i + 1).Cell;
            return (b.Col - a.Col) * (c.Col - b.Col) + (b.Row - a.Row) * (c.Row - b.Row) <= 0;
        }

        void Stop(CoastContour.Point point)
        {
            double view = NavMath.Wrap180(90 * Math.Round(point.WaterYawDeg / 90));
            if (view == -180) view = 180;
            stops.Add(new(new NavGoal(point.Cell, 1.15, false, null), point.WaterYawDeg,
                point.WaterBodyId, covered.ToImmutable(), arc, view));
            covered.Clear();
        }
    }

    public Func<double, double, bool>? CreateTargetFilter(INavGridProvider grid, PatrolStop stop, TwinState pose) => null;

    /// <summary>
    /// Measures how far down the 3D frame (normY in [0..0.56]) ocean water reaches across x in [0.22..0.78].
    /// Flush shoreline reaches normY >= 0.36; inland drift retreats to normY &lt;= 0.24.
    /// </summary>
    public static (double WaterEdgeNormY, double TopOceanRatio) MeasureCoastWaterline(Mat frame)
    {
        if (frame is null || frame.Empty() || frame.Width < 200 || frame.Height < 200 || frame.Channels() is not (3 or 4))
            return (0, 0);
        using var small = new Mat();
        Cv2.Resize(frame, small, new Size(200, 200), interpolation: InterpolationFlags.Area);
        using var bgr = new Mat();
        if (small.Channels() == 4) Cv2.CvtColor(small, bgr, ColorConversionCodes.BGRA2BGR);
        var bgrMat = bgr.Empty() ? small : bgr;
        using var hsv = new Mat();
        Cv2.CvtColor(bgrMat, hsv, ColorConversionCodes.BGR2HSV);
        var bgrIdx = bgrMat.GetGenericIndexer<Vec3b>();
        var hsvIdx = hsv.GetGenericIndexer<Vec3b>();

        const int x0 = 44, x1 = 156;
        const int bandW = x1 - x0;
        double topSum = 0;
        int topBands = 0;
        double edgeY = 0;
        for (int y0 = 12; y0 < 112; y0 += 4)
        {
            int oceanPx = 0;
            for (int y = y0; y < y0 + 4; y++)
            for (int x = x0; x < x1; x++)
            {
                var p = bgrIdx[y, x];
                var q = hsvIdx[y, x];
                int b = p.Item0, g = p.Item1, r = p.Item2;
                int h = q.Item0, s = q.Item1, v = q.Item2;
                bool deep = h is >= 95 and <= 126 && s >= 85 && v is >= 35 and <= 215 &&
                            (b - g) >= 8 && (b - r) >= 28;
                bool turq = h is >= 88 and <= 102 && s >= 135 && v >= 165 &&
                            (b - r) >= 75 && (g - r) >= 65;
                if (deep || turq) oceanPx++;
            }
            double ratio = oceanPx / (double)(4 * bandW);
            if (y0 <= 36)
            {
                topSum += ratio;
                topBands++;
            }
            if (ratio >= 0.35)
                edgeY = (y0 + 4) / 200.0;
        }
        return (edgeY, topBands > 0 ? topSum / topBands : 0);
    }

    public static async Task<int> TryAlignCoastWaterlineAsync(
        INavigationSession session,
        PatrolStop stop,
        Func<CancellationToken, ValueTask<Mat?>> captureFrameAsync,
        Func<int, CancellationToken, Task> lipBumpForwardAsync,
        CancellationToken ct)
    {
        var pose = session.Twin.Current;
        if (!pose.PositionValid || !pose.BodyKnown || !pose.NorthTrusted || !pose.PitchLocked) return 0;
        var state = pose.State;
        if (Math.Abs(NavMath.Wrap180(stop.WaterYawDeg - state.CameraYawDeg)) > 55) return 0;

        using var firstShot = await captureFrameAsync(ct).ConfigureAwait(false);
        if (firstShot is null || firstShot.Empty()) return 0;
        var (edgeY, topOcean) = MeasureCoastWaterline(firstShot);
        if (edgeY >= 0.36 || (topOcean < 0.06 && edgeY < 0.04)) return 0;

        var (ux, uy) = NavMath.Unit(state.CameraYawDeg);
        var spec = session.Grid.Metadata.Spec;
        double aheadCol = state.Col + ux, aheadRow = state.Row + uy;
        if (aheadCol >= 0 && aheadCol < spec.Width && aheadRow >= 0 && aheadRow < spec.Height)
        {
            var ahead = NavMath.Round(new(aheadCol, aheadRow), state.Layer, spec);
            if (session.Grid.TryGet(ahead, out var aheadCell) && (aheadCell.Tags & (Region.Dock | Region.Cliff)) != 0)
                return 0;
        }

        await session.AlignHeadingAsync(state.CameraYawDeg, ct).ConfigureAwait(false);

        double startEdge = edgeY, prevEdge = edgeY;
        int stagnant = 0, stepsTaken = 0;
        for (int step = 0; step < 5; step++)
        {
            ct.ThrowIfCancellationRequested();
            // Lip bump closes inland drift without pushing the digital twin into water.
            await lipBumpForwardAsync(240, ct).ConfigureAwait(false);
            stepsTaken++;
            using var check = await captureFrameAsync(ct).ConfigureAwait(false);
            if (check is null || check.Empty()) break;
            var (curEdge, curTop) = MeasureCoastWaterline(check);
            if (curEdge >= 0.36) { edgeY = curEdge; break; }
            if (curEdge <= prevEdge + 0.02 && curTop <= topOcean + 0.05)
            {
                if (++stagnant >= 2) { edgeY = curEdge; break; }
            }
            else stagnant = 0;
            prevEdge = curEdge;
            topOcean = Math.Max(topOcean, curTop);
            edgeY = curEdge;
        }
        Trace.TraceInformation("CoastWaterlineAlign Stop={0} Steps={1} EdgeY={2:F2}->{3:F2}",
            stop.Goal.Cell, stepsTaken, startEdge, edgeY);
        return stepsTaken;
    }

    public static ImmutableArray<PatrolStop> SmoothCardinalCoastViews(ImmutableArray<PatrolStop> stops)
    {
        int n = stops.Length;
        if (n < 9) return stops;
        var yaws = new double[n];
        for (int i = 0; i < n; i++)
        {
            double cur = stops[i].ViewYawDeg ?? 0;
            var counts = new Dictionary<double, int>();
            for (int d = -4; d <= 4; d++)
            {
                double y = stops[(i + d + n) % n].ViewYawDeg ?? 0;
                counts[y] = counts.TryGetValue(y, out int c) ? c + 1 : 1;
            }
            double best = cur;
            int bestCount = counts.TryGetValue(cur, out int cc) ? cc : 0;
            foreach (var kv in counts)
                if (kv.Value > bestCount) { best = kv.Key; bestCount = kv.Value; }
            yaws[i] = best;
        }

        for (int iter = 0; iter < n; iter++)
        {
            var runs = new List<(int Start, int Length, double Yaw)>();
            int idx = 0;
            while (idx < n)
            {
                int start = idx;
                double y = yaws[idx];
                while (idx < n && yaws[idx] == y) idx++;
                runs.Add((start, idx - start, y));
            }
            if (runs.Count <= 1) break;
            if (runs.Count > 1 && runs[0].Yaw == runs[^1].Yaw)
            {
                runs[0] = (runs[^1].Start, runs[^1].Length + runs[0].Length, runs[0].Yaw);
                runs.RemoveAt(runs.Count - 1);
            }
            int shortestIdx = -1, shortestLen = int.MaxValue;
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

    private sealed class WalkGraph(INavGridProvider grid, ObstacleView obstacles, RoutePolicy policy, CancellationToken ct)
    {
        private bool Blocked(CellId id) => policy.Forbidden.Contains(id) || obstacles.Blocked.Contains(id);

        private IEnumerable<NavEdge> Edges(CellId id, bool allowAllWalkable = false)
        {
            foreach (var edge in grid.EdgesFrom(id))
            {
                if (!policy.AllowDiagonal && id.Col != edge.To.Col && id.Row != edge.To.Row) continue;
                if (Blocked(edge.To) || edge.Swept.Any(Blocked)) continue;
                if (!grid.TryGet(edge.To, out var cell)) continue;
                if (allowAllWalkable ? GridEdgeBuilder.Walkable(cell) : CoastContour.Dry(cell))
                    yield return edge;
            }
        }

        internal HashSet<CellId> ReachableFromStart(CellId start)
        {
            var seen = new HashSet<CellId>();
            if (Blocked(start) || !grid.TryGet(start, out _)) return seen;
            var queue = new Queue<CellId>();
            queue.Enqueue(start);
            seen.Add(start);
            while (queue.TryDequeue(out var cell))
            {
                ct.ThrowIfCancellationRequested();
                foreach (var edge in Edges(cell, allowAllWalkable: true))
                    if (seen.Add(edge.To)) queue.Enqueue(edge.To);
            }
            return seen;
        }

        internal List<NavEdge> Connect(CellId from, CellId to) =>
            TryConnect(from, to, allowAllWalkable: false)
            ?? TryConnect(from, to, allowAllWalkable: true)
            ?? throw new NavPlanException("CoastDisconnected", to, "No return path between coast samples");

        private List<NavEdge>? TryConnect(CellId from, CellId to, bool allowAllWalkable)
        {
            var parent = new Dictionary<CellId, NavEdge>();
            var cost = new Dictionary<CellId, double> { [from] = 0 };
            var queue = new PriorityQueue<CellId, double>();
            queue.Enqueue(from, 0);
            while (queue.TryDequeue(out var cell, out _))
            {
                ct.ThrowIfCancellationRequested();
                if (cell == to)
                {
                    var path = new List<NavEdge>();
                    while (cell != from)
                    {
                        path.Add(parent[cell]);
                        cell = path[^1].From;
                    }
                    path.Reverse();
                    return path;
                }
                foreach (var edge in Edges(cell, allowAllWalkable))
                {
                    var next = edge.To;
                    double distance = cost[cell] + edge.LengthM + policy.ExtraSeconds.GetValueOrDefault(next);
                    if (parent.TryGetValue(cell, out var last) && last.BearingDeg != edge.BearingDeg)
                        distance += 0.05;
                    if (cost.TryGetValue(next, out var known) && known <= distance) continue;
                    cost[next] = distance;
                    parent[next] = edge;
                    double estimate = NavMath.Distance(to.Col - next.Col, to.Row - next.Row);
                    queue.Enqueue(next, distance + estimate * grid.Metadata.Spec.MetersPerCell);
                }
            }
            return null;
        }
    }
}
