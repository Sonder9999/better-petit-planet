using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using OpenCvSharp;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Diagnostics;

public sealed record IslandPreview(int? Layer = null, bool Fishing = true, bool Trees = true,
    bool Trail = true, int Size = 900);
internal readonly record struct TrailPoint(GridPoint Point, int Layer);

public sealed record ObservedFixMarker(
    long Seq,
    GridPoint? Predicted,
    GridPoint Observed,
    int Layer,
    double ErrorCells,
    FixReason Reason);

public sealed record MinimapSnapshot(
    MapKey Map,
    GridSpec Spec,
    Atlas? Atlas,
    long Seq,
    TwinFrame Pose,
    int DisplayLayer,
    ImmutableArray<GridPoint> PlannedPath,
    ImmutableArray<GridPoint> PredictedTrail,
    ImmutableArray<ObservedFixMarker> ObservedFixes,
    ImmutableHashSet<CellId> HardObstacles,
    ImmutableDictionary<CellId, double> SoftObstacles,
    ImmutableArray<CellId> StepCells,
    string NextAnchorReason,
    int MapOpens,
    string StatusText);

/// <summary>
/// Immutable minimap view renderer (Section 4.5).
/// Fixed north-up orientation, uniform aspect scaling, optional Atlas alignment,
/// distinct planned dashed line, predicted solid trail, discrete observed markers with
/// deviation vectors & error rings, and dynamic obstacles.
/// </summary>
public sealed class MinimapRenderer
{
    private static readonly Scalar BgDark = new(24, 22, 20);
    private static readonly Scalar CellClear = new(56, 62, 54);
    private static readonly Scalar CellBuffer = new(52, 70, 74);
    private static readonly Scalar CellWater = new(96, 62, 36);
    private static readonly Scalar CellDock = new(74, 86, 108);
    private static readonly Scalar CellBlocked = new(36, 36, 40);
    private static readonly Scalar StepColor = new(52, 185, 220);
    private static readonly Scalar PlannedColor = new(235, 195, 95);
    private static readonly Scalar PredictedColor = new(110, 230, 145);
    private static readonly Scalar ObservedColor = new(250, 150, 70);
    private static readonly Scalar DeviationColor = new(90, 90, 240);
    private static readonly Scalar HardObstacleColor = new(65, 65, 225);
    private static readonly Scalar SoftObstacleColor = new(55, 165, 235);
    private static readonly Scalar PlayerColor = new(255, 255, 255);
    private static readonly Scalar FovColor = new(185, 220, 255);
    private static readonly Scalar TextColor = new(235, 235, 235);

    internal static Mat RenderRadarBaseMap(IslandMap map, int size = 640)
    {
        var spec = map.Grid.Metadata.Spec;
        int gridW = Math.Max(1, spec.Width);
        int gridH = Math.Max(1, spec.Height);
        double scale = Math.Clamp(size, 256, 1024) / (double)Math.Max(gridW, gridH);
        var canvas = new Mat((int)Math.Ceiling(gridH * scale), (int)Math.Ceiling(gridW * scale),
            MatType.CV_8UC3, BgDark);

        bool drewAtlas = false;
        if (!string.IsNullOrWhiteSpace(map.AtlasPath) && File.Exists(map.AtlasPath) &&
            map.Grid.Metadata.Atlas is { PixelsPerCell: > 0 } meta)
        {
            using var atlas = Cv2.ImRead(map.AtlasPath, ImreadModes.Color);
            if (!atlas.Empty())
            {
                DrawAlignedAtlas(canvas, atlas, meta, gridW, gridH, 0, 0, scale);
                using var veil = new Mat(canvas.Size(), MatType.CV_8UC3, BgDark);
                Cv2.AddWeighted(canvas, 0.86, veil, 0.14, 0, canvas);
                drewAtlas = true;
            }
        }

        if (!drewAtlas)
        {
            DrawGridCells(canvas, map.Grid, -1, 0, 0, scale, water: true);
        }

        int radius = Math.Max(2, (int)Math.Round(scale * 0.55));
        Point Pixel(double col, double row) => new((int)((col + 0.5) * scale), (int)((row + 0.5) * scale));
        foreach (var cell in map.Coast.Concat(map.Inland))
            Cv2.Circle(canvas, Pixel(cell.Col, cell.Row), radius, PlannedColor, -1);
        foreach (var tree in map.Trees)
            Cv2.Circle(canvas, Pixel(tree.Trunk.Col, tree.Trunk.Row), radius, PredictedColor, -1);

        return canvas;
    }

