using System;
using System.Collections.Generic;

namespace BetterPetitPlanet.GameTask.Navigation;

public readonly record struct Point2D(double X, double Y)
{
    public double DistanceTo(Point2D other) => double.Hypot(X - other.X, Y - other.Y);
}

public readonly record struct GridCell(int Row, int Col);

public readonly record struct DirectedEdge(GridCell From, GridCell To);

public enum TerrainCellKind : byte
{
    Flat = 0,
    Bridge = 1,
    ShallowWater = 2,
    CliffOneStep = 3,
    CliffSteep = 4,
    DeepWater = 5,
    Building = 6,
    TreeTrunk = 7,
    Unknown = 8
}

public enum PlayerDetectionKind
{
    None = 0,
    OrangeTriangle = 1,
    SmallOrangeDot = 2,
    OffscreenArrow = 3,
    AvatarFeet = 4
}

public enum OffscreenDirection
{
    None = 0,
    North = 1,
    South = 2,
    East = 3,
    West = 4
}

public sealed record PlayerArrowDetection(
    double CenterX,
    double CenterY,
    double YawDeg,
    bool YawKnown,
    double Confidence,
    PlayerDetectionKind Kind,
    OffscreenDirection Offscreen = OffscreenDirection.None);

public sealed record PlayerPose2D(
    double X,
    double Y,
    double YawDeg,
    bool YawKnown,
    double SigmaXy,
    double SigmaYawDeg,
    double Confidence,
    string Source,
    DateTimeOffset TimestampUtc);

public sealed record NavWaypoint(
    double X,
    double Y,
    bool RequiresJump,
    double StepCost,
    string? Tag = null);

public sealed record NavPath(
    IReadOnlyList<NavWaypoint> Waypoints,
    double TotalCost,
    bool Reachable,
    int JumpCount)
{
    public static NavPath Unreachable { get; } = new(Array.Empty<NavWaypoint>(), double.PositiveInfinity, false, 0);
}

public sealed record IslandPoi(
    string Id,
    string Kind,
    double X,
    double Y,
    double ApproachX,
    double ApproachY,
    bool IsFruitTree = false,
    bool Excluded = false,
    bool Completed = false);

public sealed record TspSegment(
    string TargetId,
    NavPath Path);

public sealed record TspRoute(
    IReadOnlyList<TspSegment> Segments,
    double TotalCost,
    IReadOnlyList<string> UnreachableIds)
{
    public static TspRoute Empty { get; } = new(Array.Empty<TspSegment>(), 0, Array.Empty<string>());
}

public sealed class MotionCalibrationProfile
{
    public double WalkSpeedMps { get; set; } = 3.2;
    public double SprintBurstSpeedMps { get; set; } = 4.6;
    public double SprintCruiseSpeedMps { get; set; } = 3.85;
    public double SprintBurstSec { get; set; } = 0.85;
    public double SlowWalkSpeedMps { get; set; } = 1.75;
    public double DegPerPx { get; set; } = 0.14;
    public double MetersPerPixelX { get; set; } = 0.05;
    public double MetersPerPixelY { get; set; } = 0.05;
    public bool IsCalibrated { get; set; }
    public DateTimeOffset? CalibratedUtc { get; set; }

    public MotionCalibrationProfile Clone() => new()
    {
        WalkSpeedMps = WalkSpeedMps,
        SprintBurstSpeedMps = SprintBurstSpeedMps,
        SprintCruiseSpeedMps = SprintCruiseSpeedMps,
        SprintBurstSec = SprintBurstSec,
        SlowWalkSpeedMps = SlowWalkSpeedMps,
        DegPerPx = DegPerPx,
        MetersPerPixelX = MetersPerPixelX,
        MetersPerPixelY = MetersPerPixelY,
        IsCalibrated = IsCalibrated,
        CalibratedUtc = CalibratedUtc
    };
}

public sealed record MinimapRenderSnapshot(
    long Revision,
    string? MapImagePath,
    int MapWidthPx,
    int MapHeightPx,
    PlayerPose2D? Pose,
    IReadOnlyList<NavWaypoint> ActivePath,
    IReadOnlyList<IslandPoi> Pois,
    int CompletedCount,
    int TotalTargetCount,
    bool IsOverviewMode,
    bool IsEditMode,
    string StatusLine);
