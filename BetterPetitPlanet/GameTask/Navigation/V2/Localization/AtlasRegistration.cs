using System;
using System.Collections.Generic;
using System.Linq;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Localization;

/// <summary>
/// Single calibrated max-zoom projection for a specific (MapKey, Viewport, ProjectionId).
/// Never enumerates multiple scales and never divides raw screen pixels by 32.
/// </summary>
public sealed record MaxZoomProjection(
    MapKey Map,
    int ViewportWidth,
    int ViewportHeight,
    string ProjectionId,
    double AtlasPixelsPerScreenWidth,
    double AtlasPixelsPerScreenHeight,
    double ScaleYRatio = 1.0)
{
    public bool MatchesViewport(int width, int height) =>
        ViewportWidth == width && ViewportHeight == height &&
        double.IsFinite(AtlasPixelsPerScreenWidth) && AtlasPixelsPerScreenWidth > 0 &&
        double.IsFinite(AtlasPixelsPerScreenHeight) && AtlasPixelsPerScreenHeight > 0;
}

/// <summary>
/// Perspective-corrected 16-cell chunk grid line fit from a same-viewpoint load-grid toggle pair.
/// </summary>
public sealed record PerspectiveGridFit(
    double Col0,
    double ColSpan,
    double X0InterceptNorm,
    double X0SlopePerYNorm,
    double X1InterceptNorm,
    double X1SlopePerYNorm,
    double Row0,
    double Row1,
    double Y0Norm,
    double Y1Norm)
{
    public GridPoint Project(Uv anchor)
    {
        double x0 = X0InterceptNorm + X0SlopePerYNorm * anchor.Y;
        double x1 = X1InterceptNorm + X1SlopePerYNorm * anchor.Y;
        double pAtY = (x1 - x0) / ColSpan;
        double x0AtY1 = X0InterceptNorm + X0SlopePerYNorm * Y1Norm;
        double x1AtY1 = X1InterceptNorm + X1SlopePerYNorm * Y1Norm;
        double pAtY1 = (x1AtY1 - x0AtY1) / ColSpan;

        if (!double.IsFinite(pAtY) || Math.Abs(pAtY) < 1e-9 || Math.Abs(Y1Norm - Y0Norm) < 1e-9)
            throw new LocalizationException(LocalizationFailure.ProjectionMissing, "Degenerate perspective grid fit.");

        double col = Col0 + (anchor.X - x0) / pAtY;
        double row = Row0 + (Row1 - Row0) * ((anchor.Y - Y0Norm) / (Y1Norm - Y0Norm)) * (pAtY1 / pAtY);
        return new GridPoint(col, row);
    }
}

public sealed record RegistrationResult(
    GridPoint Point,
    double Score,
    double SecondPeakMargin,
    double ErrorCells,
    bool UsedPerspectiveGrid);

public sealed class AtlasRegistration
{
    // Exclude the map's dark side fades, which are absent from the stitched atlas.
    public static readonly UvRect RegistrationViewRoi = new(0.200, 0.120, 0.800, 0.675);
    public const double DefaultMinScore = 0.65;
    public const double DefaultMinPeakMargin = 0.04;
    public const double DefaultMinTextureStdDev = 8.0;
    public const double DefaultMinGradientMean = 3.0;
    public const int ChunkCells = 16;
    private const double CnCellHeightFractionAtMaxZoom = 0.0225;
    private const double CnPerspectiveAspectYOverX = 0.895;

    /// <summary>
    /// Resolution-independent CN max-zoom projection derived from viewport aspect ratio and atlas scale.
    /// Avoids hardcoding 2560x1440 pixels while matching the verified Phase 0.1/0.2 CN geometry.
    /// </summary>
    public static MaxZoomProjection BuildAspectNormalizedDefaultProjection(MapKey mapKey, NormalizedViewport vp, Atlas atlasMeta)
    {
        if (!vp.IsValid || !double.IsFinite(atlasMeta.PixelsPerCell) || atlasMeta.PixelsPerCell <= 0)
            throw new LocalizationException(LocalizationFailure.ProjectionMissing, "Invalid viewport or atlas scale.");

        double aspect = vp.Width / (double)vp.Height;
        double atlasPxPerScreenWidth = (aspect / CnCellHeightFractionAtMaxZoom) * atlasMeta.PixelsPerCell;
        double atlasPxPerScreenHeight = (1.0 / (CnCellHeightFractionAtMaxZoom * CnPerspectiveAspectYOverX)) * atlasMeta.PixelsPerCell;
        return new MaxZoomProjection(
            mapKey,
            vp.Width,
            vp.Height,
            "cn-aspect-default",
            atlasPxPerScreenWidth,
            atlasPxPerScreenHeight,
            ScaleYRatio: 1.01);
    }

