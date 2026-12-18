using System;
using System.Collections.Generic;
using System.Linq;
using BetterPetitPlanet.GameTask.MapScanner;
using BetterPetitPlanet.GameTask.MapScanner.Navigation;
using BetterPetitPlanet.GameTask.MapScanner.Reconstruct;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Navigation;

/// <summary>
/// Renders a crisp full-island coastal patrol overlay directly from OfflineNavigationMap:
/// ocean, sandy beaches, elevation tiers, inland ponds, red hard colliders, pink building/clearance buffers,
/// vivid orange-red wooden dock exclusion zone (DockMask), runtime dynamic obstacles,
/// magenta closed coastal patrol loop, yellow dock-exit leg (when starting on dock),
/// numbered stops (1..N) with bright cyan sea-facing arrows, and optional live walked trail.
/// </summary>
public static class CoastalPatrolRenderer
{
    public static Mat Render(
        OfflineNavigationMap map,
        CoastalPatrolPlan plan,
        DynamicObstacleStore? dynamicObstacles = null,
        GridCell? currentPlayer = null,
        IReadOnlyList<GridCell>? walkedTrail = null,
        int completedStopCount = 0,
        int? activeStopIndex = null,
        string? subtitleOverride = null,
        int scale = 6)
    {
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(plan);

        var topo = map.Topology;
        var perception = map.Perception;
        var coast = map.Coast;
        var terrain = map.Terrain;
        var blocked = dynamicObstacles?.GetBlockedCells(topo);

        int rows = topo.Rows;
        int cols = topo.Cols;
        int cellPx = Math.Clamp(scale, 4, 12);
        int headerH = 66;
        int imgW = cols * cellPx;
        int imgH = headerH + rows * cellPx;
        var img = new Mat(imgH, imgW, MatType.CV_8UC3, new Scalar(22, 26, 32));

        Point Center(GridCell c) => new(
            c.Col * cellPx + cellPx / 2,
            headerH + c.Row * cellPx + cellPx / 2);

        // 1. Base terrain + hard/soft obstacles + DockMask exclusion zone
        for (int r = 0; r < rows; r++)
        {
            int y0 = headerH + r * cellPx;
            for (int c = 0; c < cols; c++)
            {
                int x0 = c * cellPx;
                var cell = new GridCell(c, r);
                bool isDock = coast is not null && coast.DockMask.Contains(cell);
                bool isOcean = coast is not null && coast.Ocean[r, c];
                bool isShoal = coast is not null && coast.IsShallowShoal(cell);
                bool isInlandWater = perception is not null && perception.InlandWater[r, c];
                bool isHard = perception is not null && perception.HardColliders[r, c];
                bool isDyn = blocked is not null && blocked.Contains(cell);
                bool isBldgRing = perception?.BuildingPerimeter is not null && perception.BuildingPerimeter[r, c];
                bool isCliff = terrain is not null && terrain.CliffMaskGrid[r, c] != 0;

                Scalar fill;
                if (isDock)
                {
                    // Distinct vivid orange-red hatch for excluded wooden dock / ramp + 1.8m safety margin
                    fill = ((r + c) & 1) == 0 ? new Scalar(34, 62, 232) : new Scalar(24, 96, 212);
                }
                else if (isOcean)
                {
                    fill = new Scalar(122, 76, 30); // deep ocean (fish spawn zone)
                }
                else if (isShoal)
                {
                    fill = new Scalar(186, 214, 88); // walkable turquoise shallow reef (SeaCatchingArea)
                }
                else if (isInlandWater)
                {
                    fill = new Scalar(216, 150, 44);
                }
                else if (isDyn)
                {
                    fill = new Scalar(36, 24, 210);
                }
                else if (isHard)
                {
                    fill = new Scalar(48, 50, 214);
                }
                else if (isCliff)
                {
                    fill = new Scalar(52, 54, 68);
                }
                else if (isBldgRing)
                {
                    fill = new Scalar(160, 102, 214);
                }
                else if (terrain is not null && terrain.TerrainGrid[r, c] == 2)
                {
                    fill = new Scalar(142, 198, 224); // dry beach sand
                }
                else if (topo.IsWalkable(cell))
                {
                    int layer = topo.GetCell(cell)!.Layer;
                    fill = layer switch
                    {
                        0 => new Scalar(74, 134, 72),
                        1 => new Scalar(64, 152, 68),
                        2 => new Scalar(56, 170, 64),
                        _ => new Scalar(68, 192, 86),
                    };
                }
                else
                {
                    fill = new Scalar(44, 48, 52);
                }

                img[new Rect(x0, y0, cellPx, cellPx)].SetTo(fill);
            }
        }

        // 2. Subtle 16x16 chunk grid
        int chunkStep = MapChunkGridDetector.ChunkSize * cellPx;
        for (int cx = 0; cx <= cols / MapChunkGridDetector.ChunkSize; cx++)
        {
            int x = Math.Min(cx * chunkStep, imgW - 1);
            Cv2.Line(img, new Point(x, headerH), new Point(x, imgH - 1), new Scalar(56, 64, 74), 1);
        }
        for (int cy = 0; cy <= rows / MapChunkGridDetector.ChunkSize; cy++)
        {
            int y = headerH + Math.Min(cy * chunkStep, imgH - headerH - 1);
            Cv2.Line(img, new Point(0, y), new Point(imgW - 1, y), new Scalar(56, 64, 74), 1);
        }

        // 3. Label the excluded wooden dock zone cleanly if present
        if (coast is not null && coast.DockMask.Count > 0)
        {
            int minDc = coast.DockMask.Min(d => d.Col);
            int maxDc = coast.DockMask.Max(d => d.Col);
            int minDr = coast.DockMask.Min(d => d.Row);
            int maxDr = coast.DockMask.Max(d => d.Row);
            var dockBox = new Rect(
                minDc * cellPx,
                headerH + minDr * cellPx,
                (maxDc - minDc + 1) * cellPx,
                (maxDr - minDr + 1) * cellPx);
            Cv2.Rectangle(img, dockBox, new Scalar(70, 120, 255), 2);
            var labelPt = new Point(
                Math.Clamp(dockBox.X, 6, Math.Max(6, imgW - 160)),
                Math.Clamp(dockBox.Y + dockBox.Height + 14, headerH + 16, imgH - 6));
            Cv2.PutText(img, $"DOCK MASK ({coast.DockMask.Count})", labelPt,
                HersheyFonts.HersheySimplex, 0.42, new Scalar(120, 168, 255), 1, LineTypes.AntiAlias);
        }

        // 4. Planned dock departure leg (yellow dashed) if starting on dock
        if (plan.DockExitPath.Count > 1)
        {
            for (int i = 1; i < plan.DockExitPath.Count; i++)
            {
                Cv2.Line(img, Center(plan.DockExitPath[i - 1]), Center(plan.DockExitPath[i]),
                    new Scalar(36, 236, 255), Math.Max(2, cellPx / 2), LineTypes.AntiAlias);
            }
        }

        // 5. Planned coastal A* loop (vivid magenta; yellow highlight on any 0.6m jump edge)
        int totalLoopEdges = 0;
        int jumpEdges = 0;
        foreach (var leg in plan.Legs)
        {
            foreach (var edge in leg.Edges)
            {
                totalLoopEdges++;
                Scalar color = edge.Kind == NavigationEdgeKind.Jump
                    ? new Scalar(30, 240, 255)
                    : new Scalar(235, 86, 245);
                if (edge.Kind == NavigationEdgeKind.Jump) jumpEdges++;
                Cv2.Line(img, Center(edge.From), Center(edge.To), color, Math.Max(2, cellPx / 3), LineTypes.AntiAlias);
            }
        }

        // 6. Walked trail during live patrol (crisp white)
        if (walkedTrail is not null && walkedTrail.Count > 1)
        {
            for (int i = 1; i < walkedTrail.Count; i++)
            {
                Cv2.Line(img, Center(walkedTrail[i - 1]), Center(walkedTrail[i]),
                    new Scalar(248, 250, 252), Math.Max(2, cellPx / 3), LineTypes.AntiAlias);
            }
        }

        // 7. Numbered coastal stops (1..N) + outward sea-facing arrows (bright cyan)
        double arrowLenPx = Math.Max(14.0, cellPx * 3.0);
        for (int i = 0; i < plan.Stops.Count; i++)
        {
            var stop = plan.Stops[i];
            var p = Center(stop.Cell);
            var (uCol, uRow) = NavigationMath.WorldYawToUnitVector(stop.WaterFacingYawDeg);
            var tip = new Point(
                (int)Math.Round(p.X + uCol * arrowLenPx),
                (int)Math.Round(p.Y + uRow * arrowLenPx));

            Cv2.ArrowedLine(img, p, tip, new Scalar(255, 232, 64), 2, LineTypes.AntiAlias, 0, 0.35);

            bool isDone = i < completedStopCount;
            bool isActive = activeStopIndex.HasValue && i == activeStopIndex.Value;
            Scalar dotColor = isDone
                ? new Scalar(72, 236, 112)
                : isActive
                    ? new Scalar(48, 212, 255)
                    : new Scalar(250, 250, 252);

            int radius = Math.Max(4, cellPx - 1);
            Cv2.Circle(img, p, radius, dotColor, -1, LineTypes.AntiAlias);
            Cv2.Circle(img, p, radius, new Scalar(24, 30, 34), 1, LineTypes.AntiAlias);
            if (isActive)
                Cv2.Circle(img, p, radius + 4, new Scalar(48, 212, 255), 2, LineTypes.AntiAlias);

            // Place stop number slightly inland (opposite sea vector) so it never covers the sea arrow.
            var textPt = new Point(
                Math.Clamp((int)Math.Round(p.X - uCol * (radius + 10) - 6), 4, imgW - 22),
                Math.Clamp((int)Math.Round(p.Y - uRow * (radius + 10) + 4), headerH + 14, imgH - 4));
            Cv2.PutText(img, (i + 1).ToString(), textPt,
                HersheyFonts.HersheySimplex, 0.38, new Scalar(255, 255, 255), 2, LineTypes.AntiAlias);
            Cv2.PutText(img, (i + 1).ToString(), textPt,
                HersheyFonts.HersheySimplex, 0.38, new Scalar(20, 24, 28), 1, LineTypes.AntiAlias);
        }

        // 8. Origin / Loop entry marker (bright green ring) + Live player marker (gold-white diamond)
        var entryPt = Center(plan.LoopEntryCell);
        Cv2.Circle(img, entryPt, Math.Max(7, cellPx + 2), new Scalar(84, 244, 128), 2, LineTypes.AntiAlias);
        if (currentPlayer.HasValue)
        {
            var curPt = Center(currentPlayer.Value);
            Cv2.Circle(img, curPt, Math.Max(5, cellPx), new Scalar(36, 224, 255), -1, LineTypes.AntiAlias);
            Cv2.Circle(img, curPt, Math.Max(6, cellPx + 1), new Scalar(255, 255, 255), 2, LineTypes.AntiAlias);
        }

        // 9. Header summary banner
        Cv2.Rectangle(img, new Rect(0, 0, imgW, headerH), new Scalar(18, 21, 26), -1);
        int dockOverlap = plan.Legs.SelectMany(l => l.Cells).Count(c => coast is not null && coast.DockMask.Contains(c));
        string loopTag = plan.ClosedLoop ? "Closed Loop" : "Open Arc";
        string header1 =
            $"Coastal Patrol ({topo.Scope.Scene}_{topo.Scope.MapId} {cols}x{rows}) | " +
            $"Stops: {plan.Stops.Count} | Loop: {totalLoopEdges} cells ({loopTag}, Jumps: {jumpEdges}) | " +
            $"DockMask: {coast?.DockMask.Count ?? 0} (Overlap: {dockOverlap}) | DynObs: {blocked?.Count ?? 0}";
        string header2 = subtitleOverride ??
            "Orange-Red=DockMask  Magenta=Coastal Loop  CyanArrow=SeaFacing  White/GreenDot=Stops  Yellow=DockExit/Jump  WhiteLine=Walked";

        Cv2.PutText(img, header1, new Point(12, 24),
            HersheyFonts.HersheySimplex, 0.48, new Scalar(240, 244, 248), 1, LineTypes.AntiAlias);
        Cv2.PutText(img, header2, new Point(12, 48),
            HersheyFonts.HersheySimplex, 0.40, new Scalar(178, 194, 206), 1, LineTypes.AntiAlias);

        return img;
    }
}
