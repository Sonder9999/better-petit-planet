using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Backpack;

public readonly record struct RelativeRegion(double X, double Y, double Width, double Height)
{
    public Mat Crop(Mat frame) => new(frame, new Rect((int)Math.Round(X * frame.Width),
        (int)Math.Round(Y * frame.Height), (int)Math.Round(Width * frame.Width), (int)Math.Round(Height * frame.Height)));
}

public static class BackpackLayout
{
    public static readonly RelativeRegion Title = new(.727, .017, .099, .042);
    public static readonly RelativeRegion Coins = new(.855, .021, .059, .035);
    public static readonly RelativeRegion Detail = new(.484, .293, .177, .044);
    public static readonly RelativeRegion Preview = new(.51, .12, .124, .148);
    public static readonly RelativeRegion Grid = new(.686, .07, .234, .81);
    private static readonly double[] TabHeights = [.30, .379, .4583, .5398, .6157, .7019];
    public static Point2d TabCenter(BackpackTab tab) => new(.9547, TabHeights[(int)tab]);
    public const double Pitch = .095463;
    public const double First = .11574, Last = .837963;
    public static double X0(double y) => .0812835 * y * y - .0882 * y + .74145833;
    public static Point2d Center(double y, int column) => new(X0(y) + column * .05453125,
        y + column * (.00075 + .0035 * Math.Max(0, 1 - y / .46)));
    public static RelativeRegion Slot(Point2d p) => new(p.X - .0224, p.Y - .03982, .0448, .07964);
    public static RelativeRegion Badge(Point2d p) => new(p.X + .002604, p.Y + .01111, .020833, .03148);

    // Estimate a common phase from radial edges across all four columns. Cap individual
    // votes so one selected border or a bright item cannot move the entire lattice.
    public static double[] DetectRows(Mat frame)
    {
        using var gray = GrayGrid(frame);
        return DetectRows(gray, frame.Size());
    }

    internal static Mat GrayGrid(Mat frame)
    {
        using var grid = Grid.Crop(frame);
        return grid.CvtColor(ColorConversionCodes.BGR2GRAY);
    }

    internal static double[] DetectRows(Mat gray, Size size)
    {
        int left = (int)Math.Round(Grid.X * size.Width), top = (int)Math.Round(Grid.Y * size.Height);
        var pixels = gray.GetGenericIndexer<byte>();
        double best = 0, anchor = 0;
        int steps = 3 * (int)Math.Ceiling(size.Height * Pitch);
        ReadOnlySpan<double> offsets = [-.6, -.32, 0, .32, .6];
        for (int phase = 0; phase < steps; phase++)
        {
            double start = First + Pitch * phase / steps;
            double score = 0;
            int votes = 0;
            for (double row = start; row <= Last; row += Pitch)
            for (int col = 0; col < 4; col++)
            {
                var center = Center(row, col);
                foreach (double dx in offsets)
                {
                    int x = (int)Math.Round((center.X + .0224 * dx) * size.Width) - left;
                    double dy = .03982 * Math.Sqrt(1 - dx * dx);
                    int Sample(double y) => pixels[Math.Clamp((int)Math.Round(y * size.Height) - top, 0, gray.Height - 1), x];
                    for (int sign = -1; sign <= 1; sign += 2)
                    {
                        double edge = center.Y + sign * dy;
                        int contrast = Sample(edge + sign * .0024) - Sample(edge - sign * .0024);
                        // A tighter second sample resolves the plateau on crisp borders.
                        int fine = Sample(edge + sign * .0008) - Sample(edge - sign * .0008);
                        score += Math.Clamp(contrast, -20, 40) + .65 * Math.Clamp(fine, -20, 40);
                        votes++;
                    }
                }
            }
            if (score / votes > best) (best, anchor) = (score / votes, start);
        }
        if (best < 1.6) throw new InvalidDataException("Backpack row anchors unavailable.");
        return Enumerable.Range(0, 9).Select(i => anchor + Pitch * i).TakeWhile(y => y <= Last).ToArray();
    }

