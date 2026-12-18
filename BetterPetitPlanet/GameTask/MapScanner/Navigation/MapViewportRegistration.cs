using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.MapScanner.Navigation;

public sealed record MapViewportMatch(Point2d ReferencePixel, Point2d CurrentPixel, double Correlation);

/// <summary>Reacquires caller-supplied static landmarks on each fresh M-map capture.</summary>
public static class MapViewportRegistration
{
    public static MapGridRegistration Register(NavigationScope scope, MapRegistrationFrame newFrame,
        Mat reference, Mat current, IReadOnlyList<MapGridControlPoint> landmarks,
        int patchRadius = 16, int searchRadius = int.MaxValue, double minimumCorrelation = 0.98,
        IReadOnlyList<Rect>? referenceExclusions = null, IReadOnlyList<Rect>? currentExclusions = null,
        double maximumResidualCells = 0.20)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(newFrame);
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(landmarks);
        scope.Validate();
        if (landmarks.Count < 4 || newFrame.Width != current.Width || newFrame.Height != current.Height)
            throw new ArgumentException("Four landmarks and a matching capture identity are required.");

        foreach (var landmark in landmarks)
        {
            if (!double.IsFinite(landmark.Gx) || !double.IsFinite(landmark.Gz) || string.IsNullOrWhiteSpace(landmark.Source))
                throw new InvalidDataException("Map landmark contains invalid grid coordinates or source evidence.");
        }

