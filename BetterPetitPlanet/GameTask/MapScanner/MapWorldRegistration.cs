using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using BetterPetitPlanet.GameTask.MapScanner.Navigation;
using BetterPetitPlanet.GameTask.MapScanner.Reconstruct;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.MapScanner;

internal static class MapWorldRegistration
{
    public const string ModeFullFourEdge = "FullFourEdge";
    public const string ModeSouthCoastDockFallback = "SouthCoastDockFallback";

    private const int Chunk = MapChunkGridDetector.ChunkSize;
    private const int Margin = 8;
    private const double LandAlignmentMin = 0.50;
    private const double FallbackSouthIoUMin = 0.45;
    private const double FallbackValidLandIoUMin = 0.40;
    private const double FallbackSideIoUMin = 0.30;
    private const double SeaGradientMax = 0.35;
    private const double RimSpreadUniformThreshold = 24.0;
    private const double FullEdgeBandCoverageMin = 0.75;
    private const double FullCoverageMin = 0.70;

    internal static MapWorldAlignment? Align(
        Mat image,
        Mat valid,
        ChunkGrid measured,
        WorldGrid world,
        byte[,] ground,
        IReadOnlyDictionary<string, bool[,]> layers,
        CancellationToken stop = default,
        IReadOnlySet<GridCell>? dockMask = null)
    {
        stop.ThrowIfCancellationRequested();
        int width = world.Width, height = world.Height;
        if (measured.ChunkSize != Chunk || measured.ChunksX < 2 || measured.ChunksY < 2 ||
            width % Chunk != 0 || height % Chunk != 0 ||
            measured.ChunkWidthPx <= 0 || measured.ChunkHeightPx <= 0 ||
            width != ground.GetLength(1) || height != ground.GetLength(0))
        {
            Serilog.Log.Warning(
                "MapWorldRegistration rejected input: measured={Cx}x{Cy}(chunk={Cs},pitch={Px:F1}x{Py:F1}) world={W}x{H} ground={Gw}x{Gh}",
                measured.ChunksX, measured.ChunksY, measured.ChunkSize, measured.ChunkWidthPx, measured.ChunkHeightPx,
                width, height, ground.GetLength(1), ground.GetLength(0));
            return null;
        }

        var wide = measured with
        {
            XLines = Extend(measured.XLines, measured.ChunkWidthPx, width / Chunk),
            YLines = Extend(measured.YLines, measured.ChunkHeightPx, height / Chunk)
        };
        var (square, mask, lines) = MapChunkGridDetector.RectifyToSquareChunks(image, wide, cellPx: 4, validMask: valid);
        using var view = square;
        using var coverage = mask;
        using var gridMask = lines;
        var cells = Classify(view, coverage, wide);
        if (cells is null)
        {
            Serilog.Log.Warning(
                "MapWorldRegistration rejected scan: could not classify valid rim water mask (measured={Cx}x{Cy}, world={W}x{H})",
                measured.ChunksX, measured.ChunksY, width, height);
            return null;
        }

        var reference = BuildReference(ground, layers, dockMask);
        int maxShift = Margin - 1;

        // Mode 1: Full four-edge alignment when validMask covers all four sides of the island.
        var fullAlignment = TryAlignFullFourEdge(cells, wide, measured, world, ground, reference, maxShift, stop);
        if (fullAlignment is not null)
            return fullAlignment;

        // Mode 2: South beach + dock fallback alignment for partial scans (cropped top/left/right)
        // or complex remodeled interiors where full-island silhouette matching fails.
        var southAlignment = TryAlignSouthCoastFallback(cells, wide, measured, world, ground, reference, maxShift, stop);
        if (southAlignment is not null)
            return southAlignment;

        Serilog.Log.Warning(
            "MapWorldRegistration rejected alignment in both FullFourEdge and SouthCoastDockFallback modes (measured={Cx}x{Cy}, world={W}x{H})",
            measured.ChunksX, measured.ChunksY, width, height);
        return null;
    }

