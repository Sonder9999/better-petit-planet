using System;
using System.Collections.Generic;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.AutoFishing;

/// <summary>
/// Optional semantic segmentation mask provider for coastline patrol.
/// Mask pixel labels: 0 = other, 1 = sea, 2 = beach, 4 = dock/obstacle.
/// </summary>
public interface ICoastlineMaskProvider
{
    Mat? TryPredictMask(Mat bgrFrame);
}

public readonly record struct CoastlineAnalysisResult(
    bool HasCoastline,
    int BoundaryPointCount,
    double SlopeDxDy,
    double ShoreAngleDeg,
    double ShoreXAtFeet1080p,
    double SignedShoreDistance1080p,
    int DetectedOceanSide,
    double DockRatio,
    double SeaRatio,
    double BeachRatio);

public sealed record CoastlinePatrolDecision(
    PatrolMoveAction Action,
    IReadOnlyList<string> MoveKeys,
    int YawDeltaPx,
    CoastlineAnalysisResult Analysis,
    int OceanSide,
    bool DidFlipOceanSide,
    string StatusText);

/// <summary>
/// Visual-servoing coastline patrol controller (lightweight HSV sea/beach extractor + optional segmentation mask).
/// Fits shoreline slope via least squares, steers via pure pursuit, sidesteps small reefs, and performs
/// 180-degree turnaround with OceanSide flip at docks or coast dead-ends.
/// </summary>
public sealed class CoastlinePatrolController : IDisposable
{
    public const byte MaskOther = 0;
    public const byte MaskSea = 1;
    public const byte MaskBeach = 2;
    public const byte MaskDock = 4;

    public static readonly FishingNormalizedRect PatrolRoi = new(0.15, 0.25, 0.85, 0.82);
    public static readonly FishingNormalizedRect StallCheckRoi = new(0.28, 0.48, 0.72, 0.82);

    private const double FeetX1080p = 960.0;
    private const double FeetY1080p = 760.0;
    private const double TargetShoreDistance1080p = 180.0;
    private const double DockObstacleThreshold = 0.14;
    private const int MinBoundaryPoints = 8;
    private const int CoastLostTurnaroundMs = 900;
    private const int StallWindowMs = 1200;
    private const double StallMadThreshold = 4.5;
    private const int SidestepDurationMs = 450;
    private const int Turn180Steps = 8;
    private const int Turn180YawPerStepPx = 120;
    private const int MaxSteerYawPx = 45;

    private readonly ICoastlineMaskProvider? _maskProvider;
    private FishingPatrolDirection _direction;
    private int _oceanSide; // -1 = sea on left, +1 = sea on right, 0 = undecided
    private int _turnaroundCount;
    private int _remainingTurnSteps;
    private int _turnYawSign = 1;
    private long? _coastLostSinceMs;
    private long? _sidestepUntilMs;
    private long? _stallSinceMs;
    private int _consecutiveStalls;
    private Mat? _prevStallGray;

    public CoastlinePatrolController(
        FishingPatrolDirection direction = FishingPatrolDirection.Auto,
        ICoastlineMaskProvider? maskProvider = null)
    {
        _maskProvider = maskProvider;
        _direction = direction;
        _oceanSide = ResolveInitialOceanSide(direction);
    }

    public int OceanSide => _oceanSide;
    public int TurnaroundCount => _turnaroundCount;
    public bool IsTurningAround => _remainingTurnSteps > 0;

    public FishingPatrolDirection Direction
    {
        get => _direction;
        set
        {
            if (_direction == value) return;
            _direction = value;
            if (value != FishingPatrolDirection.Auto)
                _oceanSide = ResolveInitialOceanSide(value);
        }
    }

    public void Reset()
    {
        _oceanSide = ResolveInitialOceanSide(_direction);
        _turnaroundCount = 0;
        _remainingTurnSteps = 0;
        _coastLostSinceMs = null;
        _sidestepUntilMs = null;
        _stallSinceMs = null;
        _consecutiveStalls = 0;
        _prevStallGray?.Dispose();
        _prevStallGray = null;
    }

