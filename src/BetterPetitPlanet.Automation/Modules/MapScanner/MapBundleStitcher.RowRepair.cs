using System.Diagnostics;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.MapScanner;

public static partial class MapBundleStitcher
{
    private static (double TypicalStep, Dictionary<int, int> InteriorMultCounts, int TotalInteriorOnGrid)
        ComputeInteriorStepStats(IReadOnlyList<List<TileMatch>> measuredRows, double minScore, double? increment)
    {
        var interiorShifts = new List<double>();
        for (int r = 0; r < measuredRows.Count; r++)
        {
            var rowMatches = measuredRows[r];
            int interiorEnd = Math.Max(0, rowMatches.Count - 1);
            for (int k = 0; k < interiorEnd; k++)
            {
                if (rowMatches[k].Score >= minScore && Math.Abs(rowMatches[k].Dx) > 4.0)
                    interiorShifts.Add(Math.Abs(rowMatches[k].Dx));
            }
        }

        double typicalStep = interiorShifts.Count >= 6
            ? MapSeamCompositor.Median([.. interiorShifts])
            : 0.0;

        var interiorMultCounts = new Dictionary<int, int>();
        int totalInteriorOnGrid = 0;
        if (increment is double incForStats && interiorShifts.Count >= 6)
        {
            foreach (double s in interiorShifts)
            {
                int m = (int)Math.Round(s / incForStats);
                if (m > 0 && Math.Abs(s - m * incForStats) <= Math.Max(8.0, incForStats * 0.14))
                {
                    interiorMultCounts[m] = interiorMultCounts.GetValueOrDefault(m) + 1;
                    totalInteriorOnGrid++;
                }
            }
        }

        return (typicalStep, interiorMultCounts, totalInteriorOnGrid);
    }

    private static TileMatch EvaluateQuantizedCandidates(
        Mat featureI,
        Mat featureJ,
        int dir,
        (int MinX, int MaxX, int MinY, int MaxY) rowBounds,
        int maxX,
        double inc,
        double minScore,
        bool isLastInRow,
        Dictionary<int, int> interiorMultCounts,
        int totalInteriorOnGrid,
        TileMatch fallback,
        CancellationToken stop)
    {
        int maxMult = Math.Max(1, (int)Math.Floor(maxX / inc));
        var bestCand = fallback;
        double bestRank = double.NegativeInfinity;

        for (int mult = 1; mult <= maxMult; mult++)
        {
            stop.ThrowIfCancellationRequested();
            int rx = (int)Math.Round(dir * mult * inc);
            if (rx < rowBounds.MinX || rx > rowBounds.MaxX)
                continue;

            var narrowBounds = (Math.Max(rowBounds.MinX, rx - 6), Math.Min(rowBounds.MaxX, rx + 6), -3, 3);
            var candStd = MatchOverlap(featureI, featureJ, narrowBounds, 1, preferConsistentPatches: false);
            var candCon = MatchOverlap(featureI, featureJ, narrowBounds, 1, preferConsistentPatches: true);
            var cand = candCon.Score > candStd.Score ? candCon : candStd;
            if (cand.Score < minScore * 0.75)
                continue;

            double prior = 0.0;
            if (!isLastInRow && totalInteriorOnGrid >= 10)
            {
                double freq = interiorMultCounts.GetValueOrDefault(mult) / (double)totalInteriorOnGrid;
                prior = freq >= 0.10 ? 0.045 : (freq >= 0.03 ? 0.015 : -0.04);
            }
            double rank = cand.Score + prior;
            if (rank > bestRank)
            {
                bestRank = rank;
                bestCand = cand;
            }
        }

        return bestCand;
    }

