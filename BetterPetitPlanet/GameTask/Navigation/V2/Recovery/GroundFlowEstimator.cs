using System;
using System.Collections.Generic;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using BetterPetitPlanet.GameTask.Navigation.V2.Localization;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Recovery;

public sealed record GroundFlowOptions
{
    public int MinValidBlocks { get; init; } = 8;
    public double MinTextureStdDev { get; init; } = 6.0;
    public double MinPhaseResponse { get; init; } = 0.15;
    public double MaxPixelShiftFraction { get; init; } = 0.15;
    // Calibrated ground scale (meters per normalized viewport unit). Null means qualitative only.
    public double? MetersPerNormUnit { get; init; }
}

public readonly record struct FlowBlockSample(
    double DxNorm,
    double DyNorm,
    double Response,
    double StdDev);

public sealed record GroundFlowObservation(
    bool IsKnown,
    bool IsSuppressed,
    double BgDxNorm,
    double BgDyNorm,
    double ForwardNormPerSec,
    double LateralNormPerSec,
    double? ForwardMps,
    double? LateralMps,
    int ValidBlocks,
    int TotalBlocks,
    double MeanAbsDiff,
    double DtSeconds,
    string Reason)
{
    public static GroundFlowObservation Unknown(string reason, int validBlocks = 0, int totalBlocks = 0, double dtSeconds = 0, bool suppressed = false) =>
        new(false, suppressed, 0, 0, 0, 0, null, null, validBlocks, totalBlocks, 0, dtSeconds, reason);
}

/// <summary>
/// Multi-block robust 2D ground optical flow estimator (Section 4.4).
/// Retains signed 2D displacement vectors across textured static ground blocks while excluding
/// the player center and HUD zones so WallStop (zero forward, zero lateral) and Slide (consistent lateral)
/// can be separated cleanly.
/// </summary>
public sealed class GroundFlowEstimator
{
    // Phase 0.2 reference ground ROI (right of player).
    public static readonly UvRect ReferenceGroundRoi = new(0.57031, 0.32639, 0.79297, 0.66667);

    // 16 candidate static ground blocks on left and right flanks (4x2 on right ref zone, 4x2 on left mirror zone),
    // avoiding center player (0.40..0.60, 0.34..0.72), top HUD (<0.16), bottom-left HUD, and right-edge action HUD (>0.84).
    private static readonly UvRect[] DefaultGroundBlocks = BuildDefaultBlocks();

    private readonly GroundFlowOptions _options;

    public GroundFlowEstimator(GroundFlowOptions? options = null)
    {
        _options = options ?? new GroundFlowOptions();
    }

