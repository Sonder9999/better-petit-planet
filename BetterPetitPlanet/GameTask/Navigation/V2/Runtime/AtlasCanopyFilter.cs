using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Common.Yolo;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Localization;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;
using BetterPetitPlanet.GameTask.Patrol.Trees;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Runtime;

public sealed record TreeDetectionFrame(string FrameId, IReadOnlyList<YoloDetection> Detections);

/// <summary>The caller owns the shared model and frame source. An injected atlas loader transfers Mat ownership.</summary>
public sealed class AtlasCanopyFilter(
    CompositeNavMapSource? maps = null,
    ICaptureFrameSource? frames = null,
    YoloModelManager? models = null,
    Func<CancellationToken, ValueTask<TreeDetectionFrame?>>? detect = null,
    Func<Atlas, Mat?>? atlasLoader = null,
    double horizontalFovDeg = 75,
    bool retainUnrenderedFlora = false) : ITreeDiscovery
{
    public ImmutableArray<TreeCandidate> FilterCanopies(INavGridProvider grid,
        ImmutableArray<TreeCandidate> candidates, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (candidates.IsDefaultOrEmpty) return [];
        if (grid.Metadata.Atlas is not { } atlas || !(atlas.PixelsPerCell >= 3)) return candidates;
        try
        {
            using var image = atlasLoader != null ? atlasLoader(atlas) : ReadAtlas(atlas);
            if (image == null || image.Empty() || image.Type() != MatType.CV_8UC3) return candidates;
            var output = ImmutableArray.CreateBuilder<TreeCandidate>();
            var (sin, cos) = Math.SinCos(atlas.RotationDeg * Math.PI / 180);
            foreach (var tree in candidates)
            {
                ct.ThrowIfCancellationRequested();
                double dx = tree.Trunk.Col - atlas.GridAtPixelZero.Col;
                double dy = tree.Trunk.Row - atlas.GridAtPixelZero.Row;
                double x = (cos * dx - sin * dy) * atlas.PixelsPerCell;
                double y = (sin * dx + cos * dy) * atlas.PixelsPerCell;
                double? score = Canopy(image, x, y, atlas.PixelsPerCell);
                if (score == null) output.Add(tree);
                else if (score >= .45)
                    output.Add(tree with { Confidence = Math.Clamp(.4 * tree.Confidence + .6 * score.Value, 0, 1) });
                else if (retainUnrenderedFlora && (score == 0 || atlasLoader == null))
                    // Bamboo, cacti, or trees planted after the atlas scan exist in NVDB/BTID physical cores
                    // but lack an M-map canopy. Retain them as low-prior candidates for live YOLO verification.
                    output.Add(tree with { Confidence = Math.Min(tree.Confidence, .35) });
            }
            return output.ToImmutable();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OpenCVException)
        {
            Trace.TraceWarning("Tree atlas unavailable: {0}", ex.Message);
            return candidates;
        }
    }

    private Mat? ReadAtlas(Atlas atlas)
    {
        string? path = maps != null && maps.TryGetAtlasImagePath(atlas.AssetId, out string mapped)
            ? mapped : IslandAtlasBinding.ResolveAtlasImagePath();
        if (path == null) return null;
        var bytes = File.ReadAllBytes(path);
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), atlas.Digest,
                StringComparison.OrdinalIgnoreCase)) return null;
        return Cv2.ImDecode(bytes, ImreadModes.Color);
    }

    // Normalize a 5 x 7 cell window spanning the trunk and the elevated crown.
    // Unknown/edge evidence is preserved. A flat green lawn alone is insufficient.
    private static double? Canopy(Mat image, double x, double y, double scale)
    {
        if (!(x >= 2.5 * scale && x + 2.5 * scale < image.Width &&
              y >= 5 * scale && y + 2 * scale < image.Height)) return null;
        const int unit = 12, width = 5 * unit, height = 7 * unit;
        var roi = new Rect((int)Math.Round(x - 2.5 * scale), (int)Math.Round(y - 5 * scale),
            (int)Math.Round(5 * scale), (int)Math.Round(7 * scale));
        using var crop = new Mat(image, roi);
        using var patch = new Mat();
        Cv2.Resize(crop, patch, new Size(width, height), 0, 0, InterpolationFlags.Area);
        using var hsv = new Mat();
        Cv2.CvtColor(patch, hsv, ColorConversionCodes.BGR2HSV);
        using var colors = new Mat(height, width, MatType.CV_8UC1, Scalar.All(0));
        // Estimate ground from the two side strips, outside the central silhouette.
        using var left = new Mat(patch, new Rect(0, 0, unit / 2, height));
        using var right = new Mat(patch, new Rect(width - unit / 2, 0, unit / 2, height));
        Scalar a = Cv2.Mean(left), b = Cv2.Mean(right);
        double blue = (a.Val0 + b.Val0) / 2, green = (a.Val1 + b.Val1) / 2, red = (a.Val2 + b.Val2) / 2;
        int textured = 0;
        for (int j = 0; j < height; j++)
        for (int i = 0; i < width; i++)
        {
            var color = patch.At<Vec3b>(j, i);
            var pixel = hsv.At<Vec3b>(j, i);
            double contrast = Math.Max(Math.Abs(color.Item0 - blue),
                Math.Max(Math.Abs(color.Item1 - green), Math.Abs(color.Item2 - red)));
            if (contrast < 25) continue;
            if (Math.Abs(i - width / 2) < 1.25 * unit && j >= unit && j < 5.5 * unit) textured++;
            bool foliage = pixel.Item1 >= 48 && pixel.Item2 >= 55 && (pixel.Item0 <= 87 || pixel.Item0 >= 168);
            bool snow = pixel.Item1 <= 52 && pixel.Item2 >= 195;
            // Keep neighboring hue families separate so grass, sand and a crown
            // touching one another cannot become a single giant contour.
            byte family = snow ? (byte)1 : !foliage ? (byte)0 : (byte)(pixel.Item0 switch
            {
                <= 15 or >= 168 => 2,
                <= 29 => 3,
                <= 54 => 4,
                _ => 5
            });
            colors.Set(j, i, family);
        }

        using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(3, 3));
        using var mask = new Mat();
        double best = 0;
        for (int family = 1; family <= 5; family++)
        {
            Cv2.InRange(colors, Scalar.All(family), Scalar.All(family), mask);
            best = Math.Max(best, CrownScore(mask, kernel, patch, unit));
        }
        if (best > 0) return best;
        // Occlusion and mixed backgrounds are ambiguous. Strongly downweight them.
        return textured >= unit * unit * .85 ? .12 : 0;
    }

    private static double CrownScore(Mat mask, Mat kernel, Mat patch, int unit)
    {
        Cv2.MorphologyEx(mask, mask, MorphTypes.Close, kernel);
        Cv2.FindContours(mask, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        double best = 0;
        foreach (var contour in contours)
        {
            var box = Cv2.BoundingRect(contour);
            // A strip spanning both sides of the window is usually paving or lawn.
            if (box.X == 0 || box.Right == mask.Width) continue;
            double area = Cv2.ContourArea(contour) / (unit * unit);
            double cx = (box.X + box.Width * .5) / unit - 2.5;
            double cy = (box.Y + box.Height * .5) / unit - 5;
            if (Math.Abs(cx) > 1.1 || cy is < -3.8 or > .7 || area < .38 ||
                Math.Min(box.Width, box.Height) < .6 * unit || box.Width < .32 * box.Height) continue;
            using var block = new Mat(patch, box);
            Cv2.MeanStdDev(block, out _, out Scalar deviation);
            double texture = (deviation.Val0 + deviation.Val1 + deviation.Val2) / 3;
            double fill = area * unit * unit / (box.Width * box.Height);
            if (fill < .30 || area > 12 || box.Width > 2.5 * box.Height) continue;
            best = Math.Max(best, .5 + .2 * Math.Min(area / 2, 1) + .15 * Math.Min(texture / 28, 1)
                + .1 * Math.Min(fill / .7, 1));
        }
        return best;
    }

    // Fixed CN overhead pitch. Estimate displacement from the feet to the trunk
    // base, not from the center of the elevated crown.
    private const double FootY = .63, CellWidth = .067, CellHeight = .085;

    private static bool IsHarvestableTree(YoloDetection d) =>
        d.ModelKind == YoloModelKind.Tree &&
        (d.Key == "tree_mature" || d.Key == "bamboo" || d.Key == "cactus");

    internal async Task<GridPoint?> LocateTrunkAsync(TreeStand stand, CancellationToken ct)
    {
        var tree = stand.Tree;
        double dx = tree.Trunk.Col - stand.Goal.Cell.Col, dy = tree.Trunk.Row - stand.Goal.Cell.Row;
        var sample = await DetectFrame(tree.Id + "_approach", .5 + dx * CellWidth, ct).ConfigureAwait(false);
        if (sample == null) return null;
        GridPoint? match = null;
        double best = 2.25, next = double.PositiveInfinity;
        foreach (var d in sample.Detections)
        {
            if (!IsHarvestableTree(d) ||
                d.Confidence < .45f || d.NormH < .20 || d.NormY + d.NormH >= .98) continue;
            double x = (d.NormX + d.NormW / 2 - .5) / CellWidth;
            double y = (d.NormY + d.NormH - FootY) / CellHeight;
            double error = NavMath.Distance(x - dx, y - dy);
            if (error < best)
            {
                if (match != null) next = best;
                best = error;
                match = new(x, y);
            }
            else next = Math.Min(next, error);
        }
        return next - best > .65 ? match : null;
    }

    public async Task<bool> VerifyMatureAsync(TreeCandidate tree, Arrival stand, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var pose = stand.Pose;
        var state = pose.State;
        double angle = double.NaN;
        bool Reject(string reason)
        {
            if (detect == null)
                Serilog.Log.Information("NavV2 TreeVerifySkip: id={Id} reason={Reason} err={Err:F2} tol={Tol:F2} angle={Angle:F1}",
                    tree.Id, reason, stand.ErrorCells, stand.Goal.ToleranceCells, angle);
            return false;
        }

        if (!stand.IsSafeStand) return Reject("UnsafeStand");
        if (!pose.PositionValid || !pose.NorthTrusted) return Reject("UntrustedPose");
        if (tree.Layer != state.Layer || tree.Layer != stand.Goal.Cell.Layer) return Reject("LayerMismatch");
        if (!(horizontalFovDeg is > 0 and < 180) || !double.IsFinite(state.CameraYawDeg)) return Reject("InvalidCamera");
        double dx = tree.Trunk.Col - state.Col, dy = tree.Trunk.Row - state.Row;
        if (!double.IsFinite(dx) || !double.IsFinite(dy) || NavMath.Distance(dx, dy) < .15) return Reject("InvalidGeometry");
        bool melee = detect == null && Math.Abs(NavMath.Wrap180(state.CameraYawDeg)) < 1 &&
            NavMath.Distance(dx, dy) <= 3.3;
        double maxErr = melee ? Math.Max(stand.Goal.ToleranceCells, 2.0) : stand.Goal.ToleranceCells;
        if (!(stand.ErrorCells >= 0 && stand.ErrorCells <= maxErr)) return Reject("StandError");
        double bearing = NavMath.Bearing(dx, dy);
        angle = NavMath.Wrap180(bearing - state.CameraYawDeg);
        bool outside = Math.Abs(angle) >= horizontalFovDeg / 2;
        if (outside && !melee) return Reject("OutsideFov");
        double maxFacing = ChopRing.CalibratedMelee.FacingToleranceDeg;
        if (!melee && (stand.Goal.FacingDeg is not double facing ||
            !double.IsFinite(facing) || Math.Abs(NavMath.Wrap180(bearing - facing)) > maxFacing))
            return Reject("FacingMismatch");
        double angProj = outside
            ? Math.Clamp(.5 + .5 * Math.Sin(angle * Math.PI / 180), .08, .92)
            : .5 + .5 * Math.Tan(angle * Math.PI / 180) / Math.Tan(horizontalFovDeg * Math.PI / 360);
        double linearProj = .5 + dx * CellWidth;
        double projectedX = angProj;
        // At melee range an off-axis or edge-clipped tree spans the band between linear and angular projection.
        double projMin = projectedX, projMax = projectedX;
        if (melee)
        {
            projMin = Math.Clamp(Math.Min(linearProj, angProj), .06, .94);
            projMax = Math.Clamp(Math.Max(linearProj, angProj), .06, .94);
            projectedX = Math.Clamp(.5 * (linearProj + angProj), projMin, projMax);
        }
        try
        {
            if (detect == null)
                Serilog.Log.Information("NavV2 TreeStand: id={Id} col={Col:F2} row={Row:F2} dist={Dist:F2} camera={Camera:F1} body={Body:F1} bearing={Bearing:F1}",
                    tree.Id, state.Col, state.Row, NavMath.Distance(dx, dy), state.CameraYawDeg, state.BodyYawDeg, bearing);
            var seen = new HashSet<string>();
            double lastX = 0, lastBottom = 0;
            float? liveConf = melee ? 0.34f : null;
            for (int i = 0; i < 3; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (i > 0 && detect == null) await Task.Delay(75, ct).ConfigureAwait(false);
                var sample = detect == null
                    ? await DetectFrame(i == 0 ? tree.Id : null, projectedX, ct, liveConf).ConfigureAwait(false)
                    : await detect(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (sample == null || string.IsNullOrWhiteSpace(sample.FrameId)) return Reject("MissingFrame");
                if (!seen.Add(sample.FrameId)) return Reject("DuplicateFrame");
                if (i == 0 && detect == null)
                {
                    for (int j = 0; j < sample.Detections.Count; j++)
                    {
                        var d = sample.Detections[j];
                        Serilog.Log.Information("NavV2 TreeVerifyDet: id={Id} det={Idx}/{Count} key={Key} cls={Cls} conf={Conf:F3} nx={Nx:F3} ny={Ny:F3} nw={Nw:F3} nh={Nh:F3} cx={Cx:F3} bot={Bot:F3} projX={Proj:F3} angle={Angle:F1}",
                            tree.Id, j + 1, sample.Detections.Count, d.Key, d.ClassId, d.Confidence,
                            d.NormX, d.NormY, d.NormW, d.NormH, d.NormX + d.NormW / 2, d.NormY + d.NormH, projectedX, angle);
                    }
                }
                YoloDetection? match = null;
                double bestDist = double.PositiveInfinity;
                double secondDist = double.PositiveInfinity;
                double bestMismatchDist = double.PositiveInfinity;
                foreach (var d in sample.Detections)
                {
                    double center = d.NormX + d.NormW / 2, bottom = d.NormY + d.NormH;
                    if (d.ModelKind != YoloModelKind.Tree || !(d.NormW is > 0 and <= 1 && d.NormH is > 0 and <= 1 &&
                        bottom is >= .18 and <= 1.001)) continue;
                    bool harvestable = IsHarvestableTree(d);
                    // In dense groves, foreground crowns clipped at the bottom frame edge are frequently
                    // classified as tree_medium/tree_sapling and must not veto a mature tree behind them.
                    bool bottomClippedNonMature = !harvestable && bottom >= .94;
                    if (melee)
                    {
                        bool edgeClipped = d.NormX <= .02 || d.NormX + d.NormW >= .98;
                        double xTol = edgeClipped ? .18 : .14;
                        double minX = projMin - xTol, maxX = projMax + xTol;
                        bool inX = center >= minX && center <= maxX;
                        if (edgeClipped)
                        {
                            double inner = d.NormX <= .02 ? d.NormX + d.NormW : d.NormX;
                            inX |= Math.Sign(center - .5) == Math.Sign(dx) && Math.Abs(inner - projMin) <= .18;
                        }
                        if (!inX || bottom < .25) continue;
                        double dist = Math.Abs(center - projectedX);
                        if (!harvestable)
                        {
                            if (!bottomClippedNonMature && dist <= .12 && dist < bestMismatchDist)
                                bestMismatchDist = dist;
                            continue;
                        }
                        if (dist < bestDist)
                        {
                            secondDist = bestDist;
                            bestDist = dist;
                            match = d;
                        }
                        else if (dist < secondDist)
                        {
                            secondDist = dist;
                        }
                        continue;
                    }
                    else if (Math.Abs(center - projectedX) > .18)
                    {
                        continue;
                    }
                    if (!harvestable)
                    {
                        if (!bottomClippedNonMature) return Reject("ClassMismatch");
                        continue;
                    }
                    // A second plausible trunk or a conflicting class makes the association unsafe.
                    if (match != null) return Reject("AmbiguousTrunk");
                    if (!(d.Confidence is >= .45f and <= 1) || d.NormH < .16) return Reject("WeakDetection");
                    match = d;
                }
                if (melee && match is null && double.IsFinite(bestMismatchDist))
                    return Reject("ClassMismatch");
                if (melee && match is not null)
                {
                    if (secondDist < .08 && Math.Abs(secondDist - bestDist) < .035) return Reject("AmbiguousTrunk");
                    float minConf = match.NormH >= .30 ? .34f : .45f;
                    if (!(match.Confidence >= minConf && match.Confidence <= 1) || match.NormH < .16) return Reject("WeakDetection");
                }
                if (i == 0 && detect == null)
                    Serilog.Log.Information("NavV2 TreeVerify: id={Id} angle={Angle:F1} projX={Proj:F2} dets={Count} match={Match}",
                        tree.Id, angle, projectedX, sample.Detections.Count, match is not null ? $"{match.Key}:{match.Confidence:F2}" : "none");
                if (match == null) return Reject("NoMatch");
                double x = match.NormX + match.NormW / 2, foot = match.NormY + match.NormH;
                if (i > 0 && (Math.Abs(x - lastX) > .04 || Math.Abs(foot - lastBottom) > .06)) return Reject("UnstableMatch");
                (lastX, lastBottom) = (x, foot);
            }
            return true;
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            ct.ThrowIfCancellationRequested();
            Trace.TraceWarning("Tree verification unavailable: {0}", ex.Message);
            return Reject(ex.GetType().Name);
        }
    }

    private async ValueTask<TreeDetectionFrame?> DetectFrame(string? diagnosticId, double projectedX, CancellationToken ct, float? confThreshold = null)
    {
        if (frames == null || models == null) return null;
        var detector = models.GetOrLoad(YoloModelKind.Tree);
        if (!detector.IsAvailable) return null;
        using var frame = await frames.CaptureAsync(ct).ConfigureAwait(false);
        if (frame == null || frame.Image.Empty()) return null;
        ct.ThrowIfCancellationRequested();
        var sample = new TreeDetectionFrame(frame.FrameId, detector.Detect(frame.Image, confThreshold));
        if (diagnosticId != null) SaveDiagnostic(frame.Image, sample, diagnosticId, projectedX);
        return sample;
    }

    private static void SaveDiagnostic(Mat image, TreeDetectionFrame sample, string id, double projectedX)
    {
        string? dir = Environment.GetEnvironmentVariable("BPP_TREE_DIAG_DIR");
        if (string.IsNullOrWhiteSpace(dir)) return;
        try
        {
            Directory.CreateDirectory(dir);
            using var annotated = image.Clone();
            int w = image.Width, h = image.Height;
            int x = Math.Clamp((int)Math.Round(projectedX * w), 0, w - 1);
            Cv2.Line(annotated, new Point(x, 0), new Point(x, h - 1), new Scalar(255, 0, 255, 255), 2);
            foreach (var d in sample.Detections)
            {
                var topLeft = new Point((int)(d.NormX * w), (int)(d.NormY * h));
                var bottomRight = new Point((int)((d.NormX + d.NormW) * w), (int)((d.NormY + d.NormH) * h));
                Cv2.Rectangle(annotated, topLeft, bottomRight, new Scalar(0, 255, 255, 255), 2);
            }
            string safeId = string.Join("_", id.Split(Path.GetInvalidFileNameChars()));
            string path = Path.Combine(dir, $"{DateTime.Now:yyyyMMdd_HHmmss_fff}_{safeId}.png");
            if (!Cv2.ImWrite(path, annotated))
                Serilog.Log.Warning("NavV2 TreeVerifySave failed: {Path}", path);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            Serilog.Log.Warning(ex, "NavV2 TreeVerifySave failed: id={Id}", id);
        }
    }
}