    /// <summary>
    /// Calibrates a single-scale MaxZoomProjection directly from a same-viewpoint (noGrid, grid) green-line diff pair.
    /// </summary>
    public static bool TryCalibrateProjectionFromGridDiff(
        Mat noGridBgr,
        Mat gridBgr,
        MapKey mapKey,
        Atlas atlasMeta,
        out MaxZoomProjection? projection)
    {
        projection = null;
        if (!double.IsFinite(atlasMeta.PixelsPerCell) || atlasMeta.PixelsPerCell <= 0)
            return false;
        if (!TryExtractGridDiffLines(noGridBgr, gridBgr, out var lines))
            return false;

        double midY = (lines.Y0Norm + lines.Y1Norm) * 0.5;
        double x0AtMid = lines.X0InterceptNorm + lines.X0SlopePerYNorm * midY;
        double x1AtMid = lines.X1InterceptNorm + lines.X1SlopePerYNorm * midY;
        double deltaX = x1AtMid - x0AtMid;
        double deltaY = lines.Y1Norm - lines.Y0Norm;
        if (!double.IsFinite(deltaX) || !double.IsFinite(deltaY) || deltaX <= 0.04 || deltaY <= 0.04)
            return false;

        double atlasPxPerScreenWidth = (ChunkCells / deltaX) * atlasMeta.PixelsPerCell;
        double atlasPxPerScreenHeight = (ChunkCells / deltaY) * atlasMeta.PixelsPerCell;
        projection = new MaxZoomProjection(
            mapKey,
            noGridBgr.Width,
            noGridBgr.Height,
            "grid-diff-calibrated",
            atlasPxPerScreenWidth,
            atlasPxPerScreenHeight,
            ScaleYRatio: 1.0);
        return true;
    }

