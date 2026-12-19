using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.MapScanner;

public static partial class MapBundleStitcher
{
    private static HashSet<int> ConnectedTiles(int count,
        IReadOnlyList<(int I, int J, TileMatch Match, double Weight)> edges, IReadOnlyList<string> links,
        double[] residuals, double minScore, int firstRecovery = int.MaxValue)
    {
        var verified = Enumerable.Range(0, count).Select(_ => new List<int>()).ToArray();
        for (int e = 0; e < edges.Count; e++)
        {
            var (i, j, match, _) = edges[e];
            if (links[e] == "boundary" || residuals[e] > 7) continue;
            // A weak original edge must never become verified solely because a different tile recovered.
            if (links[e] != "turn" && match.Score < minScore && (e < firstRecovery || residuals[e] > 5)) continue;
            verified[i].Add(j);
            verified[j].Add(i);
        }

        var visited = new HashSet<int> { 0 };
        var pending = new Stack<int>();
        pending.Push(0);
        while (pending.TryPop(out int current))
            foreach (int neighbor in verified[current])
                if (visited.Add(neighbor)) pending.Push(neighbor);
        return visited;
    }

    private static void RecoverCloudTiles(List<int[]> rowIds, List<Mat> features, HashSet<int> visited,
        double[,] positions, double recoveryMinScore, Action<int, int, TileMatch, double, string> addEdge,
        CancellationToken stop)
    {
        int activeCount = positions.GetLength(0);
        int w = features[0].Cols, h = features[0].Rows;
        var tileToRow = new int[activeCount];
        for (int r = 0; r < rowIds.Count; r++)
            foreach (int id in rowIds[r]) tileToRow[id] = r;

        var unvisitedList = Enumerable.Range(0, activeCount).Where(id => !visited.Contains(id)).ToList();
        foreach (int u in unvisitedList)
        {
            int ur = tileToRow[u];
            for (int dr = -1; dr <= 1; dr++)
            {
                int nr = ur + dr;
                if (nr < 0 || nr >= rowIds.Count) continue;
                foreach (int nb in rowIds[nr])
                {
                    if (nb == u || !visited.Contains(nb)) continue;
                    stop.ThrowIfCancellationRequested();
                    double estDx = positions[u, 0] - positions[nb, 0];
                    double estDy = positions[u, 1] - positions[nb, 1];
                    if (Math.Abs(estDx) > w * 0.55 || Math.Abs(estDy) > h * 0.65)
                        continue;

                    int rx = (int)Math.Round(estDx);
                    int ry = (int)Math.Round(estDy);
                    int yWin = dr == 0 ? 3 : 6;
                    var rec = MatchOverlap(
                        features[nb], features[u],
                        (rx - 14, rx + 14, ry - yWin, ry + yWin),
                        1,
                        preferConsistentPatches: true);
                    double ex = rec.Dx - estDx;
                    double ey = rec.Dy - estDy;
                    double err = Math.Sqrt(ex * ex + ey * ey);
                    if (rec.Score >= recoveryMinScore && err <= 6.0)
                    {
                        string kind = dr == 0 ? "horizontal" : "cross-row";
                        addEdge(nb, u, new TileMatch(rec.Dx, dr == 0 ? 0.0 : rec.Dy, rec.Score), Math.Max(0.05, rec.Score * rec.Score), kind);
                    }
                }
            }
        }
    }
}
