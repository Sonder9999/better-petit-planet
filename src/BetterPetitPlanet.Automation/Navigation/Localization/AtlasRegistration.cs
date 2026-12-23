using System.Diagnostics;
using BetterPetitPlanet.Automation.Navigation.Contracts;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Navigation.Localization;

/// <summary>
/// Single calibrated max-zoom projection for a specific (MapKey, Viewport, ProjectionId).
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

public sealed partial class AtlasRegistration
{
    public static readonly UvRect RegistrationViewROI = new(0.200, 0.120, 0.800, 0.675);
    public const double DefaultMinScore = 0.65;
    public const double DefaultMinPeakMargin = 0.04;
    public const double DefaultMinTextureStdDev = 8.0;
    public const double DefaultMinGradientMean = 3.0;
    public const int ChunkCells = 16;
    private const double CellHeightFractionAtMaxZoom = 0.0225;
    private const double PerspectiveAspectYOverX = 0.895;

    /// <summary>
    /// Resolution-independent max-zoom projection derived from viewport aspect ratio and atlas scale.
    /// </summary>
    public static MaxZoomProjection BuildAspectNormalizedDefaultProjection(MapKey mapKey, NormalizedViewport vp, Atlas atlasMeta)
    {
        if (!vp.IsValid || !double.IsFinite(atlasMeta.PixelsPerCell) || atlasMeta.PixelsPerCell <= 0)
            throw new LocalizationException(LocalizationFailure.ProjectionMissing, "Invalid viewport or atlas scale.");

        double aspect = vp.Width / (double)vp.Height;
        double atlasPxPerScreenWidth = (aspect / CellHeightFractionAtMaxZoom) * atlasMeta.PixelsPerCell;
        double atlasPxPerScreenHeight = (1.0 / (CellHeightFractionAtMaxZoom * PerspectiveAspectYOverX)) * atlasMeta.PixelsPerCell;
        return new MaxZoomProjection(
            mapKey,
            vp.Width,
            vp.Height,
            "aspect-default",
            atlasPxPerScreenWidth,
            atlasPxPerScreenHeight,
            ScaleYRatio: 1.01);
    }