        var matches = Reacquire(reference, current, landmarks.Select(p => p.Pixel).ToArray(),
            patchRadius, searchRadius, minimumCorrelation, referenceExclusions, currentExclusions);
        var byPixel = landmarks.ToDictionary(p => p.Pixel);
        var controls = matches.Select(m => byPixel[m.ReferencePixel]
            with { Pixel = m.CurrentPixel, Source = byPixel[m.ReferencePixel].Source + ":reacquired" }).ToArray();
        // Missing anchors can leave the first three survivors collinear. Pick the widest
        // independent triangle for fitting and retain all other matches as validation.
        var triangle = (from i in Enumerable.Range(0, controls.Length)
                        from j in Enumerable.Range(i + 1, controls.Length - i - 1)
                        from k in Enumerable.Range(j + 1, controls.Length - j - 1)
                        let a = controls[i].Pixel
                        let b = controls[j].Pixel
                        let c = controls[k].Pixel
                        orderby Math.Abs((b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X)) descending
                        select new[] { i, j, k }).First();
        controls = triangle.Select(i => controls[i]).Concat(controls.Where((_, i) => !triangle.Contains(i))).ToArray();
        return MapGridRegistration.Create(scope, newFrame, controls.Take(3).ToArray(), controls.Skip(3).ToArray(), maximumResidualCells);
    }

    public static IReadOnlyList<MapViewportMatch> Reacquire(Mat reference, Mat current, IReadOnlyList<Point2d> landmarks,
        int patchRadius = 16, int searchRadius = int.MaxValue, double minimumCorrelation = 0.98,
        IReadOnlyList<Rect>? referenceExclusions = null, IReadOnlyList<Rect>? currentExclusions = null)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(landmarks);
        if (landmarks.Count == 0 || reference.Empty() || current.Empty() || reference.Size() != current.Size() ||
            patchRadius is < 4 or > 64 || searchRadius < 1 || !double.IsFinite(minimumCorrelation) ||
            minimumCorrelation < .8 || minimumCorrelation > 1)
            throw new ArgumentException("Matching captures, at least one landmark and valid search settings are required.");

        using var a = Gray(reference);
        using var b = Gray(current);
        using var coarseA = new Mat();
        using var coarseB = new Mat();
        Cv2.PyrDown(a, coarseA);
        Cv2.PyrDown(b, coarseB);
        searchRadius = Math.Min(searchRadius, Math.Max(a.Width, a.Height));

        if (landmarks.Distinct().Count() != landmarks.Count)
            throw new ArgumentException("Viewport anchors must be independent.", nameof(landmarks));
        var candidates = landmarks.Select(pixel => FindCandidates(pixel, a, b, coarseA, coarseB, patchRadius,
            searchRadius, minimumCorrelation, referenceExclusions ?? [], currentExclusions ?? [])).ToArray();
        if (landmarks.Count >= 4) return ConsistentSubset(candidates);
        if (candidates.Any(group => group.Length == 0))
            throw new InvalidDataException("Too few visible map landmarks.");
        if (candidates.All(group => group.Length == 1))
            return candidates.Select(group => group[0]).ToArray();

        // Repeated shoreline steps can each match well. Resolve them using the geometry from
        // independent, unambiguous features and reject any correspondence that remains ambiguous.
        const double predictionRadius = 12;
        var anchors = candidates.Where(group => group.Length == 1).Select(group => group[0]).ToArray();
        if (anchors.Length < 3) throw new InvalidDataException("Too few unambiguous map landmarks.");
        using var from = InputArray.Create(anchors.Select(m => new Point2f((float)m.ReferencePixel.X, (float)m.ReferencePixel.Y)).ToArray());
        using var to = InputArray.Create(anchors.Select(m => new Point2f((float)m.CurrentPixel.X, (float)m.CurrentPixel.Y)).ToArray());
        using var inliers = new Mat();
        using var warp = Cv2.EstimateAffine2D(from, to, inliers, ransacReprojThreshold: predictionRadius);
        if (warp is null || warp.Empty() || Cv2.CountNonZero(inliers) != anchors.Length)
            throw new InvalidDataException("Unambiguous map landmarks do not establish a consistent viewport.");
        return candidates.Select(group => Resolve(group, warp)).ToArray();

        static MapViewportMatch Resolve(MapViewportMatch[] group, Mat warp)
        {
            if (group.Length == 1) return group[0];
            var p = group[0].ReferencePixel;
            double x = warp.At<double>(0, 0) * p.X + warp.At<double>(0, 1) * p.Y + warp.At<double>(0, 2);
            double y = warp.At<double>(1, 0) * p.X + warp.At<double>(1, 1) * p.Y + warp.At<double>(1, 2);
            var near = group.Where(m => double.Hypot(m.CurrentPixel.X - x, m.CurrentPixel.Y - y) <= predictionRadius).ToArray();
            if (near.Length != 1) throw new InvalidDataException($"Map landmark {p} has ambiguous viewport matches.");
            return near[0];
        }
    }

    // Enumerate independent, unambiguous triples, then validate against at least one unused
    // landmark. A masked/occluded patch is missing evidence, never a low-correlation match.
    private static IReadOnlyList<MapViewportMatch> ConsistentSubset(MapViewportMatch[][] candidates)
    {
        const double maximumResidualPixels = 3;
        var anchors = candidates.Where(g => g.Length == 1).Select(g => g[0]).ToArray();
        MapViewportMatch[] best = [];
        bool ambiguous = false;
        for (int i = 0; i < anchors.Length - 2; i++)
        for (int j = i + 1; j < anchors.Length - 1; j++)
        for (int k = j + 1; k < anchors.Length; k++)
        {
            var triple = new[] { anchors[i], anchors[j], anchors[k] };
            var p = triple.Select(m => m.ReferencePixel).ToArray();
            double bx = p[1].X - p[0].X, by = p[1].Y - p[0].Y;
            double cx = p[2].X - p[0].X, cy = p[2].Y - p[0].Y;
            if (Math.Abs(bx * cy - by * cx) <= 1e-4 * double.Hypot(bx, by) * double.Hypot(cx, cy)) continue;
            using var warp = Cv2.GetAffineTransform(
                p.Select(v => new Point2f((float)v.X, (float)v.Y)),
                triple.Select(m => new Point2f((float)m.CurrentPixel.X, (float)m.CurrentPixel.Y)));
            var selected = candidates.Select(group => group.Where(m => Error(m, warp) <= maximumResidualPixels).ToArray())
                .Where(group => group.Length == 1).Select(group => group[0]).ToArray();
            if (selected.Length < 4 || selected.Length < best.Length) continue;
            using var from = new Mat(selected.Length, 3, MatType.CV_64FC1);
            using var to = new Mat(selected.Length, 2, MatType.CV_64FC1);
            for (int n = 0; n < selected.Length; n++)
            {
                from.Set(n, 0, selected[n].ReferencePixel.X); from.Set(n, 1, selected[n].ReferencePixel.Y); from.Set(n, 2, 1d);
                to.Set(n, 0, selected[n].CurrentPixel.X); to.Set(n, 1, selected[n].CurrentPixel.Y);
            }
            using var fit = new Mat();
            if (!Cv2.Solve(from, to, fit, DecompTypes.SVD)) continue;
            using var refined = fit.T().ToMat();
            if (selected.Any(m => Error(m, refined) > maximumResidualPixels)) continue;
            if (selected.Length > best.Length) { best = selected; ambiguous = false; }
            else if (!selected.SequenceEqual(best)) ambiguous = true;
        }
        if (best.Length < 4 || ambiguous)
            throw new InvalidDataException($"Need a unique consistent viewport subset of at least four unobstructed landmarks (<=3 px). Candidates=[{string.Join(',', candidates.Select(g => g.Length))}] Best={best.Length} Ambiguous={ambiguous}.");
        return best;

        static double Error(MapViewportMatch match, Mat warp)
        {
            var p = match.ReferencePixel;
            return double.Hypot(warp.At<double>(0, 0) * p.X + warp.At<double>(0, 1) * p.Y + warp.At<double>(0, 2) - match.CurrentPixel.X,
                warp.At<double>(1, 0) * p.X + warp.At<double>(1, 1) * p.Y + warp.At<double>(1, 2) - match.CurrentPixel.Y);
        }
    }

    private static MapViewportMatch[] FindCandidates(Point2d pixel, Mat a, Mat b, Mat coarseA, Mat coarseB,
        int radius, int searchRadius, double minimum, IReadOnlyList<Rect> referenceExclusions,
        IReadOnlyList<Rect> currentExclusions)
    {
        if (!double.IsFinite(pixel.X) || !double.IsFinite(pixel.Y) ||
            pixel.X < radius || pixel.Y < radius || pixel.X >= a.Width - radius || pixel.Y >= a.Height - radius)
            throw new InvalidDataException("Landmark patch lies outside the map capture.");
        int x = (int)Math.Round(pixel.X), y = (int)Math.Round(pixel.Y);
        int size = 2 * radius + 1;
        var patch = new Rect(x - radius, y - radius, size, size);
        if (patch.Right > a.Width || patch.Bottom > a.Height)
            throw new InvalidDataException("Reference landmark lies outside the capture.");
        if (referenceExclusions.Any(rect => rect.IntersectsWith(patch))) return [];

        using var template = new Mat(a, patch);
        Cv2.MeanStdDev(template, out _, out var deviation);
        if (deviation.Val0 < 10) throw new InvalidDataException("Landmark patch is textureless.");

        int left = Math.Max(0, patch.X - searchRadius), top = Math.Max(0, patch.Y - searchRadius);
        int right = Math.Min(b.Width - size, patch.X + searchRadius);
        int bottom = Math.Min(b.Height - size, patch.Y + searchRadius);
        var search = new Rect(left, top, right - left + size, bottom - top + size);
        int coarseRadius = radius / 2;
        int coarseSize = 2 * coarseRadius + 1;
        var coarsePatch = new Rect(x / 2 - coarseRadius, y / 2 - coarseRadius, coarseSize, coarseSize);
        int coarseLeft = Math.Max(0, coarsePatch.X - (searchRadius + 1) / 2);
        int coarseTop = Math.Max(0, coarsePatch.Y - (searchRadius + 1) / 2);
        int coarseRight = Math.Min(coarseB.Width - coarseSize, coarsePatch.X + (searchRadius + 1) / 2);
        int coarseBottom = Math.Min(coarseB.Height - coarseSize, coarsePatch.Y + (searchRadius + 1) / 2);
        var coarseSearch = new Rect(coarseLeft, coarseTop, coarseRight - coarseLeft + coarseSize,
            coarseBottom - coarseTop + coarseSize);
        using var coarseTemplate = new Mat(coarseA, coarsePatch);
        using var coarseRoi = new Mat(coarseB, coarseSearch);
        using var coarseScores = new Mat();
        Cv2.MatchTemplate(coarseRoi, coarseTemplate, coarseScores, TemplateMatchModes.CCoeffNormed);
        var coarseExclusions = currentExclusions.Select(r => new Rect(r.X / 2, r.Y / 2,
            (r.Right + 1) / 2 - r.X / 2, (r.Bottom + 1) / 2 - r.Y / 2));
        MaskOverlappingPatches(coarseScores, coarseSearch.Location, coarseSize, coarseExclusions);

        // Refine several peaks at native resolution. Quantization and repeated terrain can change
        // their order after downsampling, so the coarse score never decides acceptance.
        using var fineScores = new Mat();
        var matches = new List<MapViewportMatch>();
        double best = -1;
        for (int i = 0; i < 12; i++)
        {
            Cv2.MinMaxLoc(coarseScores, out _, out double coarseScore, out _, out var at);
            if (!double.IsFinite(coarseScore) || coarseScore <= 0) break;
            var suppress = new Rect(at.X - 4, at.Y - 4, 9, 9).Intersect(new Rect(0, 0, coarseScores.Width, coarseScores.Height));
            coarseScores.Rectangle(suppress, Scalar.All(-1), -1);

            int nearX = patch.X + 2 * (coarseSearch.X + at.X - coarsePatch.X);
            int nearY = patch.Y + 2 * (coarseSearch.Y + at.Y - coarsePatch.Y);
            var fineSearch = new Rect(nearX - 4, nearY - 4, size + 8, size + 8).Intersect(search);
            if (fineSearch.Width < size || fineSearch.Height < size) continue;
            using var fineRoi = new Mat(b, fineSearch);
            Cv2.MatchTemplate(fineRoi, template, fineScores, TemplateMatchModes.CCoeffNormed);
            MaskOverlappingPatches(fineScores, fineSearch.Location, size, currentExclusions);
            Cv2.MinMaxLoc(fineScores, out _, out double score, out _, out var offset);
            var match = fineSearch.Location + offset;
            if (!double.IsFinite(score)) continue;
            best = Math.Max(best, score);
            if (score >= minimum)
                matches.Add(new(pixel, new(pixel.X + match.X - patch.X, pixel.Y + match.Y - patch.Y), score));
        }

        return matches.Where(m => m.Correlation >= best - .03).DistinctBy(m => m.CurrentPixel)
            .OrderByDescending(m => m.Correlation).ToArray();
    }

    private static void MaskOverlappingPatches(Mat scores, Point searchOrigin, int size, IEnumerable<Rect> exclusions)
    {
        var bounds = new Rect(0, 0, scores.Width, scores.Height);
        foreach (var rect in exclusions)
        {
            var forbidden = new Rect(rect.X - searchOrigin.X - size + 1, rect.Y - searchOrigin.Y - size + 1,
                rect.Width + size - 1, rect.Height + size - 1).Intersect(bounds);
            if (forbidden.Width > 0 && forbidden.Height > 0) scores.Rectangle(forbidden, Scalar.All(-1), -1);
        }
    }

    private static Mat Gray(Mat input)
    {
        var gray = new Mat();
        if (input.Channels() == 1) input.CopyTo(gray);
        else Cv2.CvtColor(input, gray, input.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
        return gray;
    }
}
