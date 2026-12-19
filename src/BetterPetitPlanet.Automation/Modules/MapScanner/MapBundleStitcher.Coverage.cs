using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.MapScanner;

public static partial class MapBundleStitcher
{
    private static void FillObstructions(List<Mat> images, (int X, int Y)[] origins, List<int[]> rows,
        Mat valid, Mat invalid, CancellationToken stop)
    {
        // The strip compositor uses a common Y for each row. Use the identical coordinates for mask projection.
        foreach (int[] row in rows)
            foreach (int id in row)
                origins[id].Y = origins[row[0]].Y;

        Rect hole = Cv2.BoundingRect(invalid);
        if (hole.Width == 0) return;
        for (int i = 0; i < images.Count; i++)
        {
            stop.ThrowIfCancellationRequested();
            var target = origins[i];
            images[i].SetTo(Scalar.All(0), invalid);
            for (int j = 0; j < images.Count; j++)
            {
                if (i == j) continue;
                int dx = origins[j].X - target.X, dy = origins[j].Y - target.Y;
                var overlap = hole.Intersect(new Rect(dx, dy, valid.Width, valid.Height));
                if (overlap.Width <= 0 || overlap.Height <= 0) continue;
                var donor = new Rect(overlap.X - dx, overlap.Y - dy, overlap.Width, overlap.Height);
                using var available = new Mat(valid, donor);
                using var needed = new Mat(invalid, overlap);
                using var select = new Mat();
                Cv2.BitwiseAnd(available, needed, select);
                using var src = new Mat(images[j], donor);
                using var dst = new Mat(images[i], overlap);
                src.CopyTo(dst, select);
            }
        }
    }

    private static void ApplyTileCoverage(Mat canvas, Mat mask, (int X, int Y)[] origins, Mat valid)
    {
        using var union = new Mat(mask.Size(), MatType.CV_8UC1, Scalar.All(0));
        foreach (var (x, y) in origins)
        {
            using var region = new Mat(union, new Rect(x, y, valid.Width, valid.Height));
            Cv2.BitwiseOr(region, valid, region);
        }
        Cv2.BitwiseAnd(mask, union, mask);
        Cv2.BitwiseNot(mask, union);
        canvas.SetTo(Scalar.All(0), union);
    }
}