    public RegistrationResult Register(
        Mat maxZoomFrameBGR,
        Mat atlasBGR,
        Atlas atlasMeta,
        MaxZoomProjection projection,
        Uv anchorUv,
        UvRect? nameplateBox = null,
        PerspectiveGridFit? perspectiveGrid = null,
        GridPoint? priorCell = null,
        double minScore = DefaultMinScore,
        double minPeakMargin = DefaultMinPeakMargin,
        double? maxPriorRadiusCells = null,
        MapSearchBounds? searchBounds = null)
    {
        if (maxZoomFrameBGR is null || maxZoomFrameBGR.Empty() || atlasBGR is null || atlasBGR.Empty())
            throw new LocalizationException(LocalizationFailure.ProjectionMissing, "Frame or atlas is empty.");
        if (!projection.MatchesViewport(maxZoomFrameBGR.Width, maxZoomFrameBGR.Height))
            throw new LocalizationException(LocalizationFailure.ProjectionMissing, "Projection does not match current viewport.");
        if (!double.IsFinite(atlasMeta.PixelsPerCell) || atlasMeta.PixelsPerCell <= 0)
            throw new LocalizationException(LocalizationFailure.ProjectionMissing, "Invalid atlas PixelsPerCell.");
        if (!NavMath.TryPixelRect(maxZoomFrameBGR.Width, maxZoomFrameBGR.Height, RegistrationViewROI, out var viewRect))
            throw new LocalizationException(LocalizationFailure.ProjectionMissing, "Invalid registration ROI.");

        using var viewCrop = PrepareMaskedView(maxZoomFrameBGR, viewRect, nameplateBox, out int validPixels);

        bool textured = HasSufficientTexture(viewCrop, out double stdDev, out double textureEnergy);
        LocalizationException Rejected(string reason, double score, double secondPeak) =>
            new(LocalizationFailure.WeakTexture, FormattableString.Invariant(
                $"{reason}: score={score:R}, secondPeak={secondPeak:R}, margin={score - secondPeak:R}, validPixels={validPixels}, textureEnergy={textureEnergy:R}, usedGridFit={perspectiveGrid is not null}, stdDev={stdDev:R}, minScore={minScore:R}, minPeakMargin={minPeakMargin:R}, projection={projection.ProjectionId}, quadrant={searchBounds?.QuadrantLabel ?? "None"}"));

        if (!textured)
            throw Rejected("Insufficient texture before matching", double.NaN, double.NaN);

        using var workAtlas = new Mat();
        using var template = new Mat();
        if (!TryBuildWorkMats(atlasBGR, viewCrop, viewRect, maxZoomFrameBGR, projection, workAtlas, template))
            throw new LocalizationException(LocalizationFailure.ProjectionMissing, "Calibrated template exceeds atlas dimensions.");
        int tplW = template.Width, tplH = template.Height;

        double anchorInViewX = (anchorUv.X * maxZoomFrameBGR.Width - viewRect.X) / viewRect.Width;
        double anchorInViewY = (anchorUv.Y * maxZoomFrameBGR.Height - viewRect.Y) / viewRect.Height;
        double atlasWCells = atlasBGR.Width / atlasMeta.PixelsPerCell;
        double atlasHCells = atlasBGR.Height / atlasMeta.PixelsPerCell;
        bool quadrantConstrained = searchBounds is { IsValid: true } sb && sb.IsConstrained(atlasWCells, atlasHCells);

        using var rgbScores = ComputeMaskedScores(
            workAtlas, template, atlasMeta, AtlasDownsample, anchorInViewX, anchorInViewY, searchBounds, out var allowedRect);

        var (bestVal, secondVal, bestLoc) = EvaluateScoreMap(
            rgbScores, allowedRect, template.Width, template.Height, atlasMeta, AtlasDownsample,
            priorCell, anchorInViewX, anchorInViewY, maxPriorRadiusCells, boundedMinRaw: 0.58);
        double margin = bestVal - secondVal;
        double effectiveMinScore = maxPriorRadiusCells.HasValue && priorCell.HasValue
            ? Math.Min(minScore, 0.58)
            : minScore;
        double effectiveMinMargin = bestVal >= 0.85
            ? Math.Min(minPeakMargin, 0.015)
            : (bestVal >= 0.78 ? Math.Min(minPeakMargin, 0.025) : minPeakMargin);
        bool resolvedByOdometry = false;
        if (!priorCell.HasValue && searchBounds is { IsValid: true, CoarseCenter: { } coarse }
            && bestVal >= Math.Max(0.72, effectiveMinScore) && margin < effectiveMinMargin)
        {
            // Use distance only for strong, ambiguous matches. Keep the raw correlation and report the actual ranked gap.
            double scale = atlasMeta.PixelsPerCell * AtlasDownsample;
            double cx = (coarse.Col - atlasMeta.GridAtPixelZero.Col) * scale - anchorInViewX * tplW;
            double cy = (coarse.Row - atlasMeta.GridAtPixelZero.Row) * scale - anchorInViewY * tplH;
            double norm = Math.Max(allowedRect.Width, allowedRect.Height);
            using var ranked = new Mat(rgbScores.Size(), MatType.CV_32FC1, Scalar.All(-1));
            for (int y = allowedRect.Top; y < allowedRect.Bottom; y++)
            for (int x = allowedRect.Left; x < allowedRect.Right; x++)
            {
                float raw = rgbScores.At<float>(y, x);
                if (!float.IsFinite(raw)) continue;
                double dx = x - cx, dy = y - cy;
                ranked.Set(y, x, (float)(raw - 0.04 * Math.Min(1, (dx * dx + dy * dy) / (norm * norm))));
            }

            var tie = TopTwoPeaks(ranked, Math.Max(6, Math.Min(tplW, tplH) / 5));
            double rawWinner = rgbScores.At<float>(tie.Loc.Y, tie.Loc.X);
            if (rawWinner >= effectiveMinScore && tie.Best - tie.Second >= margin + 0.001)
            {
                bestLoc = tie.Loc;
                bestVal = rawWinner;
                margin = tie.Best - tie.Second;
                resolvedByOdometry = true;
            }
        }

        bool strongDistinctPeak = (bestVal >= 0.56 && margin >= 0.18)
            || (quadrantConstrained && bestVal >= 0.54 && margin >= 0.10);

        bool accepted = resolvedByOdometry || strongDistinctPeak || (bestVal >= effectiveMinScore && margin >= effectiveMinMargin);
        double finalScore = bestVal;
        double finalMargin = margin;
        Point finalLoc = bestLoc;

        if (!accepted)
        {
            // Augment with illumination-invariant gradient magnitude correlation for day/night shifts and symmetric layouts.
            using var atlasGrad = ComputeGradientFeature(workAtlas);
            using var tplGrad = ComputeGradientFeature(template);
            using var gradScores = new Mat();
            Cv2.MatchTemplate(atlasGrad, tplGrad, gradScores, TemplateMatchModes.CCoeffNormed);
            using var fusedScores = new Mat();
            Cv2.AddWeighted(rgbScores, 0.55, gradScores, 0.45, 0.0, fusedScores);
            MaskOutsideRect(fusedScores, allowedRect);

            double fusedBoundedMin = (quadrantConstrained || priorCell.HasValue) ? 0.46 : 0.55;
            var (fBest, fSecond, fLoc) = EvaluateScoreMap(
                fusedScores, allowedRect, template.Width, template.Height, atlasMeta, AtlasDownsample,
                priorCell, anchorInViewX, anchorInViewY, maxPriorRadiusCells, boundedMinRaw: fusedBoundedMin);
            double fMargin = fBest - fSecond;
            double rgbAtFused = IsInsideMat(rgbScores, fLoc) ? rgbScores.At<float>(fLoc.Y, fLoc.X) : -1.0;

            bool fusedOk = (quadrantConstrained || (priorCell.HasValue && maxPriorRadiusCells.HasValue))
                ? ((fBest >= 0.60 && fMargin >= 0.04 && rgbAtFused >= 0.50) ||
                   (fBest >= 0.48 && fMargin >= 0.06 && rgbAtFused >= 0.30) ||
                   (fBest >= 0.44 && fMargin >= 0.14 && rgbAtFused >= 0.28))
                : ((fBest >= 0.66 && fMargin >= 0.05 && rgbAtFused >= 0.54) ||
                   (fBest >= 0.58 && fMargin >= 0.08 && rgbAtFused >= 0.40));

            if (fusedOk)
            {
                accepted = true;
                finalScore = Math.Max(fBest, rgbAtFused);
                finalMargin = fMargin;
                finalLoc = fLoc;
            }
            else
            {
                Trace.TraceWarning(
                    "LocalizationFusedFallbackRejected RgbBest={0:F3} RgbSecond={1:F3} FusedBest={2:F3} FusedSecond={3:F3} FusedMargin={4:F3} RgbAtFused={5:F3} Quadrant={6}",
                    bestVal, secondVal, fBest, fSecond, fMargin, rgbAtFused, searchBounds?.QuadrantLabel ?? "None");
            }
        }

        if (!accepted)
            throw Rejected("Registration rejected", bestVal, secondVal);

        double atlasX = (finalLoc.X + anchorInViewX * tplW) / AtlasDownsample;
        double atlasY = (finalLoc.Y + anchorInViewY * tplH) / AtlasDownsample;

        var coarsePoint = new GridPoint(
            atlasMeta.GridAtPixelZero.Col + atlasX / atlasMeta.PixelsPerCell,
            atlasMeta.GridAtPixelZero.Row + atlasY / atlasMeta.PixelsPerCell);

        if (perspectiveGrid is not null)
        {
            var refined = perspectiveGrid.Project(anchorUv);
            return new RegistrationResult(refined, finalScore, finalMargin, 0.35, UsedPerspectiveGrid: true);
        }

        return new RegistrationResult(coarsePoint, finalScore, finalMargin, 0.60, UsedPerspectiveGrid: false);
    }

