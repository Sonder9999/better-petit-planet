using BetterPetitPlanet.Perception;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.MapScanner;

/// <summary>
/// Perspective-corrected 2D bundle-adjustment registration and compositing for serpentine map scans.
/// </summary>
public static partial class MapBundleStitcher
{
    public static (int X1, int Y1, int X2, int Y2) LargestValidRect(Mat validMask)
    {
        int h = validMask.Rows;
        int w = validMask.Cols;
        var heights = new int[w];
        var stackStart = new int[w + 1];
        var stackHeight = new int[w + 1];

        int bestArea = 0;
        (int X1, int Y1, int X2, int Y2) bestBox = (0, 0, w, h);

        unsafe
        {
            byte* ptr = validMask.DataPointer;
            long step = validMask.Step();

            for (int y = 0; y < h; y++)
            {
                byte* row = ptr + y * step;
                for (int x = 0; x < w; x++)
                    heights[x] = row[x] > 0 ? heights[x] + 1 : 0;

                int sp = 0;
                for (int x = 0; x <= w; x++)
                {
                    int curH = x < w ? heights[x] : 0;
                    int start = x;
                    while (sp > 0 && stackHeight[sp - 1] > curH)
                    {
                        sp--;
                        start = stackStart[sp];
                        int prevH = stackHeight[sp];
                        int area = prevH * (x - start);
                        if (area > bestArea)
                        {
                            bestArea = area;
                            bestBox = (start, y + 1 - prevH, x, y + 1);
                        }
                    }
                    if (sp == 0 || curH > stackHeight[sp - 1])
                    {
                        stackStart[sp] = start;
                        stackHeight[sp] = curH;
                        sp++;
                    }
                }
            }
        }
        return bestBox;
    }

