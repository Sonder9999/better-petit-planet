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
    string Advice);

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
    string DataSourceNote);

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
    IReadOnlyList<string> AvailableLayers);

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

        var waterBodies = AnalyzeWaterBodies(fused, fishing, cliff);
        var buildings = DetectBuildings(fused, plazaMask, slopeMask, isHexia);
        var bugHabitat = AnalyzeBugHabitat(fused, openArea, riverBank, beach, catching, plazaMask, slopeMask, buildings);

        int validCount = waterBodies.Count(w => w.IsFishingValid);
        int invalidCount = waterBodies.Count - validCount;
        int groundCnt = waterBodies.Count(w => w.Kind == WaterBodyKind.GroundPond);
        int waterfallCnt = waterBodies.Count(w => w.Kind == WaterBodyKind.WaterfallPool);
        int highlandCnt = waterBodies.Count(w => w.Kind == WaterBodyKind.HighlandPond);
        int totalSpawnCells = waterBodies.Sum(w => w.FishingSpawnCells);

        var alerts = new List<string>();
        if (waterBodies.Count == 0)
        {
            alerts.Add("未检测到内陆水体（缺少 RiverBank.bin 或当前岛屿尚未挖池塘/河流）。");
        }
        else if (invalidCount > 0)
        {
            var badChunks = string.Join("、", waterBodies.Where(w => !w.IsFishingValid).Select(w => $"{w.Id}({w.ChunkLabel})"));
            alerts.Add($"发现 {invalidCount} 处水域未生成刷鱼点：{badChunks}。请检查水面是否达到 5×5 或被瀑布落水行占用。");
        }
        else
        {
            alerts.Add($"全部 {validCount} 处内陆水域均已生成有效刷鱼点（共 {totalSpawnCells} 格，平地 {groundCnt} / 瀑布 {waterfallCnt} / 高地 {highlandCnt}）。");
        }

        if (!fused.Snapshot.LayerPaths.ContainsKey("Fishing"))
            alerts.Add("本地缓存中缺少 Fishing.bin，刷鱼点数量可能为 0（请进入自己星球后稍等刷新再读缓存）。");

        if (bugHabitat.PlantArrayCells > 0)
            alerts.Add($"检测到树花/捕虫阵列 {bugHabitat.PlantArrayCells} 格（{bugHabitat.PlantArrayChunks}），岛内剩余平地空地 {bugHabitat.OpenGrassCells} 格（{bugHabitat.OpenGrassPercent:F1}%）。");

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
            AvailableLayers: fused.Snapshot.LayerPaths.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray());
    }

    public static Mat RenderDiagnosticsMap(GameCacheFusionResult fused, IslandDiagnosticsReport report, int scale = 6)
    {
        int rows = fused.InlandWaterMask.GetLength(0);
        int cols = fused.InlandWaterMask.GetLength(1);
        int headerH = 44;
        int mapH = rows * scale;
        int mapW = cols * scale;
        var img = new Mat(headerH + mapH, mapW, MatType.CV_8UC3, new Scalar(26, 28, 34));

        var fishing = GetLayer(fused.Layers, "Fishing", rows, cols);
        var openArea = GetLayer(fused.Layers, "OpenArea", rows, cols);

        // 1. Base terrain, elevation, water, and bug-farm flag=16 overlay
        for (int r = 0; r < rows; r++)
        {
            int y1 = headerH + r * scale;
            for (int c = 0; c < cols; c++)
            {
                int x1 = c * scale;
                byte z = fused.CoastGround[r, c];
                Scalar col;
                if (z == GameCacheTerrainFuser.ZoneSea)
                {
                    col = new Scalar(150, 108, 42);
                }
                else if (z == GameCacheTerrainFuser.ZoneBeach)
                {
                    col = new Scalar(154, 218, 240);
                }
                else if (fused.InlandWaterMask[r, c])
                {
                    int wt = fused.WaterElevationGrid[r, c];
                    col = wt > 0 ? new Scalar(235, 130, 36) : new Scalar(235, 190, 56);
                }
                else
                {
                    int lv = fused.LandElevationGrid[r, c];
                    col = lv switch
                    {
                        0 => new Scalar(118, 176, 104),
                        1 => new Scalar(96, 166, 86),
                        2 => new Scalar(72, 154, 70),
                        3 => new Scalar(52, 136, 58),
                        _ => new Scalar(38, 112, 48),
                    };

                    // Overlay flag=16 (bug farm / tree-flower array) in violet
                    if (fused.Nav.Flags[r, c] == 16)
                        col = new Scalar(220, 96, 150);
                    else if (!openArea[r, c] && fused.Nav.Flags[r, c] == 8 && lv == 0)
                        col = new Scalar(146, 126, 176);
                }

                img[new Rect(x1, y1, scale, scale)].SetTo(col);
            }
        }

        // 2. 16x16 chunk grid and A1..L13 coordinates
        int chunkStep = 16 * scale;
        for (int cx = 0; cx <= cols / 16; cx++)
        {
            int x = Math.Min(cx * chunkStep, mapW - 1);
            Cv2.Line(img, new Point(x, headerH), new Point(x, headerH + mapH - 1), new Scalar(68, 76, 86), 1);
            if (cx < cols / 16)
            {
                Cv2.PutText(img, (cx + 1).ToString(), new Point(x + 4, headerH + 14),
                    HersheyFonts.HersheySimplex, 0.40, new Scalar(220, 230, 240), 1, LineTypes.AntiAlias);
            }
        }
        for (int cy = 0; cy <= rows / 16; cy++)
        {
            int y = headerH + Math.Min(cy * chunkStep, mapH - 1);
            Cv2.Line(img, new Point(0, y), new Point(mapW - 1, y), new Scalar(68, 76, 86), 1);
            if (cy < rows / 16)
            {
                char rowChar = (char)('A' + (cy % 26));
                Cv2.PutText(img, rowChar.ToString(), new Point(4, y + 26),
                    HersheyFonts.HersheySimplex, 0.42, new Scalar(220, 230, 240), 1, LineTypes.AntiAlias);
            }
        }

        // 3. Highlight detected building footprints in warm orange
        foreach (var b in report.Buildings)
        {
            var rect = new Rect(b.WorldCol * scale, headerH + b.WorldRow * scale, b.Width * scale, b.Height * scale);
            Cv2.Rectangle(img, rect, new Scalar(48, 148, 255), 2);
        }

        // 4. Outline each water body (green = valid fish spawn, bright red = 0 spawn warning)
        foreach (var wb in report.WaterBodies)
        {
            var rect = new Rect(wb.WorldCol * scale - 1, headerH + wb.WorldRow * scale - 1, wb.Width * scale + 2, wb.Height * scale + 2);
            Scalar borderCol = wb.IsFishingValid
                ? (wb.Kind == WaterBodyKind.HighlandPond ? new Scalar(120, 245, 130) : new Scalar(90, 235, 195))
                : new Scalar(55, 65, 255);
            Cv2.Rectangle(img, rect, borderCol, 2);

            string tag = wb.IsFishingValid ? wb.Id : $"{wb.Id}!";
            int ty = Math.Max(headerH + 12, rect.Y - 3);
            Cv2.PutText(img, tag, new Point(rect.X, ty),
                HersheyFonts.HersheySimplex, 0.36, borderCol, 1, LineTypes.AntiAlias);
        }

        // 5. Mark exact Fishing.bin spawn centers with bright yellow crosshairs
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                if (!fishing[r, c]) continue;
                int px = c * scale + scale / 2;
                int py = headerH + r * scale + scale / 2;
                Cv2.DrawMarker(img, new Point(px, py), new Scalar(40, 245, 255), MarkerTypes.Cross, Math.Max(7, scale + 2), 2);
            }
        }

        // 6. Header summary & ASCII legend
        string headerText =
            $"Cache {report.MapKeyPrefix} (UID {report.Uid}) | Ponds: {report.ValidFishingBodies}/{report.TotalWaterBodies} OK " +
            $"(Invalid: {report.InvalidFishingBodies}, FishPts: {report.TotalFishingSpawnCells}) | BugFarm(f16): {report.BugHabitat.PlantArrayCells} | Bldgs: {report.Buildings.Count}";
        Cv2.PutText(img, headerText, new Point(12, 18),
            HersheyFonts.HersheySimplex, 0.48, new Scalar(240, 244, 248), 1, LineTypes.AntiAlias);
        Cv2.PutText(img,
            "Legend: [Green]=Valid Pond  [Red !]=0-Spawn Pond  [Yellow +]=Fishing.bin Spawn  [Violet]=Bug/Tree Array(f16)  [Orange]=Building",
            new Point(12, 36),
            HersheyFonts.HersheySimplex, 0.42, new Scalar(190, 200, 212), 1, LineTypes.AntiAlias);

        return img;
    }

    public static string FormatChunkLabel(int row, int col)
    {
        char rowChar = (char)('A' + ((row / 16) % 26));
        int colNum = (col / 16) + 1;
        return $"{rowChar}{colNum}";
    }

    private static List<WaterBodyDiagnostic> AnalyzeWaterBodies(
        GameCacheFusionResult fused,
        bool[,] fishing,
        bool[,] cliff)
    {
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

        ReadOnlySpan<(int Dy, int Dx)> dirs4 = [(-1, 0), (1, 0), (0, -1), (0, 1)];
        int index = 1;
        foreach (var item in rawItems)
        {
            int fishCnt = 0;
            int waterElev = 0;
            bool hasSubmergedDrop = false;
            bool touchesHighCliff = false;
            int clearCells = 0;
            int cMinR = int.MaxValue, cMaxR = int.MinValue, cMinC = int.MaxValue, cMaxC = int.MinValue;

            for (int r = item.Row; r < item.Row + item.Height; r++)
            {
                for (int c = item.Col; c < item.Col + item.Width; c++)
                {
                    if (labels.Get<int>(r, c) != item.Label) continue;
                    waterElev = fused.WaterElevationGrid[r, c];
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
                        if (fused.InlandWaterMask[ny, nx]) continue;
                        if (cliff[ny, nx] || fused.LandElevationGrid[ny, nx] >= waterElev + 2)
                            touchesHighCliff = true;
                    }
                }
            }

            int clearW = clearCells > 0 ? (cMaxC - cMinC + 1) : 0;
            int clearH = clearCells > 0 ? (cMaxR - cMinR + 1) : 0;

            WaterBodyKind kind = waterElev >= 1
                ? WaterBodyKind.HighlandPond
                : (hasSubmergedDrop || touchesHighCliff)
                    ? WaterBodyKind.WaterfallPool
                    : WaterBodyKind.GroundPond;

            string kindLabel = kind switch
            {
                WaterBodyKind.HighlandPond => $"高地水域 ({waterElev + 1}层)",
                WaterBodyKind.WaterfallPool => "瀑布下游水域",
                _ => "平地水域 (1层)",
            };

            bool isValid = fishCnt > 0;
            string statusLabel = isValid ? "正常刷鱼" : "异常：无刷鱼点";
            string advice;
            if (isValid)
            {
                advice = $"已检测到 {fishCnt} 格刷鱼点（净水面 {clearW}×{clearH}）";
            }
            else if (kind == WaterBodyKind.WaterfallPool && (clearW < 5 || clearH < 5))
            {
                advice = $"瀑布落水行占用导致净水面仅 {clearW}×{clearH}（不足 5×5），建议向空旷侧扩挖至少 1 格";
            }
            else if (item.Width < 5 || item.Height < 5)
            {
                advice = $"水面尺寸 {item.Width}×{item.Height} 不足 5×5，不满足游戏刷鱼边距要求";
            }
            else
            {
                advice = "Fishing.bin 未收录此水域，请检查水面连通性/周边障碍或在游戏内重新进出星球刷新";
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
                Advice: advice));
            index++;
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
            string cid;
            int fw, fh;
            if ((cand.W >= 6 || cand.Area >= 21) && i65 < pavilions6x5.Length)
            {
                cid = pavilions6x5[i65++];
                fw = 6; fh = 5;
            }
            else if ((cand.W >= 5 || cand.Area >= 17) && i55 < cabins5x5.Length)
            {
                cid = cabins5x5[i55++];
                fw = 5; fh = 5;
            }
            else if (i54 < cabins5x4.Length)
            {
                cid = cabins5x4[i54++];
                fw = 5; fh = 4;
            }
            else
            {
                continue;
            }

            int ax = Math.Clamp((int)Math.Round(cand.Col + (cand.W - fw) / 2.0), 0, cols - fw);
            int ay = Math.Clamp(cand.Row + cand.H - fh, 0, rows - fh);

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
            int doorEnd = Math.Min(rows, ay + fh + 2);
            for (int r = ay + fh; r < doorEnd && ok; r++)
                for (int c = ax; c < ax + fw; c++)
                    if (fused.InlandWaterMask[r, c] || fused.LandElevationGrid[r, c] != baseElev)
                    { ok = false; break; }

            if (!ok) continue;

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
        int plantCells = 0, openGrassCells = 0, totalGrassCells = 0, rbCells = 0, beachCells = 0, catchCells = 0, obsCells = 0;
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
                if (fused.InlandWaterMask[r, c] || plazaMask[r, c] || slopeMask[r, c] || bldgCover[r, c]) continue;

                if (fused.Nav.Flags[r, c] == 16)
                {
                    flag16Mask[r, c] = true;
                    plantCells++;
                    if (r < minR16) minR16 = r;
                    if (r > maxR16) maxR16 = r;
                    if (c < minC16) minC16 = c;
                    if (c > maxC16) maxC16 = c;
                }
                else if (openArea[r, c])
                {
                    openGrassCells++;
                }
                else if (fused.Nav.Flags[r, c] == 8 || float.IsNaN(fused.Nav.Height[r, c]) || fused.Nav.Coverage[r, c] < 0.35f)
                {
                    obsCells++;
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
            ? $"已识别 {zoneCount} 处树花/捕虫阵列（共 {plantCells} 格，集中于 {chunkSpan}）；岛内剩余平地空地占比 {openPct:F1}%（空地越少越利于挂机捕虫场聚怪）。"
            : $"未检测到成规模树花捕虫阵（flag=16 仅 {plantCells} 格）；当前开阔草地 {openGrassCells} 格（{openPct:F1}%）、河岸带 {rbCells} 格、沙滩带 {beachCells} 格。";

        return new BugHabitatSummary(
            PlantArrayCells: plantCells,
            PlantArrayZoneCount: zoneCount,
            PlantArrayChunks: chunkSpan,
            OpenGrassCells: openGrassCells,
            OpenGrassPercent: Math.Round(openPct, 1),
            RiverBankCells: rbCells,
            BeachCells: beachCells,
            SeaCatchingCells: catchCells,
            ObstacleFenceCells: obsCells,
            Advice: advice,
            DataSourceNote: "说明：游戏本地缓存无独立 BugSpawn.bin，以上由 Navmesh(flag=16/8) 与 BTID(OpenArea/RiverBank/Beach) 推导。");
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
