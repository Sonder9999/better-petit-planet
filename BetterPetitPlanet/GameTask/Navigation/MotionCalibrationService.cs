using System;

namespace BetterPetitPlanet.GameTask.Navigation;

public sealed record CalibrationCorridor(
    GridCell Origin,
    double YawDeg,
    double LengthCells,
    double LengthMeters);

/// <summary>
/// Multi-speed (walk / sprint burst+cruise / slow-walk) and turn-sensitivity calibration helper.
/// Finds a strictly flat 卤2-cell wide corridor with zero jumps before measuring real displacements.
/// </summary>
public static class MotionCalibrationService
{
    public static double MeasureCorridorAlongYaw(
        WeightedNavigationGrid grid,
        GridCell origin,
        double yawDeg,
        int halfWidthCells = 2,
        int maxLengthCells = 40)
    {
        double rad = yawDeg * (Math.PI / 180.0);
        double dirCol = Math.Sin(rad);
        double dirRow = -Math.Cos(rad);
        double perpCol = Math.Cos(rad);
        double perpRow = Math.Sin(rad);

        int baseElev = grid.Elevation[origin.Row, origin.Col];

        for (int step = 0; step <= maxLengthCells; step++)
        {
            for (int lateral = -halfWidthCells; lateral <= halfWidthCells; lateral++)
            {
                int r = (int)Math.Round(origin.Row + dirRow * step + perpRow * lateral);
                int c = (int)Math.Round(origin.Col + dirCol * step + perpCol * lateral);
                if (!grid.IsStrictlyFlat(r, c, maxCost: 1.25f) || grid.Elevation[r, c] != baseElev)
                    return Math.Max(0, step - 1);
            }
        }

        return maxLengthCells;
    }

    public static CalibrationCorridor? FindOpenCalibrationCorridor(
        WeightedNavigationGrid grid,
        GridCell origin,
        double minLengthCells = 10.0,
        int halfWidthCells = 2)
    {
        if (!grid.InBounds(origin.Row, origin.Col) || !grid.IsStrictlyFlat(origin.Row, origin.Col, maxCost: 1.5f))
            return null;

        CalibrationCorridor? best = null;
        for (int deg = 0; deg < 360; deg += 15)
        {
            double len = MeasureCorridorAlongYaw(grid, origin, deg, halfWidthCells);
            if (len >= minLengthCells && (best is null || len > best.LengthCells))
            {
                best = new CalibrationCorridor(origin, deg, len, len * grid.MetersPerCell);
            }
        }

        return best;
    }

    public static CalibrationCorridor? FindNearestCalibrationSpot(
        WeightedNavigationGrid grid,
        GridCell playerCell,
        double minLengthCells = 10.0,
        int searchRadiusCells = 30)
    {
        var immediate = FindOpenCalibrationCorridor(grid, playerCell, minLengthCells);
        if (immediate is not null)
            return immediate;

        CalibrationCorridor? best = null;
        double bestDist = double.PositiveInfinity;

        for (int r = Math.Max(2, playerCell.Row - searchRadiusCells); r <= Math.Min(grid.Rows - 3, playerCell.Row + searchRadiusCells); r += 2)
        {
            for (int c = Math.Max(2, playerCell.Col - searchRadiusCells); c <= Math.Min(grid.Cols - 3, playerCell.Col + searchRadiusCells); c += 2)
            {
                if (!grid.IsStrictlyFlat(r, c, maxCost: 1.25f)) continue;
                double dist = double.Hypot(r - playerCell.Row, c - playerCell.Col);
                if (dist >= bestDist) continue;

                var cand = FindOpenCalibrationCorridor(grid, new GridCell(r, c), minLengthCells);
                if (cand is not null)
                {
                    best = cand;
                    bestDist = dist;
                }
            }
        }

        return best;
    }

    public static MotionCalibrationProfile SolveFromMeasurements(
        MetricField metric,
        double walkDistM, double walkSec,
        double sprintShortDistM, double sprintShortSec,
        double sprintLongDistM, double sprintLongSec,
        double slowDistM, double slowSec,
        double turnDeltaDeg, double turnMouseDxPx)
    {
        var profile = new MotionCalibrationProfile
        {
            MetersPerPixelX = metric.MetersPerPixelX,
            MetersPerPixelY = metric.MetersPerPixelY
        };

        if (walkSec > 0.2 && walkDistM > 0.3)
            profile.WalkSpeedMps = walkDistM / walkSec;

        if (slowSec > 0.2 && slowDistM > 0.15)
            profile.SlowWalkSpeedMps = slowDistM / slowSec;

        if (sprintShortSec > 0.2 && sprintShortDistM > 0.4)
            profile.SprintBurstSpeedMps = sprintShortDistM / sprintShortSec;

        if (sprintLongSec > sprintShortSec + 0.3 && sprintLongDistM > sprintShortDistM)
        {
            double cruiseDist = sprintLongDistM - sprintShortDistM;
            double cruiseSec = sprintLongSec - sprintShortSec;
            profile.SprintCruiseSpeedMps = cruiseDist / cruiseSec;
            profile.SprintBurstSec = Math.Clamp(sprintShortSec, 0.4, 1.4);
        }
        else if (sprintLongSec > 0.2 && sprintLongDistM > 0.5)
        {
            profile.SprintCruiseSpeedMps = sprintLongDistM / sprintLongSec;
        }

        if (Math.Abs(turnMouseDxPx) >= 20.0 && Math.Abs(turnDeltaDeg) >= 5.0)
            profile.DegPerPx = Math.Abs(turnDeltaDeg / turnMouseDxPx);

        profile.IsCalibrated = true;
        profile.CalibratedUtc = DateTimeOffset.UtcNow;
        return SanitizeProfile(profile);
    }

    public static MotionCalibrationProfile SanitizeProfile(MotionCalibrationProfile? raw)
    {
        var p = raw?.Clone() ?? new MotionCalibrationProfile();
        p.WalkSpeedMps = ClampFinite(p.WalkSpeedMps, 1.2, 6.5, 3.2);
        p.SlowWalkSpeedMps = ClampFinite(p.SlowWalkSpeedMps, 0.6, p.WalkSpeedMps * 0.92, p.WalkSpeedMps * 0.55);
        p.SprintCruiseSpeedMps = ClampFinite(p.SprintCruiseSpeedMps, p.WalkSpeedMps, p.WalkSpeedMps * 1.45, p.WalkSpeedMps * 1.20);
        p.SprintBurstSpeedMps = ClampFinite(p.SprintBurstSpeedMps, p.SprintCruiseSpeedMps, p.WalkSpeedMps * 1.85, p.WalkSpeedMps * 1.42);
        p.SprintBurstSec = ClampFinite(p.SprintBurstSec, 0.35, 1.5, 0.85);
        p.DegPerPx = ClampFinite(p.DegPerPx, 0.02, 1.2, 0.14);
        p.MetersPerPixelX = ClampFinite(p.MetersPerPixelX, 1e-4, 10.0, 0.05);
        p.MetersPerPixelY = ClampFinite(p.MetersPerPixelY, 1e-4, 10.0, p.MetersPerPixelX);
        return p;
    }

    private static double ClampFinite(double value, double min, double max, double fallback)
    {
        if (!double.IsFinite(value)) return fallback;
        return Math.Clamp(value, min, max);
    }
}
