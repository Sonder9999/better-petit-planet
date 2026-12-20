using OpenCvSharp;

namespace BetterPetitPlanet.Automation.IslandCache;

public enum WaterBodyKind
{
    GroundPond = 0,
    WaterfallPool = 1,
    HighlandPond = 2,
}

public sealed record WaterBodyDiagnostic(
    string Id,
    string ChunkLabel,
    int WorldRow,
    int WorldCol,
    int Width,
    int Height,
    int TotalCells,
    int ClearWaterCells,
    int ClearWidth,
    int ClearHeight,
    int ElevationTier,
    WaterBodyKind Kind,
    int FishingSpawnCells,
    bool IsFishingValid,
    bool HasWaterfallSpout = false,
    bool UsesUBLKDimensions = false)
{
    internal IReadOnlySet<(int X, int Y)>? ComponentCells { get; init; }
}

public sealed record BugHabitatSummary(
    int PlantArrayCells,
    int PlantArrayZoneCount,
    string PlantArrayChunks,
    int OpenGrassCells,
    double OpenGrassPercent,
    int RiverBankCells,
    int BeachCells,
    int SeaCatchingCells,
    int ObstacleFenceCells,
    int PhysicalColliderCells = 0,
    int PassableFlowerBufferCells = 0,
    int RoadCells = 0);

public sealed record DetectedBuildingFootprint(
    string Id,
    string SuggestedCatalogId,
    int WorldRow,
    int WorldCol,
    int Width,
    int Height,
    int ElevationTier,
    string ChunkLabel);

public sealed record IslandDiagnosticsReport(
    string MapKeyPrefix,
    bool IsHexiaAligned,
    bool HasFishingLayer,
    int TotalWaterBodies,
    int ValidFishingBodies,
    int InvalidFishingBodies,
    int GroundPondCount,
    int WaterfallPoolCount,
    int HighlandPondCount,
    int TotalFishingSpawnCells,
    IReadOnlyList<WaterBodyDiagnostic> WaterBodies,
    BugHabitatSummary BugHabitat,
    IReadOnlyList<DetectedBuildingFootprint> Buildings,
    IReadOnlyList<string> AvailableLayers,
    bool HasUBLKTerrain = false,
    int RoadCells = 0,
    int PhysicalColliderCells = 0,
    IslandFeatureMap? Features = null)
{
    // Keep component membership for the exporter without changing the diagnostics JSON.
    internal bool[,]? InvalidFishingMask { get; init; }
}

/// <summary>
/// Analyzes fused BTID/NVDB island cache data to diagnose fishing water bodies (ground, waterfall,
/// highland), validate exact game-computed fish spawn cells (Fishing.bin), derive bug-farm and
/// habitat zones (Navmesh flag=16/8 + OpenArea/RiverBank/Beach), detect building footprints,
/// and render a chunk-labeled diagnostic PNG map.
/// </summary>
public static partial class IslandTerrainDiagnostics
{
    public const int HexiaWidth = 169;
    public const int HexiaHeight = 140;
    public const int HexiaOffsetX = 15;
    public const int HexiaOffsetY = 23;
    public const int PlazaHexiaX = 79;
    public const int PlazaHexiaY = 64;
    public const int PlazaWidth = 20;
    public const int PlazaHeight = 27;

    private const float SubmergedWaterfallBedMeters = -0.35f;