    public static (Mat Canvas, Mat ValidMask, RegistrationSummary Summary) StitchSerpentineRows(
        IReadOnlyDictionary<int, List<Mat>> rowsByIndex,
        double phaseResponseMin,
        CancellationToken stop = default,
        VisionThresholds? thresholds = null,
        Mat? tileValidMask = null)
    {
        var rowIds = new List<int[]>();
        var originals = new List<Mat>();
        foreach (var kv in rowsByIndex.OrderBy(kv => kv.Key))
        {
            if (kv.Value.Count == 0)
                throw new InvalidOperationException("Map scan contains an empty row.");
            var ids = new int[kv.Value.Count];
            for (int k = 0; k < kv.Value.Count; k++)
            {
                ids[k] = originals.Count;
                originals.Add(kv.Value[k]);
            }
            rowIds.Add(ids);
        }

        if (originals.Count == 0)
            throw new InvalidOperationException("Cannot stitch empty serpentine rows.");
        var firstSize = originals[0].Size();
        if (originals.Any(t => t.Size() != firstSize))
            throw new InvalidOperationException("Game viewport size changed while capturing the map.");

        if (tileValidMask is not null && (tileValidMask.Size() != firstSize || tileValidMask.Type() != MatType.CV_8UC1 ||
            Cv2.CountNonZero(tileValidMask) == 0))
            throw new InvalidDataException("MapTileMaskInvalid");
        thresholds ??= VisionThresholds.Empty;
        // Trim only verified uniform ocean beyond the last useful row, before projection and feature extraction.
        var excluded = new List<int>();
        while (rowIds.Count >= 3)
        {
            stop.ThrowIfCancellationRequested();
            int[] tail = rowIds[^1];
            bool oceanCap = tail.Length == 1 && rowIds[^2].Length >= 3 && tileValidMask is not null &&
                MapCoastalScan.IsOceanCap(originals[tail[0]], tileValidMask);
            if (!oceanCap && !tail.All(id => MapCoastalScan.IsUniformCoast(originals[id], tileValidMask, thresholds, waterOnly: true)))
                break;
            excluded.InsertRange(0, tail);
            originals.RemoveRange(tail[0], tail.Length);
            rowIds.RemoveAt(rowIds.Count - 1);
        }
        using var projected = new Mat();
        using var invalid = new Mat();
        var (images, projection) = RectifyTiles(originals, stop, tileValidMask, projected);
        var features = new List<Mat>(images.Count);
        var half = new List<Mat>(images.Count);

        try
        {
            var valid = projected.Empty() ? tileValidMask : projected;
            using var excludedFeatures = new Mat();
            if (valid is not null)
            {
                Cv2.BitwiseNot(valid, invalid);
                using var guard = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(41, 41));
                Cv2.Dilate(invalid, excludedFeatures, guard);
            }
            foreach (var im in images)
            {
                stop.ThrowIfCancellationRequested();
                var f = ExtractFeatures(im);
                features.Add(f);
                if (valid is not null) f.SetTo(Scalar.All(0), excludedFeatures);
                var hf = new Mat();
                half.Add(hf);
                Cv2.PyrDown(f, hf);
            }

            int h = images[0].Rows;
            int w = images[0].Cols;
            var edges = new List<(int I, int J, TileMatch Match, double Weight)>();
            var links = new List<string>();

            TileMatch Measure(
                int i,
                int j,
                (int MinX, int MaxX, int MinY, int MaxY) bounds,
                bool preferConsistentPatches = false,
                bool preferUniquePatches = false)
            {
                stop.ThrowIfCancellationRequested();
                var coarse = MatchOverlap(half[i], half[j], bounds, 2, preferConsistentPatches, preferUniquePatches);
                if (coarse.Score <= 0) return coarse;
                int rx = (int)Math.Round(coarse.Dx);
                int ry = (int)Math.Round(coarse.Dy);
                return MatchOverlap(
                    features[i], features[j],
                    (Math.Max(bounds.MinX, rx - 5), Math.Min(bounds.MaxX, rx + 5),
                     Math.Max(bounds.MinY, ry - 5), Math.Min(bounds.MaxY, ry + 5)),
                    1,
                    preferConsistentPatches,
                    preferUniquePatches);
            }

            void AddEdge(int i, int j, TileMatch m, double weight, string kind)
            {
                edges.Add((i, j, m, weight));
                links.Add(kind);
            }

            double minScore = thresholds.Number("map.overlapMinScore", Math.Min(0.48, phaseResponseMin));
            double verticalMinScore = thresholds.Number("map.verticalOverlapMinScore", 0.31);
            double incrementMinScore = thresholds.Number("map.cameraIncrementMinScore", 0.63);
            double refineBelowScore = thresholds.Number("map.overlapRefineBelowScore", 0.76);
            int maxX = (int)(w * 0.42);
            int maxY = (int)(h * 0.57);

            var measuredRows = new List<List<TileMatch>>(rowIds.Count);
            for (int r = 0; r < rowIds.Count; r++)
            {
                var ids = rowIds[r];
                var bounds = r % 2 == 0 ? (-3, maxX, -3, 3) : (-maxX, 3, -3, 3);
                var rowMatches = new List<TileMatch>(Math.Max(0, ids.Length - 1));
                for (int k = 0; k < ids.Length - 1; k++)
                    rowMatches.Add(Measure(ids[k], ids[k + 1], bounds, preferUniquePatches: true));
                measuredRows.Add(rowMatches);
            }

            double? increment = InferCameraIncrement(measuredRows.SelectMany(r => r).ToList(), incrementMinScore);
            var (typicalStep, interiorMultCounts, totalInteriorOnGrid) = ComputeInteriorStepStats(measuredRows, minScore, increment);

            var widths = new List<double>(rowIds.Count);
            var rowX = new double[images.Count];
            var horizEdgeIndex = new Dictionary<(int I, int J), int>();

            for (int r = 0; r < rowIds.Count; r++)
            {
                var ids = rowIds[r];
                var matches = measuredRows[r];
                int dir = r % 2 == 0 ? 1 : -1;
                var rowBounds = dir > 0 ? (-3, maxX, -3, 3) : (-maxX, 3, -3, 3);
                for (int k = 0; k < ids.Length - 1; k++)
                {
                    int i = ids[k], j = ids[k + 1];
                    bool isLastInRow = k == ids.Length - 2;
                    var result = matches[k];
                    if (increment is double inc)
                    {
                        int baseMult = (int)Math.Round(result.Dx / inc);
                        double nominal = baseMult * inc;
                        double drift = Math.Abs(result.Dx - nominal);
                        double gridTol = Math.Max(8.0, inc * 0.14);
                        bool offGrid = dir * result.Dx <= inc * 0.5 || baseMult == 0 || drift > gridTol;
                        bool suspiciousShortInterior = !isLastInRow && typicalStep > 0 && Math.Abs(result.Dx) < typicalStep * 0.55;

                        if (offGrid || suspiciousShortInterior)
                        {
                            var bestCandidate = EvaluateQuantizedCandidates(
                                features[i], features[j], dir, rowBounds, maxX, inc, minScore,
                                isLastInRow, interiorMultCounts, totalInteriorOnGrid, result, stop);
                            if (bestCandidate.Score >= minScore)
                                result = bestCandidate;
                        }
                        else if (result.Score < refineBelowScore)
                        {
                            if (nominal != 0 && drift < inc * 0.38 && (drift > 5.0 || result.Score < minScore))
                            {
                                int rx = (int)Math.Round(nominal);
                                var refined = MatchOverlap(features[i], features[j], (rx - 5, rx + 5, -3, 3), 1, preferConsistentPatches: true);
                                if (refined.Score >= minScore) result = refined;
                            }
                            if (result.Score < minScore)
                            {
                                var bestCandidate = EvaluateQuantizedCandidates(
                                    features[i], features[j], dir, rowBounds, maxX, inc, minScore,
                                    isLastInRow, interiorMultCounts, totalInteriorOnGrid, result, stop);
                                if (bestCandidate.Score >= minScore)
                                    result = bestCandidate;
                            }
                        }
                    }
                    else
                    {
                        bool suspiciousShortInterior = !isLastInRow && typicalStep > 0 && Math.Abs(result.Dx) < typicalStep * 0.55;
                        if (suspiciousShortInterior)
                        {
                            int loStep = (int)Math.Round(typicalStep * 0.55);
                            var motionBounds = dir > 0 ? (loStep, maxX, -3, 3) : (-maxX, -loStep, -3, 3);
                            var predMatch = Measure(i, j, motionBounds, preferUniquePatches: true);
                            if (predMatch.Score >= Math.Max(minScore, result.Score - 0.12))
                                result = predMatch;
                        }
                        if (result.Score < minScore)
                        {
                            var consistent = Measure(i, j, rowBounds, preferConsistentPatches: true);
                            if (consistent.Score > result.Score)
                                result = consistent;
                        }
                    }
                    double weight = result.Score >= minScore ? Math.Max(0.025, result.Score * result.Score) : 0.025;
                    horizEdgeIndex[(i, j)] = edges.Count;
                    AddEdge(i, j, new TileMatch(result.Dx, 0.0, result.Score), weight, "horizontal");
                    rowX[j] = rowX[i] + result.Dx;
                }

                double minRx = ids.Min(id => rowX[id]);
                double maxRx = ids.Max(id => rowX[id]);
                foreach (int id in ids) rowX[id] -= minRx;
                widths.Add(maxRx - minRx);
            }

            RepairAnomalousRowWidths(
                rowIds, widths, rowX, edges, horizEdgeIndex, features,
                Measure, w, maxX, maxY, minScore, verticalMinScore, increment, typicalStep, stop);

            int activeCount = images.Count;

            // Vertical row-to-row registration
            for (int r = 0; r < rowIds.Count - 1; r++)
            {
                var below = rowIds[r];
                var above = rowIds[r + 1];
                var yPairs = new List<(int I, int J, int X)>();
                double rowOffset = rowX[below[^1]] - rowX[above[0]];
                foreach (int j in above)
                {
                    int bestI = below.OrderBy(cand => Math.Abs(rowX[j] + rowOffset - rowX[cand])).First();
                    int rx = (int)Math.Round(rowX[j] + rowOffset - rowX[bestI]);
                    if (Math.Abs(rx) <= w * 0.42) yPairs.Add((bestI, j, rx));
                }
                if (yPairs.Count == 0)
                    throw new InvalidOperationException($"Rows {r} and {r + 1} have no overlap.");

                int sampleN = Math.Min(9, yPairs.Count);
                var sampled = UniqueLinspace(0, yPairs.Count - 1, sampleN);
                var trials = sampled.Select(idx =>
                {
                    var (i, j, rx) = yPairs[idx];
                    return Measure(i, j, (rx - 85, rx + 85, -maxY, 1));
                }).ToList();

                var candidates = trials.Where(m => m.Score >= verticalMinScore && m.Dy < -2.0).ToList();
                if (candidates.Count == 0)
                    throw new InvalidOperationException($"No measurable vertical overlap between rows {r} and {r + 1}.");

                var peak = candidates.OrderByDescending(c =>
                    candidates.Where(m => Math.Abs(m.Dy - c.Dy) <= 9.0).Sum(m => m.Score * m.Score)).First();
                var inliers = candidates.Where(m => Math.Abs(m.Dy - peak.Dy) <= 9.0).ToList();
                double dy = MapSeamCompositor.Median(inliers.Select(m => m.Dy).ToArray());

                if (inliers.Count < Math.Min(2, trials.Count))
                    throw new InvalidOperationException($"Vertical overlap in rows {r}/{r + 1} has no agreement.");

                double medScore = MapSeamCompositor.Median(inliers.Select(m => m.Score).ToArray());
                AddEdge(below[^1], above[0], new TileMatch(0.0, dy, medScore), 4.0, "turn");
                if (Math.Abs(widths[r] - widths[r + 1]) <= 25.0)
                    AddEdge(below[0], above[^1], new TileMatch(0.0, dy, 1.0), 0.5, "boundary");

                int ry = (int)Math.Round(dy);
                foreach (var (i, j, rx) in yPairs)
                {
                    var crossBounds = (rx - 75, rx + 75, ry - 9, ry + 9);
                    var res = Measure(i, j, crossBounds);
                    if (!(res.Score >= minScore && Math.Abs(res.Dy - dy) < 5.5))
                    {
                        var consistent = Measure(i, j, crossBounds, preferConsistentPatches: true);
                        if (consistent.Score >= minScore && Math.Abs(consistent.Dy - dy) < 5.5)
                            res = consistent;
                    }
                    if (res.Score >= minScore && Math.Abs(res.Dy - dy) < 5.5)
                        AddEdge(i, j, new TileMatch(res.Dx, dy, res.Score), res.Score * res.Score, "cross-row");
                }
            }

            stop.ThrowIfCancellationRequested();
            var (positions, residuals) = SolvePositions(activeCount, edges);
            bool anyRejected = false;
            var filteredEdges = new List<(int, int, TileMatch, double)>(edges.Count);
            var filteredLinks = new List<string>(links.Count);

            var strongCrossCount = new int[activeCount];
            for (int e = 0; e < edges.Count; e++)
            {
                if (links[e] is "cross-row" or "turn" && residuals[e] <= 7.0)
                {
                    strongCrossCount[edges[e].I]++;
                    strongCrossCount[edges[e].J]++;
                }
            }

            for (int e = 0; e < edges.Count; e++)
            {
                if (links[e] == "cross-row" && residuals[e] > 7.0)
                {
                    anyRejected = true;
                    continue;
                }
                if (links[e] == "horizontal" && residuals[e] > 12.0 &&
                    strongCrossCount[edges[e].I] >= 1 && strongCrossCount[edges[e].J] >= 1)
                {
                    var (ei, ej, _, _) = edges[e];
                    int solvedDx = (int)Math.Round(positions[ej, 0] - positions[ei, 0]);
                    if (Math.Abs(solvedDx) <= maxX)
                    {
                        var recheck = MatchOverlap(
                            features[ei], features[ej],
                            (solvedDx - 8, solvedDx + 8, -3, 3), 1, preferConsistentPatches: true);
                        if (recheck.Score >= minScore)
                        {
                            filteredEdges.Add((ei, ej, new TileMatch(recheck.Dx, 0.0, recheck.Score), Math.Max(0.025, recheck.Score * recheck.Score)));
                            filteredLinks.Add(links[e]);
                            anyRejected = true;
                            continue;
                        }
                    }
                    anyRejected = true;
                    continue;
                }
                filteredEdges.Add(edges[e]);
                filteredLinks.Add(links[e]);
            }
            if (anyRejected)
            {
                edges = filteredEdges;
                links = filteredLinks;
                (positions, residuals) = SolvePositions(activeCount, edges);
            }

            var visited = ConnectedTiles(activeCount, edges, links, residuals, minScore);
            if (visited.Count != activeCount)
            {
                int firstRecovery = edges.Count;
                double floor = thresholds.Number("map.cloudRecoveryMinScore", Math.Min(0.32, minScore * 0.7));
                RecoverCloudTiles(rowIds, features, visited, positions, floor, AddEdge, stop);
                if (edges.Count > firstRecovery)
                {
                    (positions, residuals) = SolvePositions(activeCount, edges);
                    visited = ConnectedTiles(activeCount, edges, links, residuals, minScore, firstRecovery);
                }
                if (visited.Count != activeCount)
                {
                    var missing = Enumerable.Range(0, activeCount).Where(id => !visited.Contains(id));
                    throw new InvalidOperationException($"MapAlignmentDisconnected: {string.Join(",", missing)}");
                }
            }

            // Release feature pyramids before compositing to save RAM
            foreach (var f in features) f.Dispose();
            foreach (var hf in half) hf.Dispose();
            features.Clear();
            half.Clear();

            var origins = new (int X, int Y)[activeCount];
            int minOx = int.MaxValue, minOy = int.MaxValue;
            for (int k = 0; k < activeCount; k++)
            {
                int ox = (int)Math.Round(positions[k, 0]);
                int oy = (int)Math.Round(positions[k, 1]);
                origins[k] = (ox, oy);
                if (ox < minOx) minOx = ox;
                if (oy < minOy) minOy = oy;
            }
            for (int k = 0; k < activeCount; k++)
                origins[k] = (origins[k].X - minOx, origins[k].Y - minOy);

            var pairs = new List<(int I, int J)>();
            for (int e = 0; e < edges.Count; e++)
            {
                if (links[e] != "boundary" && residuals[e] < 7.0)
                    pairs.Add((edges[e].I, edges[e].J));
            }

            if (valid is not null) FillObstructions(images, origins, rowIds, valid, invalid, stop);
            var (canvas, mask) = MapSeamCompositor.CompositeRows(images, origins, rowIds, pairs, stop, thresholds);
            using (canvas)
            using (mask)
            {
                var (x1, y1, x2, y2) = LargestValidRect(mask);
                // Crop by geometric coverage before subtracting the blind southwest corner.
                if (valid is not null) ApplyTileCoverage(canvas, mask, origins, valid);
                var cropRect = new Rect(x1, y1, x2 - x1, y2 - y1);
                using var croppedCanvas = new Mat(canvas, cropRect);
                using var croppedMask = new Mat(mask, cropRect);

                double medRes = residuals.Length > 0 ? MapSeamCompositor.Median((double[])residuals.Clone()) : 0.0;
                var horiz = new List<double>();
                var vert = new List<double>();
                var regEdges = new List<RegistrationEdge>(edges.Count);
                for (int e = 0; e < edges.Count; e++)
                {
                    var (i, j, m, _) = edges[e];
                    if (links[e] == "horizontal") horiz.Add(Math.Abs(m.Dx));
                    else if (links[e] == "turn") vert.Add(Math.Abs(m.Dy));
                    regEdges.Add(new RegistrationEdge(i, j, links[e], m.Dx, m.Dy, m.Score, residuals[e]));
                }

                var posArray = new double[activeCount][];
                for (int k = 0; k < activeCount; k++) posArray[k] = [positions[k, 0], positions[k, 1]];


                var summary = new RegistrationSummary(
                    GlobalDx: horiz.Count > 0 ? Math.Round(MapSeamCompositor.Median([.. horiz]), 2) : 0.0,
                    GlobalDy: vert.Count > 0 ? Math.Round(MapSeamCompositor.Median([.. vert]), 2) : 0.0,
                    ProjectionSlope: projection,
                    MedianResidualPx: Math.Round(medRes, 3),
                    TileWidth: w,
                    TileHeight: h,
                    CropBox: [x1, y1, x2, y2],
                    Positions: posArray,
                    RowIds: [.. rowIds],
                    ExcludedOceanFringeTiles: [.. excluded],
                    CameraIncrementPx: increment,
                    Edges: regEdges);

                return (croppedCanvas.Clone(), croppedMask.Clone(), summary);
            }
        }
        finally
        {
            foreach (var im in images) im.Dispose();
            foreach (var f in features) f.Dispose();
            foreach (var hf in half) hf.Dispose();
        }
    }
}