    /// <summary>
    /// Registers a max-zoom map frame against the stitched atlas using a SINGLE calibrated projection scale.
    /// Rejects weak/repetitive textures and ambiguous peaks.
    /// </summary>
    public RegistrationResult Register(
        Mat maxZoomFrameBgr,
        Mat atlasBgr,
        Atlas atlasMeta,
        MaxZoomProjection projection,
        Uv anchorUv,
        UvRect? nameplateBox = null,
        PerspectiveGridFit? perspectiveGrid = null,
        GridPoint? priorCell = null,
        double minScore = DefaultMinScore,
        double minPeakMargin = DefaultMinPeakMargin,
        double? maxPriorRadiusCells = null)
    {
        if (maxZoomFrameBgr is null || maxZoomFrameBgr.Empty() || atlasBgr is null || atlasBgr.Empty())
            throw new LocalizationException(LocalizationFailure.ProjectionMissing, "Frame or atlas is empty.");
        if (!projection.MatchesViewport(maxZoomFrameBgr.Width, maxZoomFrameBgr.Height))
            throw new LocalizationException(LocalizationFailure.ProjectionMissing, "Projection does not match current viewport.");
        if (!double.IsFinite(atlasMeta.PixelsPerCell) || atlasMeta.PixelsPerCell <= 0)
            throw new LocalizationException(LocalizationFailure.ProjectionMissing, "Invalid atlas PixelsPerCell.");
        if (!FrameRoiMath.TryPixelRect(maxZoomFrameBgr.Width, maxZoomFrameBgr.Height, RegistrationViewRoi, out var viewRect))
            throw new LocalizationException(LocalizationFailure.ProjectionMissing, "Invalid registration ROI.");

        using var view = new Mat(maxZoomFrameBgr, viewRect);
        using var viewCrop = view.Clone();
        int validPixels = viewRect.Width * viewRect.Height;
        // Mask out dynamic player nameplate so it does not bias terrain correlation.
        if (nameplateBox is { } plate && FrameRoiMath.TryPixelRect(maxZoomFrameBgr.Width, maxZoomFrameBgr.Height, plate, out var platePx))
        {
            var local = new Rect(platePx.X - viewRect.X, platePx.Y - viewRect.Y, platePx.Width, platePx.Height)
                        & new Rect(0, 0, viewCrop.Width, viewCrop.Height);
            if (local.Width > 0 && local.Height > 0)
            {
                validPixels -= local.Width * local.Height;
                var mean = Cv2.Mean(viewCrop);
                Cv2.Rectangle(viewCrop, local, mean, -1);
            }
        }

        bool textured = HasSufficientTexture(viewCrop, out double stdDev, out double textureEnergy);
        LocalizationException Rejected(string reason, double score, double secondPeak) =>
            new(LocalizationFailure.WeakTexture, FormattableString.Invariant(
                $"{reason}: score={score:R}, secondPeak={secondPeak:R}, margin={score - secondPeak:R}, validPixels={validPixels}, textureEnergy={textureEnergy:R}, usedGridFit={perspectiveGrid is not null}, stdDev={stdDev:R}, minScore={minScore:R}, minPeakMargin={minPeakMargin:R}, projection={projection.ProjectionId}"));

        if (!textured)
            throw Rejected("Insufficient texture before matching", double.NaN, double.NaN);

        // Single calibrated scale conversion to atlas downsampled working space (1/4 atlas).
        const double atlasDownsample = 0.25;
        int workAtlasW = Math.Max(8, (int)Math.Round(atlasBgr.Width * atlasDownsample));
        int workAtlasH = Math.Max(8, (int)Math.Round(atlasBgr.Height * atlasDownsample));
        double viewNormW = viewRect.Width / (double)maxZoomFrameBgr.Width;
        double viewNormH = viewRect.Height / (double)maxZoomFrameBgr.Height;
        int tplW = Math.Max(8, (int)Math.Round(viewNormW * projection.AtlasPixelsPerScreenWidth * atlasDownsample));
        int tplH = Math.Max(8, (int)Math.Round(viewNormH * projection.AtlasPixelsPerScreenHeight * projection.ScaleYRatio * atlasDownsample));

        if (tplW >= workAtlasW || tplH >= workAtlasH)
            throw new LocalizationException(LocalizationFailure.ProjectionMissing, "Calibrated template exceeds atlas dimensions.");

        using var workAtlas = new Mat();
        Cv2.Resize(atlasBgr, workAtlas, new Size(workAtlasW, workAtlasH), 0, 0, InterpolationFlags.Area);
        using var template = new Mat();
        Cv2.Resize(viewCrop, template, new Size(tplW, tplH), 0, 0, InterpolationFlags.Area);

        double anchorInViewX = (anchorUv.X * maxZoomFrameBgr.Width - viewRect.X) / viewRect.Width;
        double anchorInViewY = (anchorUv.Y * maxZoomFrameBgr.Height - viewRect.Y) / viewRect.Height;
        var (bestVal, secondVal, bestLoc) = MatchSingleScale(
            workAtlas, template, atlasMeta, atlasDownsample, priorCell, anchorInViewX, anchorInViewY, maxPriorRadiusCells);
        double margin = bestVal - secondVal;
        double effectiveMinScore = maxPriorRadiusCells.HasValue && priorCell.HasValue
            ? Math.Min(minScore, 0.58)
            : minScore;
        double effectiveMinMargin = bestVal >= 0.78 ? Math.Min(minPeakMargin, 0.025) : minPeakMargin;
        // Under nighttime lighting vs a daytime stitched atlas, NCC scores drop ~0.04-0.08 while
        // the true location still stands out with a very large peak margin (>= 0.18).
        bool strongDistinctPeak = bestVal >= 0.56 && margin >= 0.18;
        if (!strongDistinctPeak && (bestVal < effectiveMinScore || margin < effectiveMinMargin))
            throw Rejected("Registration rejected", bestVal, secondVal);

        double atlasX = (bestLoc.X + anchorInViewX * tplW) / atlasDownsample;
        double atlasY = (bestLoc.Y + anchorInViewY * tplH) / atlasDownsample;

        var coarsePoint = new GridPoint(
            atlasMeta.GridAtPixelZero.Col + atlasX / atlasMeta.PixelsPerCell,
            atlasMeta.GridAtPixelZero.Row + atlasY / atlasMeta.PixelsPerCell);

        if (perspectiveGrid is not null)
        {
            var refined = perspectiveGrid.Project(anchorUv);
            return new RegistrationResult(refined, bestVal, margin, 0.35, UsedPerspectiveGrid: true);
        }

        return new RegistrationResult(coarsePoint, bestVal, margin, 0.60, UsedPerspectiveGrid: false);
    }

