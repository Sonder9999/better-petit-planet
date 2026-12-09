using System;
using System.Collections.Generic;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.AutoFishing;

public readonly record struct WhiteLineAnalysisResult(
    bool HasLine,
    double HeadingAngleDeg,
    double TargetX1080p,
    double TargetY1080p,
    int ComponentArea1080p,
    double UsedOuterRadius1080p);

public sealed record WhiteLinePatrolDecision(
    PatrolMoveAction Action,
    IReadOnlyList<string> MoveKeys,
    int YawDeltaPx,
    WhiteLineAnalysisResult Analysis,
    double CurrentOuterRadius1080p,
    long LostElapsedMs,
    string StatusText);

/// <summary>
/// Lakeside white-decal loop patrol controller.
/// Scans an annular band centered on the character feet (InnerRadius=60 to OuterRadius=500, adaptively expanding
/// on line loss), computes the forward white-component heading mapped to W/A/S/D, and stops safely after 7s loss.
/// </summary>
public sealed class WhiteLinePatrolController
{
    public const double DefaultInnerRadius1080p = 60.0;
    public const double DefaultOuterRadius1080p = 500.0;
    public const double DefaultMaxOuterRadius1080p = 740.0;
    public const double DefaultExpandStep1080p = 60.0;
    public const int DefaultLostLineTimeoutMs = 7000;

    private const double CenterNormX = 0.50;
    private const double CenterNormY = 0.72;
    private const int MinComponentArea1080p = 35;
    private const int SearchSpinYawPx = 42;
    private const int MaxFollowYawPx = 35;

    private readonly double _innerRadius1080p;
    private readonly double _baseOuterRadius1080p;
    private readonly double _maxOuterRadius1080p;
    private readonly double _expandStep1080p;
    private readonly int _lostLineTimeoutMs;

    private FishingPatrolDirection _direction;
    private double _currentOuterRadius1080p;
    private double? _lastHeadingDeg;
    private long? _lineLostSinceMs;

    public WhiteLinePatrolController(
        FishingPatrolDirection direction = FishingPatrolDirection.Auto,
        double innerRadius1080p = DefaultInnerRadius1080p,
        double baseOuterRadius1080p = DefaultOuterRadius1080p,
        double maxOuterRadius1080p = DefaultMaxOuterRadius1080p,
        double expandStep1080p = DefaultExpandStep1080p,
        int lostLineTimeoutMs = DefaultLostLineTimeoutMs)
    {
        _direction = direction;
        _innerRadius1080p = Math.Max(10.0, innerRadius1080p);
        _baseOuterRadius1080p = Math.Max(_innerRadius1080p + 40.0, baseOuterRadius1080p);
        _maxOuterRadius1080p = Math.Max(_baseOuterRadius1080p, maxOuterRadius1080p);
        _expandStep1080p = Math.Max(10.0, expandStep1080p);
        _lostLineTimeoutMs = Math.Max(1000, lostLineTimeoutMs);
        _currentOuterRadius1080p = _baseOuterRadius1080p;
    }

    public double CurrentOuterRadius1080p => _currentOuterRadius1080p;
    public double? LastHeadingDeg => _lastHeadingDeg;

    public FishingPatrolDirection Direction
    {
        get => _direction;
        set => _direction = value;
    }

    public void Reset()
    {
        _currentOuterRadius1080p = _baseOuterRadius1080p;
        _lastHeadingDeg = null;
        _lineLostSinceMs = null;
    }

