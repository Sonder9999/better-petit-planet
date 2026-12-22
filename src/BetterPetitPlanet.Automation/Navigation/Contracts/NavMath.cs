using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Navigation.Contracts;

public static class NavMath
{
    public static double Wrap360(double degrees)
    {
        if (!double.IsFinite(degrees)) throw new ArgumentOutOfRangeException(nameof(degrees));
        double yaw = degrees % 360;
        return yaw < 0 ? yaw + 360 : yaw;
    }

    public static double Wrap180(double degrees)
    {
        double yaw = Wrap360(degrees);
        return yaw > 180 ? yaw - 360 : yaw;
    }

    public static double Bearing(double dCol, double dRow) =>
        Math.Abs(dCol) < 1e-9 && Math.Abs(dRow) < 1e-9
            ? 0 : Wrap360(Math.Atan2(dCol, -dRow) * (180 / Math.PI));

    public static (double Col, double Row) Unit(double yaw)
    {
        double rad = Wrap360(yaw) * (Math.PI / 180);
        return (Math.Sin(rad), -Math.Cos(rad));
    }

    public static double Distance(double dx, double dy) => Math.Sqrt(dx * dx + dy * dy);

    public static CellId Round(GridPoint point, int layer, GridSpec spec)
    {
        double x = Math.Round(point.Col), y = Math.Round(point.Row);
        if (!(x >= 0 && x < spec.Width && y >= 0 && y < spec.Height))
            throw new ArgumentOutOfRangeException(nameof(point));
        return new((int)x, (int)y, layer);
    }

    internal static bool TryPixelRect(int width, int height, UvRect roi, out Rect rect)
    {
        rect = default;
        if (width <= 0 || height <= 0 ||
            !double.IsFinite(roi.Left) || !double.IsFinite(roi.Top) ||
            !double.IsFinite(roi.Right) || !double.IsFinite(roi.Bottom) ||
            roi.Left >= roi.Right || roi.Top >= roi.Bottom)
            return false;

        int left = Math.Clamp((int)Math.Floor(Math.Clamp(roi.Left, 0, 1) * width), 0, width - 1);
        int top = Math.Clamp((int)Math.Floor(Math.Clamp(roi.Top, 0, 1) * height), 0, height - 1);
        int right = Math.Clamp((int)Math.Ceiling(Math.Clamp(roi.Right, 0, 1) * width), left + 1, width);
        int bottom = Math.Clamp((int)Math.Ceiling(Math.Clamp(roi.Bottom, 0, 1) * height), top + 1, height);
        if (right <= left || bottom <= top) return false;
        rect = new Rect(left, top, right - left, bottom - top);
        return true;
    }

    internal static Mat ToGray(Mat source)
    {
        if (source.Channels() == 1) return source.Clone();
        var gray = new Mat();
        Cv2.CvtColor(source, gray, ColorConversionCodes.BGR2GRAY);
        return gray;
    }
}
