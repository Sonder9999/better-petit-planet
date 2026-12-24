namespace BetterPetitPlanet.Automation.IslandCache;

public sealed record IslandTreeAnchor(
    int Col,
    int Row,
    double CenterCol,
    double CenterRow,
    int ElevationTier,
    double Confidence);

public sealed record IslandFishingSpot(
    int Col,
    int Row,
    int ElevationTier,
    bool IsCoast);

public sealed record IslandCoastGeometry(
    bool[,] Ocean,
    bool[,] DockMask,
    bool[,] ShallowShoal);

public sealed record IslandFeatureMap(
    IReadOnlyList<IslandTreeAnchor> Trees,
    IReadOnlyList<IslandFishingSpot> CoastalFishingSpots,
    IReadOnlyList<IslandFishingSpot> InlandFishingSpots,
    // Derived raster masks belong to the live grid. Keep the point lists in the diagnostics JSON.
    [property: System.Text.Json.Serialization.JsonIgnore] IslandCoastGeometry? Coast = null);

/// <summary>
/// Extracts full-island coast/ocean/dock geometry, tree trunk anchors (from dual-surface 5cm
/// sub-cell physical cores), continuous coastal fishing contours, and radius-2 inland lake fishing
/// banks directly from fused BTID/NVDB/UBLK island cache data.
/// </summary>
public static class IslandFeatureAnalyzer
{
    private const double MaxBankRiseM = 0.45;
    private static readonly (int Dx, int Dy)[] FourDirs = [(0, -1), (1, 0), (0, 1), (-1, 0)];
    private static readonly (int Dx, int Dy)[] CoastNeighbors =
    [
        (0, -1), (1, 0), (0, 1), (-1, 0),
        (1, -1), (1, 1), (-1, 1), (-1, -1),
        (0, -2), (2, 0), (0, 2), (-2, 0)
    ];

    public static IslandFeatureMap Analyze(
        GameCacheFusionResult fused,
        IReadOnlyList<WaterBodyDiagnostic>? waterBodies = null)
    {
        var coast = ExtractCoastGeometry(fused);
        var trees = ExtractTreeAnchors(fused, coast);
        var (coastal, inland) = ExtractFishingSpots(fused, coast, waterBodies);
        return new IslandFeatureMap(trees, coastal, inland, coast);
    }

