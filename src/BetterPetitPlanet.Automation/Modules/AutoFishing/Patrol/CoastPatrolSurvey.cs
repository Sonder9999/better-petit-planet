using System.Collections.Immutable;
using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Automation.Navigation.Planning;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol;

internal static class CoastPatrolSurvey
{
    internal static readonly RoutePolicy InlandPolicy = new(
        AllowDiagonal: true,
        Mode: TravelMode.Walk,
        Forbidden: [],
        ExtraSeconds: ImmutableDictionary<CellId, double>.Empty);

    internal static CellId StartCell(INavGridProvider grid, TwinState state) =>
        NavMath.Round(new(state.Col, state.Row), state.Layer, grid.Metadata.Spec);

    internal static (CoastContour Coast, DockDeparture Departure, RoutePolicy Policy, List<CoastContour.Point> Points)
        Survey(INavGridProvider grid, ObstacleView obstacles, CellId start, CoastMode mode, bool clockwise, CancellationToken ct,
            CoastRoutingConfig? routing = null)
    {
        ct.ThrowIfCancellationRequested();
        bool spotTour = routing is not null;
        routing ??= new();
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
        var points = coast.Trace(grid, obstacles, clockwise, ct, hugWaterline: fine, forbidden: traceForbidden);
        var waterlineDist = new Dictionary<CellId, int>();
        if (fine && points.Count > 0)
        {
            var bfs = new Queue<(CellId Id, int Dist)>();
            foreach (var p in points)
            {
                if (waterlineDist.TryAdd(p.Cell, 0))
                    bfs.Enqueue((p.Cell, 0));
            }
            while (bfs.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var (cur, dist) = bfs.Dequeue();
                if (dist >= 3) continue;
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
        var openShore = ImmutableHashSet.CreateBuilder<CellId>();
        foreach (var cell in grid.Cells)
        {
            ct.ThrowIfCancellationRequested();
            if (!CoastContour.Dry(cell) && !(spotTour && GridEdgeBuilder.Walkable(cell))) continue;
            if (fine)
            {
                int distance = waterlineDist.GetValueOrDefault(cell.Id, int.MaxValue);
                bool constrained = distance <= 2 && ConstrainedBank(grid, obstacles, cell, routing);
                if (spotTour && distance <= 2 && !constrained) openShore.Add(cell.Id);
                double extra = distance switch
                {
                    0 when constrained || cell.RiskSeconds > 0 => routing.ReefPenaltySec,
                    0 or 1 => 0,
                    2 => routing.SecondRowPenaltySec,
                    3 => routing.ThirdRowPenaltySec,
                    _ => routing.InlandPenaltySec
                };
                if (extra > 0) inland[cell.Id] = extra;
            }
            else if ((cell.Tags & CoastContour.Band) == 0)
            {
                inland[cell.Id] = 0.15;
            }
        }
        if (fine)
        {
            foreach (var n in traceForbidden)
            {
                if (!departure.Forbidden.Contains(n))
                    inland[n] = 5.0;
            }
        }
        var policy = new RoutePolicy(fine, TravelMode.Walk, departure.Forbidden, inland.ToImmutable())
        {
            TurnPenaltySeconds = fine ? routing.TurnPenaltySec : 0,
            OpenShore = openShore.ToImmutable()
        };
        return (coast, departure, policy, points);
    }

    private static bool ConstrainedBank(INavGridProvider grid, ObstacleView obstacles, NavCell cell, CoastRoutingConfig routing)
    {
        if (cell.ClearanceM < routing.TightClearanceM ||
            obstacles.RiskSeconds.GetValueOrDefault(cell.Id) > 0) return true;
        for (int dx = -1; dx <= 1; dx++)
        for (int dy = -1; dy <= 1; dy++)
        {
            var id = new CellId(cell.Id.Col + dx, cell.Id.Row + dy, cell.Id.Layer);
            if (obstacles.Blocked.Contains(id) || grid.TryGet(id, out var neighbor) &&
                (neighbor.Tags & (Region.Water | Region.Ocean)) == 0 && !GridEdgeBuilder.Walkable(neighbor)) return true;
        }
        return false;
    }
}
