using System;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Runtime;

public sealed partial class LiveFishingStopRunner
{
    internal FishingConfig? TourSettings { get; set; }
    internal Action? OnFishingProgress { get; set; }
    internal Action<string>? OnRejectedRetry { get; set; }
    internal string? LastRejectReason { get; private set; }

    private void ConfirmWaterline(double normal)
    {
        if (TourSettings is null || _twin is null) return;
        var frame = _twin.Current;
        if (frame.Phase != MotionPhase.Idle || frame.State.ActiveKeys != KeyMask.None) return;
        _twin.Apply(new MotionEvent(frame.Seq + 1, frame.MonoMs, MotionEventKind.Waterline,
            KeyMask.None, 0, 0, 0, true) { ShoreNormalDeg = normal });
    }

    private static readonly FishingWatchdogConfig DefaultWatchdog = new();

    private bool MissingBank(Mat image, double body, TwinState pose, FishingConfig settings)
    {
        if (!MissingWater(image, body, pose.CameraYawDeg, settings)) return false;
        if (IsInland) return true;
        var limits = settings.Watchdog;
        var (edge, ocean) = MeasureCoastWaterline(image, limits);
        return edge < limits.MissingCoastEdgeY && ocean < limits.MissingTopOceanFraction &&
            pose.EstimatedDriftCells >= settings.ReplanDriftCells;
    }

    // BGR. Warm sand/wood are red-dominant. Yellow-green grass lacks the blue component
    // of the shaded shoal, while pale reflections have too little chroma.
    private static bool WaterColor(Vec3b pixel, FishingWatchdogConfig limits)
    {
        int b = pixel.Item0, g = pixel.Item1, r = pixel.Item2;
        int contrast = limits.WaterColorContrast;
        if (b - r >= contrast && g - r >= contrast && Math.Max(b, g) - r >= 3 * contrast) return true;
        if (b - g >= contrast && b - r >= 3 * contrast && g >= r) return true;
        int green = g <= limits.DuskGreenMax ? limits.DuskGreenContrast : limits.ShallowGreenContrast;
        return g - r >= green && b >= g * limits.ShallowBlueRatio && b >= r - contrast && b <= g;
    }

    // Sample the expected forward or lateral strip in the existing arrival frames. No extra captures.
    internal static bool MissingWater(Mat image, double body, double camera, FishingConfig settings)
    {
        if (image.Empty() || image.Channels() is not (3 or 4) ||
            !CanViewWater(body, camera, settings.SideCastAllowed)) return false;
        using var small = new Mat();
        Cv2.Resize(image, small, new Size(200, 200), interpolation: InterpolationFlags.Area);
        using var bgr = new Mat();
        if (small.Channels() == 4) Cv2.CvtColor(small, bgr, ColorConversionCodes.BGRA2BGR);
        var pixels = (bgr.Empty() ? small : bgr).GetGenericIndexer<Vec3b>();
        var (dx, dy) = NavMath.Unit(body - camera);
        int water = 0, total = 0;
        for (int y = 0; y < small.Height; y++)
        for (int x = 0; x < small.Width; x++)
        {
            double u = x / (double)small.Width - .5, v = y / (double)small.Height - .5;
            double depth = u * dx + v * dy;
            if (depth < settings.Watchdog.WaterSampleNear || depth > settings.Watchdog.WaterSampleFar ||
                Math.Abs(u * dy - v * dx) > settings.Watchdog.WaterSampleHalfWidth) continue;
            total++;
            var pixel = pixels[y, x];
            if (WaterColor(pixel, settings.Watchdog)) water++;
        }
        return total > 0 && water < settings.Watchdog.MinimumWaterFraction * total;
    }
}
