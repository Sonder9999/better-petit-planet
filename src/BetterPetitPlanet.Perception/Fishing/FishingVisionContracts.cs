using System.Collections.Immutable;
using System.Drawing;
using BetterPetitPlanet.Capture;

namespace BetterPetitPlanet.Perception.Fishing;

public enum TensionLevel { None, WhiteSafe, YellowCaution, RedDanger }
public enum ShadowType { None, SingleShadow, FiveFishSchool, GoldenShadow }
public enum AimRingState { None, SolidLocked, DashedNotLocked, InvalidTerrain }

public readonly record struct FishingButtonObservation(bool HasReelIcon, bool HasBiteGlow);
public readonly record struct AimRingResult(AimRingState State, Rectangle Bounds, ClientPoint Center, float Confidence = 0);
public readonly record struct ShadowCandidate(ShadowType Type, ClientPoint Center, double Score, Rectangle Bounds);
public readonly record struct FishingYOLODetection(string ClassKey, float Confidence, Rectangle Bounds);
public sealed record FishingShadowObservation(CaptureFrameInfo Source, IReadOnlyList<ShadowCandidate> Candidates,
    int GoldSparklePixels1080p = 0, ImmutableArray<FishingYOLODetection> RawDetections = default, bool FromYOLO = false);

public sealed record LineSegmentGeometry(
    int X1, int Y1, int X2, int Y2, double AngleDeg, double Length1080p,
    double CoreWidth1080p, double NormalThickness1080p, double ContinuityRatio)
{
    public Rectangle Bounds => Rectangle.FromLTRB(Math.Min(X1, X2), Math.Min(Y1, Y2),
        Math.Max(X1, X2) + 1, Math.Max(Y1, Y2) + 1);
}

public enum LineDetectionPath { None, Search, Track, StrictRed }
public enum LineDetectionFailure { None, MissingIcon, NoVerifiedLine }

public readonly record struct TensionResult(
    TensionLevel Level, int RedLinePx1080p, int YellowLinePx1080p, int WhiteLinePx1080p,
    LineSegmentGeometry? PrimaryLine, Rectangle LockedROI = default, double FishVel1080PerSec = 0, bool IsFishStalled = false,
    TensionLevel RawLevel = TensionLevel.None, int SupportStations = 0,
    LineDetectionPath DetectionPath = LineDetectionPath.None, LineDetectionFailure Failure = LineDetectionFailure.None,
    LineSegmentGeometry? MotionLine = null, bool HasMotionEvidence = false)
{
    public bool HasLineEvidence => Level != TensionLevel.None && PrimaryLine is not null;
}
