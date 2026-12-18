using System;
using System.Collections.Generic;
using System.Linq;
using BetterPetitPlanet.GameTask.MapScanner;
using BetterPetitPlanet.GameTask.MapScanner.Reconstruct;
using OpenCvSharp;

using BetterPetitPlanet.GameTask.MapScanner.Navigation;

namespace BetterPetitPlanet.Test.MapScanner;

public sealed record NavigationDiagnosticSummary(
    string Uid,
    string MapKeyPrefix,
    int Rows,
    int Cols,
    bool UsedUblk,
    bool SkippedStaleUblk,
    int WalkableCells,
    int WaterCells,
    int HardColliderCells,
    int Surface1ClearanceCells,
    int FlowerCells,
    int SoftBufferCells,
    int FurniturePriorCells,
    int FalseHardOnFlowerCells,
    int FalseHardOnBufferCells,
    int WaterBodyCount,
    int ReachableStandCount,
    int JumpEdgePairCount,
    int PlannedTourLegs);

/// <summary>
/// Renders offline/Lab navigation perception overlays showing dual-surface 5cm obstacles
/// (red Surface_0 hard collision, pink Surface_1 soft clearance), furniture priors, passable flowers,
/// clustered inland water bodies, safe shoreline standpoints with facing vectors, 0.6m jump edges,
/// and optional planned pond patrol routes.
/// </summary>
public static class NavigationDiagnosticsRenderer
{
    public static (Mat Image, NavigationDiagnosticSummary Summary) Render(
        OfflineNavigationMap map,
        IReadOnlyList<WaterBody> waterBodies,
        IReadOnlyList<PondLeg>? tour = null,
        GridCell? startCell = null,
        int scale = 8)
    {
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(waterBodies);

        var topology = map.Topology;
        var perception = map.Perception ?? throw new ArgumentException("OfflineNavigationMap requires RichCachePerception.", nameof(map));
        var terrain = map.Terrain;
        var nav = map.Nav;

        int rows = topology.Rows;
        int cols = topology.Cols;
        int headerH = 64;
        int mapW = cols * scale;
        int mapH = rows * scale;
        var img = new Mat(headerH + mapH, mapW, MatType.CV_8UC3, new Scalar(24, 26, 32));

        int waterCells = 0, hardCells = 0, s1Cells = 0, flowerCells = 0, bufferCells = 0, furnitureCells = 0;
        int falseHardFlowers = 0, falseHardBuffers = 0;
        var jumpEdges = new List<NavigationEdge>();

        // 1. Base terrain, elevation tiers, furniture priors, passable flowers
        for (int r = 0; r < rows; r++)
        {
            int y0 = headerH + r * scale;
            for (int c = 0; c < cols; c++)
            {
                int x0 = c * scale;
                var cell = new GridCell(c, r);
                var raw = topology.GetRawEvidence(cell);

                bool isWater = perception.InlandWater[r, c];
                bool isHard = perception.HardColliders[r, c];
                bool isS1 = perception.Surface1Clearance is not null && perception.Surface1Clearance[r, c];
                bool isFlower = perception.Flowers[r, c];
                bool isBuffer = perception.SoftBuffers[r, c];
                bool isFurniture = perception.FurniturePriors[r, c];

                if (isWater) waterCells++;
                if (isHard) hardCells++;
                if (isS1) s1Cells++;
                if (isFlower) flowerCells++;
                if (isBuffer) bufferCells++;
                if (isFurniture) furnitureCells++;
                if (raw.Flags == 16 && raw.Coverage >= 0.99f && isHard) falseHardFlowers++;
                if (raw.Flags == 8 && raw.Coverage >= 0.99f && isHard) falseHardBuffers++;

                byte zone = map.CoastGround is not null
                    ? map.CoastGround[r, c]
                    : terrain is not null
                        ? terrain.TerrainGrid[r, c] switch
                        {
                            0 => GameCacheTerrainFuser.ZoneSea,
                            2 => GameCacheTerrainFuser.ZoneBeach,
                            _ => GameCacheTerrainFuser.ZoneGrass,
                        }
                        : GameCacheTerrainFuser.ZoneGrass;

                bool isCliff = terrain is not null && terrain.CliffMaskGrid[r, c] != 0;

                Scalar fill;
                if (zone == GameCacheTerrainFuser.ZoneSea)
                {
                    fill = new Scalar(128, 86, 34); // ocean blue
                }
                else if (zone == GameCacheTerrainFuser.ZoneBeach)
                {
                    fill = new Scalar(152, 212, 232); // beach sand
                }
                else if (isWater)
                {
                    fill = new Scalar(235, 160, 48); // inland water cyan-blue
                }
                else if (isCliff)
                {
                    fill = new Scalar(58, 56, 74); // cliff wall dark slate
                }
                else if (isFlower)
                {
                    fill = new Scalar(198, 128, 198); // walkable flower orchid
                }
                else if (isFurniture)
                {
                    fill = new Scalar(68, 178, 224); // soft furniture prior amber (cost=6)
                }
                else if (topology.IsWalkable(cell))
                {
                    int layer = topology.GetCell(cell)!.Layer;
                    fill = layer switch
                    {
                        0 => new Scalar(88, 146, 82),
                        1 => new Scalar(74, 162, 74),
                        2 => new Scalar(60, 178, 68),
                        3 => new Scalar(52, 194, 78),
                        _ => new Scalar(68, 210, 108),
                    };
                }
                else
                {
                    fill = new Scalar(48, 54, 52); // non-walkable / unwalkable gap
                }

                img[new Rect(x0, y0, scale, scale)].SetTo(fill);

                // Collect unique undirected jump step pairs (South and East neighbors)
                foreach (var edge in topology.GetEdges(cell))
                {
                    if (edge.Kind == NavigationEdgeKind.Jump &&
                        (edge.To.Col > cell.Col || edge.To.Row > cell.Row))
                    {
                        jumpEdges.Add(edge);
                    }
                }
            }
        }

        // 2. Overlay 5cm sub-cell dual-surface obstacles:
        //    Surface_0 holes -> bright RED; Surface_1-only clearance -> bright PINK
        OverlayDualSurfaceObstacles(img, perception, nav, headerH, scale);

        // 3. 16x16 chunk grid and labels
        int chunkStep = MapChunkGridDetector.ChunkSize * scale;
        for (int cx = 0; cx <= cols / MapChunkGridDetector.ChunkSize; cx++)
        {
            int x = Math.Min(cx * chunkStep, mapW - 1);
            Cv2.Line(img, new Point(x, headerH), new Point(x, headerH + mapH - 1), new Scalar(64, 72, 82), 1);
            if (cx < cols / MapChunkGridDetector.ChunkSize)
            {
                Cv2.PutText(img, (cx + 1).ToString(), new Point(x + 4, headerH + 15),
                    HersheyFonts.HersheySimplex, 0.42, new Scalar(216, 226, 236), 1, LineTypes.AntiAlias);
            }
        }
        for (int cy = 0; cy <= rows / MapChunkGridDetector.ChunkSize; cy++)
        {
            int y = headerH + Math.Min(cy * chunkStep, mapH - 1);
            Cv2.Line(img, new Point(0, y), new Point(mapW - 1, y), new Scalar(64, 72, 82), 1);
            if (cy < rows / MapChunkGridDetector.ChunkSize)
            {
                char rowChar = (char)('A' + (cy % 26));
                Cv2.PutText(img, rowChar.ToString(), new Point(4, y + 28),
                    HersheyFonts.HersheySimplex, 0.42, new Scalar(216, 226, 236), 1, LineTypes.AntiAlias);
            }
        }

        Point CellCenter(GridCell cell) => new(cell.Col * scale + scale / 2, headerH + cell.Row * scale + scale / 2);

        // 4. Draw 0.6m jump edges in vivid yellow
        foreach (var edge in jumpEdges)
        {
            var p0 = CellCenter(edge.From);
            var p1 = CellCenter(edge.To);
            Cv2.Line(img, p0, p1, new Scalar(20, 240, 255), Math.Max(2, scale / 3), LineTypes.AntiAlias);
        }

        // 5. Draw clustered water body labels and safe shoreline standpoints with facing arrows
        int totalStands = 0;
        foreach (var body in waterBodies)
        {
            totalStands += body.Stands.Count;
            foreach (var stand in body.Stands)
            {
                var p = CellCenter(stand.Cell);
                var tip = new Point(
                    p.X + (int)Math.Round(stand.Facing.Col * scale * 0.55),
                    p.Y + (int)Math.Round(stand.Facing.Row * scale * 0.55));
                Cv2.Circle(img, p, Math.Max(2, scale / 3), new Scalar(245, 255, 245), -1, LineTypes.AntiAlias);
                Cv2.ArrowedLine(img, p, tip, new Scalar(80, 255, 160), 1, LineTypes.AntiAlias, 0, 0.45);
            }

            if (body.Water.Count > 0)
            {
                double meanCol = body.Water.Average(w => w.Col);
                double meanRow = body.Water.Average(w => w.Row);
                var center = new Point(
                    (int)Math.Round(meanCol * scale) - 8,
                    headerH + (int)Math.Round(meanRow * scale) + 4);
                Cv2.PutText(img, $"P{body.Id}", center,
                    HersheyFonts.HersheySimplex, 0.42, new Scalar(255, 255, 255), 2, LineTypes.AntiAlias);
                Cv2.PutText(img, $"P{body.Id}", center,
                    HersheyFonts.HersheySimplex, 0.42, new Scalar(30, 34, 42), 1, LineTypes.AntiAlias);
            }
        }

        // 6. Optional planned tour route in bright magenta
        if (tour is not null)
        {
            foreach (var leg in tour)
            {
                foreach (var edge in leg.Path.Edges)
                {
                    var color = edge.Kind == NavigationEdgeKind.Jump
                        ? new Scalar(0, 255, 255)
                        : new Scalar(240, 60, 245);
                    Cv2.Line(img, CellCenter(edge.From), CellCenter(edge.To), color, 2, LineTypes.AntiAlias);
                }
                Cv2.Circle(img, CellCenter(leg.Stand.Cell), Math.Max(4, scale / 2 + 1), new Scalar(255, 255, 255), 2, LineTypes.AntiAlias);
            }
        }

        if (startCell is { } s)
        {
            Cv2.DrawMarker(img, CellCenter(s), new Scalar(255, 255, 255), MarkerTypes.Cross, scale * 2, 2);
        }

        // 7. Header text & legend
        string sourceTag = map.UsedUblk
            ? "NVDB+BTID+UBLK"
            : map.SkippedStaleUblk
                ? "NVDB+BTID (stale UBLK skipped)"
                : "NVDB+BTID";
        string header1 =
            $"RichCache Nav {topology.Scope.Scene}_{topology.Scope.MapId} (UID {topology.Scope.Uid}) [{sourceTag}] | " +
            $"Ponds: {waterBodies.Count} (Stands: {totalStands}) | JumpEdges: {jumpEdges.Count} | Walkable: {topology.WalkableCellCount}";
        string header2 =
            $"Hard(S0 Red): {hardCells} | SoftClear(S1 Pink): {s1Cells} | Furniture(cost=6 Amber): {furnitureCells} | " +
            $"Flowers(f16): {flowerCells} (0-FP={falseHardFlowers == 0}) | Buffers(f8): {bufferCells} (0-FP={falseHardBuffers == 0})";
        string header3 =
            "Legend: [Red]=S0 Hard Collider  [Pink]=S1 Soft Clearance  [Amber]=Furniture Prior  [Orchid]=Flowers  [Blue]=Water  [White/Green->]=Shore Stand  [Yellow]=0.6m Jump Edge  [Magenta]=Tour";

        Cv2.PutText(img, header1, new Point(12, 18), HersheyFonts.HersheySimplex, 0.46, new Scalar(242, 246, 250), 1, LineTypes.AntiAlias);
        Cv2.PutText(img, header2, new Point(12, 38), HersheyFonts.HersheySimplex, 0.42, new Scalar(210, 224, 236), 1, LineTypes.AntiAlias);
        Cv2.PutText(img, header3, new Point(12, 56), HersheyFonts.HersheySimplex, 0.38, new Scalar(182, 196, 210), 1, LineTypes.AntiAlias);

        var summary = new NavigationDiagnosticSummary(
            Uid: topology.Scope.Uid,
            MapKeyPrefix: $"{topology.Scope.Scene}_{topology.Scope.MapId}",
            Rows: rows,
            Cols: cols,
            UsedUblk: map.UsedUblk,
            SkippedStaleUblk: map.SkippedStaleUblk,
            WalkableCells: topology.WalkableCellCount,
            WaterCells: waterCells,
            HardColliderCells: hardCells,
            Surface1ClearanceCells: s1Cells,
            FlowerCells: flowerCells,
            SoftBufferCells: bufferCells,
            FurniturePriorCells: furnitureCells,
            FalseHardOnFlowerCells: falseHardFlowers,
            FalseHardOnBufferCells: falseHardBuffers,
            WaterBodyCount: waterBodies.Count,
            ReachableStandCount: totalStands,
            JumpEdgePairCount: jumpEdges.Count,
            PlannedTourLegs: tour?.Count ?? 0);

        return (img, summary);
    }

