using System;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.GameTask.MapScanner.Navigation;

namespace BetterPetitPlanet.GameTask.Navigation;

/// <summary>
/// Calibrated 2.5D dead-reckoning locomotion kinematics derived from 69 real-machine live trials
/// (Round 10B blind-walk sweeps, 8-way octant bearings, mid-walk turns, and Win 11 cross-checks):
/// - Walk:   v = 2.946 m/s (4.911 cells/s at 0.6 m/cell), steady-state dead-time = 167 ms (RMS 0.059 m over 2-8 s)
/// - Sprint: v = 4.259 m/s (7.098 cells/s at 0.6 m/cell), steady-state dead-time = 41 ms (RMS 0.182 m over 1-4 s)
/// - Slow:   v = 0.875 m/s (1.458 cells/s at 0.6 m/cell), steady-state dead-time = 40 ms
/// 100% cross-island generic; contains zero island-specific coordinates or IDs.
/// </summary>
public static class DeadReckoningKinematics
{
    public const double WalkSpeedMps = 2.946;
    public const double WalkSteadyDeadTimeMs = 167.0;
    public const double WalkShortDeadTimeMs = 95.0;

    public const double SprintSpeedMps = 4.259;
    public const double SprintSteadyDeadTimeMs = 41.0;

    public const double SlowWalkSpeedMps = 0.875;
    public const double SlowWalkDeadTimeMs = 40.0;

    // Empirical radial drift rates (cells of drift per walked cell) measured in Round 10B:
    // ~1.5% along-track + ~1.2% cross-track after single-leg bearing trim vs ~4.5% before trim.
    public const double TrimmedDriftCellsPerCell = 0.035;
    public const double UntrimmedDriftCellsPerCell = 0.062;

    public static double GetSteadySpeedMps(LabMoveMode mode) => mode switch
    {
        LabMoveMode.SlowWalk => SlowWalkSpeedMps,
        LabMoveMode.Sprint => SprintSpeedMps,
        _ => WalkSpeedMps
    };

    /// <summary>
    /// Computes calibrated key-hold duration (ms) for a straight segment, accounting for
    /// startup acceleration minus key-release brake coasting and Delta-Sigma modulation speed factor.
    /// </summary>
    public static int ComputeHoldMs(
        double distanceMeters,
        LabMoveMode mode,
        double modulatorSpeedFactor = 1.0,
        double turnFromPrevDeg = 0.0)
    {
        if (!double.IsFinite(distanceMeters) || distanceMeters <= 0.0)
            return 0;

        double factor = double.IsFinite(modulatorSpeedFactor)
            ? Math.Clamp(modulatorSpeedFactor, 0.70, 1.0)
            : 1.0;
        double speedMps = GetSteadySpeedMps(mode) * factor;

        double deadTimeMs = StartupLossMs(distanceMeters, mode);

        double turnLossM = ComputeTurnPenaltyMeters(turnFromPrevDeg);
        double effectiveMeters = distanceMeters + turnLossM;
        double rawMs = (effectiveMeters / speedMps) * 1000.0 + deadTimeMs;
        return Math.Max(60, (int)Math.Round(rawMs, MidpointRounding.AwayFromZero));
    }

    private static double StartupLossMs(double meters, LabMoveMode mode) => mode switch
    {
        LabMoveMode.SlowWalk => SlowWalkDeadTimeMs,
        LabMoveMode.Sprint => SprintSteadyDeadTimeMs * Math.Clamp(meters / 1.8, 0.4, 1.0),
        _ => InterpolateWalkDeadTimeMs(meters)
    };

    // Integrate a linear speed ramp once per hold. Its missing area equals the calibrated
    // intercept. Normalize to the scheduled duration so custom profiles retain their endpoint.
    internal static double EstimateHeldMeters(double elapsedMs, int durationMs, double meters, LabMoveMode mode)
    {
        if (!double.IsFinite(elapsedMs) || elapsedMs <= 0 || durationMs <= 0 ||
            !double.IsFinite(meters) || meters <= 0) return 0;
        if (elapsedMs >= durationMs) return meters;

        double loss = StartupLossMs(meters, mode);
        double delay = mode == LabMoveMode.Walk ? Math.Min(WalkShortDeadTimeMs, loss / 2) : 0;
        double ramp = Math.Min(durationMs - delay, 2 * (loss - delay));
        double t = Math.Max(0, elapsedMs - delay);
        double area = t < ramp ? t * t / (2 * ramp) : t - ramp / 2;
        return meters * area / (durationMs - delay - ramp / 2);
    }