    private static void RepairAnomalousRowWidths(
        IReadOnlyList<int[]> rowIds,
        List<double> widths,
        double[] rowX,
        List<(int I, int J, TileMatch Match, double Weight)> edges,
        Dictionary<(int I, int J), int> horizEdgeIndex,
        IReadOnlyList<Mat> features,
        Func<int, int, (int MinX, int MaxX, int MinY, int MaxY), bool, bool, TileMatch> measure,
        int tileW,
        int maxX,
        int maxY,
        double minScore,
        double verticalMinScore,
        double? increment,
        double typicalStep,
        CancellationToken stop)
    {
        if (rowIds.Count < 3)
            return;
        double medWidth = MapSeamCompositor.Median([.. widths]);
        if (medWidth < tileW * 0.5)
            return;

        double widthTol = increment is double incVal
            ? Math.Max(25.0, incVal * 0.45)
            : Math.Max(30.0, typicalStep > 0 ? typicalStep * 0.25 : 40.0);

        var healthy = new bool[rowIds.Count];
        int healthyCount = 0;
        for (int r = 0; r < rowIds.Count; r++)
        {
            healthy[r] = Math.Abs(widths[r] - medWidth) <= widthTol;
            if (healthy[r])
                healthyCount++;
        }
        if (healthyCount < 2 || healthyCount == rowIds.Count)
            return;

        for (int pass = 0; pass < 3; pass++)
        {
            bool repairedAny = false;
            for (int r = 0; r < rowIds.Count; r++)
            {
                stop.ThrowIfCancellationRequested();
                if (healthy[r])
                    continue;
                int refRow = r > 0 && healthy[r - 1] ? r - 1
                    : (r + 1 < rowIds.Count && healthy[r + 1] ? r + 1 : -1);
                if (refRow < 0)
                    continue;

                var ids = rowIds[r];
                var refIds = rowIds[refRow];
                if (ids.Length < 3 || refIds.Length < 2)
                    continue;

                bool refBelow = refRow < r;
                int dir = r % 2 == 0 ? 1 : -1;
                double startX = dir > 0 ? 0.0 : medWidth;
                double endX = dir > 0 ? medWidth : 0.0;

                int anchorR = refBelow ? ids[0] : ids[^1];
                int anchorRef = refBelow ? refIds[^1] : refIds[0];
                var dyBounds = refBelow ? (-90, 90, -maxY, 1) : (-90, 90, -1, maxY);
                var dyTrials = new List<TileMatch>();
                var endSample = measure(anchorRef, anchorR, dyBounds, false, true);
                if (endSample.Score >= verticalMinScore && (refBelow ? endSample.Dy < -2.0 : endSample.Dy > 2.0))
                    dyTrials.Add(endSample);

                int oppR = refBelow ? ids[^1] : ids[0];
                int oppRef = refBelow ? refIds[0] : refIds[^1];
                var oppSample = measure(oppRef, oppR, dyBounds, false, true);
                if (oppSample.Score >= verticalMinScore && (refBelow ? oppSample.Dy < -2.0 : oppSample.Dy > 2.0))
                    dyTrials.Add(oppSample);

                if (dyTrials.Count == 0)
                    continue;
                double dy = dyTrials.OrderByDescending(t => t.Score).First().Dy;
                int ry = (int)Math.Round(dy);

                var anchoredX = new double?[ids.Length];
                anchoredX[0] = startX;
                anchoredX[^1] = endX;

                double avgStep = (endX - startX) / Math.Max(1, ids.Length - 1);
                int searchHalfX = Math.Clamp((int)Math.Round(Math.Max(140.0, Math.Abs(avgStep) * 0.95)), 120, maxX);

                for (int k = 1; k < ids.Length - 1; k++)
                {
                    stop.ThrowIfCancellationRequested();
                    double predX = startX + avgStep * k;
                    int bestRef = refIds.OrderBy(cand => Math.Abs(predX - rowX[cand])).First();
                    int estDx = (int)Math.Round(predX - rowX[bestRef]);
                    int loX = Math.Max(-maxX, estDx - searchHalfX);
                    int hiX = Math.Min(maxX, estDx + searchHalfX);
                    if (hiX - loX < 16)
                        continue;

                    var cross = measure(bestRef, ids[k], (loX, hiX, ry - 9, ry + 9), false, true);
                    if (!(cross.Score >= minScore && Math.Abs(cross.Dy - dy) < 5.5))
                    {
                        var con = measure(bestRef, ids[k], (loX, hiX, ry - 9, ry + 9), true, false);
                        if (con.Score >= minScore && Math.Abs(con.Dy - dy) < 5.5)
                            cross = con;
                    }
                    if (cross.Score >= minScore && Math.Abs(cross.Dy - dy) < 5.5)
                    {
                        double candidateX = rowX[bestRef] + cross.Dx;
                        if (candidateX >= -40.0 && candidateX <= medWidth + 40.0)
                            anchoredX[k] = candidateX;
                    }
                }

                var anchors = new List<int> { 0 };
                double lastA = startX;
                for (int k = 1; k < ids.Length - 1; k++)
                {
                    if (anchoredX[k] is not double ax)
                        continue;
                    double deltaFromLast = dir * (ax - lastA);
                    double deltaToEnd = dir * (endX - ax);
                    if (deltaFromLast > 20.0 && deltaToEnd > 20.0)
                    {
                        anchors.Add(k);
                        lastA = ax;
                    }
                }
                anchors.Add(ids.Length - 1);

                bool changedRow = false;
                for (int ai = 0; ai < anchors.Count - 1; ai++)
                {
                    int a = anchors[ai];
                    int b = anchors[ai + 1];
                    double targetSpan = anchoredX[b]!.Value - anchoredX[a]!.Value;
                    double curSpan = 0.0;
                    for (int k = a; k < b; k++)
                        curSpan += edges[horizEdgeIndex[(ids[k], ids[k + 1])]].Match.Dx;

                    if (Math.Abs(curSpan - targetSpan) <= 14.0)
                        continue;

                    int segCount = b - a;
                    if (increment is double inc && segCount >= 1)
                    {
                        int totalMults = (int)Math.Round(Math.Abs(targetSpan) / inc);
                        int maxMult = Math.Max(1, (int)Math.Floor(maxX / inc));
                        if (totalMults >= segCount && totalMults <= segCount * maxMult)
                        {
                            changedRow |= SolveIntervalQuantizedDP(
                                ids, a, segCount, dir, totalMults, maxMult, inc, maxX, minScore,
                                features, edges, horizEdgeIndex, stop);
                        }
                    }
                    else
                    {
                        double expectedDx = targetSpan / segCount;
                        int ex = (int)Math.Round(expectedDx);
                        int win = Math.Max(14, (int)Math.Round(Math.Abs(expectedDx) * 0.25));
                        for (int s = 0; s < segCount; s++)
                        {
                            int ei = ids[a + s], ej = ids[a + s + 1];
                            int edgeIdx = horizEdgeIndex[(ei, ej)];
                            var nb = (Math.Max(-maxX, ex - win), Math.Min(maxX, ex + win), -3, 3);
                            var rec = measure(ei, ej, nb, false, true);
                            if (rec.Score < minScore)
                            {
                                var con = measure(ei, ej, nb, true, false);
                                if (con.Score > rec.Score)
                                    rec = con;
                            }
                            double dx = rec.Score >= minScore * 0.5 ? rec.Dx : expectedDx;
                            double sc = Math.Max(rec.Score, minScore);
                            edges[edgeIdx] = (ei, ej, new TileMatch(dx, 0.0, sc), Math.Max(0.025, sc * sc));
                        }
                        changedRow = true;
                    }
                }

                if (changedRow)
                {
                    double oldWidth = widths[r];
                    rowX[ids[0]] = 0.0;
                    for (int k = 0; k < ids.Length - 1; k++)
                        rowX[ids[k + 1]] = rowX[ids[k]] + edges[horizEdgeIndex[(ids[k], ids[k + 1])]].Match.Dx;
                    double minRx = ids.Min(id => rowX[id]);
                    double maxRx = ids.Max(id => rowX[id]);
                    foreach (int id in ids)
                        rowX[id] -= minRx;
                    widths[r] = maxRx - minRx;
                    healthy[r] = Math.Abs(widths[r] - medWidth) <= widthTol;
                    repairedAny = true;
                    Trace.TraceInformation("MapStitcherRowRepaired Row={0} RefRow={1} OldWidth={2:F1} NewWidth={3:F1} Median={4:F1}",
                        r, refRow, oldWidth, widths[r], medWidth);
                }
            }
            if (!repairedAny)
                break;
        }
    }