    private static void OverlayDualSurfaceObstacles(
        Mat img,
        RichCachePerception perception,
        NavGrid? nav,
        int headerH,
        int scale)
    {
        int rows = perception.HardColliders.GetLength(0);
        int cols = perception.HardColliders.GetLength(1);
        var subMap = nav?.SubcellColliderMap;
        int subScale = nav?.SubcellScale ?? 0;
        var s1Clear = perception.Surface1Clearance;

        if (subMap is not null && subScale > 0)
        {

            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    if (perception.InlandWater[r, c] || perception.Flowers[r, c])
                        continue;

                    bool isHard = perception.HardColliders[r, c];
                    bool isS1 = s1Clear is not null && s1Clear[r, c];
                    if (!isHard && !isS1)
                        continue;

                    int y0 = headerH + r * scale;
                    int x0 = c * scale;
                    int sr0 = r * subScale;
                    int sc0 = c * subScale;

                    for (int py = 0; py < scale; py++)
                    {
                        int sy = sr0 + (py * subScale) / scale;
                        for (int px = 0; px < scale; px++)
                        {
                            int sx = sc0 + (px * subScale) / scale;
                            byte code = subMap[sy, sx];
                            if (code == 2 && isHard)
                            {
                                img.Set(y0 + py, x0 + px, new Vec3b(40, 40, 245)); // bright red = Surface_0 hard collider
                            }
                            else if (code == 1 || (isS1 && code == 0))
                            {
                                img.Set(y0 + py, x0 + px, new Vec3b(212, 122, 255)); // bright pink = Surface_1 soft clearance
                            }
                        }
                    }
                }
            }
            return;
        }

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                if (perception.HardColliders[r, c])
                    img[new Rect(c * scale + 1, headerH + r * scale + 1, Math.Max(1, scale - 2), Math.Max(1, scale - 2))]
                        .SetTo(new Scalar(40, 40, 245));
                else if (s1Clear is not null && s1Clear[r, c])
                    img[new Rect(c * scale + 1, headerH + r * scale + 1, Math.Max(1, scale - 2), Math.Max(1, scale - 2))]
                        .SetTo(new Scalar(212, 122, 255));
            }
        }
    }
}