    /// <summary>
    /// Smoothly ramps walk net dead-time from 95 ms on sub-1.2 m micro-steps (where full acceleration
    /// is not reached) to the 167 ms steady-state intercept measured across 2-11 s corridors.
    /// </summary>
    public static double InterpolateWalkDeadTimeMs(double distanceMeters)
    {
        if (distanceMeters <= 0.6) return WalkShortDeadTimeMs;
        if (distanceMeters >= 3.0) return WalkSteadyDeadTimeMs;
        double t = (distanceMeters - 0.6) / 2.4;
        return WalkShortDeadTimeMs + t * (WalkSteadyDeadTimeMs - WalkShortDeadTimeMs);
    }

    /// <summary>
    /// Extra along-path distance lost when pivoting into a new heading mid-walk (Round 10B turn trials 51-61).
    /// </summary>
    public static double ComputeTurnPenaltyMeters(double turnAngleDeg)
    {
        if (!double.IsFinite(turnAngleDeg)) return 0.0;
        double absDeg = Math.Abs(NavigationMath.WrapDeg180(turnAngleDeg));
        if (absDeg < 25.0) return 0.0;
        if (absDeg < 65.0) return 0.14;
        if (absDeg <= 125.0) return 0.42;
        return 0.25;
    }

    /// <summary>
    /// Estimates dead-reckoning position uncertainty growth (cells) over a walked segment.
    /// </summary>
    public static double ComputeUncertaintyDeltaCells(
        double distanceMeters,
        double turnAngleDeg,
        bool isBearingTrimmed)
    {
        if (!double.IsFinite(distanceMeters) || distanceMeters <= 0.0)
            return 0.0;

        double distCells = distanceMeters / NavigationMath.MetersPerCell;
        double rate = isBearingTrimmed ? TrimmedDriftCellsPerCell : UntrimmedDriftCellsPerCell;
        double absTurn = double.IsFinite(turnAngleDeg) ? Math.Abs(NavigationMath.WrapDeg180(turnAngleDeg)) : 0.0;
        double turnVar = absTurn >= 60.0 ? 0.28 : (absTurn >= 25.0 ? 0.10 : 0.0);
        return distCells * rate + turnVar;
    }

    /// <summary>
    /// Estimates the minimum lateral clearance (in grid cells, capped at maxSearchCells) along a chord
    /// to any unwalkable cell, hard collider, water body, ocean drop-off, wooden dock, or dynamic obstacle.
    /// </summary>
    public static double ComputeCorridorClearanceCells(
        OfflineNavigationMap map,
        DynamicObstacleStore? dynamicObstacles,
        GridCell from,
        GridCell to,
        int maxSearchCells = 4)
    {
        ArgumentNullException.ThrowIfNull(map);
        var topo = map.Topology;
        var perception = map.Perception;
        var coast = map.Coast;
        var blocked = dynamicObstacles?.GetBlockedCells(topo);

        int searchR = Math.Clamp(maxSearchCells, 1, 6);
        double dCol = to.Col - from.Col;
        double dRow = to.Row - from.Row;
        int steps = Math.Max(1, (int)Math.Ceiling(double.Hypot(dCol, dRow) * 2.0));
        double minClearance = searchR;

        bool IsHazard(GridCell c)
        {
            if (!topo.Contains(c) || !topo.IsWalkable(c)) return true;
            if (perception is not null && (perception.HardColliders[c.Row, c.Col] || perception.InlandWater[c.Row, c.Col]))
                return true;
            if (coast is not null && (coast.Ocean[c.Row, c.Col] || coast.DockMask.Contains(c)))
                return true;
            if (blocked is not null && blocked.Contains(c))
                return true;
            return false;
        }

        for (int s = 0; s <= steps; s++)
        {
            double frac = s / (double)steps;
            int col = (int)Math.Round(from.Col + dCol * frac);
            int row = (int)Math.Round(from.Row + dRow * frac);

            for (int dy = -searchR; dy <= searchR; dy++)
            {
                for (int dx = -searchR; dx <= searchR; dx++)
                {
                    double dist = double.Hypot(dx, dy);
                    if (dist >= minClearance) continue;
                    if (IsHazard(new GridCell(col + dx, row + dy)))
                    {
                        minClearance = dist;
                        if (minClearance <= 0.0) return 0.0;
                    }
                }
            }
        }

        return minClearance;
    }

    /// <summary>
    /// Computes adaptive dead-reckoning reprobe thresholds based on corridor clearance and bearing calibration.
    /// Wide, obstacle-free corridors safely stretch up to 28 m with zero intermediate M-map opens.
    /// </summary>
    public static (double DistanceBudgetM, double UncertaintyBudgetCells) ComputeAdaptiveReprobeBudget(
        double corridorClearanceCells,
        bool isBearingTrimmed)
    {
        if (corridorClearanceCells >= 2.5 && isBearingTrimmed)
            return (28.0, 3.6);
        if (corridorClearanceCells >= 1.5)
            return (isBearingTrimmed ? 22.0 : 20.0, 3.2);
        return (14.0, 2.2);
    }
}