    /// <summary>
    /// Extracts 16-cell green chunk grid lines from a same-viewpoint (noGrid, grid) pair and fits local perspective.
    /// </summary>
    public static bool TryFitGridDiff(
        Mat noGridBgr,
        Mat gridBgr,
        Func<Uv, GridPoint> coarseProjector,
        out PerspectiveGridFit? fit)
    {
        fit = null;
        if (!TryExtractGridDiffLines(noGridBgr, gridBgr, out var lines))
            return false;

        double midY = (lines.Y0Norm + lines.Y1Norm) * 0.5;
        double x0AtMid = lines.X0InterceptNorm + lines.X0SlopePerYNorm * midY;

        double col0 = Math.Round(coarseProjector(new Uv(x0AtMid, midY)).Col / ChunkCells) * ChunkCells;
        double row0 = Math.Round(coarseProjector(new Uv(0.5, lines.Y0Norm)).Row / ChunkCells) * ChunkCells;
        double row1 = Math.Round(coarseProjector(new Uv(0.5, lines.Y1Norm)).Row / ChunkCells) * ChunkCells;
        if (Math.Abs(row1 - row0 - ChunkCells) > 1e-6) return false;

        fit = new PerspectiveGridFit(
            col0, ChunkCells,
            lines.X0InterceptNorm, lines.X0SlopePerYNorm,
            lines.X1InterceptNorm, lines.X1SlopePerYNorm,
            row0, row1, lines.Y0Norm, lines.Y1Norm);
        return true;
    }

    private readonly record struct GridDiffLines(
        double X0InterceptNorm,
        double X0SlopePerYNorm,
        double X1InterceptNorm,
        double X1SlopePerYNorm,
        double Y0Norm,
        double Y1Norm);

