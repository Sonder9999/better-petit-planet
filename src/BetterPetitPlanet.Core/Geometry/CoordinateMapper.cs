using System.Drawing;

namespace BetterPetitPlanet.Core.Geometry;

public enum AnchorMode { Stretch, Center16x9, TopLeft, TopRight, BottomLeft, BottomRight, BottomCenter16x9 }

/// <summary>
/// A normalized rectangle within the selected viewport. For corner modes, X and Y measure inward
/// from that client corner in units of a 16:9 reference scaled to the client height.
/// </summary>
public readonly record struct AnchoredRect(double X, double Y, double Width, double Height, AnchorMode Mode);

public static class CoordinateMapper
{
    private const double ReferenceAspect = 16.0 / 9;

    /// <summary>Maps a rectangle to client-relative physical pixels, rounding outward and clipping to the client.</summary>
    public static Rectangle ToClientPixels(AnchoredRect rect, Size client)
    {
        if (client.Width <= 0 || client.Height <= 0 || !double.IsFinite(rect.X) || !double.IsFinite(rect.Y) ||
            !double.IsFinite(rect.Width) || !double.IsFinite(rect.Height) || rect.Width <= 0 || rect.Height <= 0)
        {
            return Rectangle.Empty;
        }

        double x = Math.Clamp(rect.X, 0, 1);
        double y = Math.Clamp(rect.Y, 0, 1);
        double right = Math.Clamp(rect.X + rect.Width, 0, 1);
        double bottom = Math.Clamp(rect.Y + rect.Height, 0, 1);
        if (right <= x || bottom <= y)
        {
            return Rectangle.Empty;
        }

        double width = client.Width, height = client.Height, offsetX = 0, offsetY = 0;
        switch (rect.Mode)
        {
            case AnchorMode.Stretch:
                break;
            case AnchorMode.Center16x9:
            case AnchorMode.BottomCenter16x9:
                width = Math.Min(client.Width, client.Height * ReferenceAspect);
                height = Math.Min(client.Height, client.Width / ReferenceAspect);
                offsetX = (client.Width - width) / 2;
                offsetY = rect.Mode == AnchorMode.BottomCenter16x9 ? client.Height - height : (client.Height - height) / 2;
                break;
            case AnchorMode.TopLeft:
            case AnchorMode.TopRight:
            case AnchorMode.BottomLeft:
            case AnchorMode.BottomRight:
                width = client.Height * ReferenceAspect;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(rect));
        }

        double leftPixel = offsetX + x * width;
        double rightPixel = offsetX + right * width;
        double topPixel = offsetY + y * height;
        double bottomPixel = offsetY + bottom * height;
        if (rect.Mode is AnchorMode.TopRight or AnchorMode.BottomRight)
        {
            (leftPixel, rightPixel) = (client.Width - rightPixel, client.Width - leftPixel);
        }
        if (rect.Mode is AnchorMode.BottomLeft or AnchorMode.BottomRight)
        {
            (topPixel, bottomPixel) = (client.Height - bottomPixel, client.Height - topPixel);
        }

        int left = (int)Math.Floor(Math.Clamp(leftPixel, 0, client.Width));
        int top = (int)Math.Floor(Math.Clamp(topPixel, 0, client.Height));
        int rightEdge = (int)Math.Ceiling(Math.Clamp(rightPixel, 0, client.Width));
        int bottomEdge = (int)Math.Ceiling(Math.Clamp(bottomPixel, 0, client.Height));
        return rightEdge > left && bottomEdge > top ? Rectangle.FromLTRB(left, top, rightEdge, bottomEdge) : Rectangle.Empty;
    }

    public static Rectangle ToScreenPixels(AnchoredRect rect, Rectangle clientScreenRect)
    {
        var result = ToClientPixels(rect, clientScreenRect.Size);
        if (!result.IsEmpty)
        {
            result.Offset(clientScreenRect.Location);
        }
        return result;
    }
}
