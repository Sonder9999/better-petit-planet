using BetterPetitPlanet.Perception;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.MapScanner;

/// <summary>
/// Recovers discrete terrain elevation tiers (Layer 1/2/3) from visible cliff crests
/// using beach-grounded seeding and shadow-penalized Dijkstra propagation.
/// </summary>
public static class MapElevationEstimator
{
    public static bool[,] DetectCliffCrests(
        Mat hsvFull,
        int cellPx,
        int rows,
        int cols,
        Mat? validMask,
        Mat? excludeMask,
        VisionThresholds? thresholds = null)
    {
        var crests = new bool[rows, cols];
        if (rows < 3 || cols < 3 || cellPx < 4) return crests;

        int h = rows * cellPx;
        int w = cols * cellPx;
        using var hsv = new Mat(hsvFull, new Rect(0, 0, w, h));

        using var earth = new Mat();
        InRange("map.cliffEarth", new(4, 25, 28), new(34, 255, 160), earth);
        if (validMask is not null)
        {
            using var vmSub = new Mat(validMask, new Rect(0, 0, w, h));
            using var invalid = vmSub.Equals(0);
            using var invalidMask = invalid.ToMat();
            earth.SetTo(Scalar.All(0), invalidMask);
        }
        if (excludeMask is not null)
        {
            using var exSub = new Mat(excludeMask, new Rect(0, 0, w, h));
            using var excluded = exSub.GreaterThan(0);
            using var excludedMask = excluded.ToMat();
            earth.SetTo(Scalar.All(0), excludedMask);
        }

        using var openKernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(Math.Max(2, cellPx / 2), 1));
        Cv2.MorphologyEx(earth, earth, MorphTypes.Open, openKernel);

        var sampleSize = new Size(Math.Max(1, cellPx / 4), Math.Max(1, cellPx / 3));
        using var grassRaw = new Mat();
        using var grass = new Mat();
        InRange("map.cliffGrass", new(34, 45, 100), new(84, 230, 255), grassRaw);
        Cv2.BoxFilter(grassRaw, grass, -1, sampleSize);