    public CoastlinePatrolDecision Step(Mat? bgrFrame, long nowMs, Mat? externalMask = null)
    {
        // Continue active 180-degree turnaround sequence first
        if (_remainingTurnSteps > 0)
        {
            _remainingTurnSteps--;
            return new CoastlinePatrolDecision(
                PatrolMoveAction.TurnAround180,
                Array.Empty<string>(),
                _turnYawSign * Turn180YawPerStepPx,
                default,
                _oceanSide,
                DidFlipOceanSide: false,
                StatusText: $"海岸掉头中 (剩余 {_remainingTurnSteps} 步)");
        }

        // Continue active inland sidestep around a small reef/rock
        if (_sidestepUntilMs is { } sidestepUntil && nowMs < sidestepUntil)
        {
            string inlandKey = _oceanSide <= 0 ? "D" : "A";
            return new CoastlinePatrolDecision(
                PatrolMoveAction.SidestepInland,
                new[] { "W", inlandKey },
                0,
                default,
                _oceanSide,
                DidFlipOceanSide: false,
                StatusText: "海岸巡逻 · 内陆侧移绕障");
        }
        _sidestepUntilMs = null;

        Mat? ownedMask = null;
        Mat? maskToUse = externalMask;
        try
        {
            if (maskToUse is null && bgrFrame is not null && !bgrFrame.Empty())
            {
                ownedMask = _maskProvider?.TryPredictMask(bgrFrame) ?? ExtractCoastlineMaskFromHsv(bgrFrame);
                maskToUse = ownedMask;
            }

            if (maskToUse is null || maskToUse.Empty())
            {
                return new CoastlinePatrolDecision(
                    PatrolMoveAction.Stop,
                    Array.Empty<string>(),
                    0,
                    default,
                    _oceanSide,
                    DidFlipOceanSide: false,
                    StatusText: "海岸巡逻 · 无有效画面");
            }

            int fw = bgrFrame is not null && !bgrFrame.Empty() ? bgrFrame.Width : maskToUse.Width;
            int fh = bgrFrame is not null && !bgrFrame.Empty() ? bgrFrame.Height : maskToUse.Height;
            var analysis = AnalyzeMask(maskToUse, fw, fh);

            if (_oceanSide == 0 && analysis.DetectedOceanSide != 0)
                _oceanSide = analysis.DetectedOceanSide;
            int activeSide = _oceanSide != 0 ? _oceanSide : (analysis.DetectedOceanSide != 0 ? analysis.DetectedOceanSide : -1);

            // Trigger 180-degree turnaround on dock obstacle ahead
            if (analysis.DockRatio >= DockObstacleThreshold)
            {
                return BeginTurnaround(analysis, "海岸巡逻 · 前方码头障碍，180度掉头");
            }

            // Handle lost coastline / coast dead-end
            if (!analysis.HasCoastline)
            {
                _coastLostSinceMs ??= nowMs;
                if ((nowMs - _coastLostSinceMs.Value) >= CoastLostTurnaroundMs)
                {
                    return BeginTurnaround(analysis, "海岸巡逻 · 海岸尽头，180度掉头");
                }

                // Gentle turn toward last known ocean side while waiting for confirmation
                int probeYaw = activeSide < 0 ? -18 : 18;
                return new CoastlinePatrolDecision(
                    activeSide < 0 ? PatrolMoveAction.TurnLeft : PatrolMoveAction.TurnRight,
                    new[] { "W" },
                    probeYaw,
                    analysis,
                    activeSide,
                    DidFlipOceanSide: false,
                    StatusText: "海岸巡逻 · 搜寻岸线");
            }

            _coastLostSinceMs = null;

            // Check forward stall via grayscale MAD when BGR frame is supplied
            if (bgrFrame is not null && !bgrFrame.Empty() && CheckStall(bgrFrame, nowMs))
            {
                _consecutiveStalls++;
                if (_consecutiveStalls >= 2)
                {
                    _consecutiveStalls = 0;
                    return BeginTurnaround(analysis, "海岸巡逻 · 连续卡阻，180度掉头");
                }

                _sidestepUntilMs = nowMs + SidestepDurationMs;
                string inlandKey = activeSide <= 0 ? "D" : "A";
                return new CoastlinePatrolDecision(
                    PatrolMoveAction.SidestepInland,
                    new[] { "W", inlandKey },
                    0,
                    analysis,
                    activeSide,
                    DidFlipOceanSide: false,
                    StatusText: "海岸巡逻 · 遇礁石侧移绕障");
            }

            // Pure-pursuit yaw compensation:
            // Combine shoreline angle error and shore-distance error so ocean stays on target side at stable offset.
            double distError = analysis.SignedShoreDistance1080p - TargetShoreDistance1080p;
            // If ocean is on left (-1) and we are too far inland (distError > 0), steer left (negative yaw).
            // If ocean is on right (+1) and we are too far inland (distError > 0), steer right (positive yaw).
            double distYaw = activeSide * distError * 0.08;
            // ShoreAngleDeg: positive means shoreline shifts right as y increases (i.e. leans left ahead -> steer left).
            double slopeYaw = -analysis.ShoreAngleDeg * 0.95;
            int yawPx = Math.Clamp((int)Math.Round(slopeYaw + distYaw), -MaxSteerYawPx, MaxSteerYawPx);

            PatrolMoveAction action = Math.Abs(yawPx) <= 6
                ? PatrolMoveAction.MoveForward
                : (yawPx < 0 ? PatrolMoveAction.TurnLeft : PatrolMoveAction.TurnRight);

            string sideLabel = activeSide < 0 ? "海在左" : "海在右";
            return new CoastlinePatrolDecision(
                action,
                new[] { "W" },
                yawPx,
                analysis,
                activeSide,
                DidFlipOceanSide: false,
                StatusText: $"海岸巡逻 · {sideLabel} · 岸距 {analysis.SignedShoreDistance1080p:0}px");
        }
        finally
        {
            ownedMask?.Dispose();
        }
    }

