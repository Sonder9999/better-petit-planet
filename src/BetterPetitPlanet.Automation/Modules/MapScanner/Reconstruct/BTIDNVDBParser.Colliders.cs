using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.MapScanner.Reconstruct;

public static partial class BTIDNVDBParser
{
    /// <summary>
    /// Parses Surface_0 (agentRadius=0.13m) and optional Surface_1 (agentRadius=0.20m),
    /// combining plane-fitted height/flag rasterization with 0.05m (12x12 voxel) dual-surface
    /// physical collider extraction.
    /// </summary>
    public static NavGrid RasterizeDualSurfaceNavmesh(
        ReadOnlySpan<byte> nvdbData,
        WorldGrid grid,
        MapKey? key = null,
        int heightSamples = 6, bool vertexAligned = false) =>
        RasterizeSurfaces(nvdbData, grid, key, ParseNVDB(nvdbData, surface: 0, key: key), heightSamples, vertexAligned);

    internal static NavGrid RasterizeSurfaces(ReadOnlySpan<byte> nvdbData, WorldGrid grid, MapKey? key,
        IReadOnlyList<NavPolygon> s0Polys, int heightSamples = 6, bool vertexAligned = false)
    {
        if (s0Polys.Count == 0)
            throw new InvalidDataException("Navmesh Surface_0 is empty.");

        var baseGrid = RasterizeNavmesh(s0Polys, grid, heightSamples, vertexAligned);

        const int voxelSamples = 12; // 0.60m / 12 = 0.05m native Unity NavMesh voxel size
        const int subScale = 4;      // 3x3 voxels -> 1 subcell pixel (0.15m) for crisp diagnostics rendering

        using var v0 = RasterizeWalkableVoxels(s0Polys, grid, voxelSamples, vertexAligned);
        var cov0 = ComputeCellCoverage(v0, grid.Height, grid.Width, voxelSamples);

        Mat? v1 = null;
        float[,]? cov1 = null;
        if (ReadNVDBSurfaceCount(nvdbData) >= 2)
        {
            try
            {
                var s1Polys = ParseNVDB(nvdbData, surface: 1, key: key);
                if (s1Polys.Count > 0)
                {
                    v1 = RasterizeWalkableVoxels(s1Polys, grid, voxelSamples, vertexAligned);
                }
            }
            catch (Exception error) when (error is InvalidDataException or OverflowException)
            {
                System.Diagnostics.Trace.TraceWarning("MapNVDBSecondaryInvalid ErrorType={0}", error.GetType().Name);
                v1?.Dispose();
                v1 = null;
                cov1 = null;
            }
        }

        try
        {
            if (v1 is not null) cov1 = ComputeCellCoverage(v1, grid.Height, grid.Width, voxelSamples);
            var subMap = BuildSubcellColliderMap(v0, v1, grid.Height, grid.Width, voxelSamples, subScale);
            return new NavGrid(baseGrid.Height, baseGrid.Flags, cov0, cov1, subMap, subScale);
        }
        finally
        {
            v1?.Dispose();
        }
    }

    private static Mat RasterizeWalkableVoxels(IReadOnlyList<NavPolygon> polygons, WorldGrid grid, int samples, bool vertexAligned)
    {
        int sh = grid.Height * samples;
        int sw = grid.Width * samples;
        var mask = new Mat(sh, sw, MatType.CV_8UC1, Scalar.All(0));
        try
        {
            var ptsBuf = new Point[6];

            foreach (var poly in polygons)
            {
                int n = poly.Vertices.Length;
                var pts = n == 6 ? ptsBuf : new Point[n];
                for (int i = 0; i < n; i++)
                {
                    var (vx, _, vz) = poly.Vertices[i];
                    var (ex, ey) = grid.WorldToCellEdge(vx, vz);
                    if (vertexAligned) { ex += 0.5; ey += 0.5; }
                    pts[i] = new Point(
                        (int)Math.Round(ex * samples - 0.5),
                        (int)Math.Round(ey * samples - 0.5));
                }
                Cv2.FillPoly(mask, [pts], Scalar.All(1));
            }

            return mask;
        }
        catch
        {
            mask.Dispose();
            throw;
        }
    }

    private static unsafe float[,] ComputeCellCoverage(Mat voxelMask, int rows, int cols, int samples)
    {
        var cov = new float[rows, cols];
        float invTotal = 1f / (samples * samples);
        byte* basePtr = voxelMask.DataPointer;
        long step = voxelMask.Step();

        for (int r = 0; r < rows; r++)
        {
            int y0 = r * samples;
            for (int c = 0; c < cols; c++)
            {
                int x0 = c * samples;
                int sum = 0;
                for (int dy = 0; dy < samples; dy++)
                {
                    byte* rowPtr = basePtr + (y0 + dy) * step + x0;
                    for (int dx = 0; dx < samples; dx++)
                        sum += rowPtr[dx];
                }
                cov[r, c] = sum * invTotal;
            }
        }
        return cov;
    }

    private static unsafe byte[,] BuildSubcellColliderMap(
        Mat v0,
        Mat? v1,
        int rows,
        int cols,
        int voxelSamples,
        int subScale)
    {
        int block = voxelSamples / subScale; // 3x3 voxels per subcell
        int outH = rows * subScale;
        int outW = cols * subScale;
        var map = new byte[outH, outW];

        byte* p0 = v0.DataPointer;
        long s0 = v0.Step();
        byte* p1 = v1 is not null ? v1.DataPointer : null;
        long s1 = v1 is not null ? v1.Step() : 0;

        for (int sy = 0; sy < outH; sy++)
        {
            int y0 = sy * block;
            for (int sx = 0; sx < outW; sx++)
            {
                int x0 = sx * block;
                int hole0 = 0;
                int hole1 = 0;
                for (int dy = 0; dy < block; dy++)
                {
                    byte* r0 = p0 + (y0 + dy) * s0 + x0;
                    byte* r1 = p1 is not null ? p1 + (y0 + dy) * s1 + x0 : null;
                    for (int dx = 0; dx < block; dx++)
                    {
                        if (r0[dx] == 0) hole0++;
                        if (r1 is not null && r1[dx] == 0) hole1++;
                    }
                }

                if (hole0 >= 3) map[sy, sx] = 2;       // Surface_0 hard physical collider
                else if (hole1 >= 5) map[sy, sx] = 1;  // Surface_1 7cm safety margin
            }
        }
        return map;
    }
}