    internal Mat RenderIsland(IslandMap map, IslandPreview options, TrailPoint[] trail)
    {
        var spec = map.Grid.Metadata.Spec;
        double scale = Math.Clamp(options.Size, 128, 1600) / (double)Math.Max(spec.Width, spec.Height);
        var image = new Mat((int)Math.Ceiling(spec.Height * scale), (int)Math.Ceiling(spec.Width * scale),
            MatType.CV_8UC3, BgDark);
        bool Visible(int layer) => options.Layer is null || layer == options.Layer;
        Point Pixel(double x, double y) => new((int)((x + .5) * scale), (int)((y + .5) * scale));
        DrawGridCells(image, map.Grid, options.Layer ?? -1, 0, 0, scale, options.Fishing);
        int radius = Math.Max(2, (int)Math.Round(scale * .7));
        if (options.Fishing)
        {
            foreach (var cell in map.Coast.Concat(map.Inland))
                if (Visible(cell.Layer)) Cv2.Circle(image, Pixel(cell.Col, cell.Row), radius, PlannedColor, -1);
        }
        if (options.Trees)
            foreach (var t in map.Trees)
                if (Visible(t.Layer)) Cv2.Circle(image, Pixel(t.Trunk.Col, t.Trunk.Row), radius, PredictedColor, -1);
        if (!options.Trail) return image;
        Point? first = null, previous = null, last = null;
        foreach (var sample in trail)
        {
            if (!Visible(sample.Layer)) { previous = null; continue; }
            var point = Pixel(sample.Point.Col, sample.Point.Row);
            first ??= point;
            if (previous is { } start)
            {
                Cv2.Line(image, start, point, Scalar.Black, 7, LineTypes.AntiAlias);
                Cv2.Line(image, start, point, new Scalar(0, 235, 255), 4, LineTypes.AntiAlias);
            }
            last = previous = point;
        }
        if (first is { } origin && last is { } end)
        {
            Cv2.Circle(image, origin, 11, Scalar.Black, -1, LineTypes.AntiAlias);
            Cv2.Circle(image, origin, 9, new Scalar(80, 235, 55), -1, LineTypes.AntiAlias);
            Cv2.Circle(image, end, 7, Scalar.Black, -1, LineTypes.AntiAlias);
            Cv2.Circle(image, end, 5, new Scalar(80, 70, 255), -1, LineTypes.AntiAlias);
        }
        return image;
    }

    public Mat Render(
        MinimapSnapshot snapshot,
        INavGridProvider? grid = null,
        Mat? atlasBgr = null,
        int width = 512,
        int height = 512)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        int w = Math.Clamp(width, 128, 2048);
        int h = Math.Clamp(height, 128, 2048);
        var canvas = new Mat(h, w, MatType.CV_8UC3, BgDark);

        int gridW = Math.Max(1, snapshot.Spec.Width);
        int gridH = Math.Max(1, snapshot.Spec.Height);
        int pad = 28;
        int hudFooter = 44;
        double availW = Math.Max(32, w - pad * 2);
        double availH = Math.Max(32, h - pad * 2 - hudFooter);
        double scale = Math.Min(availW / gridW, availH / gridH);
        double offsetX = pad + (availW - gridW * scale) * 0.5;
        double offsetY = pad + (availH - gridH * scale) * 0.5;

        Point ToPixel(double col, double row) =>
            new((int)Math.Round(offsetX + (col + 0.5) * scale),
                (int)Math.Round(offsetY + (row + 0.5) * scale));

        if (atlasBgr is { } atlas && !atlas.Empty() && snapshot.Atlas is { } meta && meta.PixelsPerCell > 0)
        {
            DrawAlignedAtlas(canvas, atlas, meta, gridW, gridH, offsetX, offsetY, scale);
        }
        else if (grid is not null)
        {
            DrawGridCells(canvas, grid, snapshot.DisplayLayer, offsetX, offsetY, scale);
        }
        else
        {
            DrawFallbackGridLines(canvas, gridW, gridH, offsetX, offsetY, scale);
        }

