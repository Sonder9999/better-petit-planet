using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Automation.Navigation.Planning;
using BetterPetitPlanet.Automation.Navigation.Twin;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol.Sites;

internal sealed class SweepSegmentBuilder(FishingTourConfig config, MotionProfile profile)
{
    internal IEnumerable<FishingSpot> Build(INavGridProvider grid, ObstacleView obstacles,
        IEnumerable<LakeStandGenerator.Lake> lakes, List<FishingSpot> points, CancellationToken ct)
    {
        var search = new TimeCostSearch(grid, obstacles, CoastPatrolSurvey.InlandPolicy,
            new(profile, grid.Metadata.Spec.MetersPerCell));
        var seen = new HashSet<string>();
        foreach (var lake in lakes)
        {
            ct.ThrowIfCancellationRequested();
            var water = lake.Targets.ToHashSet();
            if (Elongation(water, ct) < config.SweepElongation) continue;
            var banks = lake.Banks.ToHashSet();
            int waterLayer = lake.Targets[0].Layer;
            foreach (var group in points.Where(p => banks.Contains(p.Stand) && p.WaterBodyIds.Contains(lake.Id))
                         .GroupBy(p => (p.Stand.Layer, p.BodyYawDeg, p.ViewYawDeg)))
            {
                var (dx, dy) = NavMath.Unit(group.Key.BodyYawDeg);
                int fx = (int)Math.Round(dx), fy = (int)Math.Round(dy);
                int Along(CellId p) => -fy * p.Col + fx * p.Row;
                bool Facing(CellId p)
                {
                    for (int d = 1; d <= config.BankRadiusCells; d++)
                        if (water.Contains(new(p.Col + d * fx, p.Row + d * fy, waterLayer))) return true;
                    return false;
                }
                // Longest continuous track, moving along the bank with water in the same sector.
                // Keep parallel tracks (e.g. the second dry row behind a lip) as alternatives.
                var candidates = group.Where(s => Facing(s.Stand)).ToDictionary(s => s.Stand);
                var next = new Dictionary<CellId, CellId>();
                var lengths = new Dictionary<CellId, int>();
                foreach (var cell in candidates.Keys.OrderByDescending(Along))
                {
                    ct.ThrowIfCancellationRequested();
                    lengths[cell] = 1;
                    foreach (var edge in grid.EdgesFrom(cell))
                    {
                        if (Along(edge.To) <= Along(cell) || !lengths.TryGetValue(edge.To, out int tail) ||
                            tail + 1 <= lengths[cell] || edge.Kind == EdgeKind.Step || !search.Allowed(edge, 0)) continue;
                        next[cell] = edge.To;
                        lengths[cell] = tail + 1;
                    }
                }
                var used = new HashSet<CellId>();
                foreach (var start in candidates.Keys.OrderByDescending(p => lengths[p]))
                {
                    if (lengths[start] < config.SweepMinLengthCells) break;
                    if (used.Contains(start)) continue;
                    var path = new List<CellId> { start };
                    while (next.TryGetValue(path[^1], out var to) && !used.Contains(to)) path.Add(to);
                    if (path.Count < config.SweepMinLengthCells) continue;
                    used.UnionWith(path);
                    var first = candidates[start];
                    string id = FishingSpot.Key(grid.Metadata.Key, start, first.BodyYawDeg, path[^1]);
                    if (!seen.Add(id)) continue;
                    var stops = path.Select(p => candidates[p]).ToArray();
                    yield return first with
                    {
                        Id = id, Kind = SpotKind.Sweep, Path = [.. path],
                        Covered = stops.Aggregate(BigInteger.Zero, (a, s) => a | s.Covered),
                        WaterBodyIds = [.. stops.SelectMany(s => s.WaterBodyIds).Distinct()],
                        PenaltySec = stops.Max(s => s.PenaltySec)
                    };
                }
            }
        }
    }

    private static readonly (int X, int Y)[] Neighbors =
        [(0, -1), (1, -1), (1, 0), (1, 1), (0, 1), (-1, 1), (-1, 0), (-1, -1)];

    // Zhang-Suen thinning preserves branches and closed moats. Average width = area / skeleton length.
    internal static double Elongation(HashSet<CellId> water, CancellationToken ct)
    {
        if (water.Count == 0) return 0;
        int width = water.Max(p => p.Col) - water.Min(p => p.Col) + 1;
        int height = water.Max(p => p.Row) - water.Min(p => p.Row) + 1;
        if (water.Count == width * height) return (double)Math.Max(width, height) / Math.Min(width, height);

        var skeleton = new HashSet<CellId>(water);
        var remove = new List<CellId>();
        Span<bool> adjacent = stackalloc bool[8];
        bool changed;
        do
        {
            changed = false;
            for (int pass = 0; pass < 2; pass++)
            {
                remove.Clear();
                foreach (var p in skeleton)
                {
                    ct.ThrowIfCancellationRequested();
                    int count = 0, runs = 0;
                    for (int i = 0; i < 8; i++)
                    {
                        var (dx, dy) = Neighbors[i];
                        adjacent[i] = skeleton.Contains(new(p.Col + dx, p.Row + dy, p.Layer));
                        if (adjacent[i]) count++;
                    }
                    if (count is < 2 or > 6) continue;
                    for (int i = 0; i < 8; i++)
                        if (!adjacent[i] && adjacent[(i + 1) % 8]) runs++;
                    if (runs != 1) continue;
                    bool n = adjacent[0], e = adjacent[2], s = adjacent[4], w = adjacent[6];
                    if (pass == 0 ? e && s && (n || w) : n && w && (e || s)) continue;
                    remove.Add(p);
                }
                skeleton.ExceptWith(remove);
                changed |= remove.Count > 0;
            }
        } while (changed);

        double length = 0;
        foreach (var p in skeleton)
        {
            ct.ThrowIfCancellationRequested();
            int degree = 0;
            (int X, int Y) direction = default;
            foreach (var (dx, dy) in Neighbors)
            {
                if (!skeleton.Contains(new(p.Col + dx, p.Row + dy, p.Layer))) continue;
                // Do not double-count a diagonal shortcut around a connected corner.
                if (dx != 0 && dy != 0 && (skeleton.Contains(new(p.Col + dx, p.Row, p.Layer)) ||
                    skeleton.Contains(new(p.Col, p.Row + dy, p.Layer)))) continue;
                direction = (dx, dy);
                degree++;
                length += FishingSpot.Distance(p, new(p.Col + dx, p.Row + dy, p.Layer)) / 2;
            }
            if (degree != 1) continue;
            // Extend each thinned endpoint to the outer edge of the last wet cell.
            var (x, y) = direction;
            int steps = 1;
            while (water.Contains(new(p.Col - x * steps, p.Row - y * steps, p.Layer))) steps++;
            length += (steps - .5) * NavMath.Distance(x, y);
        }
        return length * length / water.Count;
    }
}