    private static bool TryExtractGridDiffLines(Mat noGridBgr, Mat gridBgr, out GridDiffLines lines)
    {
        lines = default;
        if (noGridBgr is null || gridBgr is null || noGridBgr.Empty() || gridBgr.Empty() ||
            noGridBgr.Size() != gridBgr.Size())
            return false;

        int w = noGridBgr.Width;
        int h = noGridBgr.Height;
        using var absDiff = new Mat();
        Cv2.Absdiff(gridBgr, noGridBgr, absDiff);
        using var diffFloat = new Mat();
        absDiff.ConvertTo(diffFloat, MatType.CV_32FC3);
        Cv2.Split(diffFloat, out Mat[] channels);
        using var meanDiff = new Mat();
        try
        {
            Cv2.Add(channels[0], channels[1], meanDiff);
            Cv2.Add(meanDiff, channels[2], meanDiff);
            meanDiff.ConvertTo(meanDiff, MatType.CV_32FC1, 1.0 / 3.0, -7.0);
            Cv2.Threshold(meanDiff, meanDiff, 0, 0, ThresholdTypes.Tozero);
            Cv2.Min(meanDiff, 50.0, meanDiff);
        }
        finally
        {
            foreach (var ch in channels) ch.Dispose();
        }

        if (!FrameRoiMath.TryPixelRect(w, h, new UvRect(0.165, 0.119, 0.849, 0.731), out var yRoi)) return false;
        using var ySub = new Mat(meanDiff, yRoi);
        double[] yProfile = ReduceMean1D(ySub, horizontal: false);
        var yPeaks = FindPeaks(yProfile, 5, Math.Max(4, (int)Math.Round(h * 0.10)))
            .Where(p => p.Value > 2.5)
            .OrderBy(p => p.Index)
            .ToArray();
        if (yPeaks.Length < 2) return false;

        double[] rowLines = yPeaks.Select(p => RefineCentroid(yProfile, p.Index, Math.Max(2, (int)Math.Round(h * 0.009))) + yRoi.Y).ToArray();

        if (!FrameRoiMath.TryPixelRect(w, h, new UvRect(0.285, 0.125, 0.730, 0.674), out var xRoi)) return false;
        using var xField = new Mat(meanDiff, xRoi).Clone();
        int band = Math.Max(2, (int)Math.Round(h * 0.011));
        foreach (double ry in rowLines)
        {
            int r0 = Math.Clamp((int)Math.Round(ry - xRoi.Y - band), 0, xField.Rows);
            int r1 = Math.Clamp((int)Math.Round(ry - xRoi.Y + band), 0, xField.Rows);
            if (r1 > r0) xField[new Rect(0, r0, xField.Cols, r1 - r0)].SetTo(0);
        }

        double[] xProfile = ReduceMean1D(xField, horizontal: true);
        var xPeaks = FindPeaks(xProfile, 2, Math.Max(4, (int)Math.Round(w * 0.088)))
            .Where(p => p.Value > 1.0)
            .OrderBy(p => p.Index)
            .ToArray();
        if (xPeaks.Length < 2) return false;

        var fittedCols = new List<(double InterceptNorm, double SlopePerYNorm)>(2);
        int segH = Math.Max(4, (int)Math.Round(h * 0.052));
        int stepH = Math.Max(4, (int)Math.Round(h * 0.046));
        int rad = Math.Max(3, (int)Math.Round(w * 0.014));

        foreach (var xp in xPeaks)
        {
            var pts = new List<(double YNorm, double XNorm)>();
            for (int k = 0; k <= xField.Rows - segH; k += stepH)
            {
                using var seg = new Mat(xField, new Rect(0, k, xField.Cols, segH));
                double[] segProf = ReduceMean1D(seg, horizontal: true);
                int lo = Math.Max(0, xp.Index - rad);
                int hi = Math.Min(segProf.Length - 1, xp.Index + rad);
                double localMax = 0;
                for (int i = lo; i <= hi; i++) if (segProf[i] > localMax) localMax = segProf[i];
                if (localMax > 2.0)
                {
                    double xPos = RefineCentroid(segProf, xp.Index, rad) + xRoi.X;
                    double yPos = xRoi.Y + k + segH * 0.5;
                    pts.Add((yPos / h, xPos / w));
                }
            }
            if (pts.Count < 2) return false;
            fittedCols.Add(FitLine(pts));
        }

        lines = new GridDiffLines(
            fittedCols[0].InterceptNorm, fittedCols[0].SlopePerYNorm,
            fittedCols[1].InterceptNorm, fittedCols[1].SlopePerYNorm,
            rowLines[0] / h, rowLines[1] / h);
        return true;
    }

    public static bool HasSufficientTexture(Mat bgr) => HasSufficientTexture(bgr, out _, out _);

    private static bool HasSufficientTexture(Mat bgr, out double stdDev, out double textureEnergy)
    {
        using var gray = FrameRoiMath.ToGray(bgr);
        Cv2.MeanStdDev(gray, out _, out Scalar stddev);
        stdDev = stddev.Val0;

        using var gx = new Mat();
        using var gy = new Mat();
        Cv2.Sobel(gray, gx, MatType.CV_32F, 1, 0, 3);
        Cv2.Sobel(gray, gy, MatType.CV_32F, 0, 1, 3);
        using var mag = new Mat();
        Cv2.Magnitude(gx, gy, mag);
        textureEnergy = Cv2.Mean(mag).Val0;
        return stdDev >= DefaultMinTextureStdDev && double.IsFinite(textureEnergy) && textureEnergy >= DefaultMinGradientMean;
    }

