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
/// Physical spatial constraint derived from M-map pan odometry and nameplate UV.
/// Masks contradictory quadrants out of template matching and global recovery.
/// </summary>
public readonly record struct MapSearchBounds(
    double MinCol,
    double MaxCol,
    double MinRow,
    double MaxRow,
    GridPoint? CoarseCenter = null,
    string? QuadrantLabel = null)
{
    public bool IsValid =>
        double.IsFinite(MinCol) && double.IsFinite(MaxCol) &&
        double.IsFinite(MinRow) && double.IsFinite(MaxRow) &&
        MaxCol > MinCol && MaxRow > MinRow;

    public bool IsConstrained(double widthCells, double heightCells) =>
        IsValid && (MinCol > 0.5 || MaxCol < widthCells - 0.5 || MinRow > 0.5 || MaxRow < heightCells - 0.5);

    public bool Contains(double col, double row) =>
        col >= MinCol && col <= MaxCol && row >= MinRow && row <= MaxRow;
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
    private const double AtlasDownsample = 0.25;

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
        out MaxZoomProjection? projection,
        MaxZoomProjection? referenceProjection = null)
    {
        projection = null;
        if (!double.IsFinite(atlasMeta.PixelsPerCell) || atlasMeta.PixelsPerCell <= 0)
            return false;

        double? expectedDeltaX = null;
        double? expectedDeltaY = null;
        if (referenceProjection is not null && referenceProjection.MatchesViewport(noGridBgr.Width, noGridBgr.Height))
        {
            expectedDeltaX = (ChunkCells * atlasMeta.PixelsPerCell) / referenceProjection.AtlasPixelsPerScreenWidth;
            expectedDeltaY = (ChunkCells * atlasMeta.PixelsPerCell) / (referenceProjection.AtlasPixelsPerScreenHeight * referenceProjection.ScaleYRatio);
        }

        if (!TryExtractGridDiffLines(noGridBgr, gridBgr, out var lines, expectedDeltaX, expectedDeltaY))
            return false;

        double midY = (lines.Y0Norm + lines.Y1Norm) * 0.5;
        double x0AtMid = lines.X0InterceptNorm + lines.X0SlopePerYNorm * midY;
        double x1AtMid = lines.X1InterceptNorm + lines.X1SlopePerYNorm * midY;
        double deltaX = x1AtMid - x0AtMid;
        double deltaY = lines.Y1Norm - lines.Y0Norm;
        if (!double.IsFinite(deltaX) || !double.IsFinite(deltaY) || deltaX <= 0.04 || deltaY <= 0.04)
            return false;

        // Guard against bogus non-grid peaks or 2x-aliased chunk lines poisoning the projection scale.
        if (expectedDeltaX is { } expX && expectedDeltaY is { } expY)
        {
            double rx = deltaX / expX;
            double ry = deltaY / expY;
            if (rx is < 0.72 or > 1.28 || ry is < 0.72 or > 1.28)
            {
                Serilog.Log.Information(
                    "Localization:GridDiffScaleRejected delta=({DX:F4},{DY:F4}) expected=({EX:F4},{EY:F4}) ratio=({RX:F2},{RY:F2})",
                    deltaX, deltaY, expX, expY, rx, ry);
                return false;
            }
        }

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
    /// Registers a max-zoom map frame against the stitched atlas using a SINGLE calibrated projection scale,
    /// respecting optional physical quadrant constraints and augmenting RGB correlation with gradient/edge features
    /// when lighting shifts or local renovations degrade pure RGB correlation.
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
        double? maxPriorRadiusCells = null,
        MapSearchBounds? searchBounds = null)
    {
        if (maxZoomFrameBgr is null || maxZoomFrameBgr.Empty() || atlasBgr is null || atlasBgr.Empty())
            throw new LocalizationException(LocalizationFailure.ProjectionMissing, "Frame or atlas is empty.");
        if (!projection.MatchesViewport(maxZoomFrameBgr.Width, maxZoomFrameBgr.Height))
            throw new LocalizationException(LocalizationFailure.ProjectionMissing, "Projection does not match current viewport.");
        if (!double.IsFinite(atlasMeta.PixelsPerCell) || atlasMeta.PixelsPerCell <= 0)
            throw new LocalizationException(LocalizationFailure.ProjectionMissing, "Invalid atlas PixelsPerCell.");
        if (!FrameRoiMath.TryPixelRect(maxZoomFrameBgr.Width, maxZoomFrameBgr.Height, RegistrationViewRoi, out var viewRect))
            throw new LocalizationException(LocalizationFailure.ProjectionMissing, "Invalid registration ROI.");

        using var viewCrop = PrepareMaskedView(maxZoomFrameBgr, viewRect, nameplateBox, out int validPixels);

        bool textured = HasSufficientTexture(viewCrop, out double stdDev, out double textureEnergy);
        LocalizationException Rejected(string reason, double score, double secondPeak) =>
            new(LocalizationFailure.WeakTexture, FormattableString.Invariant(
                $"{reason}: score={score:R}, secondPeak={secondPeak:R}, margin={score - secondPeak:R}, validPixels={validPixels}, textureEnergy={textureEnergy:R}, usedGridFit={perspectiveGrid is not null}, stdDev={stdDev:R}, minScore={minScore:R}, minPeakMargin={minPeakMargin:R}, projection={projection.ProjectionId}, quadrant={searchBounds?.QuadrantLabel ?? "None"}"));

        if (!textured)
            throw Rejected("Insufficient texture before matching", double.NaN, double.NaN);

        if (!TryBuildWorkMats(atlasBgr, viewCrop, viewRect, maxZoomFrameBgr.Width, maxZoomFrameBgr.Height, projection,
                out var workAtlas, out var template))
            throw new LocalizationException(LocalizationFailure.ProjectionMissing, "Calibrated template exceeds atlas dimensions.");

        using (workAtlas)
        using (template)
        {
            double anchorInViewX = (anchorUv.X * maxZoomFrameBgr.Width - viewRect.X) / viewRect.Width;
            double anchorInViewY = (anchorUv.Y * maxZoomFrameBgr.Height - viewRect.Y) / viewRect.Height;
            double atlasWCells = atlasBgr.Width / atlasMeta.PixelsPerCell;
            double atlasHCells = atlasBgr.Height / atlasMeta.PixelsPerCell;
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
            double effectiveMinMargin = bestVal >= 0.78 ? Math.Min(minPeakMargin, 0.025) : minPeakMargin;

            // Under nighttime lighting vs a daytime stitched atlas, NCC scores drop ~0.04-0.12 while
            // the true location still stands out cleanly (especially when opposite quadrants are masked out).
            bool strongDistinctPeak = (bestVal >= 0.56 && margin >= 0.18)
                || (quadrantConstrained && bestVal >= 0.54 && margin >= 0.10);

            bool accepted = strongDistinctPeak || (bestVal >= effectiveMinScore && margin >= effectiveMinMargin);
            double finalScore = bestVal;
            double finalMargin = margin;
            Point finalLoc = bestLoc;

            if (!accepted)
            {
                // Augment with illumination-invariant gradient magnitude correlation to resist day/night shifts and partial remodels.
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
                    double fCol = atlasMeta.GridAtPixelZero.Col + ((fLoc.X + anchorInViewX * template.Width) / AtlasDownsample) / atlasMeta.PixelsPerCell;
                    double fRow = atlasMeta.GridAtPixelZero.Row + ((fLoc.Y + anchorInViewY * template.Height) / AtlasDownsample) / atlasMeta.PixelsPerCell;
                    Serilog.Log.Information(
                        "Localization:FusedFallbackRejected rgbBest={Rgb:F3} rgbSecond={Rgb2:F3} fusedBest={FB:F3} fusedSecond={FS:F3} fusedMargin={FM:F3} rgbAtFused={RAtF:F3} cand=({C:F1},{R:F1}) quad={Q}",
                        bestVal, secondVal, fBest, fSecond, fMargin, rgbAtFused, fCol, fRow, searchBounds?.QuadrantLabel ?? "None");
                }
            }

            if (!accepted)
                throw Rejected("Registration rejected", bestVal, secondVal);

            double atlasX = (finalLoc.X + anchorInViewX * template.Width) / AtlasDownsample;
            double atlasY = (finalLoc.Y + anchorInViewY * template.Height) / AtlasDownsample;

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
    }

    /// <summary>
    /// Resolves player coordinates using the 16x16 green region-load chunk lines combined with a digital-twin prior
    /// or pan-odometry quadrant constraint. Locks exact sub-chunk offset (col % 16, row % 16) from the green lines
    /// and selects among the sparse 16-cell-spaced candidate chunks without requiring pure RGB score >= 0.65.
    /// </summary>
    public bool TryResolveFromGridDiff(
        Mat noGridBgr,
        Mat gridBgr,
        Mat atlasBgr,
        Atlas atlasMeta,
        MaxZoomProjection projection,
        Uv anchorUv,
        UvRect? nameplateBox,
        GridPoint? priorCell,
        double? maxPriorRadiusCells,
        MapSearchBounds? searchBounds,
        out RegistrationResult? result,
        GridSpec? gridSpec = null,
        Func<int, int, bool>? isPlausibleCell = null)
    {
        result = null;
        if (noGridBgr is null || gridBgr is null || atlasBgr is null ||
            noGridBgr.Empty() || gridBgr.Empty() || atlasBgr.Empty() ||
            !projection.MatchesViewport(noGridBgr.Width, noGridBgr.Height) ||
            !double.IsFinite(atlasMeta.PixelsPerCell) || atlasMeta.PixelsPerCell <= 0)
            return false;

        double expDx = (ChunkCells * atlasMeta.PixelsPerCell) / projection.AtlasPixelsPerScreenWidth;
        double expDy = (ChunkCells * atlasMeta.PixelsPerCell) / (projection.AtlasPixelsPerScreenHeight * projection.ScaleYRatio);
        if (!TryExtractGridDiffLines(noGridBgr, gridBgr, out var lines, expDx, expDy))
            return false;

        double midY = (lines.Y0Norm + lines.Y1Norm) * 0.5;
        double dX = (lines.X1InterceptNorm + lines.X1SlopePerYNorm * midY) - (lines.X0InterceptNorm + lines.X0SlopePerYNorm * midY);
        double dY = lines.Y1Norm - lines.Y0Norm;
        if (dX / expDx is < 0.72 or > 1.28 || dY / expDy is < 0.72 or > 1.28)
        {
            Serilog.Log.Information(
                "Localization:GridDiffResolveScaleRejected delta=({DX:F4},{DY:F4}) expected=({EX:F4},{EY:F4})",
                dX, dY, expDx, expDy);
            return false;
        }

        var relativeFit = new PerspectiveGridFit(
            0, ChunkCells,
            lines.X0InterceptNorm, lines.X0SlopePerYNorm,
            lines.X1InterceptNorm, lines.X1SlopePerYNorm,
            0, ChunkCells, lines.Y0Norm, lines.Y1Norm);

        GridPoint rel;
        try { rel = relativeFit.Project(anchorUv); }
        catch (LocalizationException) { return false; }

        if (!double.IsFinite(rel.Col) || !double.IsFinite(rel.Row))
            return false;

        if (!FrameRoiMath.TryPixelRect(noGridBgr.Width, noGridBgr.Height, RegistrationViewRoi, out var viewRect))
            return false;

        using var viewCrop = PrepareMaskedView(noGridBgr, viewRect, nameplateBox, out _);
        if (!TryBuildWorkMats(atlasBgr, viewCrop, viewRect, noGridBgr.Width, noGridBgr.Height, projection,
                out var workAtlas, out var template))
            return false;

        using (workAtlas)
        using (template)
        {
            double anchorInViewX = (anchorUv.X * noGridBgr.Width - viewRect.X) / viewRect.Width;
            double anchorInViewY = (anchorUv.Y * noGridBgr.Height - viewRect.Y) / viewRect.Height;

            using var rgbScores = ComputeMaskedScores(
                workAtlas, template, atlasMeta, AtlasDownsample, anchorInViewX, anchorInViewY, searchBounds, out var allowedRect);
            using var atlasGrad = ComputeGradientFeature(workAtlas);
            using var tplGrad = ComputeGradientFeature(template);
            using var gradScores = new Mat();
            Cv2.MatchTemplate(atlasGrad, tplGrad, gradScores, TemplateMatchModes.CCoeffNormed);
            MaskOutsideRect(gradScores, allowedRect);

            double worldW = gridSpec?.Width ?? (atlasBgr.Width / atlasMeta.PixelsPerCell);
            double worldH = gridSpec?.Height ?? (atlasBgr.Height / atlasMeta.PixelsPerCell);

            double minCol = 0.0, maxCol = worldW - 1.0, minRow = 0.0, maxRow = worldH - 1.0;
            if (searchBounds is { IsValid: true } sb)
            {
                minCol = Math.Max(minCol, sb.MinCol);
                maxCol = Math.Min(maxCol, sb.MaxCol);
                minRow = Math.Max(minRow, sb.MinRow);
                maxRow = Math.Min(maxRow, sb.MaxRow);
            }
            if (priorCell is { } pr && maxPriorRadiusCells is { } maxRad && maxRad > 0 && double.IsFinite(maxRad))
            {
                minCol = Math.Max(minCol, pr.Col - maxRad - 1.0);
                maxCol = Math.Min(maxCol, pr.Col + maxRad + 1.0);
                minRow = Math.Max(minRow, pr.Row - maxRad - 1.0);
                maxRow = Math.Min(maxRow, pr.Row + maxRad + 1.0);
            }
            if (maxCol < minCol || maxRow < minRow)
                return false;

            int kxMin = (int)Math.Ceiling((minCol - rel.Col) / ChunkCells);
            int kxMax = (int)Math.Floor((maxCol - rel.Col) / ChunkCells);
            int kyMin = (int)Math.Ceiling((minRow - rel.Row) / ChunkCells);
            int kyMax = (int)Math.Floor((maxRow - rel.Row) / ChunkCells);

            double cellsToWorkPx = atlasMeta.PixelsPerCell * AtlasDownsample;
            var candidates = new List<GridChunkCandidate>();
            for (int ky = kyMin; ky <= kyMax; ky++)
            {
                double candRow = ky * ChunkCells + rel.Row;
                if (candRow < minRow || candRow > maxRow) continue;
                for (int kx = kxMin; kx <= kxMax; kx++)
                {
                    double candCol = kx * ChunkCells + rel.Col;
                    if (candCol < minCol || candCol > maxCol) continue;

                    double distToPrior = priorCell is { } p
                        ? NavMath.Distance(candCol - p.Col, candRow - p.Row)
                        : double.NaN;
                    if (priorCell.HasValue && maxPriorRadiusCells is { } rad && distToPrior > rad + 1.0)
                        continue;

                    int tx = (int)Math.Round((candCol - atlasMeta.GridAtPixelZero.Col) * cellsToWorkPx - anchorInViewX * template.Width);
                    int ty = (int)Math.Round((candRow - atlasMeta.GridAtPixelZero.Row) * cellsToWorkPx - anchorInViewY * template.Height);
                    if (tx < -2 || ty < -2 || tx >= rgbScores.Cols + 2 || ty >= rgbScores.Rows + 2)
                        continue;

                    var sampleRect = new Rect(tx - 2, ty - 2, 5, 5) & allowedRect;
                    if (sampleRect.Width <= 0 || sampleRect.Height <= 0)
                        continue;

                    using var rgbPatch = new Mat(rgbScores, sampleRect);
                    using var gradPatch = new Mat(gradScores, sampleRect);
                    Cv2.MinMaxLoc(rgbPatch, out _, out double rgbMax);
                    Cv2.MinMaxLoc(gradPatch, out _, out double gradMax);
                    if (!double.IsFinite(rgbMax)) rgbMax = -1.0;
                    if (!double.IsFinite(gradMax)) gradMax = -1.0;

                    double fused = 0.55 * rgbMax + 0.45 * gradMax;
                    double rank = fused;
                    if (priorCell.HasValue)
                    {
                        double normDist = distToPrior / Math.Max(8.0, maxPriorRadiusCells ?? 16.0);
                        rank -= 0.06 * normDist * normDist;
                    }
                    else if (searchBounds?.CoarseCenter is { } coarseCenter)
                    {
                        double distToCenter = NavMath.Distance(candCol - coarseCenter.Col, candRow - coarseCenter.Row);
                        rank -= 0.03 * Math.Min(1.0, distToCenter / 64.0);
                    }

                    if (isPlausibleCell is not null)
                    {
                        int ic = Math.Clamp((int)Math.Round(candCol), 0, Math.Max(0, (int)Math.Floor(worldW) - 1));
                        int ir = Math.Clamp((int)Math.Round(candRow), 0, Math.Max(0, (int)Math.Floor(worldH) - 1));
                        if (!isPlausibleCell(ic, ir))
                            rank -= 0.18;
                    }

                    candidates.Add(new GridChunkCandidate(kx, ky, candCol, candRow, rgbMax, gradMax, fused, rank, distToPrior));
                }
            }

            if (candidates.Count == 0)
                return false;

            candidates.Sort((a, b) => b.Rank.CompareTo(a.Rank));
            var best = candidates[0];
            var second = candidates.Count > 1 ? candidates[1] : (GridChunkCandidate?)null;
            double rankMargin = second.HasValue ? best.Rank - second.Value.Rank : 0.25;

            bool accepted;
            if (priorCell.HasValue)
            {
                double priorRadius = maxPriorRadiusCells ?? 16.0;
                bool singleCloseChunk = candidates.Count == 1
                    && best.DistToPrior <= Math.Min(priorRadius, 10.5)
                    && (best.Fused >= 0.22 || best.Rgb >= 0.22 || best.Grad >= 0.25);
                bool multiChunkClear = (best.Fused >= 0.28 || best.Rgb >= 0.30 || best.Grad >= 0.30)
                    && (!second.HasValue || rankMargin >= 0.025 || (best.DistToPrior <= 6.5 && best.Fused >= second.Value.Fused - 0.03));
                accepted = singleCloseChunk || multiChunkClear;
            }
            else
            {
                accepted = (best.Fused >= 0.34 || (best.Rgb >= 0.35 && best.Grad >= 0.28))
                    && (!second.HasValue || rankMargin >= 0.035);
            }

            if (!accepted)
            {
                Serilog.Log.Information(
                    "Localization:GridDiffRejected cands={Cnt} best=({C:F1},{R:F1},k={Kx},{Ky},rgb={Rgb:F3},grad={Grad:F3},fused={Fused:F3},rank={Rank:F3}) secondRank={S2:F3} margin={M:F3} hadPrior={HasP}",
                    candidates.Count, best.Col, best.Row, best.Kx, best.Ky, best.Rgb, best.Grad, best.Fused, best.Rank,
                    second?.Rank ?? double.NaN, rankMargin, priorCell.HasValue);
                return false;
            }

            var fit = new PerspectiveGridFit(
                best.Kx * ChunkCells, ChunkCells,
                lines.X0InterceptNorm, lines.X0SlopePerYNorm,
                lines.X1InterceptNorm, lines.X1SlopePerYNorm,
                best.Ky * ChunkCells, (best.Ky + 1) * ChunkCells,
                lines.Y0Norm, lines.Y1Norm);
            var resolved = fit.Project(anchorUv);
            double reportedScore = Math.Max(best.Rgb, best.Fused);
            double errorCells = priorCell.HasValue ? 0.35 : 0.45;
            result = new RegistrationResult(resolved, reportedScore, Math.Max(0.0, rankMargin), errorCells, UsedPerspectiveGrid: true);
            return true;
        }
    }

    private readonly record struct GridChunkCandidate(
        int Kx,
        int Ky,
        double Col,
        double Row,
        double Rgb,
        double Grad,
        double Fused,
        double Rank,
        double DistToPrior);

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

    internal readonly record struct GridDiffLines(
        double X0InterceptNorm,
        double X0SlopePerYNorm,
        double X1InterceptNorm,
        double X1SlopePerYNorm,
        double Y0Norm,
        double Y1Norm);

    internal static bool TryExtractGridDiffLines(
        Mat noGridBgr,
        Mat gridBgr,
        out GridDiffLines lines,
        double? expectedDeltaXNorm = null,
        double? expectedDeltaYNorm = null)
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
        if (yPeaks.Length < 2)
        {
            double yMax = yProfile.Length > 0 ? yProfile.Max() : 0;
            Serilog.Log.Information("Localization:GridDiffNoYLines yPeaks={Cnt} yProfileMax={Max:F2} img={W}x{H}", yPeaks.Length, yMax, w, h);
            return false;
        }

        double[] rowLines = yPeaks.Select(p => RefineCentroid(yProfile, p.Index, Math.Max(2, (int)Math.Round(h * 0.009))) + yRoi.Y).ToArray();
        var (row0Px, row1Px) = SelectBestAdjacentPair(rowLines, expectedDeltaYNorm.HasValue ? expectedDeltaYNorm.Value * h : null);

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
        var allXPeaks = FindPeaks(xProfile, 5, Math.Max(4, (int)Math.Round(w * 0.088)))
            .Where(p => p.Value > 1.0)
            .OrderBy(p => p.Index)
            .ToArray();
        if (allXPeaks.Length < 2)
        {
            double xMax = xProfile.Length > 0 ? xProfile.Max() : 0;
            Serilog.Log.Information("Localization:GridDiffNoXLines yPeaks={YCnt} xPeaks={XCnt} xProfileMax={Max:F2}", yPeaks.Length, allXPeaks.Length, xMax);
            return false;
        }

        var xPeaks = SelectBestPeakPair(allXPeaks, expectedDeltaXNorm.HasValue ? expectedDeltaXNorm.Value * w : null);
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
            row0Px / h, row1Px / h);
        return true;
    }

    private static (double First, double Second) SelectBestAdjacentPair(double[] sortedPositions, double? expectedSpacingPx)
    {
        if (sortedPositions.Length <= 2 || !expectedSpacingPx.HasValue || expectedSpacingPx.Value <= 1.0)
            return (sortedPositions[0], sortedPositions[1]);

        double bestErr = double.PositiveInfinity;
        double bestA = sortedPositions[0], bestB = sortedPositions[1];
        for (int i = 0; i < sortedPositions.Length; i++)
        for (int j = i + 1; j < sortedPositions.Length; j++)
        {
            double d = sortedPositions[j] - sortedPositions[i];
            double err = Math.Abs(d - expectedSpacingPx.Value);
            if (err < bestErr)
            {
                bestErr = err;
                bestA = sortedPositions[i];
                bestB = sortedPositions[j];
            }
        }
        return (bestA, bestB);
    }

    private static (int Index, double Value)[] SelectBestPeakPair((int Index, double Value)[] sortedPeaks, double? expectedSpacingPx)
    {
        if (sortedPeaks.Length <= 2)
            return sortedPeaks;
        if (!expectedSpacingPx.HasValue || expectedSpacingPx.Value <= 1.0)
            return sortedPeaks.OrderByDescending(p => p.Value).Take(2).OrderBy(p => p.Index).ToArray();

        double bestScore = double.NegativeInfinity;
        (int Index, double Value) bestA = sortedPeaks[0], bestB = sortedPeaks[1];
        for (int i = 0; i < sortedPeaks.Length; i++)
        for (int j = i + 1; j < sortedPeaks.Length; j++)
        {
            double d = sortedPeaks[j].Index - sortedPeaks[i].Index;
            double relErr = Math.Abs(d - expectedSpacingPx.Value) / expectedSpacingPx.Value;
            double score = (sortedPeaks[i].Value + sortedPeaks[j].Value) - relErr * 20.0;
            if (score > bestScore)
            {
                bestScore = score;
                bestA = sortedPeaks[i];
                bestB = sortedPeaks[j];
            }
        }
        return [bestA, bestB];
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

    private static Mat PrepareMaskedView(Mat maxZoomFrameBgr, Rect viewRect, UvRect? nameplateBox, out int validPixels)
    {
        using var view = new Mat(maxZoomFrameBgr, viewRect);
        var viewCrop = view.Clone();
        validPixels = viewRect.Width * viewRect.Height;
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
        return viewCrop;
    }

    private static bool TryBuildWorkMats(
        Mat atlasBgr,
        Mat viewCrop,
        Rect viewRect,
        int frameW,
        int frameH,
        MaxZoomProjection projection,
        out Mat workAtlas,
        out Mat template)
    {
        workAtlas = new Mat();
        template = new Mat();
        int workAtlasW = Math.Max(8, (int)Math.Round(atlasBgr.Width * AtlasDownsample));
        int workAtlasH = Math.Max(8, (int)Math.Round(atlasBgr.Height * AtlasDownsample));
        double viewNormW = viewRect.Width / (double)frameW;
        double viewNormH = viewRect.Height / (double)frameH;
        int tplW = Math.Max(8, (int)Math.Round(viewNormW * projection.AtlasPixelsPerScreenWidth * AtlasDownsample));
        int tplH = Math.Max(8, (int)Math.Round(viewNormH * projection.AtlasPixelsPerScreenHeight * projection.ScaleYRatio * AtlasDownsample));

        if (tplW >= workAtlasW || tplH >= workAtlasH)
        {
            workAtlas.Dispose();
            template.Dispose();
            return false;
        }

        Cv2.Resize(atlasBgr, workAtlas, new Size(workAtlasW, workAtlasH), 0, 0, InterpolationFlags.Area);
        Cv2.Resize(viewCrop, template, new Size(tplW, tplH), 0, 0, InterpolationFlags.Area);
        return true;
    }

    private static Mat ComputeGradientFeature(Mat bgr)
    {
        using var gray = FrameRoiMath.ToGray(bgr);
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
        Mat workAtlas,
        Mat template,
        Atlas atlasMeta,
        double downsample,
        double anchorInViewX,
        double anchorInViewY,
        MapSearchBounds? searchBounds,
        out Rect allowedRect)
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
        Mat scores,
        Rect allowedRect,
        int templateW,
        int templateH,
        Atlas atlasMeta,
        double downsample,
        GridPoint? priorCell,
        double anchorInViewX,
        double anchorInViewY,
        double? maxPriorRadiusCells,
        double boundedMinRaw)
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
                // Bounded local drift-correction mode (e.g. LongDistance with a live Digital Twin):
                // Never jump to a distant symmetric pond 30-60 cells away. Search strictly within
                // maxRadCells of the dead-reckoned prior (intersected with physical quadrant bounds).
                int boundRad = Math.Max(8, (int)Math.Round(maxRadCells * cellsToWorkPx));
                var bounded = new Rect(px - boundRad, py - boundRad, boundRad * 2 + 1, boundRad * 2 + 1)
                              & allowedRect;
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
                    if (double.IsFinite(bestRaw) && bestRaw >= boundedMinRaw && contrastOverBg >= 0.10)
                        return (bestRaw, Math.Min(bestRaw - DefaultMinPeakMargin, bgMean), bestPt);

                    return (double.IsFinite(bestRaw) ? bestRaw : -1.0, double.IsFinite(bestRaw) ? bestRaw : -1.0, bestPt);
                }
                return (-1.0, -1.0, default);
            }

            // Unbounded mode (Start / Recovery): check a tight neighborhood around prior first so
            // symmetric/repetitive pond grids 12-70 cells away cannot hijack a strong match near prior.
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
                double localMargin = lv >= 0.78 ? Math.Min(DefaultMinPeakMargin, 0.025) : DefaultMinPeakMargin;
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
