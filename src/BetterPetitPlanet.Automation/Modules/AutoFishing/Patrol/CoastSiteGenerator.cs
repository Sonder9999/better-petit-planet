using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Automation.Navigation.Planning;
using BetterPetitPlanet.Automation.Navigation.Twin;
using BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol;
using BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol.Sites;
using Point = BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol.CoastContour.Point;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol;

internal sealed record CoastSites(ImmutableArray<FishingSpot> Spots, RoutePolicy Policy, DockDeparture Departure);

internal sealed class CoastSiteGenerator(FishingTourConfig config, MotionProfile profile)
{
    internal CoastSites Generate(INavGridProvider grid, ObstacleView obstacles, CellId start, CancellationToken ct)
    {
        var (_, departure, policy, points) = CoastPatrolSurvey.Survey(grid, obstacles, start, CoastMode.Fine, true, ct,
            config.CoastRouting);
        var sites = ImmutableArray.CreateBuilder<FishingSpot>();
        var fallback = new List<CellId>();
        var views = new ViewCostTable(config, profile);
        double scanStride = Math.Min(config.CoastScanStrideCells, config.CoastFootprintCells);
        double spacing = Math.Max(config.CoastMinStopSpacingCells, scanStride);
        // A gap wider than a scan footprint is a transfer, not a shoreline sweep.
        for (int begin = 0; begin < points.Count;)
        {
            ct.ThrowIfCancellationRequested();
            int end = begin;
            while (end + 1 < points.Count && points[end + 1].Cell.Layer == points[end].Cell.Layer &&
                   FishingSpot.Distance(points[end].Cell, points[end + 1].Cell) <= config.CoastFootprintCells) end++;
            if (end == begin) AddPoint(points[begin], CastSectorModel.ViewYawDeg(points[begin].WaterYawDeg));
            else AddShore(begin, end);
            begin = end + 1;
        }
        return new(sites.ToImmutable(), policy with { PreserveDriftUntilFix = true, AllowMapFixInView = true }, departure);

        CellId SafeBank(CellId id)
        {
            if (!grid.TryGet(id, out var cell) || cell.RiskSeconds == 0 && policy.OpenShore.Contains(id))
                return id;
            var best = cell;
            foreach (var edge in grid.EdgesFrom(id))
            {
                if (edge.Kind != EdgeKind.Ground || edge.To.Layer != id.Layer || policy.Forbidden.Contains(edge.To) ||
                    obstacles.Blocked.Contains(edge.To) || edge.Swept.Any(obstacles.Blocked.Contains) ||
                    policy.ExtraSeconds.ContainsKey(edge.To) || !grid.TryGet(edge.To, out var candidate) ||
                    !CoastContour.Dry(candidate) || candidate.ClearanceM < profile.RadiusM + profile.StopMarginM ||
                    !policy.OpenShore.Contains(edge.To) || candidate.RiskSeconds > cell.RiskSeconds ||
                    candidate.RiskSeconds > 0 && candidate.ClearanceM <= cell.ClearanceM) continue;
                if (best.Id == id || candidate.ClearanceM > best.ClearanceM) best = candidate;
            }
            return best.Id;
        }

        void AddPoint(Point point, double yaw)
        {
            point = point with { Cell = SafeBank(point.Cell) };
            if (fallback.Any(p => FishingSpot.Distance(p, point.Cell) < spacing)) return;
            fallback.Add(point.Cell);
            sites.Add(new(FishingSpot.Key(grid.Metadata.Key, point.Cell, yaw), SpotKind.Point, point.Cell, [],
                yaw, views.View(yaw, yaw), point.WaterBodyId is int id ? [id] : [], 0, config.StopOverheadSec, 0));
        }

        void AddShore(int first, int last)
        {
            var vertices = Simplify(points, first, last, config.CoastSimplifyCells, ct);
            var segments = new List<(int Start, int End, double View)>();
            for (int i = 1; i < vertices.Length; i++)
            {
                int a = vertices[i - 1], b = vertices[i];
                // Vote over the original water normals, including a footprint around short notches.
                double x = 0, y = 0;
                int radius = (int)Math.Ceiling(config.CoastFootprintCells / 2);
                for (int j = Math.Max(first, a - radius); j <= Math.Min(last, b + radius); j++)
                {
                    var unit = NavMath.Unit(points[j].WaterYawDeg);
                    x += unit.Col;
                    y += unit.Row;
                }
                double yaw = CastSectorModel.ViewYawDeg(NavMath.Bearing(x, y));
                if (segments.Count > 0 && segments[^1].View == yaw)
                    segments[^1] = (segments[^1].Start, b, yaw);
                else segments.Add((a, b, yaw));
            }
            foreach (var (a, b, yaw) in segments)
            {
                ct.ThrowIfCancellationRequested();
                AddPoint(points[a], yaw);
                var path = ImmutableArray.CreateBuilder<CellId>();
                path.Add(SafeBank(points[a].Cell));
                int vertex = Array.BinarySearch(vertices, a) + 1;
                for (int i = a + 1; i <= b; i++)
                {
                    var cell = points[i].Cell;
                    if (i == vertices[vertex]) vertex++;
                    else if (FishingSpot.Distance(path[^1], cell) < scanStride ||
                        FishingSpot.Distance(cell, points[vertices[vertex]].Cell) < config.CoastMinStopSpacingCells) continue;
                    var target = SafeBank(cell);
                    if (target != path[^1]) path.Add(target);
                }
                if (path.Count < 2) continue;
                var bodyIds = points.GetRange(a, b - a + 1).Select(p => p.WaterBodyId).OfType<int>().Distinct();
                sites.Add(new(FishingSpot.Key(grid.Metadata.Key, path[0], yaw, path[^1]), SpotKind.Sweep,
                    path[0], path.ToImmutable(), yaw, views.View(yaw, yaw), [.. bodyIds], 0, config.StopOverheadSec, 0));
                AddPoint(points[b], yaw);
            }
        }
    }

    // Iterative Douglas-Peucker. Clamp the projection to the segment for concave bays and hairpins.
    internal static int[] Simplify(List<Point> points, int first, int last, double tolerance, CancellationToken ct)
    {
        var keep = new SortedSet<int> { first, last };
        var stack = new Stack<(int, int)>();
        stack.Push((first, last));
        while (stack.TryPop(out var pair))
        {
            ct.ThrowIfCancellationRequested();
            var (left, right) = pair;
            var a = points[left].Cell;
            var b = points[right].Cell;
            double dx = b.Col - a.Col, dy = b.Row - a.Row;
            double size = dx * dx + dy * dy, max = tolerance;
            int pivot = -1;
            for (int i = left + 1; i < right; i++)
            {
                double x = points[i].Cell.Col - a.Col, y = points[i].Cell.Row - a.Row;
                double t = size == 0 ? 0 : Math.Clamp((x * dx + y * dy) / size, 0, 1);
                double deviation = NavMath.Distance(x - t * dx, y - t * dy);
                if (deviation > max) (max, pivot) = (deviation, i);
            }
            if (pivot < 0) continue;
            keep.Add(pivot);
            stack.Push((left, pivot));
            stack.Push((pivot, right));
        }
        return [.. keep];
    }
}