    private static MapWorldAlignment? TryAlignFullFourEdge(
        Sample[,] cells,
        ChunkGrid wide,
        ChunkGrid measured,
        WorldGrid world,
        byte[,] ground,
        AlignmentReference reference,
        int maxShift,
        CancellationToken stop)
    {
        int width = world.Width, height = world.Height;
        var best = Match.Empty;
        for (int y = -maxShift; y <= maxShift; y++)
            for (int x = -maxShift; x <= maxShift; x++)
                EvaluateFull((Margin + x) * Chunk, (Margin + y) * Chunk, includeCoverage: true, ref best);

        if (best.Score < 0)
            return null;

        if (!HasFullFourEdgeCoverage(cells, best.X, best.Y, reference))
        {
            Serilog.Log.Information(
                "MapWorldRegistration: scan lacks full four-edge coverage (cov={Cov:F3}), escalating to SouthCoastDockFallback",
                best.Coverage);
            return null;
        }

        // The measured lattice is authoritative. Sub-chunk offsets diagnose mismatched cache or bad scans.
        // Exclude the coverage bonus during local refinement so narrower scans are not pulled inward.
        var coarse = best;
        var refined = new Match(coarse.X, coarse.Y, -1, coarse.IoU, coarse.Coverage, coarse.AnchorIoU, coarse.WestIoU, coarse.EastIoU, coarse.WestSeen, coarse.EastSeen);
        for (int y = -4; y <= 4; y++)
            for (int x = -4; x <= 4; x++)
                EvaluateFull(coarse.X + x, coarse.Y + y, includeCoverage: false, ref refined);

        int dx = refined.X - coarse.X, dy = refined.Y - coarse.Y;
        int maxResidual = coarse.IoU >= 0.60 ? 3 : 2;
        if (coarse.IoU < LandAlignmentMin || Math.Abs(dx) > maxResidual || Math.Abs(dy) > maxResidual)
        {
            Serilog.Log.Information(
                "MapWorldRegistration FullFourEdge rejected: iou={IoU:F3}(min={Min:F2}) cov={Cov:F3} score={Score:F3} residual=({Dx},{Dy})(max={MaxRes}); trying SouthCoastDockFallback",
                coarse.IoU, LandAlignmentMin, coarse.Coverage, coarse.Score, dx, dy, maxResidual);
            return null;
        }

        int col = coarse.X / Chunk, row = coarse.Y / Chunk;
        var aligned = measured with
        {
            XLines = wide.XLines[col..(col + width / Chunk + 1)],
            YLines = wide.YLines[row..(row + height / Chunk + 1)]
        };
        return new MapWorldAlignment(
            aligned, world.MetersPerCell, dx, dy, coarse.Score, coarse.IoU, coarse.Coverage,
            AlignmentMode: ModeFullFourEdge,
            AnchorIoU: coarse.AnchorIoU > 0 ? coarse.AnchorIoU : coarse.IoU);

        void EvaluateFull(int left, int top, bool includeCoverage, ref Match target)
        {
            stop.ThrowIfCancellationRequested();
            int seen = 0, union = 0, overlap = 0;
            int validEdgeCount = 0, validNonEdgeCount = 0;
            double on = 0, off = 0;
            double southOverlap = 0, southUnion = 0;

            for (int r = 0; r < height; r++)
            {
                for (int c = 0; c < width; c++)
                {
                    var sample = cells[r + top, c + left];
                    bool land = ground[r, c] != GameCacheTerrainFuser.ZoneSea;
                    if (sample.Valid)
                    {
                        seen++;
                        if (reference.Edges[r, c])
                        {
                            on += sample.Gradient;
                            validEdgeCount++;
                        }
                        else
                        {
                            off += sample.Gradient;
                            validNonEdgeCount++;
                        }

                        if (reference.InSouthZone[r, c] && !reference.ShallowTransition[r, c])
                        {
                            bool anchorSolid = reference.AnchorSolid[r, c];
                            double w = reference.AnchorWeight[r, c];
                            if (anchorSolid || sample.Land) southUnion += w;
                            if (anchorSolid && sample.Land) southOverlap += w;
                        }
                    }

                    // Full four-edge mode compares against the entire reference island footprint.
                    if (land || sample.Land) union++;
                    if (land && sample.Land) overlap++;
                }
            }

            double area = width * height;
            double fraction = seen / area;
            if (fraction < FullCoverageMin || overlap == 0 || validEdgeCount == 0 || validNonEdgeCount == 0)
                return;

            double iou = (double)overlap / union;
            double southIoU = southUnion > 0 ? southOverlap / southUnion : iou;
            double score = iou
                + 0.35 * (on / validEdgeCount - off / validNonEdgeCount)
                + (includeCoverage ? 0.15 * fraction : 0.0);
            if (score > target.Score)
                target = new Match(left, top, score, iou, fraction, southIoU, 0, 0, 0, 0);
        }
    }

