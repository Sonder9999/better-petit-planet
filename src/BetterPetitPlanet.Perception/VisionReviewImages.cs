using BetterPetitPlanet.Capture;
using OpenCvSharp;
using ClientBounds = System.Drawing.RectangleF;

namespace BetterPetitPlanet.Perception;

public enum VisionOverlayKind { Model, HighlightPin, CollectibleText, WheelSlot, DialogAdvance }

/// <summary>Bounds use full client pixels and carry a stable key for presentation.</summary>
public readonly record struct VisionOverlayBox(VisionOverlayKind Kind, string Key, ClientBounds Bounds,
    float? Confidence = null);

public static class VisionReviewImages
{
    public static (byte[] Raw, byte[] Overlay) Encode(CaptureFrame preview, IReadOnlyList<VisionOverlayBox> boxes)
    {
        using var image = VisionPixels.Convert(preview, ColorConversionCodes.BGRA2BGR);
        Cv2.ImEncode(".png", image, out byte[] raw);
        var source = preview.SourceROI;
        double scaleX = preview.Width / (double)source.Width;
        double scaleY = preview.Height / (double)source.Height;
        foreach (var box in boxes)
        {
            var bounds = ClientBounds.Intersect(source, box.Bounds);
            if (!(bounds.Width > 0 && bounds.Height > 0))
                continue;
            int left = (int)Math.Floor((bounds.Left - source.Left) * scaleX);
            int top = (int)Math.Floor((bounds.Top - source.Top) * scaleY);
            int right = (int)Math.Ceiling((bounds.Right - source.Left) * scaleX);
            int bottom = (int)Math.Ceiling((bounds.Bottom - source.Top) * scaleY);
            var color = box.Kind == VisionOverlayKind.Model ? new Scalar(120, 220, 72) : new Scalar(46, 198, 255);
            Cv2.Rectangle(image, new Rect(left, top, right - left, bottom - top), color, 2);
            Cv2.PutText(image, box.Key, new Point(left, Math.Max(13, top - 4)), HersheyFonts.HersheySimplex, .42, color);
        }
        Cv2.ImEncode(".png", image, out byte[] overlay);
        return (raw, overlay);
    }
}