    internal static bool GainedSelection(Mat before, Mat after, Point2d point)
    {
        using var oldSlot = Slot(point).Crop(before);
        using var newSlot = Slot(point).Crop(after);
        using var rim = new Mat(oldSlot.Size(), MatType.CV_8UC1, Scalar.Black);
        int radius = oldSlot.Height / 2;
        rim.Circle(new Point(oldSlot.Width / 2, radius), (int)(radius * .95), Scalar.White, Math.Max(2, radius / 7));
        int Gold(Mat slot)
        {
            using var hsv = slot.CvtColor(ColorConversionCodes.BGR2HSV);
            using var mask = new Mat();
            Cv2.InRange(hsv, new Scalar(12, 80, 185), new Scalar(36, 255, 255), mask);
            Cv2.BitwiseAnd(mask, rim, mask);
            return Cv2.CountNonZero(mask);
        }
        return Gold(newSlot) - Gold(oldSlot) > Cv2.CountNonZero(rim) * .2;
    }

    internal static bool HasSelection(Mat frame, Point2d point)
    {
        using var slot = Slot(point).Crop(frame);
        using var rim = new Mat(slot.Size(), MatType.CV_8UC1, Scalar.Black);
        int radius = slot.Height / 2;
        rim.Circle(new Point(slot.Width / 2, radius), (int)(radius * .95), Scalar.White, Math.Max(2, radius / 7));
        using var hsv = slot.CvtColor(ColorConversionCodes.BGR2HSV);
        using var mask = new Mat();
        Cv2.InRange(hsv, new Scalar(12, 80, 185), new Scalar(36, 255, 255), mask);
        Cv2.BitwiseAnd(mask, rim, mask);
        return Cv2.CountNonZero(mask) > Cv2.CountNonZero(rim) * .2;
    }

    public static bool IsEmpty(Mat slot)
    {
        using var interior = new RelativeRegion(.2, .2, .6, .6).Crop(slot);
        Cv2.MeanStdDev(interior, out _, out Scalar deviation);
        return Math.Max(deviation.Val0, Math.Max(deviation.Val1, deviation.Val2)) < 9;
    }

    internal static double Difference(Mat a, Mat b) =>
        a.Size() == b.Size() ? Cv2.Norm(a, b, NormTypes.L1) / (a.Total() * a.Channels()) : double.PositiveInfinity;
}

public readonly record struct ScrollAlignment(int RowsAdvanced, double DeltaY, double Error, bool AtBottom);

public static class ScrollRowAligner
{
    public static ScrollAlignment Align(Mat before, double[] oldRows, Mat after, double[] newRows)
        => Align(before, oldRows, after, newRows, null, out _);