    public static bool HasSufficientTexture(Mat bgr) => HasSufficientTexture(bgr, out _, out _);

    private static bool HasSufficientTexture(Mat bgr, out double stdDev, out double textureEnergy)
    {
        using var gray = NavMath.ToGray(bgr);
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

    private static Mat ComputeGradientFeature(Mat bgr)
    {
        using var gray = NavMath.ToGray(bgr);
        using var blurred = new Mat();
        Cv2.GaussianBlur(gray, blurred, new Size(3, 3), 0);
        using var gx = new Mat();
        using var gy = new Mat();
        Cv2.Sobel(blurred, gx, MatType.CV_32FC1, 1, 0, 3);
        Cv2.Sobel(blurred, gy, MatType.CV_32FC1, 0, 1, 3);
        using var mag = new Mat();
        Cv2.Magnitude(gx, gy, mag);
        var smoothed = new Mat();
        Cv2.GaussianBlur(mag, smoothed, new Size(3, 3), 0);
        return smoothed;
    }

    private static Mat ComputeMaskedScores(
        Mat workAtlas, Mat template, Atlas atlasMeta, double downsample,
        double anchorInViewX, double anchorInViewY, MapSearchBounds? searchBounds, out Rect allowedRect)
    {
        var scores = new Mat();
        Cv2.MatchTemplate(workAtlas, template, scores, TemplateMatchModes.CCoeffNormed);
        allowedRect = new Rect(0, 0, scores.Cols, scores.Rows);

        if (searchBounds is { IsValid: true } bounds)
        {
            double cellsToWorkPx = atlasMeta.PixelsPerCell * downsample;
            int minX = (int)Math.Floor((bounds.MinCol - atlasMeta.GridAtPixelZero.Col) * cellsToWorkPx - anchorInViewX * template.Width);
            int maxX = (int)Math.Ceiling((bounds.MaxCol - atlasMeta.GridAtPixelZero.Col) * cellsToWorkPx - anchorInViewX * template.Width);
            int minY = (int)Math.Floor((bounds.MinRow - atlasMeta.GridAtPixelZero.Row) * cellsToWorkPx - anchorInViewY * template.Height);
            int maxY = (int)Math.Ceiling((bounds.MaxRow - atlasMeta.GridAtPixelZero.Row) * cellsToWorkPx - anchorInViewY * template.Height);

            var clipped = new Rect(minX, minY, Math.Max(1, maxX - minX + 1), Math.Max(1, maxY - minY + 1))
                          & new Rect(0, 0, scores.Cols, scores.Rows);
            if (clipped.Width > 0 && clipped.Height > 0)
            {
                allowedRect = clipped;
                MaskOutsideRect(scores, allowedRect);
            }
            else
            {
                scores.SetTo(-1.0);
                allowedRect = new Rect(0, 0, 0, 0);
            }
        }
        return scores;
    }

    private static void MaskOutsideRect(Mat scores, Rect allowedRect)
    {
        if (allowedRect.Width <= 0 || allowedRect.Height <= 0)
        {
            scores.SetTo(-1.0);
            return;
        }
        if (allowedRect.X == 0 && allowedRect.Y == 0 && allowedRect.Width == scores.Cols && allowedRect.Height == scores.Rows)
            return;

        if (allowedRect.Y > 0)
            scores[new Rect(0, 0, scores.Cols, allowedRect.Y)].SetTo(-1.0);
        int bottomY = allowedRect.Y + allowedRect.Height;
        if (bottomY < scores.Rows)
            scores[new Rect(0, bottomY, scores.Cols, scores.Rows - bottomY)].SetTo(-1.0);
        if (allowedRect.X > 0)
            scores[new Rect(0, allowedRect.Y, allowedRect.X, allowedRect.Height)].SetTo(-1.0);
        int rightX = allowedRect.X + allowedRect.Width;
        if (rightX < scores.Cols)
            scores[new Rect(rightX, allowedRect.Y, scores.Cols - rightX, allowedRect.Height)].SetTo(-1.0);
    }

    private static bool IsInsideMat(Mat mat, Point pt) =>
        pt.X >= 0 && pt.Y >= 0 && pt.X < mat.Cols && pt.Y < mat.Rows;

    private static (double Best, double Second, Point Loc) EvaluateScoreMap(
        Mat scores, Rect allowedRect, int templateW, int templateH, Atlas atlasMeta, double downsample,
        GridPoint? priorCell, double anchorInViewX, double anchorInViewY, double? maxPriorRadiusCells, double boundedMinRaw)
    {
        if (allowedRect.Width <= 0 || allowedRect.Height <= 0)
            return (-1.0, -1.0, default);

        if (priorCell is { } prior)
        {
            double cellsToWorkPx = atlasMeta.PixelsPerCell * downsample;
            double priorAtlasX = (prior.Col - atlasMeta.GridAtPixelZero.Col) * cellsToWorkPx;
            double priorAtlasY = (prior.Row - atlasMeta.GridAtPixelZero.Row) * cellsToWorkPx;
            int px = (int)Math.Round(priorAtlasX - anchorInViewX * templateW);
            int py = (int)Math.Round(priorAtlasY - anchorInViewY * templateH);

            if (maxPriorRadiusCells is { } maxRadCells && maxRadCells > 0 && double.IsFinite(maxRadCells))
            {
                int boundRad = Math.Max(8, (int)Math.Round(maxRadCells * cellsToWorkPx));
                var bounded = new Rect(px - boundRad, py - boundRad, boundRad * 2 + 1, boundRad * 2 + 1) & allowedRect;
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
                            if (!double.IsFinite(raw) || raw <= -0.99) continue;
                            sum += raw;
                            count++;

                            double dxCells = (bounded.X + c - px) / Math.Max(1e-6, cellsToWorkPx);
                            double distRatio = Math.Sqrt(dxCells * dxCells + dyCells * dyCells) / maxRadCells;
                            if (distRatio > 1.05) continue;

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
                    if (double.IsFinite(bestRaw) && bestRaw >= boundedMinRaw && contrastOverBg >= 0.10)
                        return (bestRaw, Math.Min(bestRaw - DefaultMinPeakMargin, bgMean), bestPt);

                    return (double.IsFinite(bestRaw) ? bestRaw : -1.0, double.IsFinite(bestRaw) ? bestRaw : -1.0, bestPt);
                }
                return (-1.0, -1.0, default);
            }

            int nearRad = Math.Max(10, (int)Math.Round(10.0 * cellsToWorkPx));
            var near = new Rect(px - nearRad, py - nearRad, nearRad * 2, nearRad * 2) & allowedRect;
            if (near.Width > 4 && near.Height > 4)
            {
                using var nearScores = new Mat(scores, near);
                Cv2.MinMaxLoc(nearScores, out _, out double nv, out _, out Point npt);
                Cv2.MinMaxLoc(scores, out _, out double globalBest);
                if (double.IsFinite(nv) && nv >= DefaultMinScore && nv >= globalBest - 0.08)
                    return (nv, nv - DefaultMinPeakMargin, new Point(near.X + npt.X, near.Y + npt.Y));
            }

            int rad = Math.Max(16, Math.Min(templateW, templateH) / 2);
            var local = new Rect(px - rad, py - rad, rad * 2, rad * 2) & allowedRect;
            if (local.Width > 8 && local.Height > 8)
            {
                using var localScores = new Mat(scores, local);
                var (lv, l2, lpt) = TopTwoPeaks(localScores, Math.Max(4, Math.Min(templateW, templateH) / 6));
                double localMargin = lv >= 0.85 ? Math.Min(DefaultMinPeakMargin, 0.015) : (lv >= 0.78 ? Math.Min(DefaultMinPeakMargin, 0.025) : DefaultMinPeakMargin);
                if (lv >= DefaultMinScore && lv - l2 >= localMargin)
                    return (lv, l2, new Point(local.X + lpt.X, local.Y + lpt.Y));
            }
        }

        return TopTwoPeaks(scores, Math.Max(6, Math.Min(templateW, templateH) / 5));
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

    private const double AtlasDownsample = 0.25;

    private static Mat PrepareMaskedView(Mat maxZoomFrameBGR, Rect viewRect, UvRect? nameplateBox, out int validPixels)
    {
        using var view = new Mat(maxZoomFrameBGR, viewRect);
        var viewCrop = view.Clone();
        validPixels = viewRect.Width * viewRect.Height;
        if (nameplateBox is { } plate && NavMath.TryPixelRect(maxZoomFrameBGR.Width, maxZoomFrameBGR.Height, plate, out var platePx))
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
        return viewCrop;
    }

    private static bool TryBuildWorkMats(Mat atlasBGR, Mat viewCrop, Rect viewRect, Mat maxZoomFrameBGR,
        MaxZoomProjection projection, Mat workAtlas, Mat template)
    {
        int workAtlasW = Math.Max(8, (int)Math.Round(atlasBGR.Width * AtlasDownsample));
        int workAtlasH = Math.Max(8, (int)Math.Round(atlasBGR.Height * AtlasDownsample));
        double viewNormW = viewRect.Width / (double)maxZoomFrameBGR.Width;
        double viewNormH = viewRect.Height / (double)maxZoomFrameBGR.Height;
        int tplW = Math.Max(8, (int)Math.Round(viewNormW * projection.AtlasPixelsPerScreenWidth * AtlasDownsample));
        int tplH = Math.Max(8, (int)Math.Round(viewNormH * projection.AtlasPixelsPerScreenHeight * projection.ScaleYRatio * AtlasDownsample));

        if (tplW >= workAtlasW || tplH >= workAtlasH)
            return false;

        Cv2.Resize(atlasBGR, workAtlas, new Size(workAtlasW, workAtlasH), 0, 0, InterpolationFlags.Area);
        Cv2.Resize(viewCrop, template, new Size(tplW, tplH), 0, 0, InterpolationFlags.Area);
        return true;
    }
}
