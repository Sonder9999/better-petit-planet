using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.Backpack;

public readonly record struct ScrollbarState(bool HasScrollbar, double? ThumbTopNorm, double? ThumbBottomNorm,
    bool AtTop, bool AtBottom)
{
    public double? ThumbCenterNorm => (ThumbTopNorm + ThumbBottomNorm) / 2;
    public double? ThumbHeightNorm => ThumbBottomNorm - ThumbTopNorm;
}

public static class ScrollbarThumbTracker
{
    public static ScrollbarState Read(Mat frame)
    {
        // At 1080p the live client leaves the gutter blank, even in motion. It
        // draws independent up/down affordances beside the title and filter.
        bool Arrow(int y)
        {
            using var area = new RelativeRegion(1385d / 1920, (y - 9d) / 1080, 22d / 1920, 18d / 1080).Crop(frame);
            using var mask = new Mat();
            Cv2.InRange(area, new Scalar(101, 128, 140), new Scalar(137, 164, 176), mask);
            return Cv2.CountNonZero(mask) > area.Total() * .16;
        }

        // Accept a visible thumb only if it forms an isolated narrow vertical
        // segment in the clear gutter between the grid and the category tabs.
        using var gutter = new RelativeRegion(1775d / 1920, 100d / 1080, 16d / 1920, 832d / 1080).Crop(frame);
        using var ink = new Mat();
        Cv2.InRange(gutter, new Scalar(0, 0, 0), new Scalar(181, 201, 207), ink);
        var rect = Cv2.BoundingRect(ink);
        if (rect.Height >= gutter.Height * .025 && rect.Left > 0 && rect.Right < gutter.Width && rect.Width >= 2 && rect.Width < gutter.Width * .6 &&
            Cv2.CountNonZero(ink) > rect.Width * rect.Height * .7)
        {
            double top = (double)rect.Top / gutter.Height, bottom = (double)rect.Bottom / gutter.Height;
            return new(true, top, bottom, top <= .005, bottom >= .995);
        }
        return new(false, null, null, !Arrow(25), !Arrow(1055));
    }
}
