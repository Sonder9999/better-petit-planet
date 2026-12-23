using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.MapScanner.Navigation;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;

internal readonly record struct IslandSample(CellId Id, double? Height, ushort Flag,
    double Coverage, double? Second, Region Tags, double SoftCost = 0, bool Hard = false,
    bool NoLanding = false, bool Seam = false, bool Narrow = false, bool StairOnly = false,
    int? BankLayer = null, double? WaterSurface = null, bool SupportedPerimeter = false);

internal static class IslandGridAdapter
{
    private static readonly (string Name, Region Tag)[] Masks =
    [
        ("Beach", Region.Beach), ("OpenArea", Region.OpenArea), ("RiverBank", Region.RiverBank),
        ("SeaCatchingArea", Region.SeaCatching), ("Fishing", Region.FishingHint),
        ("Cliff", Region.Cliff), ("Farmland", Region.Crop)
    ];

    internal static INavGridProvider Convert(OfflineNavigationMap map, MapMetadata metadata, CancellationToken ct)
    {
        var fusion = map.Fusion ?? throw new InvalidDataException("Missing fused layers.");
        var nav = fusion.Nav;
        var coast = map.Coast ?? throw new InvalidDataException("Missing coast.");
        var p = map.Perception ?? throw new InvalidDataException("Missing perception.");
        var topology = map.Topology;
        var samples = new List<IslandSample>();
        var links = new List<GridLink>();
        var interiors = topology.Stairs.SelectMany(s => s.BottomToTopPath.Skip(1).SkipLast(1)).ToHashSet();
        var jumps = new List<NavigationEdge>();
        var ids = new Dictionary<GridCell, CellId>();
        for (int y = 0; y < fusion.Grid.Height; y++)
        for (int x = 0; x < fusion.Grid.Width; x++)
        {
            ct.ThrowIfCancellationRequested();
            var point = new GridCell(x, y);
            double? h = float.IsFinite(nav.Height[y, x]) ? nav.Height[y, x] : null;
            double first = nav.Coverage[y, x];
            double? second = nav.Surface1Coverage?[y, x];
            var node = topology.GetCell(point);
            bool inland = p.InlandWater[y, x];
            bool ocean = coast.Ocean[y, x];
            bool fall = fusion.WaterfallSpoutMask?[y, x] == true;
            bool shoal = coast.IsShallowShoal(point) && second >= .55;
            bool inDock = coast.DockMask.Contains(point);
            bool dockWalkable = inDock && !p.HardColliders[y, x] && !inland && !fall &&
                fusion.Model.CliffMaskGrid[y, x] == 0 &&
                h.HasValue && double.IsFinite(h.Value) &&
                first is >= .55 and <= 1 && second is >= .45 and <= 1 &&
                (!ocean || h.Value > .02);
            Region tags = Region.None;
            foreach (var (name, tag) in Masks)
                if (fusion.Layers.TryGetValue(name, out var mask) && mask[y, x]) tags |= tag;
            if (inDock) tags |= Region.Dock;
            if (inland || fall || (ocean && !dockWalkable)) tags |= Region.Water;
            if (ocean && !dockWalkable) tags |= Region.Ocean;
            if (fall) tags |= Region.Waterfall;
            if (shoal) tags |= Region.Shoal;

            int? bank = inland && !fall ? fusion.WaterElevationGrid[y, x] : null;
            int layer = node?.Layer ?? bank ?? Math.Max(0, (int)Math.Floor(((h ?? 0) + .30) / .60));
            var id = new CellId(x, y, layer);
            ids.Add(point, id);
            bool seam = node is null && first is >= .15f and <= 1 && fusion.Model.CliffMaskGrid[y, x] == 0 &&
                h.HasValue && fusion.Model.TerrainGrid[y, x] is 2 or 3 or 4 &&
                !p.HardColliders[y, x] && p.BuildingPerimeter?[y, x] != true &&
                p.Surface1Clearance?[y, x] != true &&
                (tags & (Region.Cliff | Region.Water | Region.Dock)) == 0;
            double cost = topology.GetSoftCost(point);
            bool unsafeLanding = p.BuildingPerimeter?[y, x] == true || p.Surface1Clearance?[y, x] == true ||
                cost >= 1.5f && (first < .90f || second < .85f) || second is not (>= .35f and <= 1);
            samples.Add(new(id, h, nav.Flags[y, x], first, second, tags, cost,
                p.HardColliders[y, x] || node is null && !seam && !dockWalkable, unsafeLanding, seam,
                StairOnly: interiors.Contains(point), BankLayer: bank,
                WaterSurface: bank * metadata.Spec.LevelMeters,
                SupportedPerimeter: p.BuildingPerimeter?[y, x] == true && p.Surface1Clearance?[y, x] != true &&
                    first is >= .95 and <= 1 && second is >= .95 and <= 1));
            foreach (var edge in topology.GetEdges(point))
                if (edge.Kind != NavigationEdgeKind.Ground) jumps.Add(edge);
        }

        foreach (var e in jumps)
        {
            var from = ids[e.From];
            var to = ids[e.To];
            if (e.Kind == NavigationEdgeKind.Stair)
            {
                links.Add(new(from, to, EdgeKind.Stair, e.EvidenceId!));
                continue;
            }
            // The original topology has already checked subcell support and the rear apron.
            MarkNarrow(e.From, e.To);
            MarkNarrow(e.To, e.From);
            links.Add(new(from, to, EdgeKind.Step, "step"));
        }
        var survey = new IslandStepSurvey(samples, metadata.Spec, nav);
        survey.AddTerraces(links);
        return Build(metadata, samples, links, ct, survey);

        void MarkNarrow(GridCell end, GridCell other)
        {
            var rear = new GridCell(end.Col + Math.Sign(end.Col - other.Col), end.Row + Math.Sign(end.Row - other.Row));
            if (!ids.ContainsKey(rear) || topology.IsWalkable(rear)) return;
            int i = end.Row * fusion.Grid.Width + end.Col;
            samples[i] = samples[i] with { Narrow = true };
        }
    }