    private static MapWorldAlignment? TryAlignSouthCoastFallback(
        Sample[,] cells,
        ChunkGrid wide,
        ChunkGrid measured,
        WorldGrid world,
        byte[,] ground,
        AlignmentReference reference,
        int maxShift,
        CancellationToken stop)
    {
        int width = world.Width, height = world.Height;
        if (reference.SouthZoneCells < 64)
            return null;

        var best = Match.Empty;
        for (int y = -maxShift; y <= maxShift; y++)
            for (int x = -maxShift; x <= maxShift; x++)
                EvaluateSouthAnchored((Margin + x) * Chunk, (Margin + y) * Chunk, includeCoverage: true, ref best);

        if (best.Score < 0)
            return null;

        var coarse = best;
        var refined = new Match(coarse.X, coarse.Y, -1, coarse.IoU, coarse.Coverage, coarse.AnchorIoU, coarse.WestIoU, coarse.EastIoU, coarse.WestSeen, coarse.EastSeen);
        for (int y = -4; y <= 4; y++)
            for (int x = -4; x <= 4; x++)
                EvaluateSouthAnchored(coarse.X + x, coarse.Y + y, includeCoverage: false, ref refined);

        int dx = refined.X - coarse.X;
        int dy = refined.Y - coarse.Y;

        bool westConsistent = coarse.WestSeen < 80 || coarse.WestIoU >= FallbackSideIoUMin;
        bool eastConsistent = coarse.EastSeen < 80 || coarse.EastIoU >= FallbackSideIoUMin;
        if (coarse.AnchorIoU < FallbackSouthIoUMin ||
            coarse.IoU < FallbackValidLandIoUMin ||
            !westConsistent ||
            !eastConsistent ||
            Math.Abs(dx) > 3 ||
            Math.Abs(dy) > 3)
        {
            Serilog.Log.Warning(
                "MapWorldRegistration SouthCoastDockFallback rejected: southIoU={SouthIoU:F3}(min={SouthMin:F2}) validIoU={IoU:F3}(min={ValidMin:F2}) west=({WIoU:F2},n={WSeen}) east=({EIoU:F2},n={ESeen}) cov={Cov:F3} residual=({Dx},{Dy})",
                coarse.AnchorIoU, FallbackSouthIoUMin, coarse.IoU, FallbackValidLandIoUMin,
                coarse.WestIoU, coarse.WestSeen, coarse.EastIoU, coarse.EastSeen,
                coarse.Coverage, dx, dy);
            return null;
        }

        int col = coarse.X / Chunk, row = coarse.Y / Chunk;
        var aligned = measured with
        {
            XLines = wide.XLines[col..(col + width / Chunk + 1)],
            YLines = wide.YLines[row..(row + height / Chunk + 1)]
        };
        Serilog.Log.Information(
            "MapWorldRegistration aligned via SouthCoastDockFallback: southIoU={SouthIoU:F3} validIoU={IoU:F3} cov={Cov:F3} score={Score:F3} residual=({Dx},{Dy}) west={WIoU:F2}(n={WSeen}) east={EIoU:F2}(n={ESeen})",
            coarse.AnchorIoU, coarse.IoU, coarse.Coverage, coarse.Score, dx, dy,
            coarse.WestIoU, coarse.WestSeen, coarse.EastIoU, coarse.EastSeen);
        return new MapWorldAlignment(
            aligned, world.MetersPerCell, dx, dy, coarse.Score, coarse.IoU, coarse.Coverage,
            AlignmentMode: ModeSouthCoastDockFallback,
            AnchorIoU: coarse.AnchorIoU);

        void EvaluateSouthAnchored(int left, int top, bool includeCoverage, ref Match target)
        {
            stop.ThrowIfCancellationRequested();
            int seen = 0, validLandOverlap = 0, validLandUnion = 0;
            int southSeen = 0, validDockSeen = 0, validDockHits = 0, validDockFlankSeen = 0, validDockFlankSea = 0;
            int westSeen = 0, westOverlap = 0, westUnion = 0;
            int eastSeen = 0, eastOverlap = 0, eastUnion = 0;
            double southWeightedOverlap = 0, southWeightedUnion = 0;
            double southSeaOverlap = 0, southSeaUnion = 0;
            double onEdgeWeight = 0, offEdgeWeight = 0;
            double onEdgeGrad = 0, offEdgeGrad = 0;

            for (int r = 0; r < height; r++)
            {
                for (int c = 0; c < width; c++)
                {
                    var sample = cells[r + top, c + left];
                    // Strictly evaluate only over valid (scanned) cells so missing blocks never dilute denominators.
                    if (!sample.Valid) continue;
                    seen++;

                    bool land = ground[r, c] != GameCacheTerrainFuser.ZoneSea;
                    if (!reference.ShallowTransition[r, c])
                    {
                        if (land || sample.Land) validLandUnion++;
                        if (land && sample.Land) validLandOverlap++;
                    }

                    if (reference.InSouthZone[r, c])
                    {
                        southSeen++;
                        if (!reference.ShallowTransition[r, c])
                        {
                            bool anchorSolid = reference.AnchorSolid[r, c];
                            double w = reference.AnchorWeight[r, c];
                            if (anchorSolid || sample.Land) southWeightedUnion += w;
                            if (anchorSolid && sample.Land) southWeightedOverlap += w;

                            bool isDeepSea = !anchorSolid;
                            if (isDeepSea || !sample.Land) southSeaUnion += w;
                            if (isDeepSea && !sample.Land) southSeaOverlap += w;
                        }
                    }

                    if (reference.DockCore[r, c])
                    {
                        validDockSeen++;
                        if (sample.Land) validDockHits++;
                    }
                    else if (reference.DockFlankSea[r, c])
                    {
                        validDockFlankSeen++;
                        if (!sample.Land) validDockFlankSea++;
                    }

                    if (reference.InWestBand[r, c] && !reference.ShallowTransition[r, c])
                    {
                        westSeen++;
                        if (land || sample.Land) westUnion++;
                        if (land && sample.Land) westOverlap++;
                    }
                    if (reference.InEastBand[r, c] && !reference.ShallowTransition[r, c])
                    {
                        eastSeen++;
                        if (land || sample.Land) eastUnion++;
                        if (land && sample.Land) eastOverlap++;
                    }

                    double ew = reference.InSouthZone[r, c] ? 2.2 : 0.8;
                    if (reference.SouthAwareEdges[r, c])
                    {
                        onEdgeGrad += sample.Gradient * ew;
                        onEdgeWeight += ew;
                    }
                    else
                    {
                        offEdgeGrad += sample.Gradient * ew;
                        offEdgeWeight += ew;
                    }
                }
            }

            double area = width * height;
            double fraction = seen / area;
            double southCoverage = southSeen / (double)Math.Max(1, reference.SouthZoneCells);
            if (fraction < 0.15 || southCoverage < 0.35 || validLandOverlap == 0 || southWeightedUnion <= 0)
                return;

            double southIoU = southWeightedOverlap / southWeightedUnion;
            double southSeaIoU = southSeaUnion > 0 ? southSeaOverlap / southSeaUnion : southIoU;
            double validLandIoU = (double)validLandOverlap / Math.Max(1, validLandUnion);
            double edgeContrast = onEdgeWeight > 0 && offEdgeWeight > 0
                ? (onEdgeGrad / onEdgeWeight - offEdgeGrad / offEdgeWeight)
                : 0.0;

            // Dock anchor bonus requires both pier hits and flanking sea, scaled by how much of the
            // total pier actually remains visible so shifting the pier off the canvas cannot score higher.
            double dockBonus = 0.0;
            if (reference.TotalDockCoreCells >= 4 && validDockSeen >= 4 && validDockFlankSeen >= 8)
            {
                double dockRecall = validDockHits / (double)validDockSeen;
                double dockVisibility = Math.Min(1.0, validDockSeen / (double)reference.TotalDockCoreCells);
                double flankSeaAcc = validDockFlankSea / (double)validDockFlankSeen;
                dockBonus = 0.25 * dockRecall * flankSeaAcc * Math.Sqrt(dockVisibility);
            }

            double westIoU = westUnion > 0 ? (double)westOverlap / westUnion : 1.0;
            double eastIoU = eastUnion > 0 ? (double)eastOverlap / eastUnion : 1.0;
            double sideSum = 0.0;
            int sideCount = 0;
            if (westSeen >= 40 && westUnion >= 10) { sideSum += westIoU; sideCount++; }
            if (eastSeen >= 40 && eastUnion >= 10) { sideSum += eastIoU; sideCount++; }
            double sideScore = sideCount > 0 ? sideSum / sideCount : southIoU;

            // Combine south solid IoU, south open-sea IoU, valid land IoU, side consistency,
            // high-weight shoreline/dock edge contrast, and dock anchor bonus.
            double score = 0.35 * southIoU
                + 0.25 * southSeaIoU
                + 0.15 * validLandIoU
                + 0.12 * sideScore
                + 0.75 * edgeContrast
                + dockBonus
                + (includeCoverage ? 0.16 * southCoverage : 0.0);

            if (score > target.Score)
                target = new Match(left, top, score, validLandIoU, fraction, southIoU, westIoU, eastIoU, westSeen, eastSeen);
        }
    }

