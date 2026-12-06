using System;
using System.Collections.Concurrent;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.AutoFishing;

/// <summary>
/// Dual-channel fishing bite detector:
/// - Primary: Water yellow teardrop hook pin (universal for big and small fish).
/// - Secondary: Bottom-right circular action button yellow glow (gated off when Tab badge or wheel is visible).
/// </summary>
public sealed class FishingBiteDetector
{
    public static readonly FishingNormalizedRect BiteButtonRoi = new(0.921, 0.869, 0.988, 0.988);
    public static readonly FishingNormalizedRect WaterHookBounds = new(0.160, 0.140, 0.860, 0.840);

    private readonly HighlightPinDetector _pinDetector;
    private readonly ConcurrentDictionary<(int H, int W), (Mat Inner, Mat Outer, int InnerCount, int OuterCount)> _discCache = new();

    public FishingBiteDetector(HighlightPinDetector pinDetector)
    {
        _pinDetector = pinDetector;
    }

    public BiteResult Detect(
        Mat bgr,
        bool isWheelOpen = false,
        bool tabVisible = false,
        HighlightPinResult? sharedPin = null,
        Mat? sharedHsv = null)
    {
        if (bgr is null || bgr.Empty() || isWheelOpen)
            return new BiteResult();

        int hImg = bgr.Height;
        int wImg = bgr.Width;
        double areaScale = FishingNormalizedRect.AreaScaleFrom1080p(wImg, hImg);

        var pin = sharedPin ?? _pinDetector.Detect(bgr, sharedHsv);
        bool hasHook = false;
        if (pin.PinType == HighlightPinType.FishHook)
        {
            var wb = WaterHookBounds.ToPixelRect(wImg, hImg);
            double cx = pin.Bbox.X + pin.Bbox.Width * 0.5;
            double cy = pin.Bbox.Y + pin.Bbox.Height * 0.5;
            hasHook = cx >= wb.X && cx <= wb.Right && cy >= wb.Y && cy <= wb.Bottom;
        }

        int glowPx1080 = 0;
        bool hasGlow = false;
        if (!tabVisible)
        {
            Mat? ownedHsv = null;
            Mat btnHsv;
            if (sharedHsv is not null)
            {
                btnHsv = BiteButtonRoi.CropView(sharedHsv, out _);
            }
            else
            {
                using Mat btnCrop = BiteButtonRoi.CropView(bgr, out _);
                ownedHsv = new Mat();
                Cv2.CvtColor(btnCrop, ownedHsv, ColorConversionCodes.BGR2HSV);
                btnHsv = ownedHsv;
            }

            try
            {
                using Mat yellowMask = new();
                Cv2.InRange(btnHsv, new Scalar(20, 110, 145), new Scalar(38, 255, 255), yellowMask);
                glowPx1080 = (int)Math.Round(Cv2.CountNonZero(yellowMask) / areaScale);
                if (glowPx1080 >= 5200)
                    hasGlow = IsCircularButtonGlow(yellowMask);
            }
            finally
            {
                if (ownedHsv is not null) ownedHsv.Dispose();
                else btnHsv.Dispose();
            }
        }

        return new BiteResult(
            IsBiting: hasHook || hasGlow,
            HasWaterHookPin: hasHook,
            HasButtonYellowGlow: hasGlow,
            HookPinArea1080p: hasHook ? pin.Area1080p : 0,
            ButtonGlowPx1080p: glowPx1080,
            HookBbox: hasHook ? pin.Bbox : null);
    }

    private bool IsCircularButtonGlow(Mat yellowMask)
    {
        int bh = yellowMask.Rows;
        int bw = yellowMask.Cols;
        var disc = _discCache.GetOrAdd((bh, bw), static key =>
        {
            var inner = new Mat(key.H, key.W, MatType.CV_8UC1, Scalar.All(0));
            var outer = new Mat(key.H, key.W, MatType.CV_8UC1, Scalar.All(0));
            double halfW = Math.Max(1.0, key.W * 0.5);
            double halfH = Math.Max(1.0, key.H * 0.5);
            double cx = (key.W - 1) * 0.5;
            double cy = (key.H - 1) * 0.5;
            for (int y = 0; y < key.H; y++)
            {
                double ny = (y - cy) / halfH;
                for (int x = 0; x < key.W; x++)
                {
                    double nx = (x - cx) / halfW;
                    double r2 = nx * nx + ny * ny;
                    if (r2 <= 0.72) inner.Set<byte>(y, x, 255);
                    else if (r2 >= 1.25) outer.Set<byte>(y, x, 255);
                }
            }
            return (inner, outer, Math.Max(1, Cv2.CountNonZero(inner)), Math.Max(1, Cv2.CountNonZero(outer)));
        });

        using Mat innerHit = new();
        using Mat outerHit = new();
        Cv2.BitwiseAnd(yellowMask, disc.Inner, innerHit);
        Cv2.BitwiseAnd(yellowMask, disc.Outer, outerHit);

        double innerFill = Cv2.CountNonZero(innerHit) / (double)disc.InnerCount;
        double outerFill = Cv2.CountNonZero(outerHit) / (double)disc.OuterCount;
        return innerFill >= 0.65 && (innerFill - outerFill) >= 0.30;
    }
}
