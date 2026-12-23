using System.Security.Cryptography;
using BetterPetitPlanet.Automation.IslandCache;
using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Automation.Navigation.Planning;
using BetterPetitPlanet.Automation.Navigation.Twin;
using NavMapKey = BetterPetitPlanet.Automation.Navigation.Contracts.MapKey;

namespace BetterPetitPlanet.Automation.Navigation.Sources;

/// <summary>
/// Converts a singleton IIslandCacheSession MapRevision directly into an immutable INavGridProvider
/// without duplicating terrain fusion or requiring legacy OfflineNavigationMap.
/// </summary>
public static class IslandGridAdapter
{
    private static readonly (string Name, Region Tag)[] Masks =
    [
        ("Beach", Region.Beach), ("OpenArea", Region.OpenArea), ("RiverBank", Region.RiverBank),
        ("SeaCatchingArea", Region.SeaCatching), ("Fishing", Region.FishingHint),
        ("Cliff", Region.Cliff), ("Farmland", Region.Crop)
    ];

    private static readonly (int Dx, int Dy)[] CardinalDirs = [(0, -1), (1, 0), (0, 1), (-1, 0)];

    public static INavGridProvider Convert(MapRevision revision, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(revision);
        var fusion = revision.FusedTerrain;
        var nav = fusion.Nav;
        var coast = revision.Diagnostics.Features?.Coast ?? IslandFeatureAnalyzer.ExtractCoastGeometry(fusion);
        int width = fusion.Grid.Width;
        int height = fusion.Grid.Height;
        double metersPerCell = fusion.Grid.MetersPerCell > 0 ? fusion.Grid.MetersPerCell : 0.6;
        const double levelMeters = 0.6;

        Atlas? atlas = BuildAtlasMetadata(revision.Atlas);
        var spec = new GridSpec(width, height, metersPerCell, levelMeters, NorthYawDeg: 0);
        var metadata = new MapMetadata(
            new NavMapKey($"island:{revision.Snapshot.MapKey.Prefix}:{revision.Snapshot.UID}", revision.RevisionId.ToString("N")),
            spec,
            atlas,
            Entrance: null,
            Landmarks: [],
            SupportsMapUI: atlas is not null,
            SupportsRescue: true);

        var colliders = fusion.PhysicalColliderMask;
        var spouts = fusion.WaterfallSpoutMask;
        fusion.Layers.TryGetValue("Cliff", out var cliffMask);
        var samples = new List<IslandSample>(width * height);

        bool IsFlatInterior(int r, int c)
        {
            if (fusion.CoastGround[r, c] != GameCacheTerrainFuser.ZoneGrass || fusion.InlandWaterMask[r, c])
                return false;
            float low = float.PositiveInfinity, high = float.NegativeInfinity;
            for (int dy = -2; dy <= 2; dy++)
            for (int dx = -2; dx <= 2; dx++)
            {
                int nr = r + dy, nc = c + dx;
                if ((uint)nr >= (uint)height || (uint)nc >= (uint)width) continue;
                if (Math.Abs(dy) <= 1 && Math.Abs(dx) <= 1 &&
                    (fusion.InlandWaterMask[nr, nc] || (cliffMask is not null && cliffMask[nr, nc])))
                    return false;
                float nh = nav.Height[nr, nc];
                if (float.IsFinite(nh))
                {
                    if (nh < low) low = nh;
                    if (nh > high) high = nh;
                }
            }
            return high - low <= 0.20f;
        }

        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            ct.ThrowIfCancellationRequested();
            double? h = float.IsFinite(nav.Height[y, x]) ? nav.Height[y, x] : null;
            double first = nav.Coverage[y, x];
            double? second = nav.Surface1Coverage is not null ? nav.Surface1Coverage[y, x] : first;
            bool inland = fusion.InlandWaterMask[y, x];
            bool ocean = coast.Ocean[y, x];
            bool fall = spouts is not null && spouts[y, x];
            bool dock = coast.DockMask[y, x];
            bool shoal = coast.ShallowShoal[y, x] && second >= .55;
            bool dockWalkable = dock && !(colliders is not null && colliders[y, x] && IsFlatInterior(y, x)) &&
                !inland && !fall && fusion.Model.CliffMaskGrid[y, x] == 0 &&
                h.HasValue && double.IsFinite(h.Value) &&
                first is >= .55 and <= 1 && second is >= .45 and <= 1 &&
                (!ocean || h.Value > .02);

            Region tags = Region.None;
            foreach (var (name, tag) in Masks)
                if (fusion.Layers.TryGetValue(name, out var mask) && mask[y, x]) tags |= tag;
            if (dock) tags |= Region.Dock;
            if (inland || fall || (ocean && !dockWalkable)) tags |= Region.Water;
            if (ocean && !dockWalkable) tags |= Region.Ocean;
            if (fall) tags |= Region.Waterfall;
            if (shoal) tags |= Region.Shoal;

            int? bank = inland && !fall ? fusion.WaterElevationGrid[y, x] : null;
            int layer = bank ?? Math.Max(0, (int)Math.Floor(((h ?? 0) + .30) / levelMeters));
            var id = new CellId(x, y, layer);

            // Only flat interior cutouts are true hard colliders; riverbank lips and terrace step rims
            // have partial NVDB coverage due to elevation drops and must remain passable/seam candidates.
            bool hardCollider = colliders is not null && colliders[y, x] && IsFlatInterior(y, x);
            bool terrainWalkable = fusion.Model.TerrainGrid[y, x] is 2 or 3 or 4 || shoal || dockWalkable;
            bool walkableCandidate = dockWalkable || (!hardCollider && terrainWalkable && fusion.Model.CliffMaskGrid[y, x] == 0 &&
                h.HasValue && first >= 0.75 && second >= 0.35 &&
                (tags & (Region.Water | Region.Ocean | Region.Waterfall | Region.Cliff)) == 0);
            bool seam = !walkableCandidate && first is >= .15f and <= 1 && fusion.Model.CliffMaskGrid[y, x] == 0 &&
                h.HasValue && fusion.Model.TerrainGrid[y, x] is 2 or 3 or 4 &&
                !hardCollider && (tags & (Region.Cliff | Region.Water | Region.Dock)) == 0;

            bool isStair = !hardCollider && tags.HasFlag(Region.Cliff) && h.HasValue && first >= 0.60 && second >= 0.35 &&
                (tags & (Region.Water | Region.Ocean | Region.Waterfall)) == 0;

            bool unsafeLanding = second is not (>= .35f and <= 1) || hardCollider;
            double softCost = nav.Flags[y, x] == 8 ? 0.15 : 0.0;

            samples.Add(new IslandSample(
                id, h, nav.Flags[y, x], first, second, tags, softCost,
                Hard: hardCollider || (!walkableCandidate && !seam && !isStair),
                NoLanding: unsafeLanding,
                Seam: seam,
                StairOnly: isStair,
                BankLayer: bank,
                WaterSurface: bank * levelMeters));
        }