    private static bool HasFullFourEdgeCoverage(Sample[,] cells, int left, int top, AlignmentReference reference)
    {
        int nSeen = 0, sSeen = 0, wSeen = 0, eSeen = 0;
        int h = reference.InNorthBand.GetLength(0);
        int w = reference.InNorthBand.GetLength(1);
        for (int r = 0; r < h; r++)
        {
            for (int c = 0; c < w; c++)
            {
                if (!cells[r + top, c + left].Valid) continue;
                if (reference.InNorthBand[r, c]) nSeen++;
                if (reference.InSouthBand[r, c]) sSeen++;
                if (reference.InWestBand[r, c]) wSeen++;
                if (reference.InEastBand[r, c]) eSeen++;
            }
        }

        return reference.NorthBandCells > 0 && nSeen / (double)reference.NorthBandCells >= FullEdgeBandCoverageMin
            && reference.SouthBandCells > 0 && sSeen / (double)reference.SouthBandCells >= FullEdgeBandCoverageMin
            && reference.WestBandCells > 0 && wSeen / (double)reference.WestBandCells >= FullEdgeBandCoverageMin
            && reference.EastBandCells > 0 && eSeen / (double)reference.EastBandCells >= FullEdgeBandCoverageMin;
    }

    private static AlignmentReference BuildReference(
        byte[,] ground,
        IReadOnlyDictionary<string, bool[,]> layers,
        IReadOnlySet<GridCell>? dockMask)
    {
        int h = ground.GetLength(0), w = ground.GetLength(1);
        var edges = Structure(ground, layers);
        layers.TryGetValue("Beach", out var beachLayer);
        layers.TryGetValue("SeaCatchingArea", out var seaCatchingLayer);

        int landMinR = h, landMaxR = -1, landMinC = w, landMaxC = -1;
        for (int r = 0; r < h; r++)
        {
            for (int c = 0; c < w; c++)
            {
                if (ground[r, c] == GameCacheTerrainFuser.ZoneSea) continue;
                if (r < landMinR) landMinR = r;
                if (r > landMaxR) landMaxR = r;
                if (c < landMinC) landMinC = c;
                if (c > landMaxC) landMaxC = c;
            }
        }

        if (landMaxR < landMinR)
        {
            landMinR = 0; landMaxR = h - 1;
            landMinC = 0; landMaxC = w - 1;
        }

        // Extract visible pier core from inflated navigation DockMask (erosion removes navigation clearance margin).
        var dockCore = ExtractDockCore(ground, dockMask, out int totalDockCoreCells);
        var shallowTransition = new bool[h, w];
        if (seaCatchingLayer is not null)
        {
            for (int r = 0; r < h; r++)
                for (int c = 0; c < w; c++)
                    if (ground[r, c] == GameCacheTerrainFuser.ZoneSea && seaCatchingLayer[r, c] && !dockCore[r, c])
                        shallowTransition[r, c] = true;
        }
        var dockFlankSea = BuildDockFlankSea(ground, dockMask, dockCore, shallowTransition);

        int landH = Math.Max(1, landMaxR - landMinR + 1);
        int southStartR = Math.Max(0, landMaxR - Math.Max(28, (int)Math.Round(landH * 0.35)));
        int southEndR = Math.Min(h - 1, landMaxR + 24);

        var inNorthBand = new bool[h, w];
        var inSouthBand = new bool[h, w];
        var inWestBand = new bool[h, w];
        var inEastBand = new bool[h, w];
        int northBandCells = 0, southBandCells = 0, westBandCells = 0, eastBandCells = 0;

        int northBandEnd = Math.Min(h - 1, landMinR + 16);
        int southBandStart = Math.Max(0, landMaxR - 16);
        int westBandEnd = Math.Min(w - 1, landMinC + 16);
        int eastBandStart = Math.Max(0, landMaxC - 16);

        var inSouthZone = new bool[h, w];
        var anchorSolid = new bool[h, w];
        var anchorWeight = new double[h, w];
        int southZoneCells = 0;

        for (int r = 0; r < h; r++)
        {
            for (int c = 0; c < w; c++)
            {
                bool land = ground[r, c] != GameCacheTerrainFuser.ZoneSea;
                bool solid = land || dockCore[r, c];
                anchorSolid[r, c] = solid;

                if (r >= landMinR && r <= northBandEnd && c >= landMinC && c <= landMaxC)
                {
                    inNorthBand[r, c] = true;
                    northBandCells++;
                }
                if (r >= southBandStart && r <= landMaxR && c >= landMinC && c <= landMaxC)
                {
                    inSouthBand[r, c] = true;
                    southBandCells++;
                }
                if (c >= Math.Max(0, landMinC - 4) && c <= westBandEnd && r >= landMinR && r <= landMaxR)
                {
                    inWestBand[r, c] = true;
                    westBandCells++;
                }
                if (c >= eastBandStart && c <= Math.Min(w - 1, landMaxC + 4) && r >= landMinR && r <= landMaxR)
                {
                    inEastBand[r, c] = true;
                    eastBandCells++;
                }

                if (r >= southStartR && r <= southEndR)
                {
                    inSouthZone[r, c] = true;
                    southZoneCells++;
                    bool isBeach = ground[r, c] == GameCacheTerrainFuser.ZoneBeach || (beachLayer is not null && beachLayer[r, c]);
                    if (dockCore[r, c])
                        anchorWeight[r, c] = 4.0;
                    else if (dockFlankSea[r, c])
                        anchorWeight[r, c] = 2.5;
                    else if (isBeach)
                        anchorWeight[r, c] = 3.0;
                    else
                        anchorWeight[r, c] = 1.5;
                }
                else
                {
                    anchorWeight[r, c] = 0.7;
                }
            }
        }

        // Boost south shoreline boundary transition band and build south-aware structural edge map.
        var southAwareEdges = (bool[,])edges.Clone();
        for (int r = 1; r < h - 1; r++)
        {
            for (int c = 1; c < w - 1; c++)
            {
                bool centerSolid = anchorSolid[r, c];
                bool nearBoundary = false;
                for (int j = r - 1; j <= r + 1 && !nearBoundary; j++)
                    for (int i = c - 1; i <= c + 1; i++)
                        if (anchorSolid[j, i] != centerSolid)
                        {
                            nearBoundary = true;
                            break;
                        }
                if (nearBoundary)
                {
                    southAwareEdges[r, c] = true;
                    if (inSouthZone[r, c] && anchorWeight[r, c] < 2.5)
                        anchorWeight[r, c] = 2.5;
                }
            }
        }

        return new AlignmentReference(
            edges, southAwareEdges, inSouthZone, anchorSolid, anchorWeight, dockCore, dockFlankSea, shallowTransition,
            inNorthBand, inSouthBand, inWestBand, inEastBand,
            southZoneCells, totalDockCoreCells, northBandCells, southBandCells, westBandCells, eastBandCells);
    }