    internal static INavGridProvider Build(MapMetadata metadata, IEnumerable<IslandSample> samples,
        IEnumerable<GridLink> candidates, CancellationToken ct = default, IslandStepSurvey? survey = null)
    {
        var cells = new Dictionary<CellId, NavCell>();
        double scale = metadata.Spec.MetersPerCell;
        foreach (var s in samples)
        {
            var tags = s.Flag == 16 ? s.Tags | Region.Crop : s.Tags;
            var surface = s.Flag switch { 0 or 1 or 16 => Surface.Clear, 8 => Surface.Buffer, _ => Surface.Unknown };
            bool dockSurface = !s.Hard && tags.HasFlag(Region.Dock);
            double minCoverage = dockSurface ? .55 : .75;
            double minSecond = dockSurface ? .45 : 0;
            if (s.Height is not double h || !double.IsFinite(h) || s.Coverage < minCoverage || s.Coverage > 1 ||
                s.Second is not double sec || sec <= 0 || sec < minSecond || sec > 1) surface = Surface.Unknown;
            if (s.Hard || s.Seam || (tags & (Region.Water | Region.Waterfall | Region.Ocean)) != 0 ||
                !s.StairOnly && tags.HasFlag(Region.Cliff)) surface = Surface.Blocked;
            double risk = Math.Max(s.SoftCost, surface == Surface.Buffer ? .15 : 0) * scale / MotionProfile.WalkMps;
            cells.Add(s.Id, new NavCell(s.Id, s.Height, tags, surface, 0, risk, null, s.BankLayer, s.WaterSurface)
            {
                StepSeam = s.Seam && !s.Hard && s.Coverage is >= .15f and <= 1 && s.Height is double z &&
                    double.IsFinite(z) && (tags & (Region.Water | Region.Waterfall | Region.Ocean | Region.Cliff | Region.Dock)) == 0,
                NoLanding = s.NoLanding || s.Second is not (>= .35f and <= 1),
                SupportedPerimeter = s.SupportedPerimeter,
                Narrow = s.Narrow, StairOnly = s.StairOnly
            });
        }
        LabelWater(cells);
        CalibrateWaterBankLayers(cells, metadata.Spec.LevelMeters);
        MeasureClearance(cells, scale);
        survey?.MeasureEdges(cells, candidates);
        var links = candidates.Where(l => GridEdgeBuilder.TrySpecial(cells, metadata.Spec, l, out _));
        return GridEdgeBuilder.Build(metadata, cells.Values, links, ct);
    }

    private static void LabelWater(Dictionary<CellId, NavCell> cells)
    {
        int number = 0;
        var queue = new Queue<CellId>();
        foreach (var id in cells.Keys.ToArray())
        {
            var seed = cells[id];
            if (seed.WaterBodyId.HasValue || !seed.Tags.HasFlag(Region.Water) || seed.Tags.HasFlag(Region.Waterfall)) continue;
            number++;
            Visit(id);
            while (queue.TryDequeue(out var p))
            {
                Visit(p with { Col = p.Col - 1 });
                Visit(p with { Col = p.Col + 1 });
                Visit(p with { Row = p.Row - 1 });
                Visit(p with { Row = p.Row + 1 });
            }

            void Visit(CellId point)
            {
                const Region water = Region.Water | Region.Ocean | Region.Waterfall;
                if (!cells.TryGetValue(point, out var c) || c.WaterBodyId.HasValue ||
                    (c.Tags & water) != (seed.Tags & water) || c.BankLayer != seed.BankLayer) return;
                cells[point] = c with { WaterBodyId = number };
                queue.Enqueue(point);
            }
        }
    }