    public WhiteLinePatrolDecision Step(Mat? bgrFrame, long nowMs, Mat? externalWhiteMask = null)
    {
        Mat? ownedMask = null;
        Mat? maskToUse = externalWhiteMask;
        try
        {
            if (maskToUse is null && bgrFrame is not null && !bgrFrame.Empty())
            {
                ownedMask = ExtractWhiteLineMask(bgrFrame);
                maskToUse = ownedMask;
            }

            if (maskToUse is null || maskToUse.Empty())
            {
                return new WhiteLinePatrolDecision(
                    PatrolMoveAction.Stop,
                    Array.Empty<string>(),
                    0,
                    default,
                    _currentOuterRadius1080p,
                    0,
                    "白线巡线 · 无有效画面");
            }

            var analysis = AnalyzeWhiteMask(
                maskToUse,
                _innerRadius1080p,
                _currentOuterRadius1080p,
                _lastHeadingDeg);

            if (!analysis.HasLine)
            {
                _lineLostSinceMs ??= nowMs;
                long lostMs = nowMs - _lineLostSinceMs.Value;
                if (lostMs >= _lostLineTimeoutMs)
                {
                    return new WhiteLinePatrolDecision(
                        PatrolMoveAction.SafeStopTimeout,
                        Array.Empty<string>(),
                        0,
                        analysis,
                        _currentOuterRadius1080p,
                        lostMs,
                        $"白线丢失超时 ({_lostLineTimeoutMs / 1000}s) · 已安全停机");
                }

                _currentOuterRadius1080p = Math.Min(_maxOuterRadius1080p, _currentOuterRadius1080p + _expandStep1080p);
                int spinSign = _direction == FishingPatrolDirection.Left ? -1 : 1;
                return new WhiteLinePatrolDecision(
                    PatrolMoveAction.SearchSpin,
                    Array.Empty<string>(),
                    spinSign * SearchSpinYawPx,
                    analysis,
                    _currentOuterRadius1080p,
                    lostMs,
                    $"白线丢失 · 扩径至 {_currentOuterRadius1080p:0}px 原地寻线");
            }

            _lineLostSinceMs = null;
            _currentOuterRadius1080p = _baseOuterRadius1080p;
            _lastHeadingDeg = analysis.HeadingAngleDeg;

            var keys = MapAngleToWasdKeys(analysis.HeadingAngleDeg);
            int yawPx = Math.Clamp((int)Math.Round(analysis.HeadingAngleDeg * 0.45), -MaxFollowYawPx, MaxFollowYawPx);

            PatrolMoveAction action = Math.Abs(analysis.HeadingAngleDeg) <= 20.0
                ? PatrolMoveAction.MoveForward
                : (analysis.HeadingAngleDeg < 0 ? PatrolMoveAction.TurnLeft : PatrolMoveAction.TurnRight);

            return new WhiteLinePatrolDecision(
                action,
                keys,
                yawPx,
                analysis,
                _currentOuterRadius1080p,
                0,
                $"白线巡线 · 方位 {analysis.HeadingAngleDeg:0}° ({string.Join("+", keys)})");
        }
        finally
        {
            ownedMask?.Dispose();
        }
    }

