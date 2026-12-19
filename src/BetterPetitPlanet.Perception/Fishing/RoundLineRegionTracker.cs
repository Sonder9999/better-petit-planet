using System.Drawing;

namespace BetterPetitPlanet.Perception.Fishing;

/// <summary>The band prediction expires independently of the optional strict-red ROI lock.</summary>
internal sealed class RoundLineRegionTracker
{
    private long _generation;
    private Size _size;
    private long? _lastReliableMs;
    private int _trackedFrames;
    private LineSegmentGeometry? _prediction;
    private LineSegmentGeometry? _last;
    private int _count;
    private long _started;
    private Rectangle _union;

    public Rectangle LockedROI { get; private set; }
    public TensionLevel PreviousLevel { get; private set; }

    public void Reset()
    {
        _lastReliableMs = null;
        _trackedFrames = 0;
        _prediction = null;
        PreviousLevel = TensionLevel.None;
        ClearLock();
    }

    private void ClearLock()
    {
        LockedROI = Rectangle.Empty;
        _last = null;
        _count = 0;
    }

    public LineSegmentGeometry? BeginFrame(long generation, Size size, long nowMs, bool lockRegion, VisionThresholds thresholds)
    {
        if (_generation != generation || _size != size ||
            (_lastReliableMs is { } last && (nowMs < last ||
                nowMs - last > thresholds.Number("fishing.line.predictionMaxAgeMs", 250, 1, 1000))))
            Reset();
        if (!lockRegion)
            ClearLock();
        _generation = generation;
        _size = size;
        return _trackedFrames < thresholds.Number("fishing.line.maxTrackedFrames", 14, 0, 100) ? _prediction : null;
    }

    public void Observe(long nowMs, Rectangle baseROI, double scale, TensionResult result,
        bool lockRegion, VisionThresholds thresholds)
    {
        _prediction = result.PrimaryLine;
        PreviousLevel = result.Level;
        _trackedFrames = result.DetectionPath == LineDetectionPath.Track ? _trackedFrames + 1 : 0;
        if (_prediction is not { } segment)
            return;
        _lastReliableMs = nowMs;
        if (!lockRegion || !LockedROI.IsEmpty)
            return;

        if (_last is { } previous && IsConsistent(previous, segment, scale, thresholds))
        {
            _count++;
            _union = Rectangle.Union(_union, segment.Bounds);
        }
        else
        {
            _count = 1;
            _started = nowMs;
            _union = segment.Bounds;
        }
        _last = segment;
        if (_count >= thresholds.Number("fishing.line.lockFrames", 4, 1, 60) &&
            nowMs - _started >= thresholds.Number("fishing.line.lockDurationMs", 500, 0, 5000))
        {
            var padded = Rectangle.Inflate(_union,
                (int)Math.Round(thresholds.Number("fishing.line.lockPadX", 96, 0, 500) * scale),
                (int)Math.Round(thresholds.Number("fishing.line.lockPadY", 64, 0, 500) * scale));
            LockedROI = Rectangle.Intersect(padded, baseROI);
        }
    }

    private static bool IsConsistent(LineSegmentGeometry first, LineSegmentGeometry second, double scale, VisionThresholds thresholds)
    {
        double angle = Math.Abs(first.AngleDeg - second.AngleDeg) % 180;
        double dx = (second.X1 + second.X2 - first.X1 - first.X2) * 0.5;
        double dy = (second.Y1 + second.Y2 - first.Y1 - first.Y2) * 0.5;
        double radians = first.AngleDeg * Math.PI / 180;
        double normal = Math.Abs(-dx * Math.Sin(radians) + dy * Math.Cos(radians));
        return Math.Min(angle, 180 - angle) < thresholds.Number("fishing.line.lockAngle", 15, 1, 90) &&
            normal < thresholds.Number("fishing.line.lockDistance", 24, 1, 200) * scale;
    }
}
