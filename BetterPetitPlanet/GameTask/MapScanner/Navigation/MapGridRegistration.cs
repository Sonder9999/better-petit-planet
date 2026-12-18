using System;
using System.Collections.Generic;
using System.Linq;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.MapScanner.Navigation;

/// <summary>Identity of one immutable captured M-map image, NOT a reusable pan/zoom configuration.</summary>
public sealed record MapRegistrationFrame(Guid CaptureSession, long Sequence, int Width, int Height);

/// <summary>
/// An independently identified feature in pixels and absolute BTID coordinates (not raster col/row).
/// Source identifies the correspondence evidence. Chunk pitch alone does not identify an absolute cell.
/// </summary>
public sealed record MapGridControlPoint(Point2d Pixel, double Gx, double Gz, string Source);
public sealed record MapGridAffineTransform(double GxPixelX, double GxPixelY, double GxOffset,
    double GzPixelX, double GzPixelY, double GzOffset, double PixelsPerGridX, double PixelsPerGridZ);

public sealed record MapGridEstimate(GridCell? NearestCell, double Gx, double Gz, double Col, double Row,
    double ControlBasedUncertaintyCells, double ExtrapolationPixels);

public enum MapGridLocationStatus { Success, WrongFrame, OutsideControlRegion, OutsideGrid, AmbiguousCell, NotWalkable }
public sealed record MapGridLocation(MapGridLocationStatus Status, GridCell? Cell = null,
    double Col = double.NaN, double Row = double.NaN, double UncertaintyCells = double.NaN);

/// <summary>
/// Offline affine registration from three non-collinear, evidenced correspondences plus independent checks.
/// No screen/world-axis assumption, island preset, cloud boundary, player-name offset or stair inference.
/// Valid only for its exact capture, inside the control-point hull. Caller supplies a separately calibrated
/// player-marker position/error; locator confidence is not a spatial error bound.
/// </summary>
public sealed class MapGridRegistration
{
    private readonly Point2f[] _hull;
    private readonly double _gxX, _gxY, _gxOffset, _gzX, _gzY, _gzOffset;
    public NavigationScope Scope { get; }
    public MapRegistrationFrame Frame { get; }
    public double MaximumResidualCells { get; }
    public IReadOnlyList<MapGridControlPoint> ControlPoints { get; }
    public MapGridAffineTransform Transform { get; }

    private MapGridRegistration(NavigationScope scope, MapRegistrationFrame frame,
        IReadOnlyList<MapGridControlPoint> controls, double maximumResidual)
    {
        Scope = scope;
        Frame = frame;
        ControlPoints = Array.AsReadOnly(controls.ToArray());
        var a = controls[0]; var b = controls[1]; var c = controls[2];
        double bx = b.Pixel.X - a.Pixel.X, by = b.Pixel.Y - a.Pixel.Y;
        double cx = c.Pixel.X - a.Pixel.X, cy = c.Pixel.Y - a.Pixel.Y;
        double det = bx * cy - by * cx;
        double lengths = Math.Sqrt((bx * bx + by * by) * (cx * cx + cy * cy));
        if (!double.IsFinite(lengths) || lengths == 0 || Math.Abs(det) / lengths < 1e-4)
            throw new ArgumentException("Fitting controls are collinear or ill-conditioned.", nameof(controls));
        (_gxX, _gxY, _gxOffset) = Fit(a.Gx, b.Gx, c.Gx);
        (_gzX, _gzY, _gzOffset) = Fit(a.Gz, b.Gz, c.Gz);
        double transformDeterminant = _gxX * _gzY - _gxY * _gzX;
        if (Math.Abs(transformDeterminant) < 1e-12)
            throw new ArgumentException("BTID controls do not identify a two-dimensional grid.", nameof(controls));
        Transform = new MapGridAffineTransform(_gxX, _gxY, _gxOffset, _gzX, _gzY, _gzOffset,
            double.Hypot(_gzY / transformDeterminant, _gzX / transformDeterminant),
            double.Hypot(_gxY / transformDeterminant, _gxX / transformDeterminant));
        double residual = 0;
        foreach (var point in controls)
        {
            var (gx, gz) = Project(point.Pixel);
            residual = Math.Max(residual, double.Hypot(gx - point.Gx, gz - point.Gz));
        }
        if (!double.IsFinite(residual) || residual > maximumResidual)
            throw new ArgumentException($"Control/validation residual {residual:F4} exceeds {maximumResidual:F4} cells.", nameof(controls));
        MaximumResidualCells = residual;
        _hull = Cv2.ConvexHull(controls.Select(p => new Point2f((float)p.Pixel.X, (float)p.Pixel.Y)));

        (double X, double Y, double Offset) Fit(double va, double vb, double vc)
        {
            double x = ((vb - va) * cy - (vc - va) * by) / det;
            double y = (bx * (vc - va) - cx * (vb - va)) / det;
            return (x, y, va - x * a.Pixel.X - y * a.Pixel.Y);
        }
    }