        // Step cells
        foreach (var step in snapshot.StepCells)
        {
            var pt = ToPixel(step.Col, step.Row);
            int r = Math.Max(2, (int)Math.Round(scale * 0.35));
            Cv2.Rectangle(canvas, new Rect(pt.X - r, pt.Y - r, r * 2, r * 2), StepColor, 1, LineTypes.AntiAlias);
        }

        // Dynamic obstacles
        foreach (var kv in snapshot.SoftObstacles)
        {
            if (kv.Key.Layer != snapshot.DisplayLayer) continue;
            DrawCellBox(canvas, kv.Key, offsetX, offsetY, scale, SoftObstacleColor, filled: false);
        }
        foreach (var blocked in snapshot.HardObstacles)
        {
            if (blocked.Layer != snapshot.DisplayLayer) continue;
            DrawCellBox(canvas, blocked, offsetX, offsetY, scale, HardObstacleColor, filled: true);
        }

        // Planned path: dashed line
        if (!snapshot.PlannedPath.IsDefaultOrEmpty && snapshot.PlannedPath.Length >= 2)
        {
            for (int i = 0; i + 1 < snapshot.PlannedPath.Length; i++)
            {
                var p0 = ToPixel(snapshot.PlannedPath[i].Col, snapshot.PlannedPath[i].Row);
                var p1 = ToPixel(snapshot.PlannedPath[i + 1].Col, snapshot.PlannedPath[i + 1].Row);
                DrawDashedLine(canvas, p0, p1, PlannedColor, 2, 7, 5);
            }
        }

        // Predicted trail: solid line
        if (!snapshot.PredictedTrail.IsDefaultOrEmpty && snapshot.PredictedTrail.Length >= 2)
        {
            for (int i = 0; i + 1 < snapshot.PredictedTrail.Length; i++)
            {
                var p0 = ToPixel(snapshot.PredictedTrail[i].Col, snapshot.PredictedTrail[i].Row);
                var p1 = ToPixel(snapshot.PredictedTrail[i + 1].Col, snapshot.PredictedTrail[i + 1].Row);
                Cv2.Line(canvas, p0, p1, PredictedColor, 2, LineTypes.AntiAlias);
            }
        }

        // Observed fixes: discrete circles + deviation lines + error circles (never connected as continuous track)
        foreach (var fix in snapshot.ObservedFixes)
        {
            var obsPt = ToPixel(fix.Observed.Col, fix.Observed.Row);
            if (fix.Predicted is { } pred && double.IsFinite(pred.Col) && double.IsFinite(pred.Row))
            {
                var predPt = ToPixel(pred.Col, pred.Row);
                Cv2.Line(canvas, predPt, obsPt, DeviationColor, 1, LineTypes.AntiAlias);
            }
            int errRadius = Math.Max(3, (int)Math.Round(fix.ErrorCells * scale));
            Cv2.Circle(canvas, obsPt, errRadius, ObservedColor, 1, LineTypes.AntiAlias);
            Cv2.Circle(canvas, obsPt, 4, ObservedColor, -1, LineTypes.AntiAlias);
        }

        // Current player pose + camera FOV sector + drift ring
        if (snapshot.Pose.PositionValid &&
            double.IsFinite(snapshot.Pose.State.Col) &&
            double.IsFinite(snapshot.Pose.State.Row))
        {
            var playerPt = ToPixel(snapshot.Pose.State.Col, snapshot.Pose.State.Row);
            int driftPx = Math.Max(3, (int)Math.Round(snapshot.Pose.State.EstimatedDriftCells * scale));
            Cv2.Circle(canvas, playerPt, driftPx, PredictedColor, 1, LineTypes.AntiAlias);

            // Camera FOV sector
            DrawFovCone(canvas, playerPt, snapshot.Pose.State.CameraYawDeg, Math.Max(14, scale * 2.5));

            // Body heading arrow
            var (bx, by) = NavMath.Unit(snapshot.Pose.State.BodyYawDeg);
            var tip = new Point(
                (int)Math.Round(playerPt.X + bx * Math.Max(10, scale * 1.4)),
                (int)Math.Round(playerPt.Y + by * Math.Max(10, scale * 1.4)));
            Cv2.ArrowedLine(canvas, playerPt, tip, PlayerColor, 2, LineTypes.AntiAlias, 0, 0.35);
            Cv2.Circle(canvas, playerPt, 4, PlayerColor, -1, LineTypes.AntiAlias);
        }