    public static IslandDiagnosticsReport Analyze(GameCacheFusionResult fused)
    {
        int rows = fused.InlandWaterMask.GetLength(0);
        int cols = fused.InlandWaterMask.GetLength(1);

        var fishing = GetLayer(fused.Layers, "Fishing", rows, cols);
        var openArea = GetLayer(fused.Layers, "OpenArea", rows, cols);
        var riverBank = GetLayer(fused.Layers, "RiverBank", rows, cols);
        var cliff = GetLayer(fused.Layers, "Cliff", rows, cols);
        var beach = GetLayer(fused.Layers, "Beach", rows, cols);
        var catching = GetLayer(fused.Layers, "SeaCatchingArea", rows, cols);

        bool isHexia = CheckHexiaAlignment(fused);
        var plazaMask = BuildPlazaMask(rows, cols, isHexia);
        var slopeMask = BuildSlopeMask(fused.LandElevationGrid, cliff);

        var waterBodies = AnalyzeWaterBodies(fused, fishing, cliff, out var invalidFishingMask);
        var buildings = DetectBuildings(fused, plazaMask, slopeMask, isHexia);
        var bugHabitat = AnalyzeBugHabitat(fused, openArea, riverBank, beach, catching, plazaMask, slopeMask, buildings);

        int validCount = waterBodies.Count(w => w.IsFishingValid);
        int invalidCount = fused.Snapshot.LayerPaths.ContainsKey("Fishing") ? waterBodies.Count - validCount : 0;
        int groundCnt = waterBodies.Count(w => w.Kind == WaterBodyKind.GroundPond);
        int waterfallCnt = waterBodies.Count(w => w.Kind == WaterBodyKind.WaterfallPool);
        int highlandCnt = waterBodies.Count(w => w.Kind == WaterBodyKind.HighlandPond);
        int totalSpawnCells = waterBodies.Sum(w => w.FishingSpawnCells);

        bool hasUBLK = fused.UBLK is not null && fused.UBLK.ChunkCount > 0;
        var availableLayers = fused.Snapshot.LayerPaths.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
        if (hasUBLK) availableLayers.Add("UBLK(SceneUgcCache)");
        var features = IslandFeatureAnalyzer.Analyze(fused, waterBodies);

        return new IslandDiagnosticsReport(
            MapKeyPrefix: fused.Snapshot.MapKey.Prefix,
            IsHexiaAligned: isHexia,
            HasFishingLayer: fused.Snapshot.LayerPaths.ContainsKey("Fishing"),
            TotalWaterBodies: waterBodies.Count,
            ValidFishingBodies: validCount,
            InvalidFishingBodies: invalidCount,
            GroundPondCount: groundCnt,
            WaterfallPoolCount: waterfallCnt,
            HighlandPondCount: highlandCnt,
            TotalFishingSpawnCells: totalSpawnCells,
            WaterBodies: waterBodies,
            BugHabitat: bugHabitat,
            Buildings: buildings,
            AvailableLayers: availableLayers,
            HasUBLKTerrain: hasUBLK,
            RoadCells: fused.RoadCells,
            PhysicalColliderCells: bugHabitat.PhysicalColliderCells,
            Features: features)
        {
            InvalidFishingMask = invalidFishingMask,
        };
    }

    public static Mat RenderDiagnosticsMap(GameCacheFusionResult fused, IslandDiagnosticsReport report, int scale = 6) =>
        IslandDiagnosticsRenderer.RenderDiagnosticsMap(fused, report, scale);

    public static string FormatChunkLabel(int row, int col)
    {
        char rowChar = (char)('A' + ((row / 16) % 26));
        int colNum = (col / 16) + 1;
        return $"{rowChar}{colNum}";
    }

