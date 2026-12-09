using System;

namespace BetterPetitPlanet.GameTask.Navigation;

/// <summary>
/// Diagonal 2x2 metric field mapping between isometric world meters (e.g. 0.6 m per BTID/NVDB cell)
/// and stitched map pixel coordinates, preventing anisotropic heading distortion.
/// </summary>
public sealed class MetricField
{
    public const double DefaultMetersPerCell = 0.6;
    private const double MinMetersPerPx = 1e-4;
    private const double MaxMetersPerPx = 10.0;

    public double MetersPerPixelX { get; }
    public double MetersPerPixelY { get; }

    public MetricField(double metersPerPixelX, double metersPerPixelY)
    {
        MetersPerPixelX = SanitizeScale(metersPerPixelX, 0.05);
        MetersPerPixelY = SanitizeScale(metersPerPixelY, MetersPerPixelX);
    }

    public static MetricField FromUniformCell(double cellWidthPx, double cellHeightPx, double metersPerCell = DefaultMetersPerCell)
    {
        double mx = cellWidthPx > 1e-3 ? metersPerCell / cellWidthPx : 0.05;
        double my = cellHeightPx > 1e-3 ? metersPerCell / cellHeightPx : mx;
        return new MetricField(mx, my);
    }

    public (double EastM, double SouthM) PixelsToWorldDelta(double dxPx, double dyPx) =>
        (dxPx * MetersPerPixelX, dyPx * MetersPerPixelY);

    public (double DxPx, double DyPx) WorldToPixelsDelta(double eastM, double southM) =>
        (eastM / MetersPerPixelX, southM / MetersPerPixelY);

    public double WorldDistanceMeters(double axPx, double ayPx, double bxPx, double byPx)
    {
        double dxM = (bxPx - axPx) * MetersPerPixelX;
        double dyM = (byPx - ayPx) * MetersPerPixelY;
        return double.Hypot(dxM, dyM);
    }

    /// <summary>
    /// Computes clockwise bearing from North (0 = North, 90 = East, 180 = South, 270 = West)
    /// in true isometric world meters.
    /// </summary>
    public double BearingWorldDeg(double fromXPx, double fromYPx, double toXPx, double toYPx)
    {
        double eastM = (toXPx - fromXPx) * MetersPerPixelX;
        double northM = -(toYPx - fromYPx) * MetersPerPixelY;
        if (Math.Abs(eastM) < 1e-9 && Math.Abs(northM) < 1e-9)
            return 0.0;

        double deg = Math.Atan2(eastM, northM) * (180.0 / Math.PI);
        return WrapDeg360(deg);
    }

    /// <summary>
    /// Rotates camera-local (forward, right) meters into map-north (east, south) meters.
    /// YawDeg: 0 = facing North (-Y), 90 = facing East (+X).
    /// </summary>
    public static (double EastM, double SouthM) RotateCameraDeltaToNorth(double camForwardM, double camRightM, double yawDeg)
    {
        double rad = yawDeg * (Math.PI / 180.0);
        double sinY = Math.Sin(rad);
        double cosY = Math.Cos(rad);

        double eastM = camForwardM * sinY + camRightM * cosY;
        double northM = camForwardM * cosY - camRightM * sinY;
        return (eastM, -northM);
    }

    public static double WrapDeg360(double deg)
    {
        if (!double.IsFinite(deg)) return 0.0;
        double m = deg % 360.0;
        return m < 0 ? m + 360.0 : m;
    }

    /// <summary>Shortest signed angle from <paramref name="fromDeg"/> to <paramref name="toDeg"/> in [-180, 180].</summary>
    public static double ShortestAngleDiffDeg(double fromDeg, double toDeg)
    {
        double diff = (toDeg - fromDeg + 540.0) % 360.0 - 180.0;
        return diff < -180.0 ? diff + 360.0 : diff;
    }

    private static double SanitizeScale(double raw, double fallback)
    {
        if (!double.IsFinite(raw) || raw < MinMetersPerPx || raw > MaxMetersPerPx)
            return fallback;
        return raw;
    }
}
