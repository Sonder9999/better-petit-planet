using BetterPetitPlanet.Automation.Navigation.Contracts;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Navigation.Localization;

public sealed partial class AtlasRegistration
{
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
        if (!TryExtractGridDiffLines(noGridBgr, gridBgr, out var lines))
            return false;

        double midY = (lines.Y0Norm + lines.Y1Norm) * 0.5;
        double dX = (lines.X1InterceptNorm + lines.X1SlopePerYNorm * midY) - (lines.X0InterceptNorm + lines.X0SlopePerYNorm * midY);
        double dY = lines.Y1Norm - lines.Y0Norm;
        if (dX / expDx is < 0.72 or > 1.28 || dY / expDy is < 0.72 or > 1.28)
        {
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

        if (!NavMath.TryPixelRect(noGridBgr.Width, noGridBgr.Height, RegistrationViewROI, out var viewRect))
            return false;

        using var viewCrop = PrepareMaskedView(noGridBgr, viewRect, nameplateBox, out _);
        using var workAtlas = new Mat();
        using var template = new Mat();
        if (!TryBuildWorkMats(atlasBgr, viewCrop, viewRect, noGridBgr, projection, workAtlas, template))
            return false;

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
            return false;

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
}
