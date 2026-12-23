using System;
using System.Collections.Immutable;
using System.Linq;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using OpenCvSharp;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Diagnostics;

public sealed record IslandPreview(
    int? Layer = null,
    bool Fishing = true,
    bool Trees = true,
    bool Trail = true,
    int Size = 900,
    MinimapBaseLayer BaseLayer = MinimapBaseLayer.Cache,
    MinimapViewMode ViewMode = MinimapViewMode.FullIsland,
    GridPoint? FocusPoint = null,
    double FollowRadiusCells = 30.0);

public sealed record MinimapRenderOptions(
    MinimapBaseLayer BaseLayer = MinimapBaseLayer.Cache,
    MinimapViewMode ViewMode = MinimapViewMode.FullIsland,
    double FollowRadiusCells = 30.0,
    bool CompactHud = false);

internal readonly record struct TrailPoint(GridPoint Point, int Layer);

public sealed record ObservedFixMarker(
    long Seq,
    GridPoint? Predicted,
    GridPoint Observed,
    int Layer,
    double ErrorCells,
    FixReason Reason);

public sealed partial record MinimapSnapshot(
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
public sealed partial class MinimapRenderer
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

    private readonly record struct ViewportWindow(double MinCol, double MinRow, double Cols, double Rows);

    /// <summary>
    /// Renders a clean full-island base map (either Cache NVDB/BTID terrain or aligned ScanAtlas with a subtle dark veil)
    /// for 60fps vector radar overlays so route/trail/player layers stay sharp and animated without per-frame OpenCV redraws.
    /// </summary>
    internal static Mat RenderRadarBaseMap(
        IslandMap map,
        MinimapBaseLayer baseLayer,
        Mat? previewAtlasBgr = null,
        Atlas? previewAtlasMeta = null,
        int size = 640)
    {
        var spec = map.Grid.Metadata.Spec;
        int gridW = Math.Max(1, spec.Width);
        int gridH = Math.Max(1, spec.Height);
        double scale = Math.Clamp(size, 256, 1024) / (double)Math.Max(gridW, gridH);
        var canvas = new Mat(Math.Max(1, (int)Math.Ceiling(gridH * scale)), Math.Max(1, (int)Math.Ceiling(gridW * scale)),
            MatType.CV_8UC3, BgDark);

        var viewport = new ViewportWindow(0.0, 0.0, gridW, gridH);
        var effectiveMeta = previewAtlasMeta ?? map.Grid.Metadata.Atlas;
        bool drewAtlas = false;
        if (baseLayer == MinimapBaseLayer.ScanAtlas &&
            previewAtlasBgr is { } atlas && !atlas.Empty() &&
            effectiveMeta is { PixelsPerCell: > 0 })
        {
            DrawAlignedAtlasViewport(canvas, atlas, effectiveMeta, viewport, 0, 0, scale);
            using var veil = new Mat(canvas.Size(), MatType.CV_8UC3, BgDark);
            Cv2.AddWeighted(canvas, 0.86, veil, 0.14, 0, canvas);
            drewAtlas = true;
        }

        if (!drewAtlas)
        {
            DrawGridCells(canvas, map.Grid, -1, 0, 0, scale, water: true, viewport: viewport);
        }

        int radius = Math.Max(2, (int)Math.Round(scale * 0.52));
        Point Pixel(double col, double row) => new((int)((col + 0.5) * scale), (int)((row + 0.5) * scale));
        foreach (var cell in map.Coast.Concat(map.Inland))
            Cv2.Circle(canvas, Pixel(cell.Col, cell.Row), radius, PlannedColor, -1);
        foreach (var tree in map.Trees)
            Cv2.Circle(canvas, Pixel(tree.Trunk.Col, tree.Trunk.Row), radius, PredictedColor, -1);

        return canvas;
    }

    internal Mat RenderIsland(
        IslandMap map,
        IslandPreview options,
        TrailPoint[] trail,
        Mat? atlasBgr = null,
        Atlas? atlasMetaOverride = null)
    {
        var spec = map.Grid.Metadata.Spec;
        int gridW = Math.Max(1, spec.Width);
        int gridH = Math.Max(1, spec.Height);
        bool Visible(int layer) => options.Layer is null || layer == options.Layer;

        GridPoint? focus = ResolveIslandFocus(map, options, trail, Visible);
        var viewport = ComputeViewport(gridW, gridH, options.ViewMode, focus, options.FollowRadiusCells);
        int targetSize = Math.Clamp(options.Size, 128, 1600);
        double scale = targetSize / Math.Max(viewport.Cols, viewport.Rows);
        int canvasW = Math.Max(1, (int)Math.Ceiling(viewport.Cols * scale));
        int canvasH = Math.Max(1, (int)Math.Ceiling(viewport.Rows * scale));
        var image = new Mat(canvasH, canvasW, MatType.CV_8UC3, BgDark);

        Point Pixel(double x, double y) => new(
            ClampCoord((int)((x - viewport.MinCol + .5) * scale)),
            ClampCoord((int)((y - viewport.MinRow + .5) * scale)));

        bool InBounds(double col, double row, double margin = 4.0) =>
            double.IsFinite(col) && double.IsFinite(row) &&
            col >= viewport.MinCol - margin && col <= viewport.MinCol + viewport.Cols + margin &&
            row >= viewport.MinRow - margin && row <= viewport.MinRow + viewport.Rows + margin;

        var effectiveAtlasMeta = atlasMetaOverride ?? map.Grid.Metadata.Atlas;
        bool useScanAtlas = options.BaseLayer == MinimapBaseLayer.ScanAtlas
            && atlasBgr is { } atlas && !atlas.Empty()
            && effectiveAtlasMeta is { PixelsPerCell: > 0 };

        if (useScanAtlas)
        {
            DrawAlignedAtlasViewport(image, atlasBgr!, effectiveAtlasMeta!, viewport, 0, 0, scale);
        }
        else
        {
            DrawGridCells(image, map.Grid, options.Layer ?? -1, 0, 0, scale, options.Fishing, viewport);
        }

        int radius = Math.Max(2, (int)Math.Round(scale * .7));
        if (options.Fishing)
        {
            foreach (var cell in map.Coast.Concat(map.Inland))
                if (Visible(cell.Layer) && InBounds(cell.Col, cell.Row))
                    Cv2.Circle(image, Pixel(cell.Col, cell.Row), radius, PlannedColor, -1);
        }
        if (options.Trees)
        {
            foreach (var t in map.Trees)
                if (Visible(t.Layer) && InBounds(t.Trunk.Col, t.Trunk.Row))
                    Cv2.Circle(image, Pixel(t.Trunk.Col, t.Trunk.Row), radius, PredictedColor, -1);
        }

        bool drewCurrentMarker = false;
        if (options.Trail)
        {
            Point? first = null, previous = null, last = null;
            foreach (var sample in trail)
            {
                if (!Visible(sample.Layer) || !double.IsFinite(sample.Point.Col) || !double.IsFinite(sample.Point.Row))
                {
                    previous = null;
                    continue;
                }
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
                drewCurrentMarker = true;
            }
        }

        if (options.ViewMode == MinimapViewMode.FollowPlayer && !drewCurrentMarker &&
            focus is { } focusPt && InBounds(focusPt.Col, focusPt.Row))
        {
            var pt = Pixel(focusPt.Col, focusPt.Row);
            Cv2.Circle(image, pt, 8, Scalar.Black, -1, LineTypes.AntiAlias);
            Cv2.Circle(image, pt, 5, PlayerColor, -1, LineTypes.AntiAlias);
        }

        return image;
    }

    public Mat Render(
        MinimapSnapshot snapshot,
        INavGridProvider? grid = null,
        Mat? atlasBgr = null,
        int width = 512,
        int height = 512,
        MinimapRenderOptions? renderOptions = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        int w = Math.Clamp(width, 128, 2048);
        int h = Math.Clamp(height, 128, 2048);
        var canvas = new Mat(h, w, MatType.CV_8UC3, BgDark);

        int gridW = Math.Max(1, snapshot.Spec.Width);
        int gridH = Math.Max(1, snapshot.Spec.Height);

        bool compactHud = renderOptions?.CompactHud ?? false;
        MinimapViewMode viewMode = renderOptions?.ViewMode ?? MinimapViewMode.FullIsland;
        double followRadius = renderOptions?.FollowRadiusCells ?? 30.0;
        MinimapBaseLayer requestedLayer = renderOptions?.BaseLayer
            ?? ((atlasBgr is not null && !atlasBgr.Empty() && snapshot.Atlas is { PixelsPerCell: > 0 })
                ? MinimapBaseLayer.ScanAtlas
                : MinimapBaseLayer.Cache);

        GridPoint? focus = ResolveSnapshotFocus(snapshot);
        var viewport = ComputeViewport(gridW, gridH, viewMode, focus, followRadius);

        int pad = compactHud ? 6 : 28;
        int hudFooter = compactHud ? 0 : 44;
        double availW = Math.Max(32, w - pad * 2);
        double availH = Math.Max(32, h - pad * 2 - hudFooter);
        double scale = Math.Min(availW / viewport.Cols, availH / viewport.Rows);
        double offsetX = pad + (availW - viewport.Cols * scale) * 0.5;
        double offsetY = pad + (availH - viewport.Rows * scale) * 0.5;

        Point ToPixel(double col, double row) =>
            new(ClampCoord((int)Math.Round(offsetX + (col - viewport.MinCol + 0.5) * scale)),
                ClampCoord((int)Math.Round(offsetY + (row - viewport.MinRow + 0.5) * scale)));

        bool InView(double col, double row, double margin = 4.0) =>
            double.IsFinite(col) && double.IsFinite(row) &&
            col >= viewport.MinCol - margin && col <= viewport.MinCol + viewport.Cols + margin &&
            row >= viewport.MinRow - margin && row <= viewport.MinRow + viewport.Rows + margin;

        bool canUseAtlas = requestedLayer == MinimapBaseLayer.ScanAtlas
            && atlasBgr is { } atlas && !atlas.Empty()
            && snapshot.Atlas is { PixelsPerCell: > 0 };

        if (canUseAtlas)
        {
            DrawAlignedAtlasViewport(canvas, atlasBgr!, snapshot.Atlas!, viewport, offsetX, offsetY, scale);
        }
        else if (grid is not null)
        {
            DrawGridCells(canvas, grid, snapshot.DisplayLayer, offsetX, offsetY, scale, water: true, viewport: viewport);
        }
        else
        {
            DrawFallbackGridLines(canvas, gridW, gridH, viewport, offsetX, offsetY, scale);
        }

        // Step cells
        foreach (var step in snapshot.StepCells)
        {
            if (!InView(step.Col, step.Row)) continue;
            var pt = ToPixel(step.Col, step.Row);
            int r = Math.Max(2, (int)Math.Round(scale * 0.35));
            Cv2.Rectangle(canvas, new Rect(pt.X - r, pt.Y - r, r * 2, r * 2), StepColor, 1, LineTypes.AntiAlias);
        }

        // Dynamic obstacles
        foreach (var kv in snapshot.SoftObstacles)
        {
            if (kv.Key.Layer != snapshot.DisplayLayer || !InView(kv.Key.Col, kv.Key.Row)) continue;
            DrawCellBox(canvas, kv.Key, viewport, offsetX, offsetY, scale, SoftObstacleColor, filled: false);
        }
        foreach (var blocked in snapshot.HardObstacles)
        {
            if (blocked.Layer != snapshot.DisplayLayer || !InView(blocked.Col, blocked.Row)) continue;
            DrawCellBox(canvas, blocked, viewport, offsetX, offsetY, scale, HardObstacleColor, filled: true);
        }

        // Planned path: dashed line
        if (!snapshot.TourPath.IsDefaultOrEmpty)
            DrawTourPath(canvas, snapshot.TourPath, ToPixel);
        else if (!snapshot.PlannedPath.IsDefaultOrEmpty && snapshot.PlannedPath.Length >= 2)
        {
            for (int i = 0; i + 1 < snapshot.PlannedPath.Length; i++)
            {
                var a = snapshot.PlannedPath[i];
                var b = snapshot.PlannedPath[i + 1];
                if (!double.IsFinite(a.Col) || !double.IsFinite(a.Row) || !double.IsFinite(b.Col) || !double.IsFinite(b.Row))
                    continue;
                if (!InView(a.Col, a.Row, 32) && !InView(b.Col, b.Row, 32))
                    continue;
                DrawDashedLine(canvas, ToPixel(a.Col, a.Row), ToPixel(b.Col, b.Row), PlannedColor, 2, 7, 5);
            }
        }

        // Predicted trail: solid line
        if (!snapshot.PredictedTrail.IsDefaultOrEmpty && snapshot.PredictedTrail.Length >= 2)
        {
            for (int i = 0; i + 1 < snapshot.PredictedTrail.Length; i++)
            {
                var a = snapshot.PredictedTrail[i];
                var b = snapshot.PredictedTrail[i + 1];
                if (!double.IsFinite(a.Col) || !double.IsFinite(a.Row) || !double.IsFinite(b.Col) || !double.IsFinite(b.Row))
                    continue;
                if (!InView(a.Col, a.Row, 32) && !InView(b.Col, b.Row, 32))
                    continue;
                Cv2.Line(canvas, ToPixel(a.Col, a.Row), ToPixel(b.Col, b.Row), PredictedColor, 2, LineTypes.AntiAlias);
            }
        }

        if (!snapshot.TourNodes.IsDefaultOrEmpty) DrawTourNodes(canvas, snapshot, ToPixel);

        // Observed fixes: discrete circles + deviation lines + error circles (never connected as continuous track)
        foreach (var fix in snapshot.ObservedFixes)
        {
            if (!InView(fix.Observed.Col, fix.Observed.Row, 12)) continue;
            var obsPt = ToPixel(fix.Observed.Col, fix.Observed.Row);
            if (fix.Predicted is { } pred && double.IsFinite(pred.Col) && double.IsFinite(pred.Row))
            {
                var predPt = ToPixel(pred.Col, pred.Row);
                Cv2.Line(canvas, predPt, obsPt, DeviationColor, 1, LineTypes.AntiAlias);
            }
            int errRadius = Math.Clamp((int)Math.Round(fix.ErrorCells * scale), 3, Math.Max(w, h));
            Cv2.Circle(canvas, obsPt, errRadius, ObservedColor, 1, LineTypes.AntiAlias);
            Cv2.Circle(canvas, obsPt, 4, ObservedColor, -1, LineTypes.AntiAlias);
        }

        // Current player pose + camera FOV sector + drift ring
        if (snapshot.Pose.PositionValid &&
            double.IsFinite(snapshot.Pose.State.Col) &&
            double.IsFinite(snapshot.Pose.State.Row) &&
            InView(snapshot.Pose.State.Col, snapshot.Pose.State.Row, 16))
        {
            var playerPt = ToPixel(snapshot.Pose.State.Col, snapshot.Pose.State.Row);
            int driftPx = Math.Clamp((int)Math.Round(snapshot.Pose.State.EstimatedDriftCells * scale), 3, Math.Max(w, h));
            Cv2.Circle(canvas, playerPt, driftPx, PredictedColor, 1, LineTypes.AntiAlias);

            // Camera FOV sector
            DrawFovCone(canvas, playerPt, snapshot.Pose.State.CameraYawDeg, Math.Clamp(scale * 2.5, 14, 48));

            // Body heading arrow
            var (bx, by) = NavMath.Unit(snapshot.Pose.State.BodyYawDeg);
            double arrowLen = Math.Clamp(scale * 1.4, 10, 26);
            var tip = new Point(
                ClampCoord((int)Math.Round(playerPt.X + bx * arrowLen)),
                ClampCoord((int)Math.Round(playerPt.Y + by * arrowLen)));
            Cv2.ArrowedLine(canvas, playerPt, tip, PlayerColor, 2, LineTypes.AntiAlias, 0, 0.35);
            Cv2.Circle(canvas, playerPt, 4, PlayerColor, -1, LineTypes.AntiAlias);
        }

        // North marker & optional full footer HUD
        Cv2.PutText(canvas, "N", new Point(w - 20, 20), HersheyFonts.HersheySimplex, compactHud ? 0.48 : 0.55, TextColor, 1, LineTypes.AntiAlias);
        if (!compactHud)
        {
            string footer1 = $"Map:{snapshot.Map.Id} L{snapshot.DisplayLayer} Seq:{snapshot.Seq} Opens:{snapshot.MapOpens} Drift:{snapshot.Pose.State.EstimatedDriftCells:F2}c";
            string footer2 = $"NextFix:{snapshot.NextAnchorReason} Keys:{snapshot.Pose.State.ActiveKeys} {snapshot.StatusText}";
            if (snapshot.Telemetry is { } tour)
            {
                var (elapsed, rate) = tour.ReadClock();
                footer2 = $"Loop {tour.Loop}  Est {tour.EstimatedSeconds:F0}s  Used {elapsed:F0}s  {rate:F1} fish/h";
            }
            Cv2.PutText(canvas, footer1, new Point(10, h - 24), HersheyFonts.HersheySimplex, 0.40, TextColor, 1, LineTypes.AntiAlias);
            Cv2.PutText(canvas, footer2, new Point(10, h - 8), HersheyFonts.HersheySimplex, 0.38, PlannedColor, 1, LineTypes.AntiAlias);
        }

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

    private static ViewportWindow ComputeViewport(
        int gridW,
        int gridH,
        MinimapViewMode viewMode,
        GridPoint? focusPoint,
        double followRadiusCells)
    {
        if (viewMode != MinimapViewMode.FollowPlayer)
            return new ViewportWindow(0.0, 0.0, gridW, gridH);

        double radius = double.IsFinite(followRadiusCells)
            ? Math.Clamp(followRadiusCells, 8.0, Math.Max(gridW, gridH))
            : 30.0;
        double spanCols = Math.Max(1.0, Math.Min(gridW, radius * 2.0));
        double spanRows = Math.Max(1.0, Math.Min(gridH, radius * 2.0));

        double centerCol = focusPoint is { } fp && double.IsFinite(fp.Col)
            ? Math.Clamp(fp.Col, 0.0, gridW)
            : gridW * 0.5;
        double centerRow = focusPoint is { } fp2 && double.IsFinite(fp2.Row)
            ? Math.Clamp(fp2.Row, 0.0, gridH)
            : gridH * 0.5;

        double minCol = Math.Clamp(centerCol - spanCols * 0.5, 0.0, Math.Max(0.0, gridW - spanCols));
        double minRow = Math.Clamp(centerRow - spanRows * 0.5, 0.0, Math.Max(0.0, gridH - spanRows));
        return new ViewportWindow(minCol, minRow, spanCols, spanRows);
    }

    private static GridPoint? ResolveIslandFocus(
        IslandMap map,
        IslandPreview options,
        TrailPoint[] trail,
        Func<int, bool> visible)
    {
        if (options.FocusPoint is { } fp && double.IsFinite(fp.Col) && double.IsFinite(fp.Row))
            return fp;

        for (int i = trail.Length - 1; i >= 0; i--)
        {
            if (visible(trail[i].Layer) && double.IsFinite(trail[i].Point.Col) && double.IsFinite(trail[i].Point.Row))
                return trail[i].Point;
        }
        for (int i = trail.Length - 1; i >= 0; i--)
        {
            if (double.IsFinite(trail[i].Point.Col) && double.IsFinite(trail[i].Point.Row))
                return trail[i].Point;
        }

        if (map.Grid.Metadata.Entrance is { } entrance &&
            double.IsFinite(entrance.Point.Col) && double.IsFinite(entrance.Point.Row))
            return entrance.Point;

        var spec = map.Grid.Metadata.Spec;
        return new GridPoint(spec.Width * 0.5, spec.Height * 0.5);
    }

    private static GridPoint? ResolveSnapshotFocus(MinimapSnapshot snapshot)
    {
        if (snapshot.Pose.PositionValid &&
            double.IsFinite(snapshot.Pose.State.Col) &&
            double.IsFinite(snapshot.Pose.State.Row))
            return new GridPoint(snapshot.Pose.State.Col, snapshot.Pose.State.Row);

        if (!snapshot.PredictedTrail.IsDefaultOrEmpty)
        {
            for (int i = snapshot.PredictedTrail.Length - 1; i >= 0; i--)
            {
                var pt = snapshot.PredictedTrail[i];
                if (double.IsFinite(pt.Col) && double.IsFinite(pt.Row))
                    return pt;
            }
        }

        if (!snapshot.ObservedFixes.IsDefaultOrEmpty)
        {
            for (int i = snapshot.ObservedFixes.Length - 1; i >= 0; i--)
            {
                var pt = snapshot.ObservedFixes[i].Observed;
                if (double.IsFinite(pt.Col) && double.IsFinite(pt.Row))
                    return pt;
            }
        }

        return new GridPoint(snapshot.Spec.Width * 0.5, snapshot.Spec.Height * 0.5);
    }

    private static int ClampCoord(int value) => Math.Clamp(value, -16384, 16384);

    private static void DrawAlignedAtlasViewport(
        Mat canvas,
        Mat atlas,
        Atlas meta,
        ViewportWindow viewport,
        double offsetX,
        double offsetY,
        double scale)
    {
        double reqSrcX0 = (viewport.MinCol - meta.GridAtPixelZero.Col) * meta.PixelsPerCell;
        double reqSrcY0 = (viewport.MinRow - meta.GridAtPixelZero.Row) * meta.PixelsPerCell;
        double reqSrcX1 = (viewport.MinCol + viewport.Cols - meta.GridAtPixelZero.Col) * meta.PixelsPerCell;
        double reqSrcY1 = (viewport.MinRow + viewport.Rows - meta.GridAtPixelZero.Row) * meta.PixelsPerCell;

        double clipSrcX0 = Math.Clamp(reqSrcX0, 0.0, atlas.Width);
        double clipSrcY0 = Math.Clamp(reqSrcY0, 0.0, atlas.Height);
        double clipSrcX1 = Math.Clamp(reqSrcX1, 0.0, atlas.Width);
        double clipSrcY1 = Math.Clamp(reqSrcY1, 0.0, atlas.Height);
        if (clipSrcX1 - clipSrcX0 < 1.0 || clipSrcY1 - clipSrcY0 < 1.0)
            return;

        double clipCol0 = meta.GridAtPixelZero.Col + clipSrcX0 / meta.PixelsPerCell;
        double clipCol1 = meta.GridAtPixelZero.Col + clipSrcX1 / meta.PixelsPerCell;
        double clipRow0 = meta.GridAtPixelZero.Row + clipSrcY0 / meta.PixelsPerCell;
        double clipRow1 = meta.GridAtPixelZero.Row + clipSrcY1 / meta.PixelsPerCell;

        int dstX = Math.Clamp((int)Math.Round(offsetX + (clipCol0 - viewport.MinCol) * scale), 0, canvas.Width - 1);
        int dstY = Math.Clamp((int)Math.Round(offsetY + (clipRow0 - viewport.MinRow) * scale), 0, canvas.Height - 1);
        int dstX1 = Math.Clamp((int)Math.Round(offsetX + (clipCol1 - viewport.MinCol) * scale), dstX, canvas.Width);
        int dstY1 = Math.Clamp((int)Math.Round(offsetY + (clipRow1 - viewport.MinRow) * scale), dstY, canvas.Height);
        int dstW = dstX1 - dstX;
        int dstH = dstY1 - dstY;
        if (dstW < 1 || dstH < 1)
            return;

        int srcX = Math.Clamp((int)Math.Floor(clipSrcX0), 0, atlas.Width - 1);
        int srcY = Math.Clamp((int)Math.Floor(clipSrcY0), 0, atlas.Height - 1);
        int srcW = Math.Clamp((int)Math.Ceiling(clipSrcX1) - srcX, 1, atlas.Width - srcX);
        int srcH = Math.Clamp((int)Math.Ceiling(clipSrcY1) - srcY, 1, atlas.Height - srcY);

        var interp = (dstW < srcW || dstH < srcH) ? InterpolationFlags.Area : InterpolationFlags.Linear;
        using var crop = new Mat(atlas, new Rect(srcX, srcY, srcW, srcH));
        using var resized = new Mat();
        Cv2.Resize(crop, resized, new Size(dstW, dstH), 0, 0, interp);
        using var targetRoi = new Mat(canvas, new Rect(dstX, dstY, dstW, dstH));
        resized.CopyTo(targetRoi);
    }

    private static void DrawGridCells(
        Mat canvas,
        INavGridProvider grid,
        int displayLayer,
        double offsetX,
        double offsetY,
        double scale,
        bool water = true,
        ViewportWindow? viewport = null)
    {
        double minCol = viewport?.MinCol ?? 0.0;
        double minRow = viewport?.MinRow ?? 0.0;
        double maxCol = viewport is { } vp ? vp.MinCol + vp.Cols : double.PositiveInfinity;
        double maxRow = viewport is { } vp2 ? vp2.MinRow + vp2.Rows : double.PositiveInfinity;

        int cellPx = Math.Max(1, (int)Math.Ceiling(scale));
        var canvasBounds = new Rect(0, 0, canvas.Width, canvas.Height);
        foreach (var cell in grid.Cells)
        {
            if (displayLayer >= 0 && cell.Id.Layer != displayLayer) continue;
            if (cell.Id.Col + 1 < minCol || cell.Id.Col > maxCol || cell.Id.Row + 1 < minRow || cell.Id.Row > maxRow)
                continue;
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
            int x = (int)Math.Floor(offsetX + (cell.Id.Col - minCol) * scale);
            int y = (int)Math.Floor(offsetY + (cell.Id.Row - minRow) * scale);
            var rect = new Rect(x, y, cellPx, cellPx) & canvasBounds;
            if (rect.Width > 0 && rect.Height > 0)
                Cv2.Rectangle(canvas, rect, color, -1);
        }
    }

    private static void DrawFallbackGridLines(
        Mat canvas,
        int gridW,
        int gridH,
        ViewportWindow viewport,
        double offsetX,
        double offsetY,
        double scale)
    {
        int step = Math.Max(1, (int)Math.Round(Math.Max(viewport.Cols, viewport.Rows) / 16.0));
        var lineColor = new Scalar(42, 42, 46);
        int startC = Math.Max(0, ((int)Math.Floor(viewport.MinCol) / step) * step);
        int endC = Math.Min(gridW, (int)Math.Ceiling(viewport.MinCol + viewport.Cols));
        int startR = Math.Max(0, ((int)Math.Floor(viewport.MinRow) / step) * step);
        int endR = Math.Min(gridH, (int)Math.Ceiling(viewport.MinRow + viewport.Rows));

        int y0 = Math.Clamp((int)Math.Round(offsetY), 0, canvas.Height - 1);
        int y1 = Math.Clamp((int)Math.Round(offsetY + viewport.Rows * scale), 0, canvas.Height - 1);
        int x0 = Math.Clamp((int)Math.Round(offsetX), 0, canvas.Width - 1);
        int x1 = Math.Clamp((int)Math.Round(offsetX + viewport.Cols * scale), 0, canvas.Width - 1);

        for (int c = startC; c <= endC; c += step)
        {
            int x = Math.Clamp((int)Math.Round(offsetX + (c - viewport.MinCol) * scale), 0, canvas.Width - 1);
            Cv2.Line(canvas, new Point(x, y0), new Point(x, y1), lineColor, 1);
        }
        for (int r = startR; r <= endR; r += step)
        {
            int y = Math.Clamp((int)Math.Round(offsetY + (r - viewport.MinRow) * scale), 0, canvas.Height - 1);
            Cv2.Line(canvas, new Point(x0, y), new Point(x1, y), lineColor, 1);
        }
    }

    private static void DrawCellBox(
        Mat canvas,
        CellId cell,
        ViewportWindow viewport,
        double offsetX,
        double offsetY,
        double scale,
        Scalar color,
        bool filled)
    {
        int x = (int)Math.Floor(offsetX + (cell.Col - viewport.MinCol) * scale);
        int y = (int)Math.Floor(offsetY + (cell.Row - viewport.MinRow) * scale);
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