    private static List<WaterBodyDiagnostic> AnalyzeWaterBodies(
        GameCacheFusionResult fused,
        bool[,] fishing,
        bool[,] cliff,
        out bool[,]? invalidFishingMask)
    {
        invalidFishingMask = null;
        int rows = fused.InlandWaterMask.GetLength(0);
        int cols = fused.InlandWaterMask.GetLength(1);
        var list = new List<WaterBodyDiagnostic>();

        using var waterMat = BoolToMat(fused.InlandWaterMask);
        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        int num = Cv2.ConnectedComponentsWithStats(waterMat, labels, stats, centroids, PixelConnectivity.Connectivity4);
        if (num <= 1) return list;

        var rawItems = new List<(int Row, int Col, int Width, int Height, int Area, int Label)>();
        for (int lbl = 1; lbl < num; lbl++)
        {
            int x0 = stats.Get<int>(lbl, (int)ConnectedComponentsTypes.Left);
            int y0 = stats.Get<int>(lbl, (int)ConnectedComponentsTypes.Top);
            int w = stats.Get<int>(lbl, (int)ConnectedComponentsTypes.Width);
            int h = stats.Get<int>(lbl, (int)ConnectedComponentsTypes.Height);
            int area = stats.Get<int>(lbl, (int)ConnectedComponentsTypes.Area);
            rawItems.Add((y0, x0, w, h, area, lbl));
        }

        // Order top-to-bottom (grouped by 4-row bands), then left-to-right for intuitive numbering
        rawItems.Sort((a, b) =>
        {
            int rowDiff = (a.Row / 4).CompareTo(b.Row / 4);
            return rowDiff != 0 ? rowDiff : a.Col.CompareTo(b.Col);
        });

        bool usesUBLK = fused.UBLK is not null && fused.UBLK.ChunkCount > 0;
        var spouts = fused.WaterfallSpoutMask;
        ReadOnlySpan<(int Dy, int Dx)> dirs4 = [(-1, 0), (1, 0), (0, -1), (0, 1)];
        int index = 1;
        var invalidLabels = new bool[num];
        var elevationCounts = new Dictionary<int, int>();
        foreach (var item in rawItems)
        {
            var component = new HashSet<(int, int)>();
            int fishCnt = 0;
            elevationCounts.Clear();
            bool hasSubmergedDrop = false;
            bool touchesHighCliff = false;
            bool hasWaterfallSpout = false;
            int clearCells = 0;
            int cMinR = int.MaxValue, cMaxR = int.MinValue, cMinC = int.MaxValue, cMaxC = int.MinValue;

            for (int r = item.Row; r < item.Row + item.Height; r++)
            {
                for (int c = item.Col; c < item.Col + item.Width; c++)
                {
                    if (labels.Get<int>(r, c) != item.Label) continue;
                    component.Add((c, r));
                    int cellElev = fused.WaterElevationGrid[r, c];
                    elevationCounts[cellElev] = elevationCounts.GetValueOrDefault(cellElev) + 1;
                    if (fishing[r, c]) fishCnt++;

                    float navH = fused.Nav.Height[r, c];
                    bool isSubmergedBed = !float.IsNaN(navH) && navH <= SubmergedWaterfallBedMeters;
                    if (isSubmergedBed)
                    {
                        hasSubmergedDrop = true;
                    }
                    else
                    {
                        clearCells++;
                        if (r < cMinR) cMinR = r;
                        if (r > cMaxR) cMaxR = r;
                        if (c < cMinC) cMinC = c;
                        if (c > cMaxC) cMaxC = c;
                    }

                    foreach (var (dy, dx) in dirs4)
                    {
                        int ny = r + dy, nx = c + dx;
                        if ((uint)ny >= (uint)rows || (uint)nx >= (uint)cols) continue;
                        if (spouts is not null && spouts[ny, nx])
                            hasWaterfallSpout = true;
                        if (fused.InlandWaterMask[ny, nx]) continue;
                        if (cliff[ny, nx] || fused.LandElevationGrid[ny, nx] >= cellElev + 2)
                            touchesHighCliff = true;
                    }
                }
            }

            int clearW = clearCells > 0 ? (cMaxC - cMinC + 1) : 0;
            int clearH = clearCells > 0 ? (cMaxR - cMinR + 1) : 0;

            int waterElev = elevationCounts.MaxBy(pair => pair.Value).Key;
            WaterBodyKind kind = waterElev >= 1
                ? WaterBodyKind.HighlandPond
                : (hasWaterfallSpout || hasSubmergedDrop || touchesHighCliff)
                    ? WaterBodyKind.WaterfallPool
                    : WaterBodyKind.GroundPond;

            bool isValid = fishCnt > 0;
            invalidLabels[item.Label] = !isValid;
            string chunk = FormatChunkLabel(item.Row + item.Height / 2, item.Col + item.Width / 2);
            list.Add(new WaterBodyDiagnostic(
                Id: $"W{index:D2}",
                ChunkLabel: chunk,
                WorldRow: item.Row,
                WorldCol: item.Col,
                Width: item.Width,
                Height: item.Height,
                TotalCells: item.Area,
                ClearWaterCells: clearCells,
                ClearWidth: clearW,
                ClearHeight: clearH,
                ElevationTier: waterElev,
                Kind: kind,
                FishingSpawnCells: fishCnt,
                IsFishingValid: isValid,
                HasWaterfallSpout: hasWaterfallSpout,
                UsesUBLKDimensions: usesUBLK) { ComponentCells = component });
            index++;
        }

        if (fused.Snapshot.LayerPaths.ContainsKey("Fishing") && invalidLabels.Contains(true))
        {
            invalidFishingMask = new bool[rows, cols];
            for (int r = 0; r < rows; r++)
                for (int c = 0; c < cols; c++)
                    invalidFishingMask[r, c] = invalidLabels[labels.Get<int>(r, c)];
        }
        return list;
    }
}
