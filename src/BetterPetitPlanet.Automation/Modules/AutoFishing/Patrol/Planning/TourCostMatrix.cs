using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Automation.Navigation.Planning;
using BetterPetitPlanet.Automation.Navigation.Twin;
using BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol.Sites;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol.Planning;

// A graph belongs to exactly one map revision, obstacle snapshot and routing policy.
// Cache the validated, directed moves once instead of rechecking every swept cell for every row.
internal sealed class FishingTravelGraph
{
    private readonly Dictionary<CellId, int> _index;
    private readonly (int To, double Seconds)[][] _adjacency;
    private readonly CellId[] _cells;
    private readonly bool[] _canStop;

    internal FishingTravelGraph(INavGridProvider grid, ObstacleView obstacles, RoutePolicy policy,
        MotionProfile profile, CancellationToken ct)
    {
        var search = new TimeCostSearch(grid, obstacles, policy, new(profile, grid.Metadata.Spec.MetersPerCell));
        var cells = grid.Cells.Where(c => GridEdgeBuilder.Walkable(c) && !c.Narrow &&
            !obstacles.Blocked.Contains(c.Id) && !policy.Forbidden.Contains(c.Id)).ToArray();
        _cells = cells.Select(c => c.Id).ToArray();
        _canStop = cells.Select(c => !c.StairOnly && !c.NoLanding).ToArray();
        _index = new(_cells.Length);
        for (int i = 0; i < _cells.Length; i++) _index.Add(_cells[i], i);
        _adjacency = new (int, double)[_cells.Length][];
        var edges = new List<(int, double)>();
        for (int i = 0; i < _cells.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            edges.Clear();
            foreach (var (cell, seconds) in LakeStandGenerator.Moves(grid, search, profile, _cells[i]))
                if (_index.TryGetValue(cell.Id, out int j))
                    edges.Add((j, seconds + cell.RiskSeconds + obstacles.RiskSeconds.GetValueOrDefault(cell.Id)
                        + policy.ExtraSeconds.GetValueOrDefault(cell.Id)));
            _adjacency[i] = edges.ToArray();
        }
    }

    internal sealed class Row(FishingTravelGraph graph, double[] distance, int[] previous)
    {
        internal double this[CellId cell] => graph._index.TryGetValue(cell, out int i) ? distance[i] : double.PositiveInfinity;
        internal HashSet<CellId> Reachable() => graph._cells.Where((_, i) => double.IsFinite(distance[i])).ToHashSet();

        // Bound the oriented route search on long transfers using safe stops along the Dijkstra path.
        internal IEnumerable<CellId> Via(CellId goal, int stride)
        {
            if (!graph._index.TryGetValue(goal, out int i)) yield break;
            var route = new Stack<int>();
            for (int p = previous[i]; p >= 0 && previous[p] >= 0; p = previous[p]) route.Push(p);
            int since = 0;
            while (route.TryPop(out int p))
                if (++since >= stride && graph._canStop[p])
                {
                    yield return graph._cells[p];
                    since = 0;
                }
        }
    }

    internal Row Travel(CellId from, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var distance = new double[_cells.Length];
        var previous = new int[_cells.Length];
        Array.Fill(distance, double.PositiveInfinity);
        Array.Fill(previous, -1);
        var queue = new PriorityQueue<int, double>();
        if (_index.TryGetValue(from, out int origin))
        {
            distance[origin] = 0;
            queue.Enqueue(origin, 0);
        }
        while (queue.TryDequeue(out int i, out double seconds))
        {
            ct.ThrowIfCancellationRequested();
            if (seconds > distance[i]) continue;
            foreach (var (j, duration) in _adjacency[i])
            {
                double cost = seconds + duration;
                if (cost >= distance[j]) continue;
                distance[j] = cost;
                previous[j] = i;
                queue.Enqueue(j, cost);
            }
        }
        return new(this, distance, previous);
    }
}

internal sealed class TourCostMatrix
{
    private readonly FishingTourConfig _config;
    private readonly MotionProfile _profile;
    private readonly ViewCostTable _views;
    private readonly FishingTravelGraph _graph;
    private readonly Dictionary<CellId, FishingTravelGraph.Row> _rows = [];
    private readonly double[,] _cost;
    internal ImmutableArray<FishingSpot> Nodes { get; }
    internal bool IsCoast { get; }
    internal double Scale { get; }
    internal double this[int from, int to] => _cost[from, to];
    internal string? Reason(int from, int to) => double.IsInfinity(this[from, to]) ? "NoPath" : null;

    internal TourCostMatrix(FishingTravelGraph graph, ImmutableArray<FishingSpot> nodes, FishingTourConfig config,
        MotionProfile profile, double scale, CancellationToken ct, bool isCoast = false)
    {
        _graph = graph;
        Nodes = nodes;
        IsCoast = isCoast;
        _config = config;
        _profile = profile;
        _views = new(config, profile);
        Scale = scale;
        _cost = new double[nodes.Length, nodes.Length];
        for (int i = 0; i < nodes.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var a = nodes[i];
            if (!_rows.TryGetValue(a.End, out var row)) _rows[a.End] = row = graph.Travel(a.End, ct);
            for (int j = 0; j < nodes.Length; j++)
                _cost[i, j] = Leg(row, a.End, a.ViewYawDeg, nodes[j]);
        }
    }

    internal FishingTravelGraph.Row From(CellId start, CancellationToken ct) => _graph.Travel(start, ct);
    internal FishingTravelGraph.Row After(int index) => _rows[Nodes[index].End];

    internal bool Sprint(CellId start, CellId to) => start.Layer == to.Layer && _profile.Sprint > _profile.Walk &&
        (IsCoast ? FishingSpot.Distance(start, to) >= _config.SprintMinDistanceCells
            : FishingSpot.Distance(start, to) > _config.SprintMinDistanceCells);

    internal RoutePolicy SweepPolicy(RoutePolicy policy, CellId start, CellId to)
    {
        if (!IsCoast || start.Layer != to.Layer || _profile.Sprint <= _profile.Walk) return policy;
        int dx = Math.Abs(to.Col - start.Col), dy = Math.Abs(to.Row - start.Row);
        bool straight = dx == 0 || dy == 0 || dx == dy;
        return Sprint(start, to) || straight && FishingSpot.Distance(start, to) >= _config.CoastRouting.StraightSprintCells
            ? policy with { Mode = TravelMode.Sprint } : policy;
    }

    internal double Leg(FishingTravelGraph.Row row, CellId start, double view, FishingSpot next)
    {
        double travel = row[next.Stand];
        if (!double.IsFinite(travel)) return double.PositiveInfinity;
        double sprintBonus = Sprint(start, next.Stand) ? FishingSpot.Distance(start, next.Stand) * Scale *
            (1 / _profile.Sprint - 1 / _profile.Walk) : 0;
        return travel + Transition(start.Layer, view, next.Stand.Layer, next.ViewYawDeg) + sprintBonus;
    }

    internal double Transition(int layer, double yaw, int nextLayer, double nextYaw) =>
        _views.Turn(yaw, nextYaw) + (layer == nextLayer ? 0 : _config.LayerChangeSec);
}
