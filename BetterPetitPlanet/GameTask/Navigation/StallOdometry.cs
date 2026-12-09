using System;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Navigation;

/// <summary>
/// Visual stall detector (phase-correlation + frame-diff motion guard).
/// Used strictly to detect obstacle/wall stalls without corrupting 2D pose coordinates with 3D camera parallax.
/// </summary>
public sealed class StallOdometry : IDisposable
{
    private readonly double _stallMotionThresholdPx;
    private readonly double _lowTextureStdThreshold;
    private readonly int _hardStallTicksRequired;

    private Mat? _prevGray32F;
    private int _consecutiveStallTicks;
    private double _lastMotionPx;
    private bool _disposed;

    public int ConsecutiveStallTicks => _consecutiveStallTicks;
    public double LastMotionPx => _lastMotionPx;
    public bool IsHardStalled => _consecutiveStallTicks >= _hardStallTicksRequired;

    public StallOdometry(
        double stallMotionThresholdPx = 4.5,
        int hardStallTicksRequired = 3,
        double lowTextureStdThreshold = 8.0)
    {
        _stallMotionThresholdPx = Math.Max(0.5, stallMotionThresholdPx);
        _hardStallTicksRequired = Math.Max(1, hardStallTicksRequired);
        _lowTextureStdThreshold = Math.Max(1.0, lowTextureStdThreshold);
    }

    public void Reset()
    {
        _prevGray32F?.Dispose();
        _prevGray32F = null;
        _consecutiveStallTicks = 0;
        _lastMotionPx = 0.0;
    }

    /// <summary>
    /// Updates stall state from the latest BGR game frame.
    /// Set <paramref name="cameraTurning"/> to true while rotating the mouse so pure camera turns never count as forward motion or stall.
    /// </summary>
    public bool Update(Mat frameBgr, bool expectingMovement, bool cameraTurning = false)
    {
        if (_disposed || frameBgr is null || frameBgr.Empty())
            return false;

        using var roiGray = ExtractCenterFloorRoi32F(frameBgr, out double stdDev);
        if (_prevGray32F is null || _prevGray32F.Size() != roiGray.Size())
        {
            _prevGray32F?.Dispose();
            _prevGray32F = roiGray.Clone();
            _lastMotionPx = 0.0;
            return false;
        }

        if (!expectingMovement || cameraTurning)
        {
            _prevGray32F.Dispose();
            _prevGray32F = roiGray.Clone();
            if (!expectingMovement)
                _consecutiveStallTicks = 0;
            return false;
        }

        // Low-texture guard (open ocean / blank snow): never accumulate fake hard-stalls.
        if (stdDev < _lowTextureStdThreshold)
        {
            _prevGray32F.Dispose();
            _prevGray32F = roiGray.Clone();
            _consecutiveStallTicks = Math.Max(0, _consecutiveStallTicks - 1);
            return false;
        }

        using var emptyWindow = new Mat();
        var shift = Cv2.PhaseCorrelate(_prevGray32F, roiGray, emptyWindow, out double response);
        _prevGray32F.Dispose();
        _prevGray32F = roiGray.Clone();

        // Low phase response means mismatch / sudden occlusion 鈥?don't falsely accumulate stall.
        if (response < 0.08)
        {
            _lastMotionPx = 0.0;
            return false;
        }

        // Normalize to 720p logical scale.
        double scaleTo720 = 720.0 / Math.Max(1, frameBgr.Height);
        double motionPx = double.Hypot(shift.X, shift.Y) * scaleTo720;
        _lastMotionPx = motionPx;

        if (motionPx < _stallMotionThresholdPx)
            _consecutiveStallTicks++;
        else
            _consecutiveStallTicks = 0;

        return IsHardStalled;
    }

    private static Mat ExtractCenterFloorRoi32F(Mat frameBgr, out double stdDev)
    {
        int w = frameBgr.Width;
        int h = frameBgr.Height;
        // Focus on lower-center ground band (avoids sky, top HUD, and bottom hotbar).
        int x0 = (int)(w * 0.22);
        int y0 = (int)(h * 0.42);
        int rw = Math.Max(32, (int)(w * 0.56));
        int rh = Math.Max(32, (int)(h * 0.38));

        using var roi = new Mat(frameBgr, new Rect(x0, y0, Math.Min(rw, w - x0), Math.Min(rh, h - y0)));
        using var resized = new Mat();
        Cv2.Resize(roi, resized, new Size(256, 144), 0, 0, InterpolationFlags.Area);
        using var gray = new Mat();
        Cv2.CvtColor(resized, gray, ColorConversionCodes.BGR2GRAY);

        Cv2.MeanStdDev(gray, out _, out var stdScalar);
        stdDev = stdScalar.Val0;

        var f32 = new Mat();
        gray.ConvertTo(f32, MatType.CV_32FC1);
        return f32;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _prevGray32F?.Dispose();
        _prevGray32F = null;
    }
}