    internal static ScrollAlignment Align(Mat before, double[] oldRows, Mat after, double[] newRows,
        Func<double?>? track, out bool needsProbe)
    {
        needsProbe = false;
        if (oldRows.Length < 2 || newRows.Length < 2 || before.Size() != after.Size())
            throw new InvalidDataException("Incompatible backpack row strips.");
        using var first = BackpackLayout.Grid.Crop(before);
        using var second = BackpackLayout.Grid.Crop(after);
        bool stationary = BackpackLayout.Difference(first, second) < .65;
        using var oldStrip = Strips(before, oldRows);
        using var newStrip = Strips(after, newRows);
        var candidates = new List<ScrollAlignment>();
        // Search the new anchors for the two reference strips, using the rest of
        // the overlap to disambiguate rows of identical unstackable items.
        for (int advance = 0; advance <= oldRows.Length - 2; advance++)
        {
            double dy = oldRows[0] - newRows[0] + advance * BackpackLayout.Pitch;
            if (dy < -.00463) continue;
            double score = 0, weight = 0;
            for (int i = advance; i < oldRows.Length && i - advance < newRows.Length; i++)
            {
                using var a = oldStrip.Row(i);
                using var b = newStrip.Row(i - advance);
                int w = oldRows.Length - i is 2 or 3 ? 2 : 1;
                score += w * BackpackLayout.Difference(a, b);
                weight += w;
            }
            candidates.Add(new(advance, dy, score / weight, Math.Abs(dy) < .00463));
        }
        if (candidates.Count == 0) throw new InvalidDataException("No forward backpack alignment.");
        var best = candidates.MinBy(c => c.Error);
        if (best.Error > 18) throw new InvalidDataException("No reliable backpack row overlap.");
        bool ambiguous = candidates.Any(c => c.RowsAdvanced != best.RowsAdvanced && c.Error <= best.Error + .75);
        if (!ambiguous && stationary && best.AtBottom)
            return best;
        if (ambiguous || stationary)
        {
            double? motion = track?.Invoke();
            if (motion is > .00463)
            {
                var consistent = candidates.Where(c => Math.Abs(c.DeltaY - motion.Value) < BackpackLayout.Pitch * .2
                    && c.Error <= best.Error + 2 && c.Error <= 18).ToArray();
                if (consistent.Length == 1) return consistent[0];
            }
            // A zero phase shift on a periodic grid needs an independent boundary probe.
            if (ambiguous && stationary && motion is > -.00463 and < .00463 &&
                candidates[0].AtBottom && candidates[0].Error <= best.Error + .75)
            {
                needsProbe = true;
                return candidates[0];
            }
            if (ambiguous || !best.AtBottom || motion is > .00463 || (track != null && motion == null))
                throw new InvalidDataException("Uncertain backpack scroll alignment.");
        }
        return best;
    }

    // Unwrap the periodic first-row phase in the commanded direction. A jump
    // too large to follow, or only one changed frame, cannot resolve a tie.
    // Small elastic overscroll bounces at the top/bottom boundary that return
    // to the exact starting phase are treated as zero net motion.
    internal static double? Track(List<Mat> samples, Size size, double start, double end, bool rewind,
        CancellationToken token)
    {
        const double pitch = BackpackLayout.Pitch;
        double distance = 0, maxExcursion = 0, previous = start;
        int moving = 0;
        bool hadBackwardBounce = false;
        foreach (double phase in samples.Select(sample =>
        {
            token.ThrowIfCancellationRequested();
            return BackpackLayout.DetectRows(sample, size)[0];
        }).Append(end))
        {
            double step = rewind ? phase - previous : previous - phase;
            if (step < -pitch * .35) step += pitch;
            if (step > pitch * .65) step -= pitch;
            if (step > pitch * .65 || step < -pitch * .35) return null;
            if (step < -.00463) hadBackwardBounce = true;
            if (step > .00463) moving++;
            distance += step;
            maxExcursion = Math.Max(maxExcursion, Math.Abs(distance));
            previous = phase;
        }
        if (Math.Abs(distance) < .00463 && maxExcursion < pitch * .85)
            return 0.0;
        if (hadBackwardBounce || distance < -.00463)
            return null;
        return distance > .00463 && moving < 2 ? null : distance;
    }

    private static Mat Strips(Mat frame, double[] rows)
    {
        const int side = 24;
        using var strip = new Mat(rows.Length, 4 * side * side, MatType.CV_8UC3);
        for (int i = 0; i < rows.Length; i++)
        for (int col = 0; col < 4; col++)
        {
            using var outer = BackpackLayout.Slot(BackpackLayout.Center(rows[i], col)).Crop(frame);
            using var slot = new RelativeRegion(.15, .15, .7, .7).Crop(outer);
            using var block = strip.SubMat(i, i + 1, col * side * side, (col + 1) * side * side);
            using var square = block.Reshape(3, side);
            Cv2.Resize(slot, square, square.Size(), interpolation: InterpolationFlags.Area);
        }
        return strip.Clone();
    }
}
