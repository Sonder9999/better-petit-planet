using BetterPetitPlanet.Perception;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.MapScanner;

/// <summary>
/// Quantizes a stitched BGR map into a structured 2.5D terrain/elevation grid model
/// and renders color-coded preview images.
/// </summary>
public static class MapTerrainModeler
{
    public static readonly IReadOnlyDictionary<int, string> ClassLegend = new Dictionary<int, string>
    {
        [0] = "deep_ocean",
        [1] = "shallow_water",
        [2] = "sand",
        [3] = "grass",
        [4] = "plaza",
        [5] = "cliff_wall",
        [6] = "obstacle",
        [7] = "unknown",
    };

    private static readonly Dictionary<int, Scalar> PreviewPaletteBGR = new()
    {
        [0] = new Scalar(132, 78, 22),
        [1] = new Scalar(205, 192, 58),
        [2] = new Scalar(168, 214, 236),
        [3] = new Scalar(74, 156, 68),
        [4] = new Scalar(218, 218, 224),
        [5] = new Scalar(46, 70, 128),
        [6] = new Scalar(52, 52, 186),
        [7] = new Scalar(32, 32, 36),
    };

    private static readonly Dictionary<int, Scalar> ElevationGrassBGR = new()
    {
        [1] = new Scalar(74, 156, 68),
        [2] = new Scalar(98, 202, 108),
        [3] = new Scalar(134, 238, 168),
    };

    private readonly struct HSVBand((Scalar Lower, Scalar Upper) range)
    {
        private readonly Vec3b _lower = new((byte)range.Lower.Val0, (byte)range.Lower.Val1, (byte)range.Lower.Val2);
        private readonly Vec3b _upper = new((byte)range.Upper.Val0, (byte)range.Upper.Val1, (byte)range.Upper.Val2);

        public bool Contains(byte h, byte s, byte v) =>
            h >= _lower.Item0 && h <= _upper.Item0 && s >= _lower.Item1 && s <= _upper.Item1 &&
            v >= _lower.Item2 && v <= _upper.Item2;
    }

    private sealed class TerrainBands(VisionThresholds thresholds)
    {
        public readonly HSVBand Shallow = new(thresholds.Color("map.terrainShallowWater", new(82, 55, 120), new(98, 255, 255)));
        public readonly HSVBand Deep = new(thresholds.Color("map.terrainDeepWater", new(94, 50, 25), new(128, 255, 255)));
        public readonly HSVBand Grass = new(thresholds.Color("map.terrainGrass", new(34, 42, 45), new(84, 255, 255)));
        public readonly HSVBand Sand = new(thresholds.Color("map.terrainSand", new(10, 20, 140), new(30, 155, 255)));
        public readonly HSVBand Plaza = new(thresholds.Color("map.terrainPlaza", new(0, 0, 145), new(179, 35, 255)));
        public readonly HSVBand Shadow = new(thresholds.Color("map.terrainShadow", new(0, 0, 0), new(179, 255, 114)));
        public readonly HSVBand Earth = new(thresholds.Color("map.terrainEarth", new(4, 25, 0), new(34, 255, 160)));
        public readonly HSVBand Water = new(thresholds.Color("map.terrainWater", new(72, 222, 108), new(98, 255, 255)));
        public readonly HSVBand DarkObstacle = new(thresholds.Color("map.terrainDarkObstacle", new(0, 25, 0), new(179, 255, 61)));
        public readonly HSVBand GreenObstacle = new(thresholds.Color("map.terrainGreenObstacle", new(42, 75, 0), new(86, 255, 91)));
    }

