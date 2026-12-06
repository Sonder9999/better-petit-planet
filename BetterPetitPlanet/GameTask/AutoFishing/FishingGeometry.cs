using System;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.AutoFishing;

public readonly record struct FishingPoint2f(float X, float Y);

public readonly record struct FishingPixelRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public int Area => Math.Max(0, Width) * Math.Max(0, Height);

    public FishingPixelRect Intersect(FishingPixelRect other)
    {
        int x1 = Math.Max(X, other.X);
        int y1 = Math.Max(Y, other.Y);
        int x2 = Math.Min(Right, other.Right);
        int y2 = Math.Min(Bottom, other.Bottom);
        if (x2 <= x1 || y2 <= y1)
            return new FishingPixelRect(x1, y1, 0, 0);
        return new FishingPixelRect(x1, y1, x2 - x1, y2 - y1);
    }

    public Rect ToCvRect() => new(X, Y, Width, Height);

    public Mat CropView(Mat image) => new(image, ToCvRect());
}

public readonly record struct FishingNormalizedRect(double X1, double Y1, double X2, double Y2)
{
    public static FishingNormalizedRect From1080p(int x1, int y1, int x2, int y2) =>
        new(x1 / 1920.0, y1 / 1080.0, x2 / 1920.0, y2 / 1080.0);

    private static int RoundHalfAwayFromZero(double val) =>
        val >= 0 ? (int)Math.Floor(val + 0.5) : (int)Math.Ceiling(val - 0.5);

    public FishingPixelRect ToPixelRect(int width, int height)
    {
        if (width <= 0 || height <= 0)
            return new FishingPixelRect(0, 0, 0, 0);
        int px1 = Math.Clamp(RoundHalfAwayFromZero(X1 * width), 0, width - 1);
        int py1 = Math.Clamp(RoundHalfAwayFromZero(Y1 * height), 0, height - 1);
        int px2 = Math.Clamp(RoundHalfAwayFromZero(X2 * width), px1 + 1, width);
        int py2 = Math.Clamp(RoundHalfAwayFromZero(Y2 * height), py1 + 1, height);
        return new FishingPixelRect(px1, py1, px2 - px1, py2 - py1);
    }

    public Mat CropView(Mat image, out FishingPixelRect pixelRect)
    {
        pixelRect = ToPixelRect(image.Width, image.Height);
        return pixelRect.CropView(image);
    }

    public static double AreaScaleFrom1080p(int width, int height) =>
        (width / 1920.0) * (height / 1080.0);

    public static double LengthScaleFrom1080p(int width, int height) =>
        Math.Sqrt(AreaScaleFrom1080p(width, height));
}
