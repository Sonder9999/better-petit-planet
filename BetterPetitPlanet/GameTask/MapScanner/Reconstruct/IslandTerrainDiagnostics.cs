using System;
using System.Collections.Generic;
using System.Linq;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.MapScanner.Reconstruct;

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
    string KindLabel,
    string StatusLabel,
    string Advice,
    bool HasWaterfallSpout = false,
    bool UsesUblkDimensions = false);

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
    string Advice,
    string DataSourceNote,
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
    string Uid,
    string MapKeyPrefix,
    string NavmeshName,
    bool IsHexiaAligned,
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
    IReadOnlyList<string> Alerts,
    IReadOnlyList<string> AvailableLayers,
    bool HasUblkTerrain = false,
    int RoadCells = 0,
    int PhysicalColliderCells = 0)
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
public static class IslandTerrainDiagnostics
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
        int invalidCount = waterBodies.Count - validCount;
        int groundCnt = waterBodies.Count(w => w.Kind == WaterBodyKind.GroundPond);
        int waterfallCnt = waterBodies.Count(w => w.Kind == WaterBodyKind.WaterfallPool);
        int highlandCnt = waterBodies.Count(w => w.Kind == WaterBodyKind.HighlandPond);
        int totalSpawnCells = waterBodies.Sum(w => w.FishingSpawnCells);

        bool hasUblk = fused.Ublk is not null && fused.Ublk.ChunkCount > 0;
        var alerts = new List<string>();
        if (waterBodies.Count == 0)
        {
            alerts.Add("未检测到内陆水体（缺少 RiverBank.bin / UBLK 或当前岛屿尚未挖池塘/河流）。");
        }
        else if (invalidCount > 0)
        {
            var badChunks = string.Join("、", waterBodies.Where(w => !w.IsFishingValid).Select(w => $"{w.Id}({w.ChunkLabel} {w.Width}×{w.Height})"));
            string unitNote = hasUblk ? "UBLK 地形格" : "BTID 格";
            alerts.Add($"发现 {invalidCount} 处水域 Fishing.bin 无刷鱼点：{badChunks}（按{unitNote}量测；瀑布下水池常因崖壁落水占用或连通性影响刷鱼）。");
        }
        else
        {
            alerts.Add($"全部 {validCount} 处内陆水域均已生成有效刷鱼点（共 {totalSpawnCells} 格，平地 {groundCnt} / 瀑布 {waterfallCnt} / 高地 {highlandCnt}）。");
        }

        if (!fused.Snapshot.LayerPaths.ContainsKey("Fishing"))
            alerts.Add("本地缓存中缺少 Fishing.bin，刷鱼点数量可能为 0（请进入自己星球后稍等刷新再读缓存）。");

        if (hasUblk)
        {
            int roadTypes = fused.Ublk!.RoadMaterialCounts.Count;
            alerts.Add($"已加载 SceneUgcCache (UBLK)：精确还原 {fused.Ublk.ChunkCount} 个区块地形/水体顶点，识别 {fused.RoadCells} 格铺装路面（{roadTypes} 种材质）。");
        }

        if (bugHabitat.PlantArrayCells > 0)
        {
            alerts.Add($"检测到可穿过花朵/种植区 {bugHabitat.PlantArrayCells} 格（{bugHabitat.PlantArrayChunks}，无物理碰撞），另检出硬碰撞障碍（树干/围栏/摆件）{bugHabitat.PhysicalColliderCells} 格，剩余空地 {bugHabitat.OpenGrassCells} 格（{bugHabitat.OpenGrassPercent:F1}%）。");
        }

        var availableLayers = fused.Snapshot.LayerPaths.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
        if (hasUblk) availableLayers.Add("UBLK(SceneUgcCache)");

        return new IslandDiagnosticsReport(
            Uid: fused.Uid,
            MapKeyPrefix: fused.Snapshot.MapKey.Prefix,
            NavmeshName: fused.NavmeshName,
            IsHexiaAligned: isHexia,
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
            Alerts: alerts,
            AvailableLayers: availableLayers,
            HasUblkTerrain: hasUblk,
            RoadCells: fused.RoadCells,
            PhysicalColliderCells: bugHabitat.PhysicalColliderCells)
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

        bool usesUblk = fused.Ublk is not null && fused.Ublk.ChunkCount > 0;
        var spouts = fused.WaterfallSpoutMask;
        ReadOnlySpan<(int Dy, int Dx)> dirs4 = [(-1, 0), (1, 0), (0, -1), (0, 1)];
        int index = 1;
        var invalidLabels = new bool[num];
        var elevationCounts = new Dictionary<int, int>();
        foreach (var item in rawItems)
        {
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

            string kindLabel = kind switch
            {
                WaterBodyKind.HighlandPond => hasWaterfallSpout ? $"高地水域 ({waterElev + 1}层·瀑布源)" : $"高地水域 ({waterElev + 1}层)",
                WaterBodyKind.WaterfallPool => "瀑布下游水域",
                _ => "平地水域 (1层)",
            };

            bool isValid = fishCnt > 0;
            invalidLabels[item.Label] = !isValid;
            string statusLabel = isValid ? "正常刷鱼" : "异常：无刷鱼点";
            string dimTag = usesUblk ? "UBLK 地形格" : "BTID 格";
            string advice;
            if (isValid)
            {
                advice = $"已检测到 {fishCnt} 格刷鱼点（{dimTag} {item.Width}×{item.Height}）";
            }
            else if (kind == WaterBodyKind.WaterfallPool)
            {
                advice = usesUblk
                    ? $"连接瀑布出水口，实测池面 {item.Width}×{item.Height}（受崖壁水幕占用且 Fishing.bin 为 0，建议向空旷侧扩挖后进出星球复测）"
                    : $"瀑布落水行占用导致净水面 {clearW}×{clearH} 且 Fishing.bin 为 0，建议向空旷侧扩挖后复测";
            }
            else
            {
                advice = $"实测 {item.Width}×{item.Height}（{dimTag}）但 Fishing.bin 为 0，请检查水面尺寸、连通性或重新进出星球刷新";
            }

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
                KindLabel: kindLabel,
                StatusLabel: statusLabel,
                Advice: advice,
                HasWaterfallSpout: hasWaterfallSpout,
                UsesUblkDimensions: usesUblk));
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

    private static List<DetectedBuildingFootprint> DetectBuildings(
        GameCacheFusionResult fused,
        bool[,] plazaMask,
        bool[,] slopeMask,
        bool isHexia)
    {
        int rows = fused.InlandWaterMask.GetLength(0);
        int cols = fused.InlandWaterMask.GetLength(1);
        int minRow = isHexia ? HexiaOffsetY : 0;
        int maxRow = isHexia ? Math.Min(rows, HexiaOffsetY + HexiaHeight) : Math.Min(rows, 160);
        int minCol = isHexia ? HexiaOffsetX : 0;
        int maxCol = isHexia ? Math.Min(cols, HexiaOffsetX + HexiaWidth) : cols;

        using var waterMat = BoolToMat(fused.InlandWaterMask);
        using var box3 = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        using var waterDil = new Mat();
        Cv2.Dilate(waterMat, waterDil, box3);

        var nvHole = new bool[rows, cols];
        for (int r = minRow; r < maxRow; r++)
        {
            for (int c = minCol; c < maxCol; c++)
            {
                if (fused.CoastGround[r, c] != GameCacheTerrainFuser.ZoneGrass) continue;
                if (fused.InlandWaterMask[r, c] || waterDil.Get<byte>(r, c) > 0 || plazaMask[r, c] || slopeMask[r, c]) continue;
                if (float.IsNaN(fused.Nav.Height[r, c]) || fused.Nav.Coverage[r, c] < 0.35f)
                    nvHole[r, c] = true;
            }
        }

        string[] cabins5x4 =
        [
            "building-myhouse",
            "building-forest-cabin",
            "building-orchard-cabin",
            "building-peach-cabin",
            "building-pine-cabin",
            "building-starbay-cabin",
            "building-sunset-cabin",
            "building-wave-cabin",
            "building-boat-cabin",
            "building-fluorite-cabin",
        ];
        string[] cabins5x5 = ["building-bamboo-cabin", "building-plush-cabin"];
        string[] pavilions6x5 = ["facility-pavilion"];
        int i54 = 0, i55 = 0, i65 = 0;

        using var holeMat = BoolToMat(nvHole);
        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        int num = Cv2.ConnectedComponentsWithStats(holeMat, labels, stats, centroids, PixelConnectivity.Connectivity4);

        var candidates = new List<(int Row, int Col, int W, int H, int Area)>();
        for (int lbl = 1; lbl < num; lbl++)
        {
            int x0 = stats.Get<int>(lbl, (int)ConnectedComponentsTypes.Left);
            int y0 = stats.Get<int>(lbl, (int)ConnectedComponentsTypes.Top);
            int bw = stats.Get<int>(lbl, (int)ConnectedComponentsTypes.Width);
            int bh = stats.Get<int>(lbl, (int)ConnectedComponentsTypes.Height);
            int area = stats.Get<int>(lbl, (int)ConnectedComponentsTypes.Area);
            if (area >= 8 && bw >= 3 && bh >= 3)
                candidates.Add((y0, x0, bw, bh, area));
        }

        candidates.Sort((a, b) => a.Row != b.Row ? a.Row.CompareTo(b.Row) : a.Col.CompareTo(b.Col));

        var result = new List<DetectedBuildingFootprint>();
        foreach (var cand in candidates)
        {
            int fw, fh;
            if ((cand.W >= 6 || cand.Area >= 21) && i65 < pavilions6x5.Length)
                (fw, fh) = (6, 5);
            else if ((cand.W >= 5 || cand.Area >= 17) && i55 < cabins5x5.Length)
                (fw, fh) = (5, 5);
            else if (i54 < cabins5x4.Length)
                (fw, fh) = (5, 4);
            else
                continue;

            if (cols < fw || rows < fh + 2) continue;
            int ax = Math.Clamp((int)Math.Round(cand.Col + (cand.W - fw) / 2.0), 0, cols - fw);
            int ay = Math.Clamp(cand.Row + cand.H - fh, 0, rows - fh);
            if (ay + fh + 2 > rows) continue;

            // Require uniform grass & no water under footprint and 2-cell south door strip
            int baseElev = fused.LandElevationGrid[ay, ax];
            bool ok = true;
            for (int r = ay; r < ay + fh && ok; r++)
                for (int c = ax; c < ax + fw; c++)
                    if (fused.CoastGround[r, c] != GameCacheTerrainFuser.ZoneGrass ||
                        fused.InlandWaterMask[r, c] ||
                        fused.LandElevationGrid[r, c] != baseElev)
                    { ok = false; break; }

            if (!ok) continue;
            for (int r = ay + fh; r < ay + fh + 2 && ok; r++)
                for (int c = ax; c < ax + fw; c++)
                    if (fused.InlandWaterMask[r, c] || fused.LandElevationGrid[r, c] != baseElev)
                    { ok = false; break; }

            if (!ok) continue;

            string cid = (fw, fh) switch
            {
                (6, 5) => pavilions6x5[i65++],
                (5, 5) => cabins5x5[i55++],
                _ => cabins5x4[i54++],
            };
            result.Add(new DetectedBuildingFootprint(
                Id: $"cache_bldg_{result.Count + 1:D2}",
                SuggestedCatalogId: cid,
                WorldRow: ay,
                WorldCol: ax,
                Width: fw,
                Height: fh,
                ElevationTier: baseElev,
                ChunkLabel: FormatChunkLabel(ay + fh / 2, ax + fw / 2)));
        }

        return result;
    }

    private static BugHabitatSummary AnalyzeBugHabitat(
        GameCacheFusionResult fused,
        bool[,] openArea,
        bool[,] riverBank,
        bool[,] beach,
        bool[,] catching,
        bool[,] plazaMask,
        bool[,] slopeMask,
        IReadOnlyList<DetectedBuildingFootprint> buildings)
    {
        int rows = fused.InlandWaterMask.GetLength(0);
        int cols = fused.InlandWaterMask.GetLength(1);

        var bldgCover = new bool[rows, cols];
        foreach (var b in buildings)
        {
            int r0 = Math.Max(0, b.WorldRow - 1), r1 = Math.Min(rows, b.WorldRow + b.Height + 2);
            int c0 = Math.Max(0, b.WorldCol - 1), c1 = Math.Min(cols, b.WorldCol + b.Width + 1);
            for (int r = r0; r < r1; r++)
                for (int c = c0; c < c1; c++)
                    bldgCover[r, c] = true;
        }

        var flag16Mask = new bool[rows, cols];
        var flowers = fused.PassableFlowerMask;
        var flowerBuf = fused.FlowerBufferMask;
        var colliders = fused.PhysicalColliderMask;
        var roads = fused.RoadGrid;
        var spouts = fused.WaterfallSpoutMask;

        int plantCells = 0, openGrassCells = 0, totalGrassCells = 0, rbCells = 0, beachCells = 0, catchCells = 0;
        int colliderCells = 0, flowerBufCells = 0, roadCells = 0;
        int minR16 = int.MaxValue, maxR16 = int.MinValue, minC16 = int.MaxValue, maxC16 = int.MinValue;

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                if (beach[r, c]) beachCells++;
                if (catching[r, c]) catchCells++;
                if (fused.CoastGround[r, c] != GameCacheTerrainFuser.ZoneGrass) continue;
                totalGrassCells++;
                if (riverBank[r, c]) rbCells++;
                if (roads is not null && roads[r, c] != 0) roadCells++;
                if (fused.InlandWaterMask[r, c] || (spouts is not null && spouts[r, c]) ||
                    plazaMask[r, c] || slopeMask[r, c] || bldgCover[r, c]) continue;

                bool isFlower = flowers is not null ? flowers[r, c] : (fused.Nav.Flags[r, c] == 16 && fused.Nav.Coverage[r, c] >= 0.35f);
                bool isCollider = colliders is not null
                    ? colliders[r, c]
                    : (float.IsNaN(fused.Nav.Height[r, c]) || fused.Nav.Coverage[r, c] < 0.35f);
                bool isFlowerBuf = flowerBuf is not null ? flowerBuf[r, c] : (!isCollider && fused.Nav.Flags[r, c] == 8);

                if (isFlower)
                {
                    flag16Mask[r, c] = true;
                    plantCells++;
                    if (r < minR16) minR16 = r;
                    if (r > maxR16) maxR16 = r;
                    if (c < minC16) minC16 = c;
                    if (c > maxC16) maxC16 = c;
                }
                else if (isCollider)
                {
                    colliderCells++;
                }
                else if (isFlowerBuf)
                {
                    flowerBufCells++;
                }
                else if (openArea[r, c])
                {
                    openGrassCells++;
                }
            }
        }

        int zoneCount = 0;
        if (plantCells > 0)
        {
            using var f16Mat = BoolToMat(flag16Mask);
            using var k = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(5, 5));
            using var closed = new Mat();
            Cv2.MorphologyEx(f16Mat, closed, MorphTypes.Close, k);
            using var labels = new Mat();
            zoneCount = Math.Max(0, Cv2.ConnectedComponents(closed, labels, PixelConnectivity.Connectivity8) - 1);
        }

        string chunkSpan = plantCells > 0
            ? $"{FormatChunkLabel(minR16, minC16)}~{FormatChunkLabel(maxR16, maxC16)}"
            : "未检测到";
        double openPct = totalGrassCells > 0 ? (openGrassCells * 100.0 / totalGrassCells) : 0.0;

        string advice = plantCells >= 120
            ? $"已识别 {zoneCount} 片可穿过花朵/种植区（共 {plantCells} 格，集中于 {chunkSpan}，对应“花朵附近”刷虫微生境）；硬碰撞障碍（树干/围栏/摆件）{colliderCells} 格，平地空地占比 {openPct:F1}%。"
            : $"可穿过花朵/种植区 {plantCells} 格；硬碰撞障碍（树干/围栏/摆件）{colliderCells} 格，平地空地 {openGrassCells} 格（{openPct:F1}%）、河岸带 {rbCells} 格、沙滩带 {beachCells} 格。";

        return new BugHabitatSummary(
            PlantArrayCells: plantCells,
            PlantArrayZoneCount: zoneCount,
            PlantArrayChunks: chunkSpan,
            OpenGrassCells: openGrassCells,
            OpenGrassPercent: Math.Round(openPct, 1),
            RiverBankCells: rbCells,
            BeachCells: beachCells,
            SeaCatchingCells: catchCells,
            ObstacleFenceCells: colliderCells,
            Advice: advice,
            DataSourceNote: "说明：花朵区由 Navmesh flag=16(无物理挖空) 识别，硬碰撞障碍由 Surface_0(0.13m)/Surface_1(0.20m) 5cm 体素差分识别，flag=8 缓冲带不计入障碍。",
            PhysicalColliderCells: colliderCells,
            PassableFlowerBufferCells: flowerBufCells,
            RoadCells: roadCells);
    }

    public static bool CheckHexiaAlignment(GameCacheFusionResult fused)
    {
        int rows = fused.InlandWaterMask.GetLength(0);
        int cols = fused.InlandWaterMask.GetLength(1);
        if (rows < HexiaOffsetY + HexiaHeight || cols < HexiaOffsetX + HexiaWidth)
            return false;

        // Verify plaza pedestal (~0.60m => tier 1) exists at Hexia's __plaza__ coordinates
        int plazaSamples = 0, plazaTier1 = 0;
        for (int hy = PlazaHexiaY + 2; hy < PlazaHexiaY + PlazaHeight - 2; hy++)
        {
            for (int hx = PlazaHexiaX + 2; hx < PlazaHexiaX + PlazaWidth - 2; hx++)
            {
                int r = HexiaOffsetY + hy;
                int c = HexiaOffsetX + hx;
                if (fused.CoastGround[r, c] != GameCacheTerrainFuser.ZoneGrass) continue;
                plazaSamples++;
                if (fused.LandElevationGrid[r, c] == 1) plazaTier1++;
            }
        }
        if (plazaSamples < 100 || plazaTier1 < plazaSamples * 0.75)
            return false;

        // Verify no inland water or elevated mountain falls outside the 169x140 Hexia frame (excluding southern dock)
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                bool insideHexia = r >= HexiaOffsetY && r < HexiaOffsetY + HexiaHeight &&
                                   c >= HexiaOffsetX && c < HexiaOffsetX + HexiaWidth;
                if (insideHexia) continue;
                if (fused.InlandWaterMask[r, c]) return false;
                // Ignore dock area south of island (r >= 160)
                if (r < 160 && fused.CoastGround[r, c] == GameCacheTerrainFuser.ZoneGrass && fused.LandElevationGrid[r, c] > 0)
                    return false;
            }
        }
        return true;
    }

    internal static bool[,] BuildPlazaMask(int rows, int cols, bool isHexia)
    {
        var mask = new bool[rows, cols];
        if (!isHexia) return mask;
        int r0 = Math.Max(0, HexiaOffsetY + PlazaHexiaY - 1);
        int r1 = Math.Min(rows, HexiaOffsetY + PlazaHexiaY + PlazaHeight + 2);
        int c0 = Math.Max(0, HexiaOffsetX + PlazaHexiaX - 1);
        int c1 = Math.Min(cols, HexiaOffsetX + PlazaHexiaX + PlazaWidth + 2);
        for (int r = r0; r < r1; r++)
            for (int c = c0; c < c1; c++)
                mask[r, c] = true;
        return mask;
    }

    internal static bool[,] BuildSlopeMask(int[,] landElev, bool[,] cliff)
    {
        int rows = landElev.GetLength(0);
        int cols = landElev.GetLength(1);
        using var mat = new Mat(rows, cols, MatType.CV_8UC1);
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
                mat.Set(r, c, (byte)Math.Clamp(landElev[r, c], 0, 255));

        using var box3 = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        using var dil = new Mat();
        using var ero = new Mat();
        Cv2.Dilate(mat, dil, box3);
        Cv2.Erode(mat, ero, box3);

        var slope = new bool[rows, cols];
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
                slope[r, c] = cliff[r, c] || dil.Get<byte>(r, c) != ero.Get<byte>(r, c);
        return slope;
    }

    private static bool[,] GetLayer(IReadOnlyDictionary<string, bool[,]> layers, string name, int rows, int cols) =>
        layers.TryGetValue(name, out var m) ? m : new bool[rows, cols];

    private static Mat BoolToMat(bool[,] mask)
    {
        int rows = mask.GetLength(0);
        int cols = mask.GetLength(1);
        var mat = new Mat(rows, cols, MatType.CV_8UC1);
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
                mat.Set(r, c, mask[r, c] ? (byte)1 : (byte)0);
        return mat;
    }
}