    private static (int ClassId, float Shade, float Water) ClassifyCell(
        Mat hsv,
        Mat? validMask,
        Mat? excludeMask,
        TerrainBands bands,
        int y1, int x1, int cellPx)
    {
        int total = cellPx * cellPx;
        int validCount = 0;
        int filteredCount = 0;

        unsafe
        {
            byte* vPtr = validMask is not null ? validMask.DataPointer : null;
            byte* ePtr = excludeMask is not null ? excludeMask.DataPointer : null;
            long vStep = validMask is not null ? validMask.Step() : 0;
            long eStep = excludeMask is not null ? excludeMask.Step() : 0;

            for (int dy = 0; dy < cellPx; dy++)
            {
                int y = y1 + dy;
                byte* vRow = vPtr is not null ? vPtr + y * vStep : null;
                byte* eRow = ePtr is not null ? ePtr + y * eStep : null;
                for (int dx = 0; dx < cellPx; dx++)
                {
                    int x = x1 + dx;
                    bool isValid = vRow is null || vRow[x] > 0;
                    if (!isValid) continue;
                    validCount++;
                    if (eRow is null || eRow[x] == 0) filteredCount++;
                }
            }
        }

        if (validMask is not null && validCount / (double)total < 0.5)
            return (7, 0f, 0f);

        bool useExclude = excludeMask is not null && filteredCount >= Math.Max(12, total / 6);
        int count = 0;
        int shallow = 0, deep = 0, grass = 0, sand = 0, plaza = 0, darkFace = 0, water = 0, darkObs = 0;

        unsafe
        {
            byte* hPtr = hsv.DataPointer;
            long hStep = hsv.Step();
            byte* vPtr = validMask is not null ? validMask.DataPointer : null;
            byte* ePtr = useExclude && excludeMask is not null ? excludeMask.DataPointer : null;
            long vStep = validMask is not null ? validMask.Step() : 0;
            long eStep = useExclude && excludeMask is not null ? excludeMask.Step() : 0;

            for (int dy = 0; dy < cellPx; dy++)
            {
                int y = y1 + dy;
                byte* hRow = hPtr + y * hStep;
                byte* vRow = vPtr is not null ? vPtr + y * vStep : null;
                byte* eRow = ePtr is not null ? ePtr + y * eStep : null;
                for (int dx = 0; dx < cellPx; dx++)
                {
                    int x = x1 + dx;
                    if (vRow is not null && vRow[x] == 0) continue;
                    if (eRow is not null && eRow[x] > 0) continue;

                    int o = x * 3;
                    byte h = hRow[o], s = hRow[o + 1], v = hRow[o + 2];
                    count++;

                    if (bands.Shallow.Contains(h, s, v)) shallow++;
                    if (bands.Deep.Contains(h, s, v)) deep++;
                    if (bands.Grass.Contains(h, s, v)) grass++;
                    if (bands.Sand.Contains(h, s, v)) sand++;
                    if (bands.Plaza.Contains(h, s, v)) plaza++;
                    if (bands.Shadow.Contains(h, s, v) || bands.Earth.Contains(h, s, v)) darkFace++;
                    if (bands.Water.Contains(h, s, v)) water++;
                    if (bands.DarkObstacle.Contains(h, s, v) || bands.GreenObstacle.Contains(h, s, v)) darkObs++;
                }
            }
        }

        if (count == 0) return (7, 0f, 0f);
        float inv = 1.0f / count;
        float shadeR = darkFace * inv;
        float waterR = water * inv;

        if (plaza * inv >= 0.45f) return (4, shadeR, waterR);
        if (shallow * inv >= 0.32f) return (1, shadeR, waterR);
        if (deep * inv >= 0.45f) return (0, shadeR, waterR);
        if (sand * inv >= 0.30f) return (2, shadeR, waterR);
        if (darkObs * inv >= 0.30f) return (6, shadeR, waterR);
        if (grass * inv >= 0.24f) return (3, shadeR, waterR);
        return (0, shadeR, waterR);
    }

    private static int[,] SmoothIsolatedCells(int[,] terrain)
    {
        int rows = terrain.GetLength(0);
        int cols = terrain.GetLength(1);
        var output = (int[,])terrain.Clone();
        if (rows < 3 || cols < 3) return output;

        for (int candidate = 0; candidate <= 3; candidate++)
        {
            for (int r = 1; r < rows - 1; r++)
            {
                for (int c = 1; c < cols - 1; c++)
                {
                    int center = terrain[r, c];
                    if (center == candidate || center >= 4) continue;
                    int agree = (terrain[r - 1, c] == candidate ? 1 : 0)
                              + (terrain[r + 1, c] == candidate ? 1 : 0)
                              + (terrain[r, c - 1] == candidate ? 1 : 0)
                              + (terrain[r, c + 1] == candidate ? 1 : 0);
                    if (agree >= 3) output[r, c] = candidate;
                }
            }
        }
        return output;
    }