        using var shadowRaw = new Mat();
        using var shadowBox = new Mat();
        using var shadow = new Mat();
        InRange("map.cliffShadow", new(0, 0, 0), new(179, 255, 115), shadowRaw);
        Cv2.BoxFilter(shadowRaw, shadowBox, -1, sampleSize);
        using var dilateKernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(1, cellPx + 1));
        Cv2.Dilate(shadowBox, shadow, dilateKernel);

        int near = Math.Max(1, cellPx / 4);
        int far = Math.Max(near + 1, cellPx / 2);
        int below = Math.Max(1, 3 * cellPx / 4);
        int bandH = h - below - far;
        if (bandH <= 0) return crests;

        int quarter = cellPx / 4;
        int spanX = Math.Max(1, cellPx - 2 * quarter);
        var votes = new float[bandH, cols];

        unsafe
        {
            byte* ePtr = earth.DataPointer;
            byte* gPtr = grass.DataPointer;
            byte* sPtr = shadow.DataPointer;
            long eStep = earth.Step();
            long gStep = grass.Step();
            long sStep = shadow.Step();

            for (int y = 0; y < bandH; y++)
            {
                byte* eRow = ePtr + (far + y) * eStep;
                byte* gNearRow = gPtr + (far - near + y) * gStep;
                byte* gFarRow = gPtr + y * gStep;
                byte* sBelowRow = sPtr + (far + below + y) * sStep;

                for (int c = 0; c < cols; c++)
                {
                    int xStart = c * cellPx + quarter;
                    int hits = 0;
                    for (int dx = 0; dx < spanX; dx++)
                    {
                        int x = xStart + dx;
                        if (eRow[x] > 0 && (gNearRow[x] >= 155 || gFarRow[x] >= 155) && sBelowRow[x] >= 140)
                            hits++;
                    }
                    votes[y, c] = hits / (float)spanX;
                }
            }
        }

        double maxGap = cellPx * 1.35;
        for (int c = 0; c < cols; c++)
        {
            var candidates = new List<int>();
            for (int y = 0; y < bandH; y++)
            {
                if (votes[y, c] >= 0.40f) candidates.Add(y);
            }
            if (candidates.Count == 0) continue;

            int grpStart = 0;
            for (int idx = 1; idx <= candidates.Count; idx++)
            {
                if (idx == candidates.Count || candidates[idx] - candidates[idx - 1] > maxGap)
                {
                    float maxScore = 0f;
                    for (int k = grpStart; k < idx; k++)
                        if (votes[candidates[k], c] > maxScore) maxScore = votes[candidates[k], c];
                    float thresh = maxScore * 0.70f;
                    int lip = candidates[grpStart] + far;
                    for (int k = grpStart; k < idx; k++)
                    {
                        if (votes[candidates[k], c] >= thresh)
                        {
                            lip = candidates[k] + far;
                            break;
                        }
                    }
                    int r = Math.Min(rows - 1, (lip + cellPx / 2) / cellPx);
                    if (r > 0) crests[r, c] = true;
                    grpStart = idx;
                }
            }
        }

        // Corroborate crests across neighboring columns
        using var crestMat = new Mat(rows, cols, MatType.CV_8UC1);
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
                crestMat.Set(r, c, crests[r, c] ? (byte)1 : (byte)0);

        using var vKernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(1, 5));
        using var aligned = new Mat();
        Cv2.Dilate(crestMat, aligned, vKernel);
        using var nearby = new Mat();
        Cv2.BoxFilter(aligned, nearby, MatType.CV_16UC1, new Size(5, 1), normalize: false, borderType: BorderTypes.Constant);

        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
                crests[r, c] = crests[r, c] && nearby.Get<ushort>(r, c) >= 3;

        // Bridge 1-column gaps along stair-stepped rims
        for (int r = 1; r < rows; r++)
        {
            for (int c = 0; c < cols - 2; c++)
            {
                if (!crests[r, c]) continue;
                int start = Math.Max(1, r - 2);
                int stop = Math.Min(rows, r + 3);
                bool hasMid = false;
                for (int y = start; y < stop; y++)
                    if (crests[y, c + 1]) { hasMid = true; break; }
                if (hasMid) continue;

                int bestRight = -1;
                int bestDist = int.MaxValue;
                for (int y = start; y < stop; y++)
                {
                    if (crests[y, c + 2] && Math.Abs(y - r) < bestDist)
                    {
                        bestDist = Math.Abs(y - r);
                        bestRight = y;
                    }
                }
                if (bestRight >= 0) crests[(r + bestRight) / 2, c + 1] = true;
            }
        }

        return crests;

        void InRange(string key, Scalar lower, Scalar upper, Mat mask)
        {
            var range = (thresholds ?? VisionThresholds.Empty).Color(key, lower, upper);
            Cv2.InRange(hsv, range.Lower, range.Upper, mask);
        }
    }

    public static (int[,] Elevation, bool[,] ShadowFills) EstimateElevation(
        int[,] terrain,
        bool[,] crests,
        float[,] shade,
        bool[,] beach)
    {
        int rows = terrain.GetLength(0);
        int cols = terrain.GetLength(1);
        var land = new bool[rows, cols];
        var shadowFills = new bool[rows, cols];
        bool anyCrest = false;

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                int t = terrain[r, c];
                land[r, c] = t is 3 or 4 or 6;
                if (crests[r, c]) anyCrest = true;
            }
        }

        var elevation = new int[rows, cols];
        if (!anyCrest)
        {
            for (int r = 0; r < rows; r++)
                for (int c = 0; c < cols; c++)
                    elevation[r, c] = land[r, c] ? 1 : 0;
            return (elevation, shadowFills);
        }

        var seeds = new List<(int Cost, int Tier, int R, int C)>();
        var relativeSeeds = new List<(int Cost, int Tier, int R, int C)>();

        for (int c = 0; c < cols; c++)
        {
            var shoreBelow = new int[rows];
            int nextShore = -1;
            for (int r = rows - 1; r >= 0; r--)
            {
                if (!land[r, c]) nextShore = beach[r, c] ? r : -1;
                shoreBelow[r] = nextShore;
            }

            int tier = 1;
            bool grounded = false;
            int previousCrest = rows;

            for (int r = rows - 1; r >= 1; r--)
            {
                if (!crests[r, c] || !land[r - 1, c]) continue;

                int below = r;
                int limit = Math.Min(previousCrest, r + 4);
                while (below < limit && shade[below, c] >= 0.55f && (terrain[below, c] is 0 or 3 or 4 or 6))
                    below++;
                if (below >= limit) continue;

                if (beach[below, c])
                {
                    seeds.Add((1, 2, r - 1, c));
                    grounded = true;
                    tier = 2;
                    previousCrest = r;
                    continue;
                }

                bool visibleSurface = land[below, c] && shade[below, c] < 0.55f;
                if (!visibleSurface) continue;

                bool continuous = previousCrest < rows;
                if (continuous)
                {
                    for (int y = below; y < previousCrest; y++)
                        if (!land[y, c]) { continuous = false; break; }
                }
                if (!continuous)
                {
                    tier = 1;
                    grounded = shoreBelow[below] >= 0;
                }

                var list = grounded ? seeds : relativeSeeds;
                list.Add((0, tier, below, c));
                tier = Math.Min(tier + 1, 3);
                list.Add((0, tier, r - 1, c));

                for (int y = r; y < below; y++)
                    if (!land[y, c]) shadowFills[y, c] = true;
                previousCrest = r;
            }
        }

        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
            {
                if (shadowFills[r, c]) land[r, c] = true;
                elevation[r, c] = land[r, c] ? 1 : 0;
            }

        // Connected components on land
        using var landMat = new Mat(rows, cols, MatType.CV_8UC1);
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
                landMat.Set(r, c, land[r, c] ? (byte)1 : (byte)0);

        using var components = new Mat();
        Cv2.ConnectedComponents(landMat, components, PixelConnectivity.Connectivity4);
        var groundedComponents = new HashSet<int>();
        foreach (var (_, _, r, c) in seeds) groundedComponents.Add(components.Get<int>(r, c));
        foreach (var s in relativeSeeds)
        {
            if (!groundedComponents.Contains(components.Get<int>(s.R, s.C)))
                seeds.Add(s);
        }

        // Corroborate tier-3 seeds
        using var upper = new Mat(rows, cols, MatType.CV_8UC1, Scalar.All(0));
        foreach (var (_, tier, r, c) in seeds)
            if (tier == 3) upper.Set(r, c, (byte)1);
        using var k7 = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(1, 7));
        using var alignedUpper = new Mat();
        Cv2.Dilate(upper, alignedUpper, k7);
        using var support = new Mat();
        Cv2.BoxFilter(alignedUpper, support, MatType.CV_16UC1, new Size(9, 1), normalize: false, borderType: BorderTypes.Constant);

        for (int i = 0; i < seeds.Count; i++)
        {
            var (cost, tier, r, c) = seeds[i];
            if (tier == 3 && support.Get<ushort>(r, c) < 2)
                seeds[i] = (cost, 2, r, c);
        }

        // South-facing beach anchor seeds
        for (int r = 0; r < rows - 1; r++)
            for (int c = 0; c < cols; c++)
                if (land[r, c] && beach[r + 1, c])
                    seeds.Add((3, 1, r, c));

        // Side crests between staircase treads
        var sideCrests = new bool[rows, cols - 1];
        for (int r = 1; r < rows; r++)
        {
            for (int c = 0; c < cols - 1; c++)
            {
                if (!crests[r, c]) continue;
                int lo = Math.Max(1, r - 2);
                int hi = Math.Min(rows, r + 3);
                for (int other = lo; other < hi; other++)
                {
                    if (!crests[other, c + 1]) continue;
                    int yStart = Math.Min(r, other);
                    int yEnd = Math.Max(r, other);
                    for (int y = yStart; y < yEnd; y++) sideCrests[y, c] = true;
                }
            }
        }

        // Dijkstra propagation
        var distance = new double[rows, cols];
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
                distance[r, c] = double.PositiveInfinity;

        seeds.Sort((a, b) =>
        {
            int cmp = a.Cost.CompareTo(b.Cost);
            if (cmp != 0) return cmp;
            cmp = a.Tier.CompareTo(b.Tier);
            if (cmp != 0) return cmp;
            cmp = a.R.CompareTo(b.R);
            return cmp != 0 ? cmp : a.C.CompareTo(b.C);
        });

        var pq = new PriorityQueue<(double Cost, int Tier, int R, int C), double>();
        foreach (var (cost, tier, r, c) in seeds)
        {
            if (land[r, c] && cost < distance[r, c])
            {
                distance[r, c] = cost;
                elevation[r, c] = tier;
                pq.Enqueue((cost, tier, r, c), cost);
            }
        }

        ReadOnlySpan<(int Dy, int Dx)> dirs = [(-1, 0), (1, 0), (0, -1), (0, 1)];
        while (pq.TryDequeue(out var item, out _))
        {
            var (cost, tier, r, c) = item;
            if (cost != distance[r, c]) continue;

            foreach (var (dy, dx) in dirs)
            {
                int y = r + dy, x = c + dx;
                if ((uint)y >= (uint)rows || (uint)x >= (uint)cols || !land[y, x]) continue;
                bool crossesCliff = dy != 0 ? crests[Math.Max(r, y), c] : sideCrests[r, Math.Min(c, x)];
                if (crossesCliff) continue;

                double cand = cost + 1.0 + 4.0 * Math.Max(shade[r, c], shade[y, x]);
                if (cand < distance[y, x])
                {
                    distance[y, x] = cand;
                    elevation[y, x] = tier;
                    pq.Enqueue((cand, tier, y, x), cand);
                }
            }
        }

        return (elevation, shadowFills);
    }
}