    private static (double Best, double Second, Point Loc) MatchSingleScale(
        Mat workAtlas, Mat template, Atlas atlasMeta, double downsample, GridPoint? priorCell,
        double anchorInViewX = 0.5, double anchorInViewY = 0.5, double? maxPriorRadiusCells = null)
    {
        using var scores = new Mat();
        Cv2.MatchTemplate(workAtlas, template, scores, TemplateMatchModes.CCoeffNormed);

        if (priorCell is { } prior)
        {
            double cellsToWorkPx = atlasMeta.PixelsPerCell * downsample;
            double priorAtlasX = (prior.Col - atlasMeta.GridAtPixelZero.Col) * cellsToWorkPx;
            double priorAtlasY = (prior.Row - atlasMeta.GridAtPixelZero.Row) * cellsToWorkPx;
            int px = (int)Math.Round(priorAtlasX - anchorInViewX * template.Width);
            int py = (int)Math.Round(priorAtlasY - anchorInViewY * template.Height);

            if (maxPriorRadiusCells is { } maxRadCells && maxRadCells > 0 && double.IsFinite(maxRadCells))
            {
                // Bounded local drift-correction mode (e.g. LongDistance with a live Digital Twin):
                // Never jump to a distant symmetric pond 30-60 cells away. Search strictly within
                // maxRadCells of the dead-reckoned prior, using a gentle quadratic distance preference
                // to break symmetry between adjacent identical ponds inside the local window.
                int boundRad = Math.Max(8, (int)Math.Round(maxRadCells * cellsToWorkPx));
                var bounded = new Rect(px - boundRad, py - boundRad, boundRad * 2 + 1, boundRad * 2 + 1)
                              & new Rect(0, 0, scores.Cols, scores.Rows);
                if (bounded.Width > 4 && bounded.Height > 4)
                {
                    using var localScores = new Mat(scores, bounded);
                    double bestRank = double.NegativeInfinity;
                    double bestRaw = -1.0;
                    Point bestPt = default;
                    double sum = 0.0;
                    int count = 0;

                    for (int r = 0; r < bounded.Height; r++)
                    {
                        double dyCells = (bounded.Y + r - py) / Math.Max(1e-6, cellsToWorkPx);
                        for (int c = 0; c < bounded.Width; c++)
                        {
                            double raw = localScores.At<float>(r, c);
                            if (!double.IsFinite(raw)) continue;
                            sum += raw;
                            count++;

                            double dxCells = (bounded.X + c - px) / Math.Max(1e-6, cellsToWorkPx);
                            double distRatio = Math.Sqrt(dxCells * dxCells + dyCells * dyCells) / maxRadCells;
                            if (distRatio > 1.05) continue;

                            // At 2 cells: -0.0016 (negligible); at 12 cells: -0.059 (breaks symmetric-pond ties cleanly
                            // while still letting genuine 8-12 cell drift win whenever real NCC is stronger).
                            double rank = raw - 0.08 * distRatio * distRatio;
                            if (rank > bestRank)
                            {
                                bestRank = rank;
                                bestRaw = raw;
                                bestPt = new Point(bounded.X + c, bounded.Y + r);
                            }
                        }
                    }

                    double bgMean = count > 0 ? sum / count : 0.0;
                    double contrastOverBg = bestRaw - bgMean;
                    // Reject flat/mismatched local windows (e.g. real wall-stuck drift > maxRadCells) so
                    // callers fall back to Recovery full-atlas localization instead of locking onto noise.
                    if (double.IsFinite(bestRaw) && bestRaw >= 0.58 && contrastOverBg >= 0.10)
                        return (bestRaw, Math.Min(bestRaw - DefaultMinPeakMargin, bgMean), bestPt);

                    return (double.IsFinite(bestRaw) ? bestRaw : -1.0, double.IsFinite(bestRaw) ? bestRaw : -1.0, bestPt);
                }
            }

            // Unbounded mode (Start / Recovery): check a tight neighborhood around prior first so
            // symmetric/repetitive pond grids 12-70 cells away cannot hijack a strong match near prior.
            int nearRad = Math.Max(10, (int)Math.Round(10.0 * cellsToWorkPx));
            var near = new Rect(px - nearRad, py - nearRad, nearRad * 2, nearRad * 2) & new Rect(0, 0, scores.Cols, scores.Rows);
            if (near.Width > 4 && near.Height > 4)
            {
                using var nearScores = new Mat(scores, near);
                Cv2.MinMaxLoc(nearScores, out _, out double nv, out _, out Point npt);
                Cv2.MinMaxLoc(scores, out _, out double globalBest);
                if (double.IsFinite(nv) && nv >= DefaultMinScore && nv >= globalBest - 0.08)
                    return (nv, nv - DefaultMinPeakMargin, new Point(near.X + npt.X, near.Y + npt.Y));
            }

            int rad = Math.Max(16, Math.Min(template.Width, template.Height) / 2);
            var local = new Rect(px - rad, py - rad, rad * 2, rad * 2) & new Rect(0, 0, scores.Cols, scores.Rows);
            if (local.Width > 8 && local.Height > 8)
            {
                using var localScores = new Mat(scores, local);
                var (lv, l2, lpt) = TopTwoPeaks(localScores, Math.Max(4, Math.Min(template.Width, template.Height) / 6));
                double localMargin = lv >= 0.78 ? Math.Min(DefaultMinPeakMargin, 0.025) : DefaultMinPeakMargin;
                if (lv >= DefaultMinScore && lv - l2 >= localMargin)
                    return (lv, l2, new Point(local.X + lpt.X, local.Y + lpt.Y));
            }
        }

        return TopTwoPeaks(scores, Math.Max(6, Math.Min(template.Width, template.Height) / 5));
    }

