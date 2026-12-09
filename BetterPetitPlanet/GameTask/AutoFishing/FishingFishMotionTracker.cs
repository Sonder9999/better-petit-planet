using System;
using System.Collections.Generic;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.AutoFishing;

/// <summary>
/// Tracks the underwater fish/bobber endpoint (P_fish) relative to the rod tip (P_rod)
/// using pyramid Lucas-Kanade optical flow on a 960x540 downscaled canvas.
/// </summary>
public sealed class FishingFishMotionTracker : IDisposable
{
    private const int FlowW = 960;
    private const int FlowH = 540;
    private const int MaxHistory = 18;

    private Mat? _prevGray;
    private Point2f? _rodPt;
    private Point2f? _fishPt;
    private readonly Queue<(long TimeMs, double Dist1080)> _distHist = new();

    public void Reset()
    {
        _prevGray?.Dispose();
        _prevGray = null;
        _rodPt = null;
        _fishPt = null;
        _distHist.Clear();
    }

    public (double Vel1080PerSec, bool IsStalled) Update(
        Mat bgr,
        long nowMs,
        TensionLevel level,
        LineSegmentGeometry? seg)
    {
        if (bgr is null || bgr.Empty())
            return (0.0, false);

        float sx = FlowW / (float)Math.Max(1, bgr.Width);
        float sy = FlowH / (float)Math.Max(1, bgr.Height);

        using var small = new Mat();
        Cv2.Resize(bgr, small, new Size(FlowW, FlowH), 0, 0, InterpolationFlags.Area);
        var gray = new Mat();
        Cv2.CvtColor(small, gray, ColorConversionCodes.BGR2GRAY);

        if (seg is not null)
        {
            float rx = seg.X1 * sx;
            float ry = seg.Y1 * sy;
            float fx = seg.X2 * sx;
            float fy = seg.Y2 * sy;

            _rodPt = _rodPt is { } oldRod
                ? new Point2f(0.9f * oldRod.X + 0.1f * rx, 0.9f * oldRod.Y + 0.1f * ry)
                : new Point2f(rx, ry);

            if (_fishPt is null && (level == TensionLevel.WhiteSafe || level == TensionLevel.YellowCaution))
            {
                _fishPt = new Point2f(fx, fy);
            }
        }

        if (_prevGray is not null && _fishPt is { } fp)
        {
            Point2f[] prevPts = [fp];
            Point2f[] nextPts = new Point2f[1];
            Cv2.CalcOpticalFlowPyrLK(
                _prevGray,
                gray,
                prevPts,
                ref nextPts,
                out byte[] status,
                out float[] _,
                new Size(21, 21),
                3);

            if (status.Length > 0 && status[0] == 1)
            {
                var tracked = nextPts[0];
                if (seg is not null && (level == TensionLevel.WhiteSafe || level == TensionLevel.YellowCaution))
                {
                    float sx2 = seg.X2 * sx;
                    float sy2 = seg.Y2 * sy;
                    double dx = tracked.X - sx2;
                    double dy = tracked.Y - sy2;
                    if (Math.Sqrt(dx * dx + dy * dy) < 22.0)
                    {
                        tracked = new Point2f(0.7f * tracked.X + 0.3f * sx2, 0.7f * tracked.Y + 0.3f * sy2);
                    }
                }

                _fishPt = tracked;

                if (_rodPt is { } rp)
                {
                    double dx = tracked.X - rp.X;
                    double dy = tracked.Y - rp.Y;
                    double dist1080 = Math.Sqrt(dx * dx + dy * dy) * 2.0; // 960x540 -> 1920x1080
                    _distHist.Enqueue((nowMs, dist1080));
                    while (_distHist.Count > MaxHistory)
                        _distHist.Dequeue();
                }
            }
        }

        _prevGray?.Dispose();
        _prevGray = gray;

        double vel = 0.0;
        bool isStalled = false;
        if (_distHist.Count >= 6)
        {
            var arr = _distHist.ToArray();
            int n = arr.Length;
            // Compare recent 3 samples mean vs ~100ms earlier samples
            double tNow = (arr[n - 1].TimeMs + arr[n - 2].TimeMs + arr[n - 3].TimeMs) / 3.0;
            double dNow = (arr[n - 1].Dist1080 + arr[n - 2].Dist1080 + arr[n - 3].Dist1080) / 3.0;

            int oldEnd = Math.Max(2, n - 4);
            int oldStart = Math.Max(0, oldEnd - 2);
            double tOld = 0.0;
            double dOld = 0.0;
            int cnt = 0;
            for (int i = oldStart; i <= oldEnd; i++)
            {
                tOld += arr[i].TimeMs;
                dOld += arr[i].Dist1080;
                cnt++;
            }
            tOld /= cnt;
            dOld /= cnt;

            double dtSec = Math.Max(0.02, (tNow - tOld) / 1000.0);
            vel = (dNow - dOld) / dtSec;
            // Stalled when fish is NOT approaching player at >= 20 px/s (1080p)
            isStalled = vel > -20.0;
        }

        return (vel, isStalled);
    }

    public void Dispose()
    {
        _prevGray?.Dispose();
        _prevGray = null;
    }
}