    public static bool[,] FindInlandWaterMask(int[,] terrain)
    {
        int rows = terrain.GetLength(0);
        int cols = terrain.GetLength(1);
        using var waterOrMargin = new Mat(rows, cols, MatType.CV_8UC1);
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
                waterOrMargin.Set(r, c, terrain[r, c] is 0 or 1 or 7 ? (byte)1 : (byte)0);

        using var labels = new Mat();
        int numLabels = Cv2.ConnectedComponents(waterOrMargin, labels, PixelConnectivity.Connectivity4);
        var inland = new bool[rows, cols];
        if (numLabels <= 1) return inland;

        var borderLabels = new HashSet<int>();
        for (int c = 0; c < cols; c++)
        {
            int top = labels.Get<int>(0, c);
            int bot = labels.Get<int>(rows - 1, c);
            if (top > 0) borderLabels.Add(top);
            if (bot > 0) borderLabels.Add(bot);
        }
        for (int r = 0; r < rows; r++)
        {
            int lft = labels.Get<int>(r, 0);
            int rgt = labels.Get<int>(r, cols - 1);
            if (lft > 0) borderLabels.Add(lft);
            if (rgt > 0) borderLabels.Add(rgt);
        }

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                int lbl = labels.Get<int>(r, c);
                if (lbl > 0 && !borderLabels.Contains(lbl) && terrain[r, c] is 0 or 1)
                    inland[r, c] = true;
            }
        }
        return inland;
    }

    private static bool[,] RefineSurfaces(int[,] terrain, float[,] water)
    {
        int rows = terrain.GetLength(0);
        int cols = terrain.GetLength(1);

        // 1. Contiguous turquoise water patches
        using (var wMask = new Mat(rows, cols, MatType.CV_8UC1))
        using (var labels = new Mat())
        using (var stats = new Mat())
        using (var centroids = new Mat())
        {
            for (int r = 0; r < rows; r++)
                for (int c = 0; c < cols; c++)
                    wMask.Set(r, c, water[r, c] >= 0.52f ? (byte)1 : (byte)0);

            int num = Cv2.ConnectedComponentsWithStats(wMask, labels, stats, centroids, PixelConnectivity.Connectivity4);
            var supported = new bool[num];
            for (int i = 1; i < num; i++)
                supported[i] = stats.Get<int>(i, (int)ConnectedComponentsTypes.Area) >= 4;

            for (int r = 0; r < rows; r++)
                for (int c = 0; c < cols; c++)
                    if (supported[labels.Get<int>(r, c)] && terrain[r, c] is 3 or 6)
                        terrain[r, c] = 1;
        }

        // 2. Recover interior pale plaza sand & identify coastal beaches
        using var sandMat = new Mat(rows, cols, MatType.CV_8UC1);
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
                sandMat.Set(r, c, terrain[r, c] == 2 ? (byte)1 : (byte)0);

        using var sLabels = new Mat();
        using var sStats = new Mat();
        using var sCentroids = new Mat();
        int sNum = Cv2.ConnectedComponentsWithStats(sandMat, sLabels, sStats, sCentroids, PixelConnectivity.Connectivity4);

        var inland = FindInlandWaterMask(terrain);
        using var outerWater = new Mat(rows, cols, MatType.CV_8UC1);
        using var plazaMat = new Mat(rows, cols, MatType.CV_8UC1);
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                outerWater.Set(r, c, (terrain[r, c] is 0 or 1 or 7) && !inland[r, c] ? (byte)1 : (byte)0);
                plazaMat.Set(r, c, terrain[r, c] == 4 ? (byte)1 : (byte)0);
            }
        }

        using var cross = Cv2.GetStructuringElement(MorphShapes.Cross, new Size(3, 3));
        using var shore = new Mat();
        using var paving = new Mat();
        Cv2.Dilate(outerWater, shore, cross);
        Cv2.Dilate(plazaMat, paving, cross);

        var shoreLabels = new HashSet<int>();
        var pavingLabels = new HashSet<int>();
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                int lbl = sLabels.Get<int>(r, c);
                if (lbl <= 0) continue;
                if (shore.Get<byte>(r, c) > 0) shoreLabels.Add(lbl);
                if (paving.Get<byte>(r, c) > 0) pavingLabels.Add(lbl);
            }
        }

        var interiorPlaza = new HashSet<int>(pavingLabels);
        interiorPlaza.ExceptWith(shoreLabels);

        var largeShore = new HashSet<int>();
        foreach (int lbl in shoreLabels)
        {
            if (sStats.Get<int>(lbl, (int)ConnectedComponentsTypes.Area) >= 8)
                largeShore.Add(lbl);
        }

        var beach = new bool[rows, cols];
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                int lbl = sLabels.Get<int>(r, c);
                if (lbl <= 0) continue;
                if (interiorPlaza.Contains(lbl)) terrain[r, c] = 4;
                if (largeShore.Contains(lbl)) beach[r, c] = true;
            }
        }

        return beach;
    }

    public static TerrainModel BuildTerrainModel(
        Mat stitchedBGR,
        int cellPx = 24,
        Mat? validMask = null,
        Mat? excludeMask = null,
        bool smoothIsolated = false,
        VisionThresholds? thresholds = null)
    {
        int rows = Math.Max(1, stitchedBGR.Rows / cellPx);
        int cols = Math.Max(1, stitchedBGR.Cols / cellPx);

        using var hsv = new Mat();
        Cv2.CvtColor(stitchedBGR, hsv, ColorConversionCodes.BGR2HSV);

        var terrain = new int[rows, cols];
        var shade = new float[rows, cols];
        var water = new float[rows, cols];
        var bands = new TerrainBands(thresholds ?? VisionThresholds.Empty);

        for (int r = 0; r < rows; r++)
        {
            int y1 = r * cellPx;
            for (int c = 0; c < cols; c++)
            {
                int x1 = c * cellPx;
                var (cls, sh, wt) = ClassifyCell(hsv, validMask, excludeMask, bands, y1, x1, cellPx);
                terrain[r, c] = cls;
                shade[r, c] = sh;
                water[r, c] = wt;
            }
        }

        if (smoothIsolated) terrain = SmoothIsolatedCells(terrain);

        var beach = RefineSurfaces(terrain, water);
        var crests = MapElevationEstimator.DetectCliffCrests(hsv, cellPx, rows, cols, validMask, excludeMask, thresholds);
        var (elevation, shadowFills) = MapElevationEstimator.EstimateElevation(terrain, crests, shade, beach);

        var cliffMask = new int[rows, cols];
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                if (shadowFills[r, c]) terrain[r, c] = 3;
                if (r < rows - 1 && crests[r + 1, c] && elevation[r, c] > 0)
                {
                    cliffMask[r, c] = 1;
                    if (elevation[r, c] >= 2 && terrain[r, c] == 3) terrain[r, c] = 5;
                }
            }
        }

        var inlandWater = FindInlandWaterMask(terrain);
        var walkable = new int[rows, cols];
        var classCounts = new Dictionary<string, int>();
        foreach (var kv in ClassLegend) classCounts[kv.Value] = 0;
        var elevCounts = new Dictionary<string, int>
        {
            ["layer_0"] = 0, ["layer_1"] = 0, ["layer_2"] = 0, ["layer_3"] = 0
        };
        int inlandCount = 0;

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                int t = terrain[r, c];
                int e = elevation[r, c];
                walkable[r, c] = t is 1 or 2 or 3 or 4 ? 1 : 0;
                if (ClassLegend.TryGetValue(t, out var name)) classCounts[name]++;
                if (e >= 0 && e <= 3) elevCounts[$"layer_{e}"]++;
                if (inlandWater[r, c]) inlandCount++;
            }
        }

        var stats = new Dictionary<string, object>
        {
            ["class_counts"] = classCounts,
            ["elevation_counts"] = elevCounts,
            ["inland_water_cells"] = inlandCount,
        };

        return new TerrainModel(cellPx, rows, cols, ClassLegend, terrain, elevation, cliffMask, walkable, stats);
    }

    public static Mat RenderModelPreview(TerrainModel model, int scale = 12, int? chunkSize = null)
    {
        int h = model.Rows * scale;
        int w = model.Cols * scale;
        var inlandWater = FindInlandWaterMask(model.TerrainGrid);
        var img = new Mat(h, w, MatType.CV_8UC3, Scalar.All(0));

        try
        {
            for (int r = 0; r < model.Rows; r++)
            {
                int y1 = r * scale;
                for (int c = 0; c < model.Cols; c++)
                {
                    int x1 = c * scale;
                    int clsId = model.TerrainGrid[r, c];
                    int elev = model.ElevationGrid[r, c];
                    Scalar color = PreviewPaletteBGR.TryGetValue(clsId, out var baseCol) ? baseCol : new Scalar(80, 80, 80);
                    if (inlandWater[r, c])
                        color = new Scalar(230, 178, 46);
                    else if (clsId == 3 && ElevationGrassBGR.TryGetValue(Math.Min(3, elev), out var gCol))
                        color = gCol;

                    using var cell = new Mat(img, new Rect(x1, y1, scale, scale));
                    cell.SetTo(color);
                    if (model.CliffMaskGrid[r, c] == 1)
                        Cv2.Rectangle(img, new Point(x1, y1), new Point(x1 + scale - 1, y1 + scale - 1), new Scalar(36, 56, 130), 1);
                }
            }

            if (chunkSize is > 0)
            {
                int step = chunkSize.Value * scale;
                for (int x = 0; x <= w; x += step)
                    Cv2.Line(img, new Point(Math.Min(x, w - 1), 0), new Point(Math.Min(x, w - 1), h - 1), new Scalar(90, 235, 255), 1);
                for (int y = 0; y <= h; y += step)
                    Cv2.Line(img, new Point(0, Math.Min(y, h - 1)), new Point(w - 1, Math.Min(y, h - 1)), new Scalar(90, 235, 255), 1);
            }
            return img;
        }
        catch
        {
            img.Dispose();
            throw;
        }
    }
}