    /// <param name="fittingControls">Exactly three non-collinear controls.</param>
    /// <param name="validationControls">At least one independently identified, unused control.</param>
    /// <param name="maximumResidualCells">Acceptance threshold, not a guaranteed localization error bound.</param>
    public static MapGridRegistration Create(NavigationScope scope, MapRegistrationFrame frame,
        IReadOnlyList<MapGridControlPoint> fittingControls, IReadOnlyList<MapGridControlPoint> validationControls,
        double maximumResidualCells = 0.20)
    {
        ArgumentNullException.ThrowIfNull(scope);
        scope.Validate();
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.CaptureSession == Guid.Empty || frame.Sequence < 0 || frame.Width <= 0 || frame.Height <= 0)
            throw new ArgumentException("An immutable capture identity and dimensions are required.", nameof(frame));
        ArgumentNullException.ThrowIfNull(fittingControls);
        ArgumentNullException.ThrowIfNull(validationControls);
        if (fittingControls.Count != 3 || validationControls.Count < 1)
            throw new ArgumentException("Need three fitting controls and at least one independent validation control.");
        if (!double.IsFinite(maximumResidualCells) || maximumResidualCells <= 0 || maximumResidualCells > 0.85)
            throw new ArgumentOutOfRangeException(nameof(maximumResidualCells));
        var all = fittingControls.Concat(validationControls).ToArray();
        foreach (var point in all)
        {
            ArgumentNullException.ThrowIfNull(point);
            ArgumentException.ThrowIfNullOrWhiteSpace(point.Source);
            var (col, row) = scope.Grid.GridPosition(point.Gx, point.Gz);
            if (!double.IsFinite(point.Pixel.X) || !double.IsFinite(point.Pixel.Y) ||
                point.Pixel.X < 0 || point.Pixel.Y < 0 || point.Pixel.X >= frame.Width || point.Pixel.Y >= frame.Height ||
                !double.IsFinite(col) || !double.IsFinite(row) || col < 0 || row < 0 ||
                col > scope.Grid.Width - 1 || row > scope.Grid.Height - 1)
                throw new ArgumentException("Control lies outside the capture or absolute BTID raster.");
        }
        if (all.Select(p => p.Pixel).Distinct().Count() != all.Length ||
            all.Select(p => (p.Gx, p.Gz)).Distinct().Count() != all.Length)
            throw new ArgumentException("Validation controls must be independent, not duplicated fitting controls.");
        return new MapGridRegistration(scope, frame, all, maximumResidualCells);
    }

    /// <summary>
    /// Uncertainty includes player-anchor bias and control measurement uncertainty, in pixels.
    /// Rejects cell-boundary ambiguity, never snaps to nearby walkable ground. Does not establish facing,
    /// axe reach, movement calibration or a live navigation adapter.
    /// </summary>
    public MapGridLocation LocateCell(NavigationTopology topology, MapRegistrationFrame frame,
        Point2d playerMarker, double uncertaintyPixels)
    {
        ArgumentNullException.ThrowIfNull(topology);
        if (topology.Scope != Scope) throw new ArgumentException("Topology and registration have different UID/map/grid scopes.", nameof(topology));
        if (!double.IsFinite(playerMarker.X) || !double.IsFinite(playerMarker.Y) ||
            !double.IsFinite(uncertaintyPixels) || uncertaintyPixels < 0)
            throw new ArgumentOutOfRangeException(nameof(uncertaintyPixels));
        if (frame != Frame) return new(MapGridLocationStatus.WrongFrame);
        double distance = Cv2.PointPolygonTest(_hull, new Point2f((float)playerMarker.X, (float)playerMarker.Y), true);
        if (distance < uncertaintyPixels) return new(MapGridLocationStatus.OutsideControlRegion);
        var (gx, gz) = Project(playerMarker);
        var (col, row) = Scope.Grid.GridPosition(gx, gz);
        double error = MaximumResidualCells + uncertaintyPixels * Math.Max(
            Math.Sqrt(_gxX * _gxX + _gxY * _gxY), Math.Sqrt(_gzX * _gzX + _gzY * _gzY));
        if (col < -0.5 || row < -0.5 || col >= Scope.Grid.Width - 0.5 || row >= Scope.Grid.Height - 0.5)
            return new(MapGridLocationStatus.OutsideGrid, Col: col, Row: row, UncertaintyCells: error);
        var cell = new GridCell((int)Math.Floor(col + 0.5), (int)Math.Floor(row + 0.5));
        if (Math.Abs(col - cell.Col) + error >= 0.5 || Math.Abs(row - cell.Row) + error >= 0.5)
            return new(MapGridLocationStatus.AmbiguousCell, Col: col, Row: row, UncertaintyCells: error);
        if (!topology.IsWalkable(cell))
            return new(MapGridLocationStatus.NotWalkable, Col: col, Row: row, UncertaintyCells: error);
        return new(MapGridLocationStatus.Success, cell, col, row, error);
    }

    /// <summary>
    /// Explicit feasibility estimate. Does not weaken LocateCell's unique-cell or control-hull checks.
    /// Extrapolation is reported in pixels; residual is measured at controls, not an error bound outside them.
    /// Never snaps an estimate to a nearby walkable cell.
    /// </summary>
    public MapGridEstimate EstimateCell(MapRegistrationFrame frame, Point2d playerMarker, double uncertaintyPixels)
    {
        if (frame != Frame) throw new ArgumentException("Estimate belongs to another capture.", nameof(frame));
        if (!double.IsFinite(playerMarker.X) || !double.IsFinite(playerMarker.Y) ||
            playerMarker.X < 0 || playerMarker.Y < 0 || playerMarker.X >= frame.Width || playerMarker.Y >= frame.Height ||
            !double.IsFinite(uncertaintyPixels) || uncertaintyPixels < 0)
            throw new ArgumentOutOfRangeException(nameof(playerMarker));
        var (gx, gz) = Project(playerMarker);
        var (col, row) = Scope.Grid.GridPosition(gx, gz);
        double distance = Cv2.PointPolygonTest(_hull, new Point2f((float)playerMarker.X, (float)playerMarker.Y), true);
        double uncertainty = MaximumResidualCells + uncertaintyPixels * Math.Max(
            double.Hypot(_gxX, _gxY), double.Hypot(_gzX, _gzY));
        GridCell? cell = col >= -.5 && row >= -.5 && col < Scope.Grid.Width - .5 && row < Scope.Grid.Height - .5
            ? new GridCell((int)Math.Floor(col + .5), (int)Math.Floor(row + .5)) : null;
        return new(cell, gx, gz, col, row, uncertainty, Math.Max(0, -distance));
    }

    private (double Gx, double Gz) Project(Point2d pixel) =>
        (_gxX * pixel.X + _gxY * pixel.Y + _gxOffset, _gzX * pixel.X + _gzY * pixel.Y + _gzOffset);

    internal Point2d ReprojectTo(MapGridRegistration target, Point2d pixel)
    {
        if (target.Scope != Scope)
            throw new ArgumentException("Registrations have different UID/map/grid scopes.", nameof(target));
        var (gx, gz) = Project(pixel);
        gx -= target._gxOffset;
        gz -= target._gzOffset;
        double determinant = target._gxX * target._gzY - target._gxY * target._gzX;
        return new((gx * target._gzY - gz * target._gxY) / determinant,
            (gz * target._gxX - gx * target._gzX) / determinant);
    }
}