    private CoastlinePatrolDecision BeginTurnaround(CoastlineAnalysisResult analysis, string statusText)
    {
        int prevSide = _oceanSide != 0 ? _oceanSide : (analysis.DetectedOceanSide != 0 ? analysis.DetectedOceanSide : -1);
        _oceanSide = -prevSide;
        _turnYawSign = prevSide < 0 ? 1 : -1; // Turn inland (away from water) to avoid walking into deep sea
        _turnaroundCount++;
        _remainingTurnSteps = Turn180Steps - 1;
        _coastLostSinceMs = null;
        _stallSinceMs = null;
        _sidestepUntilMs = null;

        return new CoastlinePatrolDecision(
            PatrolMoveAction.TurnAround180,
            Array.Empty<string>(),
            _turnYawSign * Turn180YawPerStepPx,
            analysis,
            _oceanSide,
            DidFlipOceanSide: true,
            StatusText: statusText);
    }

    /// <summary>
    /// Extracts a lightweight semantic coastline mask (1=sea, 2=beach, 4=dock) from a BGR frame via HSV ranges.
    /// </summary>
    public static Mat ExtractCoastlineMaskFromHsv(Mat bgrFrame)
    {
        var mask = new Mat(bgrFrame.Rows, bgrFrame.Cols, MatType.CV_8UC1, Scalar.All(MaskOther));
        if (bgrFrame.Empty() || bgrFrame.Channels() != 3)
            return mask;

        var roiPx = PatrolRoi.ToPixelRect(bgrFrame.Width, bgrFrame.Height);
        using Mat crop = new(bgrFrame, roiPx.ToCvRect());
        using Mat hsv = new();
        Cv2.CvtColor(crop, hsv, ColorConversionCodes.BGR2HSV);

        using Mat seaMask = new();
        using Mat beachMask = new();
        using Mat dockMask = new();

        // Ocean blue/cyan band
        Cv2.InRange(hsv, new Scalar(85, 45, 45), new Scalar(135, 255, 255), seaMask);
        // Warm sandy beach band
        Cv2.InRange(hsv, new Scalar(12, 20, 110), new Scalar(36, 150, 255), beachMask);
        // Dark brown wooden dock/pier band
        Cv2.InRange(hsv, new Scalar(5, 40, 45), new Scalar(25, 170, 135), dockMask);

        using Mat kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(5, 5));
        Cv2.MorphologyEx(seaMask, seaMask, MorphTypes.Open, kernel);
        Cv2.MorphologyEx(beachMask, beachMask, MorphTypes.Open, kernel);
        Cv2.MorphologyEx(dockMask, dockMask, MorphTypes.Open, kernel);