    private static bool SolveIntervalQuantizedDP(
        int[] ids,
        int a,
        int segCount,
        int dir,
        int totalMults,
        int maxMult,
        double inc,
        int maxX,
        double minScore,
        IReadOnlyList<Mat> features,
        List<(int I, int J, TileMatch Match, double Weight)> edges,
        Dictionary<(int I, int J), int> horizEdgeIndex,
        CancellationToken stop)
    {
        var candMatches = new TileMatch[segCount, maxMult + 1];
        var candValid = new bool[segCount, maxMult + 1];
        for (int s = 0; s < segCount; s++)
        {
            int ei = ids[a + s], ej = ids[a + s + 1];
            for (int m = 1; m <= maxMult; m++)
            {
                stop.ThrowIfCancellationRequested();
                int rx = (int)Math.Round(dir * m * inc);
                if (Math.Abs(rx) > maxX)
                    continue;
                var nb = (Math.Max(-maxX, rx - 6), Math.Min(maxX, rx + 6), -3, 3);
                var c1 = MatchOverlap(features[ei], features[ej], nb, 1, preferConsistentPatches: false);
                var c2 = MatchOverlap(features[ei], features[ej], nb, 1, preferConsistentPatches: true);
                candMatches[s, m] = c2.Score > c1.Score ? c2 : c1;
                candValid[s, m] = true;
            }
        }

        var dp = new double[segCount + 1, totalMults + 1];
        var parent = new int[segCount + 1, totalMults + 1];
        for (int s = 0; s <= segCount; s++)
            for (int t = 0; t <= totalMults; t++)
                dp[s, t] = double.NegativeInfinity;
        dp[0, 0] = 0.0;

        for (int s = 0; s < segCount; s++)
        {
            for (int t = s; t <= totalMults; t++)
            {
                if (double.IsNegativeInfinity(dp[s, t]))
                    continue;
                for (int m = 1; m <= maxMult && t + m <= totalMults; m++)
                {
                    if (!candValid[s, m])
                        continue;
                    double score = dp[s, t] + candMatches[s, m].Score;
                    if (score > dp[s + 1, t + m])
                    {
                        dp[s + 1, t + m] = score;
                        parent[s + 1, t + m] = m;
                    }
                }
            }
        }

        if (double.IsNegativeInfinity(dp[segCount, totalMults]))
            return false;

        var chosen = new int[segCount];
        int rem = totalMults;
        for (int s = segCount - 1; s >= 0; s--)
        {
            chosen[s] = parent[s + 1, rem];
            rem -= chosen[s];
        }

        for (int s = 0; s < segCount; s++)
        {
            int ei = ids[a + s], ej = ids[a + s + 1];
            int edgeIdx = horizEdgeIndex[(ei, ej)];
            var mMatch = candMatches[s, chosen[s]];
            double dx = mMatch.Score >= minScore * 0.5 ? mMatch.Dx : dir * chosen[s] * inc;
            double sc = Math.Max(mMatch.Score, minScore);
            edges[edgeIdx] = (ei, ej, new TileMatch(dx, 0.0, sc), Math.Max(0.025, sc * sc));
        }
        return true;
    }
}