    private static (double Best, double Second, Point Loc) TopTwoPeaks(Mat scores, int suppressRadius)
    {
        Cv2.MinMaxLoc(scores, out _, out double bestVal, out _, out Point bestLoc);
        using var suppressed = scores.Clone();
        var mask = new Rect(bestLoc.X - suppressRadius, bestLoc.Y - suppressRadius, suppressRadius * 2 + 1, suppressRadius * 2 + 1)
                   & new Rect(0, 0, suppressed.Cols, suppressed.Rows);
        if (mask.Width > 0 && mask.Height > 0)
            suppressed[mask].SetTo(-1.0);
        Cv2.MinMaxLoc(suppressed, out _, out double secondVal);
        return (double.IsFinite(bestVal) ? bestVal : -1, double.IsFinite(secondVal) ? secondVal : -1, bestLoc);
    }

    private static double[] ReduceMean1D(Mat mat, bool horizontal)
    {
        using var reduced = new Mat();
        Cv2.Reduce(mat, reduced, horizontal ? ReduceDimension.Row : ReduceDimension.Column, ReduceTypes.Avg, MatType.CV_32FC1.Value);
        int len = horizontal ? reduced.Cols : reduced.Rows;
        var arr = new double[len];
        for (int i = 0; i < len; i++)
            arr[i] = horizontal ? reduced.At<float>(0, i) : reduced.At<float>(i, 0);
        return arr;
    }

    private static List<(int Index, double Value)> FindPeaks(double[] profile, int count, int span)
    {
        var copy = (double[])profile.Clone();
        var peaks = new List<(int, double)>(count);
        for (int k = 0; k < count; k++)
        {
            int bestIdx = 0;
            double bestVal = double.NegativeInfinity;
            for (int i = 0; i < copy.Length; i++)
                if (copy[i] > bestVal) { bestVal = copy[i]; bestIdx = i; }
            if (bestVal <= 0) break;
            peaks.Add((bestIdx, bestVal));
            int lo = Math.Max(0, bestIdx - span);
            int hi = Math.Min(copy.Length - 1, bestIdx + span);
            for (int i = lo; i <= hi; i++) copy[i] = 0;
        }
        return peaks;
    }

    private static double RefineCentroid(double[] profile, int center, int radius)
    {
        int lo = Math.Max(0, center - radius);
        int hi = Math.Min(profile.Length - 1, center + radius);
        var slice = new double[hi - lo + 1];
        Array.Copy(profile, lo, slice, 0, slice.Length);
        var sorted = (double[])slice.Clone();
        Array.Sort(sorted);
        double median = sorted[sorted.Length / 2];

        double wSum = 0, pSum = 0;
        for (int i = 0; i < slice.Length; i++)
        {
            double w = Math.Max(0, slice[i] - median);
            double w2 = w * w;
            wSum += w2;
            pSum += (lo + i) * w2;
        }
        return wSum > 1e-12 ? pSum / wSum + 0.5 : center + 0.5;
    }

    private static (double Intercept, double Slope) FitLine(List<(double Y, double X)> pts)
    {
        double meanY = pts.Average(p => p.Y);
        double meanX = pts.Average(p => p.X);
        double num = 0, den = 0;
        foreach (var (y, x) in pts)
        {
            num += (y - meanY) * (x - meanX);
            den += (y - meanY) * (y - meanY);
        }
        double slope = Math.Abs(den) > 1e-12 ? num / den : 0;
        double intercept = meanX - slope * meanY;
        return (intercept, slope);
    }
}