    public static IslandCoastGeometry ExtractCoastGeometry(GameCacheFusionResult fused)
    {
        int rows = fused.InlandWaterMask.GetLength(0);
        int cols = fused.InlandWaterMask.GetLength(1);
        var terrain = fused.Model.TerrainGrid;
        var nav = fused.Nav;
        var colliders = fused.PhysicalColliderMask;
        double metersPerCell = fused.Grid.MetersPerCell > 0 ? fused.Grid.MetersPerCell : 0.6;

        bool hasTerrainGrid = terrain.GetLength(0) == rows && terrain.GetLength(1) == cols;
        bool IsExteriorWaterCandidate(int r, int c)
        {
            if (fused.InlandWaterMask[r, c]) return false;
            if (hasTerrainGrid) return terrain[r, c] <= 1;
            return fused.CoastGround[r, c] == GameCacheTerrainFuser.ZoneSea;
        }

        var exteriorWater = new bool[rows, cols];
        var shallowShoal = new bool[rows, cols];
        var ocean = new bool[rows, cols];
        var dockMask = new bool[rows, cols];
        var queue = new Queue<(int Col, int Row)>();

        void FloodExterior(int c, int r)
        {
            if ((uint)r >= (uint)rows || (uint)c >= (uint)cols || exteriorWater[r, c] || !IsExteriorWaterCandidate(r, c))
                return;
            exteriorWater[r, c] = true;
            queue.Enqueue((c, r));
        }

        for (int c = 0; c < cols; c++) { FloodExterior(c, 0); FloodExterior(c, rows - 1); }
        for (int r = 0; r < rows; r++) { FloodExterior(0, r); FloodExterior(cols - 1, r); }
        while (queue.TryDequeue(out var wet))
            foreach (var (dx, dy) in FourDirs)
                FloodExterior(wet.Col + dx, wet.Row + dy);

        fused.Layers.TryGetValue("SeaCatchingArea", out var seaCatching);

        // Walkable shallow shoals (SeaCatchingArea or dual-surface wading water) remain walkable up to deep ocean drop-off.
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                if (!exteriorWater[r, c] || fused.InlandWaterMask[r, c])
                    continue;
                if (colliders is not null && colliders[r, c])
                    continue;
                if (!float.IsFinite(nav.Height[r, c]) || nav.Coverage[r, c] < 0.75f || nav.Height[r, c] > 0.02f)
                    continue;

                bool isSeaCatching = (hasTerrainGrid ? terrain[r, c] == 1 : (seaCatching is not null && seaCatching[r, c])) &&
                    (nav.Surface1Coverage is null || nav.Surface1Coverage[r, c] >= 0.55f);
                bool isWadingWater = (hasTerrainGrid ? terrain[r, c] == 0 : fused.CoastGround[r, c] == GameCacheTerrainFuser.ZoneSea) &&
                    nav.Surface1Coverage is not null && nav.Surface1Coverage[r, c] >= 0.55f && nav.Flags[r, c] != 0;

                if (isSeaCatching || isWadingWater)
                    shallowShoal[r, c] = true;
            }
        }

        // Flood true deep ocean from borders, stopping at dry land and walkable shallow shoals.
        void FloodOcean(int c, int r)
        {
            if ((uint)r >= (uint)rows || (uint)c >= (uint)cols || ocean[r, c] || shallowShoal[r, c] || !IsExteriorWaterCandidate(r, c))
                return;
            ocean[r, c] = true;
            queue.Enqueue((c, r));
        }

        for (int c = 0; c < cols; c++) { FloodOcean(c, 0); FloodOcean(c, rows - 1); }
        for (int r = 0; r < rows; r++) { FloodOcean(0, r); FloodOcean(cols - 1, r); }
        while (queue.TryDequeue(out var wet))
            foreach (var (dx, dy) in FourDirs)
                FloodOcean(wet.Col + dx, wet.Row + dy);

        // Detect raised wooden dock over exterior water (connected raised NVDB deck >= 1.4 m^2).
        var raised = new HashSet<(int Col, int Row)>();
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                bool onCoastOrBeach = exteriorWater[r, c] || fused.CoastGround[r, c] == GameCacheTerrainFuser.ZoneBeach;
                if (onCoastOrBeach && nav.Coverage[r, c] >= 0.35f &&
                    float.IsFinite(nav.Height[r, c]) && nav.Height[r, c] > 0.02f)
                {
                    raised.Add((c, r));
                }
            }
        }

        int dockMargin = (int)Math.Ceiling(1.2 / metersPerCell);
        while (raised.Count > 0)
        {
            var seed = raised.First();
            raised.Remove(seed);
            var component = new List<(int Col, int Row)> { seed };
            for (int i = 0; i < component.Count; i++)
            {
                var p = component[i];
                foreach (var (dx, dy) in FourDirs)
                {
                    var next = (p.Col + dx, p.Row + dy);
                    if (raised.Remove(next))
                        component.Add(next);
                }
            }

            double overWaterArea = component.Count(p => exteriorWater[p.Row, p.Col] && nav.Height[p.Row, p.Col] >= 0.1f)
                * metersPerCell * metersPerCell;
            if (overWaterArea < 1.4)
                continue;

            foreach (var p in component)
            {
                for (int dy = -dockMargin; dy <= dockMargin; dy++)
                {
                    for (int dx = -dockMargin; dx <= dockMargin; dx++)
                    {
                        int nx = p.Col + dx;
                        int ny = p.Row + dy;
                        if ((uint)nx < (uint)cols && (uint)ny < (uint)rows)
                        {
                            // Keep dock footprint tight over exterior water + immediate beach ramp.
                            if (exteriorWater[ny, nx] || (Math.Abs(dx) <= 1 && Math.Abs(dy) <= 1))
                            {
                                dockMask[ny, nx] = true;
                                shallowShoal[ny, nx] = false;
                            }
                        }
                    }
                }
            }
        }

        return new IslandCoastGeometry(ocean, dockMask, shallowShoal);
    }

    public static IReadOnlyList<IslandTreeAnchor> ExtractTreeAnchors(
        GameCacheFusionResult fused,
        IslandCoastGeometry? coast = null)
    {
        var nav = fused.Nav;
        if (nav.SubcellColliderMap is not { } sub ||
            nav.Surface1Coverage is not { } surface1 ||
            nav.SubcellScale <= 0)
        {
            return [];
        }

        int scale = nav.SubcellScale;
        int rows = fused.InlandWaterMask.GetLength(0);
        int cols = fused.InlandWaterMask.GetLength(1);
        if (sub.GetLength(0) < rows * scale || sub.GetLength(1) < cols * scale)
            return [];

        fused.Layers.TryGetValue("Cliff", out var cliff);
        fused.Layers.TryGetValue("Farmland", out var farmland);
        var flowers = fused.PassableFlowerMask;
        var spouts = fused.WaterfallSpoutMask;

        var seen = new bool[rows, cols];
        var queue = new Queue<(int Col, int Row)>();
        var core = new List<(int Col, int Row)>();
        var result = new List<IslandTreeAnchor>();

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                if (seen[r, c] || nav.Coverage[r, c] >= 1f || !HasHardSubcell(sub, c, r, scale))
                    continue;

                seen[r, c] = true;
                queue.Enqueue((c, r));
                core.Clear();

                while (queue.TryDequeue(out var p))
                {
                    if (core.Count <= 6)
                        core.Add(p);

                    foreach (var (dx, dy) in FourDirs)
                    {
                        int nx = p.Col + dx;
                        int ny = p.Row + dy;
                        if ((uint)nx >= (uint)cols || (uint)ny >= (uint)rows || seen[ny, nx])
                            continue;

                        for (int k = 0; k < scale; k++)
                        {
                            int sx = p.Col * scale + (dx == 0 ? k : dx < 0 ? 0 : scale - 1);
                            int sy = p.Row * scale + (dy == 0 ? k : dy < 0 ? 0 : scale - 1);
                            if (sub[sy, sx] != 2 || sub[sy + dy, sx + dx] != 2)
                                continue;

                            seen[ny, nx] = true;
                            queue.Enqueue((nx, ny));
                            break;
                        }
                    }
                }

                if (core.Count <= 6 &&
                    TryMeasureTree(core, fused, coast, sub, surface1, cliff, farmland, flowers, spouts, scale, rows, cols) is { } tree)
                {
                    result.Add(tree);
                }
            }
        }

        return result;
    }

    private static bool HasHardSubcell(byte[,] sub, int col, int row, int scale)
    {
        int y0 = row * scale;
        int x0 = col * scale;
        for (int j = y0; j < y0 + scale; j++)
            for (int i = x0; i < x0 + scale; i++)
                if (sub[j, i] == 2)
                    return true;
        return false;
    }

    private static IslandTreeAnchor? TryMeasureTree(
        List<(int Col, int Row)> core,
        GameCacheFusionResult fused,
        IslandCoastGeometry? coast,
        byte[,] sub,
        float[,] surface1,
        bool[,]? cliff,
        bool[,]? farmland,
        bool[,]? flowers,
        bool[,]? spouts,
        int scale,
        int rows,
        int cols)
    {
        int subCount = 0;
        double sumX = 0;
        double sumY = 0;
        var margin = new HashSet<(int X, int Y)>();
        var surround = new HashSet<(int Col, int Row)>();
        var coreSet = new HashSet<(int Col, int Row)>(core);

        foreach (var (c, r) in core)
        {
            if (c == 0 || r == 0 || c + 1 == cols || r + 1 == rows)
                return null;
            if (flowers is not null && flowers[r, c])
                return null;

            surround.Add((c, r));
            foreach (var (dx, dy) in FourDirs)
                surround.Add((c + dx, r + dy));

            int y0 = r * scale;
            int x0 = c * scale;
            for (int j = y0; j < y0 + scale; j++)
            {
                for (int i = x0; i < x0 + scale; i++)
                {
                    if (sub[j, i] != 2)
                        continue;
                    subCount++;
                    sumX += i + 0.5;
                    sumY += j + 0.5;
                    foreach (var (dx, dy) in FourDirs)
                    {
                        if (sub[j + dy, i + dx] == 1)
                            margin.Add((i + dx, j + dy));
                    }
                }
            }
        }

        int? elevationTier = null;
        double delta = 0;
        double minElev = double.PositiveInfinity;
        double maxElev = double.NegativeInfinity;
        int support = 0;

        foreach (var (c, r) in surround)
        {
            if (fused.CoastGround[r, c] != GameCacheTerrainFuser.ZoneGrass ||
                fused.InlandWaterMask[r, c] ||
                (coast is not null && (coast.Ocean[r, c] || coast.DockMask[r, c] || coast.ShallowShoal[r, c])) ||
                (cliff is not null && cliff[r, c]) ||
                (farmland is not null && farmland[r, c]) ||
                (spouts is not null && spouts[r, c]))
            {
                return null;
            }

            delta += Math.Max(0.0, fused.Nav.Coverage[r, c] - surface1[r, c]);

            if (coreSet.Contains((c, r)))
                continue;

            bool walkable = fused.Nav.Coverage[r, c] >= 0.45f &&
                            (fused.PhysicalColliderMask is null || !fused.PhysicalColliderMask[r, c]);
            if (!walkable)
                continue;

            int tier = fused.LandElevationGrid[r, c];
            if (elevationTier.HasValue && elevationTier.Value != tier)
                return null;
            elevationTier = tier;
            support++;

            float elev = fused.Nav.Height[r, c];
            if (float.IsFinite(elev))
            {
                minElev = Math.Min(minElev, elev);
                maxElev = Math.Max(maxElev, elev);
            }
        }

        if (elevationTier is not int resolvedTier || support < 3 || subCount < 2 || delta <= 0.02)
            return null;
        if (double.IsFinite(minElev) && double.IsFinite(maxElev) && (maxElev - minElev) > 0.25)
            return null;
        if (margin.Count == 0 && delta < 0.08)
            return null;

        double centerCol = sumX / subCount / scale;
        double centerRow = sumY / subCount / scale;
        int anchorCol = Math.Clamp((int)Math.Floor(centerCol), 0, cols - 1);
        int anchorRow = Math.Clamp((int)Math.Floor(centerRow), 0, rows - 1);
        double confidence = Math.Clamp(0.45 + 0.15 * Math.Min(1.0, delta) + 0.10 * Math.Min(1.0, margin.Count / 8.0), 0.0, 1.0);

        return new IslandTreeAnchor(anchorCol, anchorRow, centerCol, centerRow, resolvedTier, confidence);
    }

    public static (IReadOnlyList<IslandFishingSpot> Coastal, IReadOnlyList<IslandFishingSpot> Inland) ExtractFishingSpots(
        GameCacheFusionResult fused,
        IslandCoastGeometry coast,
        IReadOnlyList<WaterBodyDiagnostic>? waterBodies = null)
    {
        int rows = fused.InlandWaterMask.GetLength(0);
        int cols = fused.InlandWaterMask.GetLength(1);
        var nav = fused.Nav;
        fused.Layers.TryGetValue("Cliff", out var cliff);
        fused.Layers.TryGetValue("Beach", out var beachLayer);
        fused.Layers.TryGetValue("SeaCatchingArea", out var seaCatchingLayer);
        fused.Layers.TryGetValue("Fishing", out var fishingLayer);
        bool hasFishingLayer = fused.Snapshot.LayerPaths.ContainsKey("Fishing") && fishingLayer is not null;
        var colliders = fused.PhysicalColliderMask;
        var spouts = fused.WaterfallSpoutMask;

        bool IsWalkableDry(int c, int r)
        {
            if ((uint)c >= (uint)cols || (uint)r >= (uint)rows) return false;
            if (coast.Ocean[r, c] || coast.DockMask[r, c] || fused.InlandWaterMask[r, c]) return false;
            if (cliff is not null && cliff[r, c]) return false;
            if (spouts is not null && spouts[r, c]) return false;
            if (!float.IsFinite(nav.Height[r, c])) return false;
            if (nav.Coverage[r, c] < 0.70f) return false;
            if (nav.Surface1Coverage is not null && nav.Surface1Coverage[r, c] < 0.35f) return false;
            if (colliders is not null && colliders[r, c] &&
                (nav.Coverage[r, c] < 0.75f || (nav.Surface1Coverage is not null && nav.Surface1Coverage[r, c] < 0.50f)))
                return false;
            return true;
        }

        bool IsCoastalBand(int c, int r) =>
            coast.ShallowShoal[r, c] ||
            fused.CoastGround[r, c] == GameCacheTerrainFuser.ZoneBeach ||
            (beachLayer is not null && beachLayer[r, c]) ||
            (seaCatchingLayer is not null && seaCatchingLayer[r, c]);

        bool hasExplicitCoastalBand = false;
        for (int r = 0; r < rows && !hasExplicitCoastalBand; r++)
            for (int c = 0; c < cols; c++)
                if (IsCoastalBand(c, r)) { hasExplicitCoastalBand = true; break; }

        // 1. Continuous coastal fishing contour hugging deep ocean (matching CoastContour.Trace).
        var coastal = new List<IslandFishingSpot>();
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                if (!IsWalkableDry(c, r))
                    continue;
                if (hasExplicitCoastalBand && !IsCoastalBand(c, r))
                    continue;

                foreach (var (dx, dy) in CoastNeighbors)
                {
                    int nx = c + dx;
                    int ny = r + dy;
                    if ((uint)nx >= (uint)cols || (uint)ny >= (uint)rows || !coast.Ocean[ny, nx])
                        continue;

                    // Skip 2nd row if the cell closer to the ocean is already a valid coastal spot.
                    if (Math.Abs(dx) + Math.Abs(dy) > 1)
                    {
                        bool closerX = dx != 0 && IsWalkableDry(c + Math.Sign(dx), r) && (!hasExplicitCoastalBand || IsCoastalBand(c + Math.Sign(dx), r));
                        bool closerY = dy != 0 && IsWalkableDry(c, r + Math.Sign(dy)) && (!hasExplicitCoastalBand || IsCoastalBand(c, r + Math.Sign(dy)));
                        if (closerX || closerY)
                            break;
                    }

                    coastal.Add(new IslandFishingSpot(c, r, fused.LandElevationGrid[r, c], IsCoast: true));
                    break;
                }
            }
        }

        // 2. Inland lake/pond fishing banks within radius 2 (matching LakeStandGenerator.Lakes & NearbyBanks).
        var inlandMask = new bool[rows, cols];
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
                if (fused.InlandWaterMask[r, c] && !coast.Ocean[r, c] && (spouts is null || !spouts[r, c]))
                    inlandMask[r, c] = true;

        var visitedWater = new bool[rows, cols];
        var inlandSet = new HashSet<(int Col, int Row)>();
        var inland = new List<IslandFishingSpot>();
        var lakeQueue = new Queue<(int Col, int Row)>();

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                if (!inlandMask[r, c] || visitedWater[r, c])
                    continue;

                int waterTier = fused.WaterElevationGrid[r, c];
                var body = new List<(int Col, int Row)>();
                visitedWater[r, c] = true;
                lakeQueue.Enqueue((c, r));
                while (lakeQueue.TryDequeue(out var wp))
                {
                    body.Add(wp);
                    foreach (var (dx, dy) in FourDirs)
                    {
                        int nx = wp.Col + dx;
                        int ny = wp.Row + dy;
                        if ((uint)nx < (uint)cols && (uint)ny < (uint)rows &&
                            inlandMask[ny, nx] && !visitedWater[ny, nx] &&
                            fused.WaterElevationGrid[ny, nx] == waterTier)
                        {
                            visitedWater[ny, nx] = true;
                            lakeQueue.Enqueue((nx, ny));
                        }
                    }
                }

                if (hasFishingLayer && fishingLayer is not null)
                {
                    bool bodyHasFish = false;
                    foreach (var (wc, wr) in body)
                    {
                        if (fishingLayer[wr, wc])
                        {
                            bodyHasFish = true;
                            break;
                        }
                    }
                    if (!bodyHasFish)
                        continue;
                }

                // Collect walkable dry banks within radius 2 (x^2 + y^2 <= 4).
                var candidates = new HashSet<(int Col, int Row)>();
                foreach (var (wc, wr) in body)
                {
                    for (int dy = -2; dy <= 2; dy++)
                    {
                        for (int dx = -2; dx <= 2; dx++)
                        {
                            if (dx * dx + dy * dy > 4)
                                continue;
                            int bx = wc + dx;
                            int by = wr + dy;
                            if (IsWalkableDry(bx, by))
                                candidates.Add((bx, by));
                        }
                    }
                }

                if (candidates.Count == 0)
                    continue;

                // Keep only banks on the lowest accessible terrace within MaxBankRiseM of that terrace's bank rim.
                int minTier = candidates.Min(p => fused.LandElevationGrid[p.Row, p.Col]);
                var tierBanks = candidates.Where(p => fused.LandElevationGrid[p.Row, p.Col] == minTier).ToList();
                double minHeight = tierBanks.Min(p => (double)nav.Height[p.Row, p.Col]);

                foreach (var (bx, by) in tierBanks)
                {
                    if ((nav.Height[by, bx] - minHeight) >= MaxBankRiseM)
                        continue;

                    // Keep only front-most bank ring: cells directly 4-adjacent to water, or 2nd-row cells
                    // whose immediate water-side neighbor is blocked/cliff (unsupported lip).
                    bool touchesWaterDirectly = false;
                    bool hasCloserBank = false;
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            if (dx == 0 && dy == 0) continue;
                            int nx = bx + dx;
                            int ny = by + dy;
                            if ((uint)nx >= (uint)cols || (uint)ny >= (uint)rows) continue;
                            if (Math.Abs(dx) + Math.Abs(dy) == 1 && inlandMask[ny, nx])
                                touchesWaterDirectly = true;
                        }
                    }

                    if (!touchesWaterDirectly)
                    {
                        // Check if any 4-neighbor is already a valid bank touching water directly.
                        foreach (var (dx, dy) in FourDirs)
                        {
                            int mx = bx + dx;
                            int my = by + dy;
                            if (!candidates.Contains((mx, my))) continue;
                            foreach (var (wx, wy) in FourDirs)
                            {
                                int tx = mx + wx;
                                int ty = my + wy;
                                if ((uint)tx < (uint)cols && (uint)ty < (uint)rows && inlandMask[ty, tx])
                                {
                                    hasCloserBank = true;
                                    break;
                                }
                            }
                            if (hasCloserBank) break;
                        }
                    }

                    if (!hasCloserBank && inlandSet.Add((bx, by)))
                        inland.Add(new IslandFishingSpot(bx, by, minTier, IsCoast: false));
                }
            }
        }

        return (coastal, inland);
    }
}