        // North marker & footer HUD
        Cv2.PutText(canvas, "N", new Point(w - 22, 22), HersheyFonts.HersheySimplex, 0.55, TextColor, 1, LineTypes.AntiAlias);
        string footer1 = $"Map:{snapshot.Map.Id} L{snapshot.DisplayLayer} Seq:{snapshot.Seq} Opens:{snapshot.MapOpens} Drift:{snapshot.Pose.State.EstimatedDriftCells:F2}c";
        string footer2 = $"NextFix:{snapshot.NextAnchorReason} Keys:{snapshot.Pose.State.ActiveKeys} {snapshot.StatusText}";
        Cv2.PutText(canvas, footer1, new Point(10, h - 24), HersheyFonts.HersheySimplex, 0.40, TextColor, 1, LineTypes.AntiAlias);
        Cv2.PutText(canvas, footer2, new Point(10, h - 8), HersheyFonts.HersheySimplex, 0.38, PlannedColor, 1, LineTypes.AntiAlias);

        return canvas;
    }

    public static MinimapSnapshot FromPlan(
        INavGridProvider grid,
        RoutePlan? plan,
        TwinFrame current,
        ObstacleView? overlay,
        ImmutableArray<GridPoint> predictedTrail,
        ImmutableArray<ObservedFixMarker> fixes,
        int mapOpens,
        string nextAnchorReason,
        string statusText)
    {
        var planned = ImmutableArray.CreateBuilder<GridPoint>();
        if (plan is not null && !plan.Trajectory.IsDefaultOrEmpty)
        {
            foreach (var tp in plan.Trajectory)
                if (double.IsFinite(tp.Pose.Col) && double.IsFinite(tp.Pose.Row))
                    planned.Add(new GridPoint(tp.Pose.Col, tp.Pose.Row));
        }

        var steps = ImmutableArray.CreateBuilder<CellId>();
        if (plan is not null)
        {
            foreach (var seg in plan.Segments.Where(s => s.Kind is SegmentKind.SingleStep or SegmentKind.DoubleStep))
            foreach (var edge in seg.Edges)
                steps.Add(edge.To);
        }

        return new MinimapSnapshot(
            grid.Metadata.Key,
            grid.Metadata.Spec,
            grid.Metadata.Atlas,
            current.Seq,
            current,
            current.State.Layer,
            planned.ToImmutable(),
            predictedTrail,
            fixes,
            overlay?.Blocked ?? ImmutableHashSet<CellId>.Empty,
            overlay?.RiskSeconds ?? ImmutableDictionary<CellId, double>.Empty,
            steps.ToImmutable(),
            nextAnchorReason,
            mapOpens,
            statusText);
    }

    private static void DrawAlignedAtlas(Mat canvas, Mat atlas, Atlas meta, int gridW, int gridH, double offsetX, double offsetY, double scale)
    {
        int dstX = Math.Clamp((int)Math.Round(offsetX), 0, canvas.Width - 1);
        int dstY = Math.Clamp((int)Math.Round(offsetY), 0, canvas.Height - 1);
        int dstW = Math.Clamp((int)Math.Round(gridW * scale), 1, canvas.Width - dstX);
        int dstH = Math.Clamp((int)Math.Round(gridH * scale), 1, canvas.Height - dstY);

        int srcX = Math.Clamp((int)Math.Round(-meta.GridAtPixelZero.Col * meta.PixelsPerCell), 0, atlas.Width - 1);
        int srcY = Math.Clamp((int)Math.Round(-meta.GridAtPixelZero.Row * meta.PixelsPerCell), 0, atlas.Height - 1);
        int srcW = Math.Clamp((int)Math.Round(gridW * meta.PixelsPerCell), 1, atlas.Width - srcX);
        int srcH = Math.Clamp((int)Math.Round(gridH * meta.PixelsPerCell), 1, atlas.Height - srcY);

        using var crop = new Mat(atlas, new Rect(srcX, srcY, srcW, srcH));
        using var resized = new Mat();
        Cv2.Resize(crop, resized, new Size(dstW, dstH), 0, 0, InterpolationFlags.Area);
        using var targetRoi = new Mat(canvas, new Rect(dstX, dstY, dstW, dstH));
        resized.CopyTo(targetRoi);
    }

    private static void DrawGridCells(Mat canvas, INavGridProvider grid, int displayLayer, double offsetX, double offsetY, double scale, bool water = true)
    {
        int cellPx = Math.Max(1, (int)Math.Ceiling(scale));
        foreach (var cell in grid.Cells)
        {
            if (displayLayer >= 0 && cell.Id.Layer != displayLayer) continue;
            if (!water && (cell.Tags & (Region.Water | Region.Ocean)) != 0) continue;
            Scalar color = (cell.Tags & (Region.Water | Region.Ocean)) != 0
                ? CellWater
                : (cell.Tags & Region.Dock) != 0
                    ? CellDock
                    : cell.Surface switch
                    {
                        Surface.Clear => CellClear,
                        Surface.Buffer => CellBuffer,
                        Surface.SupportedEdge => StepColor,
                        _ => CellBlocked
                    };
            int x = (int)Math.Floor(offsetX + cell.Id.Col * scale);
            int y = (int)Math.Floor(offsetY + cell.Id.Row * scale);
            var rect = new Rect(x, y, cellPx, cellPx) & new Rect(0, 0, canvas.Width, canvas.Height);
            if (rect.Width > 0 && rect.Height > 0)
                Cv2.Rectangle(canvas, rect, color, -1);
        }
    }

    private static void DrawFallbackGridLines(Mat canvas, int gridW, int gridH, double offsetX, double offsetY, double scale)
    {
        int step = Math.Max(1, Math.Max(gridW, gridH) / 16);
        var lineColor = new Scalar(42, 42, 46);
        for (int c = 0; c <= gridW; c += step)
        {
            int x = (int)Math.Round(offsetX + c * scale);
            Cv2.Line(canvas, new Point(x, (int)offsetY), new Point(x, (int)(offsetY + gridH * scale)), lineColor, 1);
        }
        for (int r = 0; r <= gridH; r += step)
        {
            int y = (int)Math.Round(offsetY + r * scale);
            Cv2.Line(canvas, new Point((int)offsetX, y), new Point((int)(offsetX + gridW * scale), y), lineColor, 1);
        }
    }

    private static void DrawCellBox(Mat canvas, CellId cell, double offsetX, double offsetY, double scale, Scalar color, bool filled)
    {
        int x = (int)Math.Floor(offsetX + cell.Col * scale);
        int y = (int)Math.Floor(offsetY + cell.Row * scale);
        int s = Math.Max(3, (int)Math.Ceiling(scale));
        var rect = new Rect(x, y, s, s) & new Rect(0, 0, canvas.Width, canvas.Height);
        if (rect.Width > 0 && rect.Height > 0)
            Cv2.Rectangle(canvas, rect, color, filled ? -1 : 1);
    }

    private static void DrawDashedLine(Mat canvas, Point p0, Point p1, Scalar color, int thickness, int dashLen, int gapLen)
    {
        double dx = p1.X - p0.X, dy = p1.Y - p0.Y;
        double dist = Math.Sqrt(dx * dx + dy * dy);
        if (dist < 1) return;
        double ux = dx / dist, uy = dy / dist;
        for (double t = 0; t < dist; t += dashLen + gapLen)
        {
            double tEnd = Math.Min(dist, t + dashLen);
            var a = new Point((int)Math.Round(p0.X + ux * t), (int)Math.Round(p0.Y + uy * t));
            var b = new Point((int)Math.Round(p0.X + ux * tEnd), (int)Math.Round(p0.Y + uy * tEnd));
            Cv2.Line(canvas, a, b, color, thickness, LineTypes.AntiAlias);
        }
    }

    private static void DrawFovCone(Mat canvas, Point origin, double cameraYawDeg, double radius)
    {
        var (lx, ly) = NavMath.Unit(cameraYawDeg - 28);
        var (rx, ry) = NavMath.Unit(cameraYawDeg + 28);
        var left = new Point((int)Math.Round(origin.X + lx * radius), (int)Math.Round(origin.Y + ly * radius));
        var right = new Point((int)Math.Round(origin.X + rx * radius), (int)Math.Round(origin.Y + ry * radius));
        Cv2.Line(canvas, origin, left, FovColor, 1, LineTypes.AntiAlias);
        Cv2.Line(canvas, origin, right, FovColor, 1, LineTypes.AntiAlias);
    }
}
