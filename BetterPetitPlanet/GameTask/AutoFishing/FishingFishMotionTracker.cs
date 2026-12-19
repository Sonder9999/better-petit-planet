using System;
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
    private readonly Mat _small = new();
    private Mat _previous = new(), _current = new();
    private readonly Point2f[] _from = new Point2f[1];
    private Point2f[] _to = new Point2f[1];
    private readonly (long Time, double Distance)[] _history = new (long, double)[6];
    private int _count;
    private Point2f _rod, _fish;
    private long? _previousMs;
    private Size _size;

    public bool HasMotionEvidence => _count == _history.Length;

    public void Reset()
    {
        _previousMs = null;
        _count = 0;
    }

    public (double Vel1080PerSec, bool IsStalled) Update(
        Mat bgr, long nowMs, TensionLevel level, LineSegmentGeometry? seg)
    {
        if (bgr is null || bgr.Empty() || level == TensionLevel.None ||
            seg is not { Length1080p: >= 400, ContinuityRatio: >= 0.85 } ||
            seg.Y2 - seg.Y1 < bgr.Height * 0.07 ||
            !Inside(seg.X1, seg.Y1, bgr) || !Inside(seg.X2, seg.Y2, bgr))
        {
            Reset();
            return (0, false);
        }

        float sx = (float)FlowW / bgr.Width, sy = (float)FlowH / bgr.Height;
        var rod = new Point2f(seg.X1 * sx, seg.Y1 * sy);
        var fish = new Point2f(seg.X2 * sx, seg.Y2 * sy);
        if (_previousMs is { } previous && (nowMs <= previous || nowMs - previous > 120 ||
            _size != bgr.Size() || Distance(rod, _rod) > 32 || Distance(fish, _fish) > 32))
            Reset();

        Cv2.Resize(bgr, _small, new Size(FlowW, FlowH), 0, 0, InterpolationFlags.Area);
        Cv2.CvtColor(_small, _current, ColorConversionCodes.BGR2GRAY);
        if (_previousMs.HasValue)
        {
            _from[0] = _fish;
            Cv2.CalcOpticalFlowPyrLK(_previous, _current, _from, ref _to,
                out byte[] status, out float[] errors, new Size(21, 21), 3);
            if (status.Length == 1 && status[0] == 1 && errors[0] < 30 && Distance(_to[0], fish) < 12)
            {
                fish = new Point2f(.7f * _to[0].X + .3f * fish.X, .7f * _to[0].Y + .3f * fish.Y);
                if (_count == _history.Length)
                {
                    Array.Copy(_history, 1, _history, 0, _count - 1);
                    _count--;
                }
                _history[_count++] = (nowMs, 2 * Distance(fish, rod));
            }
            else
                _count = 0;
        }

        (_previous, _current) = (_current, _previous);
        _rod = rod;
        _fish = fish;
        _previousMs = nowMs;
        _size = bgr.Size();
        if (!HasMotionEvidence) return (0, false);

        // Difference of the latest and preceding three-sample means.
        double elapsed = 0, distance = 0;
        for (int i = 0; i < 3; i++)
        {
            elapsed += _history[i + 3].Time - _history[i].Time;
            distance += _history[i + 3].Distance - _history[i].Distance;
        }
        double velocity = distance * 1000 / Math.Max(60, elapsed);
        return (velocity, velocity > -20);
    }

    private static bool Inside(int x, int y, Mat frame) =>
        x >= 0 && y >= 0 && x < frame.Width && y < frame.Height;

    private static double Distance(Point2f a, Point2f b) =>
        Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    public void Dispose()
    {
        _previous.Dispose();
        _current.Dispose();
        _small.Dispose();
    }
}