        using Mat dstRoi = new(mask, roiPx.ToCvRect());
        dstRoi.SetTo(Scalar.All(MaskBeach), beachMask);
        dstRoi.SetTo(Scalar.All(MaskSea), seaMask);
        dstRoi.SetTo(Scalar.All(MaskDock), dockMask);
        return mask;
    }

    /// <summary>
    /// Extracts sea-beach boundary transitions from a semantic mask (1=sea, 2=beach, 4=dock) and performs
    /// ordinary least-squares fitting of shoreline slope and signed distance in 1080p coordinates.
    /// </summary>
    public static CoastlineAnalysisResult AnalyzeMask(Mat mask, int frameWidth = 1920, int frameHeight = 1080)
    {
        if (mask is null || mask.Empty())
            return default;

        int mw = mask.Width;
        int mh = mask.Height;
        var roi = PatrolRoi.ToPixelRect(mw, mh);
        int fwdX1 = (int)(mw * 0.35);
        int fwdX2 = (int)(mw * 0.65);
        int fwdY1 = (int)(mh * 0.32);
        int fwdY2 = (int)(mh * 0.68);

        int rowStep = Math.Max(1, roi.Height / 90);
        int colStep = Math.Max(1, roi.Width / 160);
        int transitionGap = Math.Max(2, colStep * 3);

        var boundaryPts = new List<(double X1080, double Y1080)>(96);
        int seaLeftCount = 0;
        int seaRightCount = 0;
        int totalRoiSamples = 0;
        int seaSamples = 0;
        int beachSamples = 0;
        int fwdTotal = 0;
        int fwdDock = 0;

        for (int y = roi.Y; y < roi.Bottom; y += rowStep)
        {
            int lastSeaX = -1;
            int lastBeachX = -1;
            double bestTransitionX = -1;
            int bestTransitionSide = 0; // -1: sea on left, +1: sea on right

            for (int x = roi.X; x < roi.Right; x += colStep)
            {
                byte v = mask.At<byte>(y, x);
                totalRoiSamples++;
                if (v == MaskSea) seaSamples++;
                else if (v == MaskBeach) beachSamples++;

                if (x >= fwdX1 && x <= fwdX2 && y >= fwdY1 && y <= fwdY2)
                {
                    fwdTotal++;
                    if (v == MaskDock) fwdDock++;
                }

                if (v == MaskSea)
                {
                    if (lastBeachX >= 0 && (x - lastBeachX) <= transitionGap && bestTransitionX < 0)
                    {
                        bestTransitionX = (x + lastBeachX) * 0.5;
                        bestTransitionSide = 1; // beach on left, sea on right
                    }
                    lastSeaX = x;
                }
                else if (v == MaskBeach)
                {
                    if (lastSeaX >= 0 && (x - lastSeaX) <= transitionGap && bestTransitionX < 0)
                    {
                        bestTransitionX = (x + lastSeaX) * 0.5;
                        bestTransitionSide = -1; // sea on left, beach on right
                    }
                    lastBeachX = x;
                }
            }

            if (bestTransitionX >= 0)
            {
                double x1080 = bestTransitionX * (1920.0 / Math.Max(1, mw));
                double y1080 = y * (1080.0 / Math.Max(1, mh));
                boundaryPts.Add((x1080, y1080));
                if (bestTransitionSide < 0) seaLeftCount++;
                else if (bestTransitionSide > 0) seaRightCount++;
            }
        }

        double dockRatio = fwdTotal > 0 ? (double)fwdDock / fwdTotal : 0.0;
        double seaRatio = totalRoiSamples > 0 ? (double)seaSamples / totalRoiSamples : 0.0;
        double beachRatio = totalRoiSamples > 0 ? (double)beachSamples / totalRoiSamples : 0.0;
        int detectedSide = seaLeftCount > seaRightCount ? -1 : (seaRightCount > seaLeftCount ? 1 : 0);

        if (boundaryPts.Count < MinBoundaryPoints)
        {
            return new CoastlineAnalysisResult(
                HasCoastline: false,
                BoundaryPointCount: boundaryPts.Count,
                SlopeDxDy: 0.0,
                ShoreAngleDeg: 0.0,
                ShoreXAtFeet1080p: FeetX1080p,
                SignedShoreDistance1080p: 0.0,
                DetectedOceanSide: detectedSide,
                DockRatio: dockRatio,
                SeaRatio: seaRatio,
                BeachRatio: beachRatio);
        }

        // Ordinary least squares: x = slope * y + intercept
        double sumY = 0, sumX = 0;
        for (int i = 0; i < boundaryPts.Count; i++)
        {
            sumX += boundaryPts[i].X1080;
            sumY += boundaryPts[i].Y1080;
        }
        double meanX = sumX / boundaryPts.Count;
        double meanY = sumY / boundaryPts.Count;

        double cov = 0, varY = 0;
        for (int i = 0; i < boundaryPts.Count; i++)
        {
            double dy = boundaryPts[i].Y1080 - meanY;
            double dx = boundaryPts[i].X1080 - meanX;
            cov += dy * dx;
            varY += dy * dy;
        }

        double slopeDxDy = varY > 1e-6 ? cov / varY : 0.0;
        double intercept = meanX - slopeDxDy * meanY;
        double shoreAngleDeg = Math.Atan(slopeDxDy) * (180.0 / Math.PI);
        double shoreXAtFeet = slopeDxDy * FeetY1080p + intercept;

        // Positive distance means character feet (960, 760) are on the beach side away from the ocean
        double signedDist = detectedSide <= 0
            ? (FeetX1080p - shoreXAtFeet)
            : (shoreXAtFeet - FeetX1080p);

        return new CoastlineAnalysisResult(
            HasCoastline: true,
            BoundaryPointCount: boundaryPts.Count,
            SlopeDxDy: slopeDxDy,
            ShoreAngleDeg: shoreAngleDeg,
            ShoreXAtFeet1080p: shoreXAtFeet,
            SignedShoreDistance1080p: signedDist,
            DetectedOceanSide: detectedSide,
            DockRatio: dockRatio,
            SeaRatio: seaRatio,
            BeachRatio: beachRatio);
    }

    private bool CheckStall(Mat bgrFrame, long nowMs)
    {
        using Mat crop = StallCheckRoi.CropView(bgrFrame, out _);
        using Mat small = new();
        Cv2.Resize(crop, small, new Size(96, 64), 0, 0, InterpolationFlags.Area);
        using Mat gray = new();
        Cv2.CvtColor(small, gray, ColorConversionCodes.BGR2GRAY);

        if (_prevStallGray is null || _prevStallGray.Empty() || _prevStallGray.Size() != gray.Size())
        {
            _prevStallGray?.Dispose();
            _prevStallGray = gray.Clone();
            _stallSinceMs = null;
            return false;
        }

        using Mat diff = new();
        Cv2.Absdiff(gray, _prevStallGray, diff);
        double mad = Cv2.Mean(diff).Val0;

        _prevStallGray.Dispose();
        _prevStallGray = gray.Clone();

        if (mad < StallMadThreshold)
        {
            _stallSinceMs ??= nowMs;
            if ((nowMs - _stallSinceMs.Value) >= StallWindowMs)
            {
                _stallSinceMs = null;
                return true;
            }
        }
        else
        {
            _stallSinceMs = null;
            _consecutiveStalls = 0;
        }
        return false;
    }

    private static int ResolveInitialOceanSide(FishingPatrolDirection direction) => direction switch
    {
        FishingPatrolDirection.Left => -1,
        FishingPatrolDirection.Right => 1,
        _ => 0
    };

    public void Dispose()
    {
        _prevStallGray?.Dispose();
        _prevStallGray = null;
    }
}
