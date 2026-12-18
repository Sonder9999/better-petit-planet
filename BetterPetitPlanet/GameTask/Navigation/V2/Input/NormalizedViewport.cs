using System;
using System.Drawing;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Input;

public readonly record struct Uv(double X, double Y);
public readonly record struct UvRect(double Left, double Top, double Right, double Bottom);

public readonly record struct NormalizedViewport(int ScreenX, int ScreenY, int Width, int Height, int Dpi, long Revision)
{
    public bool IsValid => Width > 0 && Height > 0 && Dpi > 0 && Revision >= 0 &&
        (long)ScreenX + Width - 1 <= int.MaxValue && (long)ScreenY + Height - 1 <= int.MaxValue;

    public Point ToScreen(Uv point)
    {
        if (!IsValid || !double.IsFinite(point.X) || !double.IsFinite(point.Y))
            throw new ArgumentOutOfRangeException(nameof(point));
        static int Pixel(double value, int size) => (int)Math.Clamp(Math.Round(value * size), 0, size - 1);
        return new(ScreenX + Pixel(point.X, Width), ScreenY + Pixel(point.Y, Height));
    }

    // Captured frames are client-local with exclusive right and bottom edges.
    public bool TryClientRect(UvRect roi, out Rectangle pixels)
    {
        pixels = Rectangle.Empty;
        if (!IsValid || !double.IsFinite(roi.Left) || !double.IsFinite(roi.Top) ||
            !double.IsFinite(roi.Right) || !double.IsFinite(roi.Bottom) ||
            roi.Left >= roi.Right || roi.Top >= roi.Bottom) return false;
        int left = (int)Math.Floor(Math.Clamp(roi.Left, 0, 1) * Width);
        int top = (int)Math.Floor(Math.Clamp(roi.Top, 0, 1) * Height);
        int right = (int)Math.Ceiling(Math.Clamp(roi.Right, 0, 1) * Width);
        int bottom = (int)Math.Ceiling(Math.Clamp(roi.Bottom, 0, 1) * Height);
        if (left >= right || top >= bottom) return false;
        pixels = Rectangle.FromLTRB(left, top, right, bottom);
        return true;
    }

    public bool MatchesCursor(Uv target, Point actual, double tolerance = 0.003)
    {
        if (!IsValid || !double.IsFinite(tolerance) || tolerance < 0 ||
            target.X is not (>= 0 and <= 1) || target.Y is not (>= 0 and <= 1)) return false;
        var expected = ToScreen(target);
        return (long)actual.X - ScreenX >= 0 && (long)actual.X - ScreenX < Width &&
            (long)actual.Y - ScreenY >= 0 && (long)actual.Y - ScreenY < Height &&
            Math.Abs((long)actual.X - expected.X) <= Width * tolerance &&
            Math.Abs((long)actual.Y - expected.Y) <= Height * tolerance;
    }
}
