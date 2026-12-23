using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core.Geometry;
using OpenCvSharp;
using PixelRect = System.Drawing.Rectangle;
using PixelSize = System.Drawing.Size;

namespace BetterPetitPlanet.Perception.Fishing;

internal sealed class FishingBiteDetector : IDisposable
{
    private GlowDiscs? _discs;

    public Signal<FishingButtonObservation> DetectButton(CaptureFrameRef frame, VisionThresholds thresholds, bool checkGlow)
    {
        var sample = frame.CaptureROI(FishingRegions.Button);
        if (sample is null)
            return Signal<FishingButtonObservation>.Unavailable;

        double scale = frame.Info.ClientScreenRect.Height / 1080.0;
        double areaScale = scale * scale;
        using var hsv = VisionPixels.HSV(sample);
        using var mask = new Mat();
        VisionPixels.Mask(hsv, mask, thresholds, "fishing.reel.iconWhite", new(0, 0, 170), new(180, 60, 255));
        int pixels = Cv2.CountNonZero(mask);
        bool reel = IsReelIcon(pixels, mask.Total(), areaScale, thresholds);
        bool glow = false;
        if (checkGlow)
        {
            VisionPixels.Mask(hsv, mask, thresholds, "fishing.bite.yellowGlow", new(20, 110, 145), new(38, 255, 255));
            glow = Cv2.CountNonZero(mask) / areaScale >= thresholds.Number("fishing.bite.glowMinPixels", 5_200, 1, 30_000) &&
                IsCircularGlow(mask, thresholds);
        }
        return Signal<FishingButtonObservation>.Available(new(reel, glow));
    }

    internal static bool IsReelIcon(int pixels, long area, double areaScale, VisionThresholds thresholds)
    {
        int white = (int)Math.Round(pixels / areaScale);
        return pixels < area && white >= thresholds.Number("fishing.reel.iconMinPixels", 2_000, 1, 30_000) &&
            white <= thresholds.Number("fishing.reel.iconMaxPixels", 9_500, 1, 30_000);
    }

    public static PixelRect? FindWaterPin(Signal<HighlightPinObservation> signal, PixelSize client)
    {
        if (!signal.IsValid || signal.Value.Matches.IsDefaultOrEmpty)
            return null;
        var water = CoordinateMapper.ToClientPixels(FishingRegions.WaterHook, client);
        foreach (var match in signal.Value.Matches)
        {
            var box = match.ClientBounds;
            if (match.Kind == HighlightPinKind.FishHook && water.Contains(box.X + box.Width / 2, box.Y + box.Height / 2))
                return box;
        }
        return null;
    }

    private bool IsCircularGlow(Mat yellow, VisionThresholds thresholds)
    {
        if (_discs is not { } discs || discs.Width != yellow.Width || discs.Height != yellow.Height)
        {
            _discs?.Dispose();
            _discs = discs = new(yellow.Width, yellow.Height);
        }
        using var inner = new Mat();
        using var outer = new Mat();
        Cv2.BitwiseAnd(yellow, discs.Inner, inner);
        Cv2.BitwiseAnd(yellow, discs.Outer, outer);
        double innerFill = Cv2.CountNonZero(inner) / (double)discs.InnerCount;
        double outerFill = Cv2.CountNonZero(outer) / (double)discs.OuterCount;
        return innerFill >= thresholds.Number("fishing.bite.innerFill", 0.65) &&
            innerFill - outerFill >= thresholds.Number("fishing.bite.glowContrast", 0.30);
    }

    public void Dispose() => _discs?.Dispose();

    private sealed class GlowDiscs(int width, int height) : IDisposable
    {
        public int Width { get; } = width;
        public int Height { get; } = height;
        public Mat Inner { get; } = Build(width, height, inner: true);
        public Mat Outer { get; } = Build(width, height, inner: false);
        public int InnerCount => Math.Max(1, Cv2.CountNonZero(Inner));
        public int OuterCount => Math.Max(1, Cv2.CountNonZero(Outer));

        private static Mat Build(int width, int height, bool inner)
        {
            var pixels = new byte[width * height];
            double halfW = Math.Max(1, width * 0.5), halfH = Math.Max(1, height * 0.5);
            for (int y = 0; y < height; y++)
            {
                double dy = (y - (height - 1) * 0.5) / halfH;
                for (int x = 0; x < width; x++)
                {
                    double dx = (x - (width - 1) * 0.5) / halfW;
                    double radiusSquared = dx * dx + dy * dy;
                    if (inner ? radiusSquared <= 0.72 : radiusSquared >= 1.25)
                        pixels[y * width + x] = 255;
                }
            }
            var mask = new Mat(height, width, MatType.CV_8UC1);
            mask.SetArray(pixels);
            return mask;
        }

        public void Dispose()
        {
            Inner.Dispose();
            Outer.Dispose();
        }
    }
}
