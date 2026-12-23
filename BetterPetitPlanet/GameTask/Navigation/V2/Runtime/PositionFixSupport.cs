using System;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Runtime;

internal static class PositionFixSupport
{
    // Only the rehearsal sees this estimate. A support cell is not a measured fix.
    internal static TwinFrame SnapStartFrameToSupported(INavGridProvider grid, ObstacleView overlay,
        TwinFrame frame, double maxRadiusCells = 2.5)
    {
        var s = frame.State;
        if (!frame.PositionValid || !double.IsFinite(s.Col) || !double.IsFinite(s.Row) ||
            !GridEdgeBuilder.NonNegative(s.EstimatedDriftCells)) return frame;

        bool Available(NavCell cell) =>
            GridEdgeBuilder.Walkable(cell) && !cell.StairOnly && !cell.Narrow && !overlay.Blocked.Contains(cell.Id);
        var point = new GridPoint(s.Col, s.Row);
        if (RoundedCell(grid, point, s.Layer) is { } current && Available(current)) return frame;

        double radius = Math.Max(maxRadiusCells, s.EstimatedDriftCells + 1.5);
        if (Nearest(grid, point, s.Layer, radius, Available) is not { } match) return frame;
        var (target, distance) = match;
        return frame with
        {
            State = s with
            {
                Col = target.Id.Col, Row = target.Id.Row, Layer = target.Id.Layer,
                ElevationM = target.ElevationM!.Value, EstimatedDriftCells = s.EstimatedDriftCells + distance
            }
        };
    }

    internal static PositionFix SnapToSupportedCell(INavGridProvider grid, PositionFix fix,
        int? preferredLayer = null, double maxRadiusCells = 5.0)
    {
        var (col, row) = fix.Point;
        if (!double.IsFinite(col) || !double.IsFinite(row)) return fix;

        bool ConnectedStoppable(NavCell cell) =>
            Supported(cell) && !cell.Narrow && !cell.StairOnly && grid.EdgesFrom(cell.Id).Length > 0;

        if (RoundedCell(grid, fix.Point, fix.Layer ?? preferredLayer ?? 0) is { } original &&
            Supported(original, fix.ElevationM) &&
            (!original.Narrow && !original.StairOnly && grid.EdgesFrom(original.Id).Length > 0 ||
             Nearest(grid, fix.Point, preferredLayer ?? fix.Layer, maxRadiusCells, ConnectedStoppable) is null))
            return fix;

        double radius = Math.Max(maxRadiusCells, (double.IsFinite(fix.ErrorCells) ? fix.ErrorCells : 0) + 1.5);
        int? layerHint = preferredLayer ?? fix.Layer;
        double cliffLayerPenalty = preferredLayer.HasValue ? 3.5 : 2.5;

        // If the raw map fix landed on a blocked dock obstacle/railing, keep it on the nearest
        // walkable dock deck instead of snapping across water onto off-dock beach.
        (NavCell Cell, double Distance)? dockMatch = null;
        if (RoundedCell(grid, fix.Point, fix.Layer ?? preferredLayer ?? 0) is { } rawCell &&
            rawCell.Tags.HasFlag(Region.Dock))
        {
            double dockRadius = Math.Min(radius, 5.0);
            if (rawCell.ElevationM is double rawH && double.IsFinite(rawH))
            {
                dockMatch = Nearest(grid, fix.Point, layerHint, dockRadius,
                    cell => ConnectedStoppable(cell) && cell.Tags.HasFlag(Region.Dock) &&
                        cell.ElevationM is double ch && Math.Abs(ch - rawH) <= 0.25,
                    layerPenalty: cliffLayerPenalty);
            }
            dockMatch ??= Nearest(grid, fix.Point, layerHint, dockRadius,
                cell => ConnectedStoppable(cell) && cell.Tags.HasFlag(Region.Dock),
                layerPenalty: cliffLayerPenalty);
        }

        var match = dockMatch
            ?? Nearest(grid, fix.Point, layerHint, radius, ConnectedStoppable, layerPenalty: cliffLayerPenalty)
            ?? Nearest(grid, fix.Point, layerHint, Math.Max(radius, 18.0), ConnectedStoppable, layerPenalty: cliffLayerPenalty)
            ?? Nearest(grid, fix.Point, layerHint, radius, cell => Supported(cell), layerPenalty: cliffLayerPenalty)
            ?? Nearest(grid, fix.Point, layerHint, Math.Max(radius, 18.0), cell => Supported(cell), layerPenalty: cliffLayerPenalty);
        if (match is not { } found)
            return fix;
        var (target, distance) = found;
        return fix with
        {
            Point = new GridPoint(target.Id.Col, target.Id.Row), Layer = target.Id.Layer,
            ElevationM = target.ElevationM, ErrorCells = fix.ErrorCells + distance
        };
    }

    private static NavCell? RoundedCell(INavGridProvider grid, GridPoint point, int layer)
    {
        var spec = grid.Metadata.Spec;
        double x = Math.Round(point.Col), y = Math.Round(point.Row);
        if (x < 0 || x >= spec.Width || y < 0 || y >= spec.Height) return null;
        return grid.TryGet(NavMath.Round(point, layer, spec), out var cell) ? cell : null;
    }

    private static (NavCell Cell, double Distance)? Nearest(INavGridProvider grid, GridPoint point,
        int? preferredLayer, double radius, Func<NavCell, bool> available, double layerPenalty = 0.35)
    {
        var (col, row) = point;
        var spec = grid.Metadata.Spec;
        int minCol = (int)Math.Clamp(Math.Floor(col - radius), 0, spec.Width - 1);
        int maxCol = (int)Math.Clamp(Math.Ceiling(col + radius), 0, spec.Width - 1);
        int minRow = (int)Math.Clamp(Math.Floor(row - radius), 0, spec.Height - 1);
        int maxRow = (int)Math.Clamp(Math.Ceiling(row + radius), 0, spec.Height - 1);
        NavCell? best = null;
        double bestScore = double.PositiveInfinity, bestDist = 0;
        for (int c = minCol; c <= maxCol; c++)
        for (int r = minRow; r <= maxRow; r++)
        foreach (var cell in grid.At(c, r))
        {
            if (!available(cell)) continue;
            double dist = NavMath.Distance(cell.Id.Col - col, cell.Id.Row - row);
            if (dist > radius) continue;
            double score = dist + (preferredLayer is int pl ? Math.Abs(cell.Id.Layer - pl) * layerPenalty : 0)
                + (cell.StepSeam || cell.Narrow ? 0.25 : 0);
            if (score >= bestScore) continue;
            best = cell;
            bestScore = score;
            bestDist = dist;
        }

        return best is NavCell target ? (target, bestDist) : null;
    }

    private static bool Supported(NavCell cell, double? height = null) =>
        cell.Surface is Surface.Clear or Surface.Buffer && cell.ElevationM is double ground &&
        (height is not double h || Math.Abs(h - ground) <= 0.20);
}