    // Align inland water body BankLayer/WaterSurfaceM when BTID WaterElevationGrid (0-indexed grass tier)
    // is offset below the actual Navmesh layer of all surveyed dry banks surrounding an elevated river/pond.
    // Lower basins that already have valid low banks (e.g. beach ponds or waterfall bases) are untouched.
    private static void CalibrateWaterBankLayers(Dictionary<CellId, NavCell> cells, double levelMeters)
    {
        const double MaxBankRiseM = 0.45;
        const Region WetOrBlocked = Region.Water | Region.Ocean | Region.Dock | Region.Cliff;

        var dryByPos = new Dictionary<(int Col, int Row), List<NavCell>>();
        var inlandBodies = new Dictionary<int, List<NavCell>>();
        foreach (var c in cells.Values)
        {
            if (GridEdgeBuilder.Walkable(c) && (c.Tags & WetOrBlocked) == 0 &&
                !c.StepSeam && !c.NoLanding && !c.Narrow && !c.StairOnly && c.SupportsTerrace is null)
            {
                var pos = (c.Id.Col, c.Id.Row);
                if (!dryByPos.TryGetValue(pos, out var list)) dryByPos[pos] = list = [];
                list.Add(c);
            }
            else if (c.WaterBodyId is int wid && (c.Tags & (Region.Ocean | Region.Waterfall)) == 0 && c.BankLayer.HasValue)
            {
                if (!inlandBodies.TryGetValue(wid, out var wlist)) inlandBodies[wid] = wlist = [];
                wlist.Add(c);
            }
        }

        foreach (var body in inlandBodies.Values)
        {
            int reportedLayer = body[0].BankLayer!.Value;
            double? reportedSurface = body.Min(c => c.WaterSurfaceM);
            var nearbyDry = new HashSet<NavCell>();
            bool hasLowBank = false;
            foreach (var w in body)
            {
                for (int dy = -2; dy <= 2; dy++)
                for (int dx = -2; dx <= 2; dx++)
                {
                    if (dx * dx + dy * dy > 4) continue;
                    if (!dryByPos.TryGetValue((w.Id.Col + dx, w.Id.Row + dy), out var candidates)) continue;
                    foreach (var d in candidates)
                    {
                        nearbyDry.Add(d);
                        if (d.Id.Layer <= reportedLayer &&
                            (!reportedSurface.HasValue || !d.ElevationM.HasValue || d.ElevationM.Value - reportedSurface.Value < MaxBankRiseM))
                        {
                            hasLowBank = true;
                        }
                    }
                }
            }

            if (hasLowBank || nearbyDry.Count == 0) continue;

            int minLayer = nearbyDry.Min(d => d.Id.Layer);
            double minElev = nearbyDry
                .Where(d => d.Id.Layer == minLayer && d.ElevationM.HasValue)
                .Select(d => d.ElevationM!.Value)
                .DefaultIfEmpty(minLayer * levelMeters)
                .Min();
            double calibratedSurface = (minElev - minLayer * levelMeters < MaxBankRiseM)
                ? minLayer * levelMeters
                : minElev - 0.10;

            foreach (var w in body)
            {
                cells[w.Id] = w with { BankLayer = minLayer, WaterSurfaceM = calibratedSurface };
            }
        }
    }

    // Chebyshev distance from an unsupported cell gives a conservative inscribed half-width.
    private static void MeasureClearance(Dictionary<CellId, NavCell> cells, double scale)
    {
        var frontier = new Queue<CellId>();
        foreach (var c in cells.Values.ToArray())
        {
            if (!GridEdgeBuilder.Walkable(c)) continue;
            if (Neighbors(c.Id).All(p => cells.TryGetValue(p, out var n) && GridEdgeBuilder.Walkable(n))) continue;
            cells[c.Id] = c with { ClearanceM = scale / 2 };
            frontier.Enqueue(c.Id);
        }
        while (frontier.TryDequeue(out var id))
        foreach (var p in Neighbors(id))
        {
            if (!cells.TryGetValue(p, out var n) || n.ClearanceM > 0 || !GridEdgeBuilder.Walkable(n)) continue;
            cells[p] = n with { ClearanceM = cells[id].ClearanceM + scale };
            frontier.Enqueue(p);
        }

        static IEnumerable<CellId> Neighbors(CellId id)
        {
            for (int x = -1; x <= 1; x++)
            for (int y = -1; y <= 1; y++)
                if (x != 0 || y != 0) yield return new(id.Col + x, id.Row + y, id.Layer);
        }
    }
}