        var links = new List<GridLink>();
        AddStairLinks(samples, width, height, links);
        var survey = new IslandStepSurvey(samples, spec, nav);
        survey.AddSingleAndTerraceSteps(links);
        return Build(metadata, samples, links, ct, survey);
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
            if (s.StairOnly && !s.Hard && s.Height.HasValue && s.Coverage >= 0.60 && s.Second >= 0.35)
                surface = Surface.Clear;
            if (s.Hard || s.Seam || (tags & (Region.Water | Region.Waterfall | Region.Ocean)) != 0 ||
                !s.StairOnly && tags.HasFlag(Region.Cliff)) surface = Surface.Blocked;
            double risk = Math.Max(s.SoftCost, surface == Surface.Buffer ? .15 : 0) * scale / MotionProfile.WalkMps;
            cells.Add(s.Id, new NavCell(s.Id, s.Height, tags, surface, 0, risk, null, s.BankLayer, s.WaterSurface)
            {
                StepSeam = s.Seam && !s.Hard && s.Coverage is >= .15f and <= 1 && s.Height is double z &&
                    double.IsFinite(z) && (tags & (Region.Water | Region.Waterfall | Region.Ocean | Region.Cliff | Region.Dock)) == 0,
                NoLanding = s.NoLanding || s.Second is not (>= .35f and <= 1),
                SupportedPerimeter = s.SupportedPerimeter,
                Narrow = s.Narrow,
                StairOnly = s.StairOnly
            });
        }
        LabelWater(cells);
        CalibrateWaterBankLayers(cells, metadata.Spec.LevelMeters);
        MeasureClearance(cells, scale);
        survey?.MeasureEdges(cells, candidates);
        var links = candidates.Where(l => GridEdgeBuilder.TrySpecial(cells, metadata.Spec, l, out _));
        return GridEdgeBuilder.Build(metadata, cells.Values, links, ct);
    }

    private static Atlas? BuildAtlasMetadata(IslandAtlasBinding? binding)
    {
        if (binding is null || binding.PixelsPerCell <= 0 || !File.Exists(binding.ImagePath))
            return null;
        using var stream = File.OpenRead(binding.ImagePath);
        string digest = System.Convert.ToHexString(SHA256.HashData(stream));
        return new Atlas(Path.GetFileName(binding.ImagePath), digest, binding.PixelsPerCell, new GridPoint(0, 0), RotationDeg: 0)
        {
            ImagePath = binding.ImagePath
        };
    }

    private static void AddStairLinks(List<IslandSample> samples, int width, int height, List<GridLink> links)
    {
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            var a = samples[y * width + x];
            if (a.Hard || !a.Height.HasValue) continue;
            bool aWalkable = a.StairOnly || (a.Coverage >= 0.75 && a.Second >= 0.35 && (a.Tags & (Region.Water | Region.Ocean | Region.Waterfall | Region.Cliff)) == 0);
            if (!aWalkable) continue;
            foreach (var (dx, dy) in CardinalDirs)
            {
                int nx = x + dx, ny = y + dy;
                if ((uint)nx >= (uint)width || (uint)ny >= (uint)height) continue;
                var b = samples[ny * width + nx];
                if (b.Hard || !b.Height.HasValue || (!a.StairOnly && !b.StairOnly)) continue;
                double delta = b.Height.Value - a.Height.Value;
                int dLayer = b.Id.Layer - a.Id.Layer;
                if (Math.Abs(dLayer) <= 1 && Math.Abs(delta) <= 0.62 && (dLayer == 0 || Math.Sign(delta) == dLayer))
                    links.Add(new(a.Id, b.Id, EdgeKind.Stair, "stair"));
            }
        }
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

    private static void CalibrateWaterBankLayers(Dictionary<CellId, NavCell> cells, double levelMeters)
    {
        const double maxBankRiseM = 0.45;
        const Region wetOrBlocked = Region.Water | Region.Ocean | Region.Dock | Region.Cliff;

        var dryByPos = new Dictionary<(int Col, int Row), List<NavCell>>();
        var inlandBodies = new Dictionary<int, List<NavCell>>();
        foreach (var c in cells.Values)
        {
            if (GridEdgeBuilder.Walkable(c) && (c.Tags & wetOrBlocked) == 0 &&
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
                            (!reportedSurface.HasValue || !d.ElevationM.HasValue || d.ElevationM.Value - reportedSurface.Value < maxBankRiseM))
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
            double calibratedSurface = (minElev - minLayer * levelMeters < maxBankRiseM)
                ? minLayer * levelMeters
                : minElev - 0.10;

            foreach (var w in body)
                cells[w.Id] = w with { BankLayer = minLayer, WaterSurfaceM = calibratedSurface };
        }
    }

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