    public static Mat ExtractWhiteLineMask(Mat bgrFrame)
    {
        var mask = new Mat(bgrFrame.Rows, bgrFrame.Cols, MatType.CV_8UC1, Scalar.All(0));
        if (bgrFrame.Empty() || bgrFrame.Channels() != 3)
            return mask;

        using Mat hsv = new();
        Cv2.CvtColor(bgrFrame, hsv, ColorConversionCodes.BGR2HSV);
        Cv2.InRange(hsv, new Scalar(0, 0, 215), new Scalar(180, 42, 255), mask);

        using Mat kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(3, 3));
        Cv2.MorphologyEx(mask, mask, MorphTypes.Open, kernel);
        return mask;
    }

    public static WhiteLineAnalysisResult AnalyzeWhiteMask(
        Mat whiteMask,
        double innerRadius1080p,
        double outerRadius1080p,
        double? preferredHeadingDeg = null)
    {
        if (whiteMask is null || whiteMask.Empty())
            return default;

        int w = whiteMask.Width;
        int h = whiteMask.Height;
        double scaleLen = FishingNormalizedRect.LengthScaleFrom1080p(w, h);
        double areaScale = FishingNormalizedRect.AreaScaleFrom1080p(w, h);

        int cx = (int)Math.Round(w * CenterNormX);
        int cy = (int)Math.Round(h * CenterNormY);
        int innerR = Math.Max(4, (int)Math.Round(innerRadius1080p * scaleLen));
        int outerR = Math.Max(innerR + 8, (int)Math.Round(outerRadius1080p * scaleLen));

        using Mat ringMask = new(h, w, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Circle(ringMask, new Point(cx, cy), outerR, Scalar.All(255), -1);
        Cv2.Circle(ringMask, new Point(cx, cy), innerR, Scalar.All(0), -1);

        using Mat band = new();
        Cv2.BitwiseAnd(whiteMask, ringMask, band);

        using Mat labels = new();
        using Mat stats = new();
        using Mat centroids = new();
        int count = Cv2.ConnectedComponentsWithStats(band, labels, stats, centroids);

        double bestScore = double.NegativeInfinity;
        double bestAngle = 0.0;
        double bestX1080 = 0.0;
        double bestY1080 = 0.0;
        int bestArea1080 = 0;

        double prefAngle = preferredHeadingDeg ?? 0.0;

        for (int i = 1; i < count; i++)
        {
            int rawArea = stats.At<int>(i, (int)ConnectedComponentsTypes.Area);
            int area1080 = (int)Math.Round(rawArea / Math.Max(1e-6, areaScale));
            if (area1080 < MinComponentArea1080p)
                continue;

            double px = centroids.At<double>(i, 0);
            double py = centroids.At<double>(i, 1);
            double dx = px - cx;
            double dy = cy - py; // upward on screen is positive forward
            double angleDeg = Math.Atan2(dx, dy) * (180.0 / Math.PI);
            double angleDiff = Math.Abs(NormalizeAngleDeg(angleDeg - prefAngle));

            // Avoid sharp backward reversals (> 130 deg) when following an active heading
            if (preferredHeadingDeg.HasValue && angleDiff > 130.0)
                continue;

            // Favor components aligned with forward/previous heading and larger clean decal patches
            double score = Math.Min(area1080, 1500) * 0.45 - angleDiff * 6.0;
            if (score > bestScore)
            {
                bestScore = score;
                bestAngle = angleDeg;
                bestX1080 = px * (1920.0 / Math.Max(1, w));
                bestY1080 = py * (1080.0 / Math.Max(1, h));
                bestArea1080 = area1080;
            }
        }

        if (bestArea1080 == 0)
        {
            return new WhiteLineAnalysisResult(
                HasLine: false,
                HeadingAngleDeg: 0.0,
                TargetX1080p: 0.0,
                TargetY1080p: 0.0,
                ComponentArea1080p: 0,
                UsedOuterRadius1080p: outerRadius1080p);
        }

        return new WhiteLineAnalysisResult(
            HasLine: true,
            HeadingAngleDeg: bestAngle,
            TargetX1080p: bestX1080,
            TargetY1080p: bestY1080,
            ComponentArea1080p: bestArea1080,
            UsedOuterRadius1080p: outerRadius1080p);
    }

    public static IReadOnlyList<string> MapAngleToWasdKeys(double angleDeg)
    {
        double a = NormalizeAngleDeg(angleDeg);
        if (a is >= -22.5 and <= 22.5) return new[] { "W" };
        if (a is > 22.5 and <= 67.5) return new[] { "W", "D" };
        if (a is > 67.5 and <= 112.5) return new[] { "D" };
        if (a is > 112.5 and <= 157.5) return new[] { "S", "D" };
        if (a is < -22.5 and >= -67.5) return new[] { "W", "A" };
        if (a is < -67.5 and >= -112.5) return new[] { "A" };
        if (a is < -112.5 and >= -157.5) return new[] { "S", "A" };
        return new[] { "S" };
    }

    private static double NormalizeAngleDeg(double deg)
    {
        while (deg > 180.0) deg -= 360.0;
        while (deg < -180.0) deg += 360.0;
        return deg;
    }
}
