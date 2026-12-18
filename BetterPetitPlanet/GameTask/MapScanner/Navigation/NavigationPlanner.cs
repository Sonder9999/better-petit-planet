using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace BetterPetitPlanet.GameTask.MapScanner.Navigation;

public enum NavigationPathStatus { Success, StartBlocked, GoalBlocked, NoPath }
public sealed record NavigationPathResult(NavigationPathStatus Status, IReadOnlyList<GridCell> Cells,
    IReadOnlyList<NavigationEdge> Edges, double Cost, int ExpandedCells)
{
    public bool Success => Status == NavigationPathStatus.Success;
}
public sealed record NavigationReplanResult(ObstacleUpdate ObstacleUpdate, NavigationPathResult Path);

/// <summary>Offline A* over immutable static topology plus one consistent persistent obstacle snapshot.</summary>
public sealed class NavigationPlanner
{
    private readonly NavigationTopology _topology;
    private readonly DynamicObstacleStore? _obstacles;

    public NavigationPlanner(NavigationTopology topology, DynamicObstacleStore? obstacles = null)
    {
        ArgumentNullException.ThrowIfNull(topology);
        if (obstacles is not null && obstacles.Scope != topology.Scope)
            throw new ArgumentException("Obstacle store belongs to a different map/UID/grid.");
        _topology = topology;
        _obstacles = obstacles;
    }

    public NavigationPathResult FindPath(GridCell start, GridCell goal, CancellationToken cancellationToken = default,
        IReadOnlySet<GridCell>? avoid = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var blocked = _obstacles?.GetBlockedCells(_topology) ?? new HashSet<GridCell>();
        if (!_topology.IsWalkable(start) || blocked.Contains(start)) return Failure(NavigationPathStatus.StartBlocked, 0);
        if (!_topology.IsWalkable(goal) || blocked.Contains(goal)) return Failure(NavigationPathStatus.GoalBlocked, 0);
        var open = new PriorityQueue<(GridCell Cell, double Cost), double>();
        var costs = new Dictionary<GridCell, double> { [start] = 0 };
        var previous = new Dictionary<GridCell, NavigationEdge>();
        open.Enqueue((start, 0), start.ManhattanDistance(goal));
        int expanded = 0;
        while (open.TryDequeue(out var current, out _))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (current.Cost != costs[current.Cell]) continue;
            if (current.Cell == goal)
            {
                var edges = new List<NavigationEdge>();
                for (var cell = goal; cell != start;)
                {
                    var edge = previous[cell];
                    edges.Add(edge);
                    cell = edge.From;
                }
                edges.Reverse();
                var cells = new List<GridCell> { start };
                cells.AddRange(edges.Select(e => e.To));
                return new NavigationPathResult(NavigationPathStatus.Success, cells.AsReadOnly(), edges.AsReadOnly(), current.Cost, expanded);
            }
            expanded++;
            foreach (var edge in _topology.GetEdges(current.Cell))
            {
                if (blocked.Contains(edge.To) || avoid?.Contains(edge.To) == true) continue;
                double cost = current.Cost + edge.Cost;
                if (costs.TryGetValue(edge.To, out double known) && cost >= known) continue;
                costs[edge.To] = cost;
                previous[edge.To] = edge;
                // All edges, including stairs, are cardinal unit steps: Manhattan is admissible.
                open.Enqueue((edge.To, cost), cost + edge.To.ManhattanDistance(goal));
            }
        }
        return Failure(NavigationPathStatus.NoPath, expanded);
    }

    /// <summary>
    /// Persist front-cell contact then immediately re-run A*. Caller owns stall detection, backoff and relocalization.
    /// Inflation excludes the confirmed start cell. Never execute movement on a failed path.
    /// </summary>
    public NavigationReplanResult ReplanAfterObstacle(GridCell start, GridCell goal, GridCell contactCell,
        int inflationRadius = 1, string reason = "movement_stall", CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_obstacles is null) throw new InvalidOperationException("Replanning after contact requires an obstacle store.");
        var update = _obstacles.RecordObstacle(_topology, contactCell, inflationRadius, reason, confirmedFreeCell: start);
        return new NavigationReplanResult(update, FindPath(start, goal, cancellationToken));
    }

    private static NavigationPathResult Failure(NavigationPathStatus status, int expanded) =>
        new(status, Array.Empty<GridCell>(), Array.Empty<NavigationEdge>(), double.PositiveInfinity, expanded);
}