    private static bool[,] ExtractDockCore(byte[,] ground, IReadOnlySet<GridCell>? dockMask, out int coreCount)
    {
        int h = ground.GetLength(0), w = ground.GetLength(1);
        var core = new bool[h, w];
        coreCount = 0;
        if (dockMask is null || dockMask.Count == 0)
            return core;

        using var raw = new Mat(h, w, MatType.CV_8UC1, Scalar.All(0));
        foreach (var cell in dockMask)
        {
            if ((uint)cell.Row < (uint)h && (uint)cell.Col < (uint)w)
                raw.Set(cell.Row, cell.Col, (byte)255);
        }

        // CoastGeometry inflates DockMask by ~3 cells for navigation clearance; erode by 2 cells to isolate the visible pier.
        using var k5 = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(5, 5));
        using var eroded = new Mat();
        Cv2.Erode(raw, eroded, k5, borderType: BorderTypes.Constant, borderValue: Scalar.All(0));

        for (int r = 0; r < h; r++)
            for (int c = 0; c < w; c++)
                if (eroded.At<byte>(r, c) > 0 && ground[r, c] == GameCacheTerrainFuser.ZoneSea)
                {
                    core[r, c] = true;
                    coreCount++;
                }

        if (coreCount >= 4)
            return core;

        // Fallback to gentler 3x3 erosion for narrow piers.
        coreCount = 0;
        Array.Clear(core);
        using var k3 = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        Cv2.Erode(raw, eroded, k3, borderType: BorderTypes.Constant, borderValue: Scalar.All(0));
        for (int r = 0; r < h; r++)
            for (int c = 0; c < w; c++)
                if (eroded.At<byte>(r, c) > 0 && ground[r, c] == GameCacheTerrainFuser.ZoneSea)
                {
                    core[r, c] = true;
                    coreCount++;
                }
        return core;
    }

    private static bool[,] BuildDockFlankSea(
        byte[,] ground,
        IReadOnlySet<GridCell>? dockMask,
        bool[,] dockCore,
        bool[,] shallowTransition)
    {
        int h = ground.GetLength(0), w = ground.GetLength(1);
        var flank = new bool[h, w];
        if (dockMask is null || dockMask.Count == 0)
            return flank;

        int minR = h, maxR = -1, minC = w, maxC = -1;
        for (int r = 0; r < h; r++)
        {
            for (int c = 0; c < w; c++)
            {
                if (!dockCore[r, c]) continue;
                if (r < minR) minR = r;
                if (r > maxR) maxR = r;
                if (c < minC) minC = c;
                if (c > maxC) maxC = c;
            }
        }
        if (maxR < minR)
            return flank;

        int r0 = Math.Max(0, minR);
        int r1 = Math.Min(h - 1, maxR + 6);
        int c0 = Math.Max(0, minC - 10);
        int c1 = Math.Min(w - 1, maxC + 10);
        for (int r = r0; r <= r1; r++)
        {
            for (int c = c0; c <= c1; c++)
            {
                if (ground[r, c] == GameCacheTerrainFuser.ZoneSea &&
                    !shallowTransition[r, c] &&
                    !dockMask.Contains(new GridCell(c, r)))
                    flank[r, c] = true;
            }
        }
        return flank;
    }

    private readonly record struct Match(
        int X,
        int Y,
        double Score,
        double IoU,
        double Coverage,
        double AnchorIoU,
        double WestIoU,
        double EastIoU,
        int WestSeen,
        int EastSeen)
    {
        public static Match Empty => new(0, 0, -1, 0, 0, 0, 0, 0, 0, 0);
    }

    private readonly record struct Sample(bool Valid, bool Land, double Gradient);

    private sealed record AlignmentReference(
        bool[,] Edges,
        bool[,] SouthAwareEdges,
        bool[,] InSouthZone,
        bool[,] AnchorSolid,
        double[,] AnchorWeight,
        bool[,] DockCore,
        bool[,] DockFlankSea,
        bool[,] ShallowTransition,
        bool[,] InNorthBand,
        bool[,] InSouthBand,
        bool[,] InWestBand,
        bool[,] InEastBand,
        int SouthZoneCells,
        int TotalDockCoreCells,
        int NorthBandCells,
        int SouthBandCells,
        int WestBandCells,
        int EastBandCells);

    private static double[] Extend(double[] measured, double period, int chunks)
    {
        int start = (int)Math.Round((measured.Length - 1 - chunks) / 2.0) - Margin;
        var extended = new double[chunks + 2 * Margin + 1];
        for (int i = 0; i < extended.Length; i++)
        {
            int k = start + i;
            int anchor = Math.Clamp(k, 0, measured.Length - 1);
            extended[i] = measured[anchor] + (k - anchor) * period;
        }
        return extended;
    }

    private static bool[,] Structure(byte[,] ground, IReadOnlyDictionary<string, bool[,]> layers)
    {
        int h = ground.GetLength(0), w = ground.GetLength(1);
        var result = new bool[h, w];
        foreach (string name in new[] { "Cliff", "Farmland", "Fishing", "RiverBank" })
            if (layers.TryGetValue(name, out var layer))
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++) result[y, x] |= layer[y, x];

        for (int y = 1; y < h - 1; y++)
            for (int x = 1; x < w - 1; x++)
                for (int j = y - 1; j <= y + 1; j++)
                    for (int i = x - 1; i <= x + 1; i++)
                        result[y, x] |= (ground[j, i] == 0) != (ground[y, x] == 0);
        return result;
    }

    private static Sample[,]? Classify(Mat square, Mat mask, ChunkGrid wide)
    {
        int w = wide.CellsX, h = wide.CellsY;
        using var pixels = new Mat();
        using var valid = new Mat();
        using var lab = new Mat();
        using var gray = new Mat();
        using var gx = new Mat();
        using var gy = new Mat();
        using var gradient = new Mat();
        Cv2.MedianBlur(square, square, 5);
        Cv2.Resize(square, pixels, new Size(w, h), interpolation: InterpolationFlags.Area);
        Cv2.Resize(mask, valid, new Size(w, h), interpolation: InterpolationFlags.Area);
        Cv2.Threshold(valid, valid, 192, 255, ThresholdTypes.Binary);
        Cv2.CvtColor(pixels, lab, ColorConversionCodes.BGR2Lab);
        Cv2.CvtColor(pixels, gray, ColorConversionCodes.BGR2GRAY);
        Cv2.Sobel(gray, gx, MatType.CV_32FC1, 1, 0);
        Cv2.Sobel(gray, gy, MatType.CV_32FC1, 0, 1);
        Cv2.Magnitude(gx, gy, gradient);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(13, 13));
        using var inner = new Mat();
        Cv2.Erode(valid, inner, kernel, borderType: BorderTypes.Constant, borderValue: Scalar.All(0));

        var maxValidY = new int[w];
        Array.Fill(maxValidY, -1);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if (valid.At<byte>(y, x) != 0)
                    maxValidY[x] = y;

        var values = new List<double>();
        var rim = new List<(Vec3b Color, double Gradient, bool IsSouthRim)>();
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                if (valid.At<byte>(y, x) == 0) continue;
                double g = gradient.At<float>(y, x);
                values.Add(g);
                if (inner.At<byte>(y, x) == 0)
                {
                    bool isSouth = maxValidY[x] >= 0 && y >= maxValidY[x] - 10;
                    rim.Add((lab.At<Vec3b>(y, x), g, isSouth));
                }
            }
        }
        if (rim.Count < 32) return null;

        // Learn local sea colour in Lab from the quiet outer rim, including dusk and night.
        // When top/side crops cut through land/snow, full-rim Lab spread spikes (> 24); fall back
        // to the southern rim (which remains open ocean south of the beach and dock).
        double scale = Math.Max(1.0, Quantile(values, 0.95));
        double limit = Math.Max(0.18 * scale, Quantile(rim.Select(p => p.Gradient), 0.65));
        var water = rim.Where(p => p.Gradient <= limit).Select(p => p.Color).ToArray();
        if (water.Length < 16)
            water = rim.Select(p => p.Color).ToArray();

        var (l, a, b, spread75) = EstimateSeaCluster(water);
        if (spread75 > RimSpreadUniformThreshold)
        {
            var southRim = rim.Where(p => p.IsSouthRim).ToArray();
            if (southRim.Length >= 24)
            {
                double southLimit = Math.Max(0.18 * scale, Quantile(southRim.Select(p => p.Gradient), 0.65));
                var southWater = southRim.Where(p => p.Gradient <= southLimit).Select(p => p.Color).ToArray();
                if (southWater.Length < 16)
                    southWater = southRim.Select(p => p.Color).ToArray();

                var (sl, sa, sb, sSpread) = EstimateSeaCluster(southWater);
                if (sSpread > RimSpreadUniformThreshold && southWater.Length >= 32)
                {
                    double bCut = Quantile(southWater.Select(p => (double)p.Item2), 0.60);
                    var blueSouth = southWater.Where(p => p.Item2 <= bCut).ToArray();
                    if (blueSouth.Length >= 16)
                        (sl, sa, sb, sSpread) = EstimateSeaCluster(blueSouth);
                }

                if (sSpread < spread75)
                    (l, a, b, spread75) = (sl, sa, sb, sSpread);
            }
        }

        double radius = Math.Clamp(spread75 * 1.45 + 6, 14, 30);
        var cells = new Sample[h, w];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                if (valid.At<byte>(y, x) == 0) continue;
                double g = Math.Min(1.5, gradient.At<float>(y, x) / scale);
                cells[y, x] = new(true, g > SeaGradientMax || Distance(lab.At<Vec3b>(y, x), l, a, b) > radius, g);
            }
        return cells;
    }

    private static (double L, double A, double B, double Spread75) EstimateSeaCluster(Vec3b[] water)
    {
        double l = Quantile(water.Select(p => (double)p.Item0), 0.5);
        double a = Quantile(water.Select(p => (double)p.Item1), 0.5);
        double b = Quantile(water.Select(p => (double)p.Item2), 0.5);
        double spread75 = Quantile(water.Select(p => Distance(p, l, a, b)), 0.75);
        return (l, a, b, spread75);
    }

    private static double Distance(Vec3b p, double l, double a, double b)
    {
        double dl = p.Item0 - l, da = p.Item1 - a, db = p.Item2 - b;
        return Math.Sqrt(dl * dl + da * da + db * db);
    }

    private static double Quantile(IEnumerable<double> samples, double fraction)
    {
        double[] sorted = samples.Order().ToArray();
        return sorted[(int)Math.Round((sorted.Length - 1) * fraction)];
    }
}
