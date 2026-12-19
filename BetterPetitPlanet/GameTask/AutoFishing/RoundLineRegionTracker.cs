using System;

namespace BetterPetitPlanet.GameTask.AutoFishing;

/// <summary>
/// Owns the short-lived prediction and a separate debug/legacy ROI. The detector clears
/// both on wheel loss. Update retains its absence grace for standalone ROI callers.
/// </summary>
public sealed class RoundLineRegionTracker
{
    public static readonly FishingNormalizedRect LineBaseRoi = new(0.260, 0.180, 0.940, 0.700);

    public int MinConsistentFrames { get; }
    public int MinLockDurationMs { get; }
    public int UnlockAbsentMs { get; }
    public int PadX1080p { get; }
    public int PadY1080p { get; }

    private FishingPixelRect? _lockedRoi;
    private LineSegmentGeometry? _lastSeg;
    private int _consistentCount;
    private long? _firstConsistentMs;
    private (int X1, int Y1, int X2, int Y2)? _unionBounds;
    private long? _iconAbsentSinceMs;

    public FishingPixelRect? LockedRoi => _lockedRoi;
    public LineSegmentGeometry? LastReliableLine { get; private set; }
    public long? LastReliableMs { get; private set; }
    public int FailureCount { get; private set; }
    internal TensionLevel PreviousLevel { get; private set; }
    private int _trackedFrames;
    private int _frameWidth, _frameHeight;

    internal LineSegmentGeometry? BeginFrame(int width, int height, long nowMs)
    {
        if (width != _frameWidth || height != _frameHeight ||
            (LastReliableMs is { } last && (nowMs < last || nowMs - last > 250)))
            Reset();

        _frameWidth = width;
        _frameHeight = height;
        return _trackedFrames < 14 && FailureCount == 0 ? LastReliableLine : null;
    }

    internal void Observe(long nowMs, LineSegmentGeometry? line, TensionLevel level, LineDetectionPath path)
    {
        PreviousLevel = level;
        _trackedFrames = path == LineDetectionPath.Track ? _trackedFrames + 1 : 0;
        if (line is null)
        {
            FailureCount++;
            return;
        }
        FailureCount = 0;
        LastReliableMs = nowMs;
        LastReliableLine = line;
    }

    public RoundLineRegionTracker(
        int minConsistentFrames = 4,
        int minLockDurationMs = 500,
        int unlockAbsentMs = 500,
        int padX1080p = 96,
        int padY1080p = 64)
    {
        MinConsistentFrames = minConsistentFrames;
        MinLockDurationMs = minLockDurationMs;
        UnlockAbsentMs = unlockAbsentMs;
        PadX1080p = padX1080p;
        PadY1080p = padY1080p;
    }

    public void Reset()
    {
        LastReliableLine = null;
        LastReliableMs = null;
        FailureCount = _trackedFrames = 0;
        PreviousLevel = TensionLevel.None;
        _lockedRoi = null;
        _lastSeg = null;
        _consistentCount = 0;
        _firstConsistentMs = null;
        _unionBounds = null;
        _iconAbsentSinceMs = null;
    }

    public FishingPixelRect GetActiveRoi(int frameW, int frameH)
    {
        var baseRect = LineBaseRoi.ToPixelRect(frameW, frameH);
        if (_lockedRoi is { } locked)
        {
            var inter = locked.Intersect(baseRect);
            if (inter.Area > 0)
                return inter;
        }
        return baseRect;
    }

    public FishingPixelRect? Update(
        long nowMs,
        int frameW,
        int frameH,
        bool isReelIconPresent,
        LineSegmentGeometry? detectedLine)
    {
        if (!isReelIconPresent)
        {
            if (_iconAbsentSinceMs is null)
                _iconAbsentSinceMs = nowMs;
            else if ((nowMs - _iconAbsentSinceMs.Value) >= UnlockAbsentMs)
                Reset();
            return _lockedRoi;
        }

        _iconAbsentSinceMs = null;

        if (_lockedRoi is not null)
            return _lockedRoi;

        if (detectedLine is null)
            return null;

        double lenScale = FishingNormalizedRect.LengthScaleFrom1080p(frameW, frameH);
        var segBox = (
            X1: Math.Min(detectedLine.X1, detectedLine.X2),
            Y1: Math.Min(detectedLine.Y1, detectedLine.Y2),
            X2: Math.Max(detectedLine.X1, detectedLine.X2),
            Y2: Math.Max(detectedLine.Y1, detectedLine.Y2));

        if (_lastSeg is not null &&
            AngleDiffDeg(_lastSeg.AngleDeg, detectedLine.AngleDeg) < 15.0 &&
            NormalDistance1080p(_lastSeg, detectedLine, lenScale) < 24.0 &&
            _unionBounds is { } ub)
        {
            _consistentCount++;
            _unionBounds = (
                Math.Min(ub.X1, segBox.X1),
                Math.Min(ub.Y1, segBox.Y1),
                Math.Max(ub.X2, segBox.X2),
                Math.Max(ub.Y2, segBox.Y2));
        }
        else
        {
            _consistentCount = 1;
            _firstConsistentMs = nowMs;
            _unionBounds = segBox;
        }

        _lastSeg = detectedLine;

        if (_consistentCount >= MinConsistentFrames &&
            _firstConsistentMs is not null &&
            (nowMs - _firstConsistentMs.Value) >= MinLockDurationMs &&
            _unionBounds is { } bounds)
        {
            int padX = (int)Math.Round(PadX1080p * lenScale);
            int padY = (int)Math.Round(PadY1080p * lenScale);
            var baseRect = LineBaseRoi.ToPixelRect(frameW, frameH);
            int rx = Math.Max(0, bounds.X1 - padX);
            int ry = Math.Max(0, bounds.Y1 - padY);
            var rawLock = new FishingPixelRect(
                rx,
                ry,
                Math.Max(1, (bounds.X2 - bounds.X1) + 2 * padX),
                Math.Max(1, (bounds.Y2 - bounds.Y1) + 2 * padY));
            var inter = rawLock.Intersect(baseRect);
            if (inter.Area > 0)
                _lockedRoi = inter;
        }

        return _lockedRoi;
    }

    private static double AngleDiffDeg(double a, double b)
    {
        double diff = Math.Abs(a - b) % 180.0;
        return diff > 90.0 ? 180.0 - diff : diff;
    }

    private static double NormalDistance1080p(LineSegmentGeometry segA, LineSegmentGeometry segB, double lenScale)
    {
        double mxA = (segA.X1 + segA.X2) * 0.5;
        double myA = (segA.Y1 + segA.Y2) * 0.5;
        double mxB = (segB.X1 + segB.X2) * 0.5;
        double myB = (segB.Y1 + segB.Y2) * 0.5;
        double rad = segA.AngleDeg * Math.PI / 180.0;
        double nx = -Math.Sin(rad);
        double ny = Math.Cos(rad);
        double distPx = Math.Abs((mxB - mxA) * nx + (myB - myA) * ny);
        return distPx / Math.Max(1e-6, lenScale);
    }
}
