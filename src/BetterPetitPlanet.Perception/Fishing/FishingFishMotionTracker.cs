using BetterPetitPlanet.Capture;
using OpenCvSharp;
using PixelRect = System.Drawing.Rectangle;

namespace BetterPetitPlanet.Perception.Fishing;

/// <summary>Tracks the fish endpoint relative to the rod tip using pyramidal Lucas-Kanade optical flow.</summary>
internal sealed class FishingFishMotionTracker : IDisposable
{
    private PixelRect _crop;
    private long _generation;
    private System.Drawing.Size _client;
    private Mat _previous = new(), _current = new();
    private readonly Point2f[] _from = new Point2f[1];
    private Point2f[] _to = new Point2f[1];
    private readonly (long Time, double Distance)[] _history = new (long, double)[6];
    private int _count;
    private Point2f _rod, _fish;
    private long? _previousMs;

    public bool HasMotionEvidence => _count == _history.Length;

    public void Reset()
    {
        _crop = PixelRect.Empty;
        _previousMs = null;
        _count = 0;
    }

    public (double Velocity, bool Stalled) Update(CaptureFrameRef frame, long nowMs,
        LineSegmentGeometry? segment, VisionThresholds thresholds)
    {
        var client = frame.Info.ClientScreenRect.Size;
        double scale = FishingRegions.LengthScale(client);
        var bounds = new PixelRect(System.Drawing.Point.Empty, client);
        if (segment is null || segment.Length1080p < thresholds.Number("fishing.line.motionLength", 400, 1, 1920) ||
            segment.ContinuityRatio < thresholds.Number("fishing.line.motionContinuity", 0.85) ||
            segment.Y2 - segment.Y1 < 1080 * scale * thresholds.Number("fishing.line.motionHeightRatio", 0.07) ||
            !bounds.Contains(segment.Bounds))
        {
            Reset();
            return default;
        }

        if (_generation != frame.Info.Generation || _client != client ||
            (_previousMs is { } last && (nowMs <= last ||
                nowMs - last > thresholds.Number("fishing.line.motionGapMs", 120, 1, 500))))
            Reset();
        _generation = frame.Info.Generation;
        _client = client;

        int margin = Math.Max(1, (int)Math.Round(110 * scale));
        var safe = PixelRect.Inflate(_crop, -margin, -margin);
        if (!safe.Contains(segment.X2, segment.Y2))
        {
            int width = Math.Clamp((int)Math.Round(560 * scale), 1, client.Width);
            int height = Math.Clamp((int)Math.Round(400 * scale), 1, client.Height);
            var next = new PixelRect(Math.Clamp(segment.X2 - width / 2, 0, client.Width - width),
                Math.Clamp(segment.Y2 - height / 2, 0, client.Height - height), width, height);
            if (next != _crop)
            {
                Reset();
                _crop = next;
            }
        }
        if (_crop.IsEmpty || frame.CaptureROI(_crop) is not { } sample)
        {
            Reset();
            return default;
        }

        using var nativeGray = VisionPixels.Convert(sample, ColorConversionCodes.BGRA2GRAY);
        var size = new Size(Math.Max(1, (int)Math.Round(_crop.Width / (2 * scale))),
            Math.Max(1, (int)Math.Round(_crop.Height / (2 * scale))));
        Cv2.Resize(nativeGray, _current, size, interpolation: InterpolationFlags.Area);
        float sx = size.Width / (float)_crop.Width, sy = size.Height / (float)_crop.Height;
        Point2f ToCrop(int x, int y) => new((x - _crop.X) * sx, (y - _crop.Y) * sy);
        var rod = ToCrop(segment.X1, segment.Y1);
        var fish = ToCrop(segment.X2, segment.Y2);
        double maxJump = thresholds.Number("fishing.line.motionJump", 32, 1, 200);
        if (_previousMs.HasValue && (Distance(rod, _rod) > maxJump || Distance(fish, _fish) > maxJump))
        {
            _previousMs = null;
            _count = 0;
        }

        if (_previousMs.HasValue)
        {
            _from[0] = _fish;
            Cv2.CalcOpticalFlowPyrLK(_previous, _current, _from, ref _to,
                out byte[] status, out float[] errors, new Size(21, 21), 3);
            if (status.Length == 1 && status[0] == 1 && errors[0] < thresholds.Number("fishing.line.flowError", 30, 1, 255) &&
                Distance(_to[0], fish) < thresholds.Number("fishing.line.flowDistance", 12, 1, 100))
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
        if (!HasMotionEvidence) return (0, false);

        // Difference of the latest and preceding three-sample means.
        double elapsed = 0, distance = 0;
        for (int i = 0; i < 3; i++)
        {
            elapsed += _history[i + 3].Time - _history[i].Time;
            distance += _history[i + 3].Distance - _history[i].Distance;
        }
        double velocity = distance * 1000 / Math.Max(60, elapsed);
        return (velocity, velocity > thresholds.Number("fishing.line.stallVelocity", -20, -1000, 0));
    }

    private static double Distance(Point2f a, Point2f b) =>
        Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    public void Dispose()
    {
        _previous.Dispose();
        _current.Dispose();
    }
}