    public GroundFlowObservation Estimate(
        Mat previousBgr,
        Mat currentBgr,
        double dtSeconds,
        double plannedWorldBearingDeg,
        double cameraYawDeg = 0,
        bool suppressed = false)
    {
        if (suppressed)
            return GroundFlowObservation.Unknown("Suppressed", 0, DefaultGroundBlocks.Length, dtSeconds, suppressed: true);

        if (previousBgr is null || currentBgr is null || previousBgr.Empty() || currentBgr.Empty() ||
            previousBgr.Size() != currentBgr.Size() || !double.IsFinite(dtSeconds) || dtSeconds <= 1e-4)
        {
            return GroundFlowObservation.Unknown("InvalidFrameOrDt", 0, DefaultGroundBlocks.Length, dtSeconds);
        }

        int w = previousBgr.Width;
        int h = previousBgr.Height;
        using var prevGray = FrameRoiMath.ToGray(previousBgr);
        using var currGray = FrameRoiMath.ToGray(currentBgr);

        var samples = new List<FlowBlockSample>(DefaultGroundBlocks.Length);
        double diffSum = 0;

        foreach (var blockRoi in DefaultGroundBlocks)
        {
            if (!FrameRoiMath.TryPixelRect(w, h, blockRoi, out var rect) || rect.Width < 16 || rect.Height < 16)
                continue;

            using var prevCrop = new Mat(prevGray, rect);
            using var currCrop = new Mat(currGray, rect);

            Cv2.MeanStdDev(prevCrop, out _, out Scalar stdPrev);
            Cv2.MeanStdDev(currCrop, out _, out Scalar stdCurr);
            if (stdPrev.Val0 < _options.MinTextureStdDev || stdCurr.Val0 < _options.MinTextureStdDev)
                continue;

            using var diff = new Mat();
            Cv2.Absdiff(prevCrop, currCrop, diff);
            double mad = Cv2.Mean(diff).Val0;

            using var prevF = new Mat();
            using var currF = new Mat();
            prevCrop.ConvertTo(prevF, MatType.CV_32FC1);
            currCrop.ConvertTo(currF, MatType.CV_32FC1);
            using var hann = new Mat();
            Cv2.CreateHanningWindow(hann, prevF.Size(), MatType.CV_32FC1);

            var shift = Cv2.PhaseCorrelate(prevF, currF, hann, out double response);
            if (!double.IsFinite(shift.X) || !double.IsFinite(shift.Y) || !double.IsFinite(response))
                continue;
            if (response < _options.MinPhaseResponse)
                continue;

            // PhaseCorrelate uses a floating midpoint but centers the peak on an integer bin.
            // An odd padded DFT axis therefore reports +0.5 px even on stationary ground.
            double dxNorm = (shift.X - (Cv2.GetOptimalDFTSize(rect.Width) % 2) * .5) / w;
            double dyNorm = (shift.Y - (Cv2.GetOptimalDFTSize(rect.Height) % 2) * .5) / h;
            if (Math.Abs(dxNorm) > _options.MaxPixelShiftFraction || Math.Abs(dyNorm) > _options.MaxPixelShiftFraction)
                continue;

            samples.Add(new FlowBlockSample(dxNorm, dyNorm, response, Math.Min(stdPrev.Val0, stdCurr.Val0)));
            diffSum += mad;
        }

        if (samples.Count < _options.MinValidBlocks)
            return GroundFlowObservation.Unknown("LowTexture", samples.Count, DefaultGroundBlocks.Length, dtSeconds);

        double medianDx = Median(samples, s => s.DxNorm);
        double medianDy = Median(samples, s => s.DyNorm);
        double meanMad = diffSum / samples.Count;

        // Character apparent motion on screen is opposite to background ground motion.
        double charVx = -medianDx / dtSeconds;
        double charVy = -medianDy / dtSeconds;

        // Planned direction in screen space relative to current camera yaw (0 deg = up = (0, -1), 90 deg = right = (+1, 0)).
        double localDeg = plannedWorldBearingDeg - cameraYawDeg;
        double rad = localDeg * (Math.PI / 180.0);
        double fwdX = Math.Sin(rad);
        double fwdY = -Math.Cos(rad);
        // Right-hand lateral unit vector (+90 deg clockwise from forward).
        double latX = Math.Cos(rad);
        double latY = Math.Sin(rad);

        double forwardNormPerSec = charVx * fwdX + charVy * fwdY;
        double lateralNormPerSec = charVx * latX + charVy * latY;

        double? fwdMps = _options.MetersPerNormUnit is double scale && double.IsFinite(scale) && scale > 0
            ? forwardNormPerSec * scale
            : null;
        double? latMps = _options.MetersPerNormUnit is double scaleL && double.IsFinite(scaleL) && scaleL > 0
            ? lateralNormPerSec * scaleL
            : null;

        return new GroundFlowObservation(
            IsKnown: true,
            IsSuppressed: false,
            BgDxNorm: medianDx,
            BgDyNorm: medianDy,
            ForwardNormPerSec: forwardNormPerSec,
            LateralNormPerSec: lateralNormPerSec,
            ForwardMps: fwdMps,
            LateralMps: latMps,
            ValidBlocks: samples.Count,
            TotalBlocks: DefaultGroundBlocks.Length,
            MeanAbsDiff: meanMad,
            DtSeconds: dtSeconds,
            Reason: "Ok");
    }

    private static UvRect[] BuildDefaultBlocks()
    {
        var blocks = new List<UvRect>(16);
        AddGrid(blocks, 0.57031, 0.32639, 0.79297, 0.66667, cols: 2, rows: 4);
        AddGrid(blocks, 0.20703, 0.32639, 0.42969, 0.66667, cols: 2, rows: 4);
        return blocks.ToArray();
    }

    private static void AddGrid(List<UvRect> target, double left, double top, double right, double bottom, int cols, int rows)
    {
        double cw = (right - left) / cols;
        double rh = (bottom - top) / rows;
        for (int r = 0; r < rows; r++)
        for (int c = 0; c < cols; c++)
        {
            target.Add(new UvRect(left + c * cw, top + r * rh, left + (c + 1) * cw, top + (r + 1) * rh));
        }
    }

    private static double Median(List<FlowBlockSample> samples, Func<FlowBlockSample, double> selector)
    {
        var arr = new double[samples.Count];
        for (int i = 0; i < samples.Count; i++) arr[i] = selector(samples[i]);
        Array.Sort(arr);
        int mid = arr.Length / 2;
        return arr.Length % 2 == 1 ? arr[mid] : 0.5 * (arr[mid - 1] + arr[mid]);
    }
}
