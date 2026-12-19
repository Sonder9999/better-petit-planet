using System.Drawing;
using BetterPetitPlanet.Core.Geometry;

namespace BetterPetitPlanet.Capture;

public readonly record struct NormalizedRect(double X, double Y, double Width, double Height)
{
    /// <summary>Clips to the client area and rounds outwards to cover the requested pixels.</summary>
    public Rectangle ToPixels(Size clientSize) =>
        CoordinateMapper.ToClientPixels(new AnchoredRect(X, Y, Width, Height, AnchorMode.Stretch), clientSize);

    internal static Rectangle ClipPixels(Rectangle roi, Size clientSize)
    {
        int left = Math.Max(roi.X, 0);
        int top = Math.Max(roi.Y, 0);
        long right = Math.Min((long)roi.X + roi.Width, clientSize.Width);
        long bottom = Math.Min((long)roi.Y + roi.Height, clientSize.Height);
        return roi.Width > 0 && roi.Height > 0 && right > left && bottom > top
            ? Rectangle.FromLTRB(left, top, (int)right, (int)bottom)
            : Rectangle.Empty;
    }
}
