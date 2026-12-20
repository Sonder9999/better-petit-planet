using System.Buffers.Binary;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.IslandCache;

/// <summary>
/// Chunk-aligned island grid covering 13x9 initial or 13x12 expanded chunks.
/// Matches official PetitMaker Hexia/Taffeh chunkGrid (13 columns x 12 rows, origin (-15, -23)).
/// </summary>
public sealed record WorldGrid(
    int GxMin = 320,
    int GzMin = 128,
    int Width = 208,
    int Height = 192,
    double MetersPerCell = 0.6,
    double OriginGx = 416.0,
    double OriginGz = 208.0)
{
    public const int ChunkSize = 16;
    public int GxMaxExclusive => GxMin + Width;
    public int GzMaxExclusive => GzMin + Height;

    /// <summary>Maps an integer BTID cell (gx, gz) to its (Col, Row) index.</summary>
    public (double Col, double Row) GridPosition(double gx, double gz) =>
        (gx - GxMin, GzMin + Height - 1 - gz);

    /// <summary>
    /// Maps a continuous world point (x, z) into continuous cell-edge coordinates where
    /// integer BTID cell (c, r) spans [c, c + 1) in X and [r, r + 1) in Y.
    /// </summary>
    public (double ColEdge, double RowEdge) WorldToCellEdge(double x, double z) =>
        (x / MetersPerCell + OriginGx - GxMin, GzMaxExclusive - (z / MetersPerCell + OriginGz));

    public (double Col, double Row) WorldPosition(double x, double z) =>
        GridPosition(x / MetersPerCell + OriginGx, z / MetersPerCell + OriginGz);
}

public sealed record BTIDRegion(
    ushort Id,
    ushort Type,
    short MinX,
    short MinZ,
    short MaxX,
    short MaxZ,
    float CenterX,
    float CenterZ,
    (short Gx, short Gz)[] Cells);

public sealed record NavPolygon((float X, float Y, float Z)[] Vertices, ushort Flags);

public sealed record NavGrid(
    float[,] Height,
    ushort[,] Flags,
    float[,] Coverage,
    float[,]? Surface1Coverage = null,
    byte[,]? SubcellColliderMap = null,
    int SubcellScale = 0);

/// <summary>
/// Pure binary parser for Petit Planet BTID (BlockTerrainInfo) and NVDB (Navmesh) files,
/// plus cell-aligned multi-sample navmesh height/flag rasterization onto the island WorldGrid.
/// </summary>
internal static partial class BTIDNVDBParser
{
    public static (short Gx, short Gz)[] ParseBTID(ReadOnlySpan<byte> data, MapKey? key = null)
    {
        var regions = ParseBTIDRegions(data, key);
        int total = 0;
        foreach (var reg in regions) total += reg.Cells.Length;
        var all = new (short Gx, short Gz)[total];
        int dst = 0;
        foreach (var reg in regions)
        {
            Array.Copy(reg.Cells, 0, all, dst, reg.Cells.Length);
            dst += reg.Cells.Length;
        }
        return all;
    }

    public static List<BTIDRegion> ParseBTIDRegions(ReadOnlySpan<byte> data, MapKey? key = null)
    {
        if (data.Length < 24) throw new InvalidDataException("Truncated BTID header.");
        if (data[0] != (byte)'B' || data[1] != (byte)'T' || data[2] != (byte)'I' || data[3] != (byte)'D')
            throw new InvalidDataException("Invalid BTID magic.");

        uint version = BinaryPrimitives.ReadUInt32LittleEndian(data[4..8]);
        uint scene = BinaryPrimitives.ReadUInt32LittleEndian(data[8..12]);
        uint mapId = BinaryPrimitives.ReadUInt32LittleEndian(data[12..16]);
        uint regionCount = BinaryPrimitives.ReadUInt32LittleEndian(data[20..24]);

        if (version != 2) throw new InvalidDataException($"Unsupported BTID version: {version}");
        if (key is not null && (scene != key.Scene || mapId != key.MapId))
            throw new InvalidDataException($"BTID belongs to {scene}_{mapId}, expected {key.Prefix}.");

        int offset = 24;
        if (regionCount > (data.Length - offset) / 24) throw new InvalidDataException("BTIDRegionCount");
        var regions = new List<BTIDRegion>((int)regionCount);
        for (int r = 0; r < regionCount; r++)
        {
            if (offset + 24 > data.Length) throw new InvalidDataException("Truncated BTID region header.");
            ushort id = BinaryPrimitives.ReadUInt16LittleEndian(data[offset..(offset + 2)]);
            ushort type = BinaryPrimitives.ReadUInt16LittleEndian(data[(offset + 2)..(offset + 4)]);
            short minX = BinaryPrimitives.ReadInt16LittleEndian(data[(offset + 4)..(offset + 6)]);
            short minZ = BinaryPrimitives.ReadInt16LittleEndian(data[(offset + 6)..(offset + 8)]);
            short maxX = BinaryPrimitives.ReadInt16LittleEndian(data[(offset + 8)..(offset + 10)]);
            short maxZ = BinaryPrimitives.ReadInt16LittleEndian(data[(offset + 10)..(offset + 12)]);
            float cx = BinaryPrimitives.ReadSingleLittleEndian(data[(offset + 12)..(offset + 16)]);
            float cz = BinaryPrimitives.ReadSingleLittleEndian(data[(offset + 16)..(offset + 20)]);
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(data[(offset + 20)..(offset + 24)]);
            offset += 24;

            int byteLen = checked((int)count * 4);
            if (byteLen > data.Length - offset) throw new InvalidDataException("Truncated BTID region cells.");

            var cells = new (short Gx, short Gz)[count];
            for (int i = 0; i < count; i++)
            {
                short gx = BinaryPrimitives.ReadInt16LittleEndian(data[(offset + i * 4)..(offset + i * 4 + 2)]);
                short gz = BinaryPrimitives.ReadInt16LittleEndian(data[(offset + i * 4 + 2)..(offset + i * 4 + 4)]);
                cells[i] = (gx, gz);
            }
            offset += byteLen;
            regions.Add(new BTIDRegion(id, type, minX, minZ, maxX, maxZ, cx, cz, cells));
        }

        if (offset != data.Length) throw new InvalidDataException("Unexpected trailing bytes after BTID regions.");
        return regions;
    }

    internal static WorldGrid InferGrid(IEnumerable<(short Gx, short Gz)> cells, IEnumerable<NavPolygon> polygons)
    {
        var full = new WorldGrid();
        const int initialHeight = 9 * WorldGrid.ChunkSize;
        int north = full.GzMin + initialHeight;
        foreach (var (x, z) in cells)
            if (x >= full.GxMin && x < full.GxMaxExclusive && z >= north && z < full.GzMaxExclusive)
                return full;

        // NVDB vertices describe edges, so the exact northern edge still belongs to the initial island.
        foreach (var polygon in polygons)
            foreach (var (x, _, z) in polygon.Vertices)
            {
                var (col, row) = full.WorldToCellEdge(x, z);
                if (col >= -.001 && col <= full.Width + .001 && row >= -.001 && row < full.Height - initialHeight - .001)
                    return full;
            }
        return full with { Height = initialHeight };
    }

    public static Dictionary<string, bool[,]> LoadBTIDMasks(GameCacheSnapshot snapshot, MapKey? key, WorldGrid grid) =>
        BuildMasks(ReadLayers(snapshot, key), grid);

    internal static Dictionary<string, (short Gx, short Gz)[]> ReadLayers(GameCacheSnapshot snapshot, MapKey? key) =>
        GameCacheSnapshot.RequiredLayers.ToDictionary(name => name, name => LoadBTIDLayerCells(snapshot, name, key));

    internal static Dictionary<string, bool[,]> BuildMasks(Dictionary<string, (short Gx, short Gz)[]> layers, WorldGrid grid)
    {
        var masks = new Dictionary<string, bool[,]>(StringComparer.Ordinal);
        foreach (var (name, cells) in layers)
        {
            var mask = new bool[grid.Height, grid.Width];
            foreach (var (gx, gz) in cells)
            {
                int x = gx - grid.GxMin, y = grid.GzMaxExclusive - 1 - gz;
                if ((uint)x < (uint)grid.Width && (uint)y < (uint)grid.Height)
                    mask[y, x] = true;
            }
            masks[name] = mask;
        }
        return masks;
    }

    public static (short Gx, short Gz)[] LoadBTIDLayerCells(GameCacheSnapshot snapshot, string layerName, MapKey? key = null)
    {
        if (!snapshot.LayerPaths.TryGetValue(layerName, out string? path) || !File.Exists(path))
            return [];
        return ParseBTID(File.ReadAllBytes(path), key ?? snapshot.MapKey);
    }

    public static int ReadNVDBSurfaceCount(ReadOnlySpan<byte> data)
    {
        if (data.Length < 20) return 0;
        if (data[0] != (byte)'N' || data[1] != (byte)'V' || data[2] != (byte)'D' || data[3] != (byte)'B')
            return 0;
        return checked((int)BinaryPrimitives.ReadUInt32LittleEndian(data[16..20]));
    }

    public static List<NavPolygon> ParseNVDB(ReadOnlySpan<byte> data, int surface = 0, MapKey? key = null)
    {
        if (data.Length < 20 || surface < 0)
            throw new InvalidDataException("Missing NVDB header or invalid surface index.");
        if (data[0] != (byte)'N' || data[1] != (byte)'V' || data[2] != (byte)'D' || data[3] != (byte)'B')
            throw new InvalidDataException("Invalid NVDB magic.");

        uint mapId = BinaryPrimitives.ReadUInt32LittleEndian(data[4..8]);
        uint surfaces = BinaryPrimitives.ReadUInt32LittleEndian(data[16..20]);
        if (surface >= surfaces || (key is not null && mapId != key.MapId))
            throw new InvalidDataException($"Invalid NVDB header for map {mapId}, surface {surface}.");

        int offset = 20;
        for (int index = 0; index <= surface; index++)
        {
            if (offset + 8 > data.Length) throw new InvalidDataException("Truncated NVDB surface header.");
            int size = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(data[offset..(offset + 4)]));
            int nameLen = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(data[(offset + 4)..(offset + 8)]));
            if (size > data.Length - offset - 4 || nameLen > size - 8) throw new InvalidDataException("NVDBSurfaceLength");
            int end = offset + 4 + size;
            int cursor = offset + 8 + nameLen;
            if (cursor + 4 > end || end > data.Length) throw new InvalidDataException("Truncated NVDB surface.");
            offset = end;
            if (index < surface) continue;

            uint tileCount = BinaryPrimitives.ReadUInt32LittleEndian(data[cursor..(cursor + 4)]);
            cursor += 4;
            var polygons = new List<NavPolygon>();

            for (int t = 0; t < tileCount; t++)
            {
                if (cursor + 4 > end) throw new InvalidDataException("Truncated NVDB tile length.");
                int length = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(data[cursor..(cursor + 4)]));
                int start = cursor + 4;
                if (length > end - start - 16) throw new InvalidDataException("NVDBTileLength");
                cursor = start + length + 16;
                if (length < 72 || cursor > end) throw new InvalidDataException("Truncated NVDB tile.");

                if (data[start] != (byte)'V' || data[start + 1] != (byte)'A' ||
                    data[start + 2] != (byte)'N' || data[start + 3] != (byte)'D')
                    throw new InvalidDataException("Unsupported navmesh tile magic.");

                int tileVersion = BinaryPrimitives.ReadInt32LittleEndian(data[(start + 4)..(start + 8)]);
                if (tileVersion != 16)
                    throw new InvalidDataException($"Unsupported navmesh tile version: {tileVersion}");

                int nPoly = BinaryPrimitives.ReadInt32LittleEndian(data[(start + 20)..(start + 24)]);
                int nVert = BinaryPrimitives.ReadInt32LittleEndian(data[(start + 24)..(start + 28)]);
                int vertsStart = start + 72;
                if (12L * nVert + 32L * nPoly > length - 72L) throw new InvalidDataException("NVDBTileCounts");
                int polyStart = vertsStart + nVert * 12;
                if (nPoly < 0 || nVert < 0 || polyStart + nPoly * 32 > start + length)
                    throw new InvalidDataException("Invalid NVDB vertex or polygon count.");

                var verts = new (float X, float Y, float Z)[nVert];
                for (int v = 0; v < nVert; v++)
                {
                    int vo = vertsStart + v * 12;
                    float vx = BinaryPrimitives.ReadSingleLittleEndian(data[vo..(vo + 4)]);
                    float vy = BinaryPrimitives.ReadSingleLittleEndian(data[(vo + 4)..(vo + 8)]);
                    float vz = BinaryPrimitives.ReadSingleLittleEndian(data[(vo + 8)..(vo + 12)]);
                    if (!float.IsFinite(vx) || !float.IsFinite(vy) || !float.IsFinite(vz))
                        throw new InvalidDataException("NVDBVertexInvalid");
                    verts[v] = (vx, vy, vz);
                }

                for (int p = 0; p < nPoly; p++)
                {
                    int po = polyStart + p * 32;
                    byte kind = data[po + 27];
                    if (kind != 0) continue;
                    byte n = data[po + 28];
                    if (n < 3 || n > 6) throw new InvalidDataException("Invalid NVDB polygon vertex count.");
                    ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(data[(po + 24)..(po + 26)]);
                    var polyVerts = new (float X, float Y, float Z)[n];
                    for (int k = 0; k < n; k++)
                    {
                        ushort vIdx = BinaryPrimitives.ReadUInt16LittleEndian(data[(po + k * 2)..(po + k * 2 + 2)]);
                        if (vIdx >= nVert) throw new InvalidDataException("NVDB polygon vertex index out of range.");
                        polyVerts[k] = verts[vIdx];
                    }
                    polygons.Add(new NavPolygon(polyVerts, flags));
                }
            }
            return polygons;
        }
        throw new InvalidDataException("Missing NVDB surface.");
    }

    public static NavGrid RasterizeNavmesh(IReadOnlyList<NavPolygon> polygons, WorldGrid grid, int samples = 6, bool vertexAligned = false)
    {
        int sh = grid.Height * samples;
        int sw = grid.Width * samples;
        var heightBuf = new float[sh, sw];
        var flagBuf = new ushort[sh, sw];
        for (int y = 0; y < sh; y++)
            for (int x = 0; x < sw; x++)
                heightBuf[y, x] = float.NaN;

        var sorted = polygons.OrderBy(p => p.Vertices.Average(v => v.Y)).ToList();

        foreach (var poly in sorted)
        {
            int n = poly.Vertices.Length;
            var xy = new (double X, double Y)[n];
            var pts = new Point[n];
            int minPx = int.MaxValue, minPy = int.MaxValue, maxPx = int.MinValue, maxPy = int.MinValue;
            float minY = float.PositiveInfinity, maxY = float.NegativeInfinity;
            double sumY = 0;

            for (int i = 0; i < n; i++)
            {
                var (vx, vy, vz) = poly.Vertices[i];
                var (ex, ey) = grid.WorldToCellEdge(vx, vz);
                if (vertexAligned) { ex += 0.5; ey += 0.5; }
                xy[i] = (ex, ey);
                // Cell (c, r) covers [c, c+1) x [r, r+1) -> pixel [c*samples, (c+1)*samples)
                int px = (int)Math.Round(ex * samples - 0.5);
                int py = (int)Math.Round(ey * samples - 0.5);
                pts[i] = new Point(px, py);
                if (px < minPx) minPx = px;
                if (py < minPy) minPy = py;
                if (px > maxPx) maxPx = px;
                if (py > maxPy) maxPy = py;
                if (vy < minY) minY = vy;
                if (vy > maxY) maxY = vy;
                sumY += vy;
            }

            int left = Math.Max(minPx, 0);
            int top = Math.Max(minPy, 0);
            int right = Math.Min(maxPx + 1, sw);
            int bottom = Math.Min(maxPy + 1, sh);
            if (right <= left || bottom <= top) continue;

            var localPts = new Point[n];
            for (int i = 0; i < n; i++) localPts[i] = new Point(pts[i].X - left, pts[i].Y - top);

            using var mask = new Mat(bottom - top, right - left, MatType.CV_8UC1, Scalar.All(0));
            Cv2.FillPoly(mask, [localPts], Scalar.All(1));

            bool hasPlane = TryFitPlane(xy, poly.Vertices, out double a, out double b, out double c);
            float avgY = (float)(sumY / n);

            unsafe
            {
                byte* mPtr = mask.DataPointer;
                long mStep = mask.Step();
                int mh = mask.Rows, mw = mask.Cols;
                for (int dy = 0; dy < mh; dy++)
                {
                    byte* mRow = mPtr + dy * mStep;
                    int py = top + dy;
                    double gy = (py + 0.5) / samples;
                    for (int dx = 0; dx < mw; dx++)
                    {
                        if (mRow[dx] == 0) continue;
                        int px = left + dx;
                        float val;
                        if (hasPlane)
                        {
                            double gx = (px + 0.5) / samples;
                            val = (float)Math.Clamp(gx * a + gy * b + c, minY, maxY);
                        }
                        else
                        {
                            val = avgY;
                        }

                        float cur = heightBuf[py, px];
                        if (float.IsNaN(cur) || cur <= val + 0.0001f)
                        {
                            heightBuf[py, px] = val;
                            flagBuf[py, px] = poly.Flags;
                        }
                    }
                }
            }
        }

        // Aggregate per cell (median height, mode flag, coverage)
        var outHeight = new float[grid.Height, grid.Width];
        var outFlags = new ushort[grid.Height, grid.Width];
        var outCov = new float[grid.Height, grid.Width];
        int totalSamples = samples * samples;
        var cellHeights = new float[totalSamples];
        var flagCounts = new Dictionary<ushort, int>(8);

        for (int r = 0; r < grid.Height; r++)
        {
            int y0 = r * samples;
            for (int c = 0; c < grid.Width; c++)
            {
                int x0 = c * samples;
                int validCount = 0;
                flagCounts.Clear();

                for (int dy = 0; dy < samples; dy++)
                {
                    for (int dx = 0; dx < samples; dx++)
                    {
                        float h = heightBuf[y0 + dy, x0 + dx];
                        if (!float.IsNaN(h))
                        {
                            cellHeights[validCount++] = h;
                            ushort f = flagBuf[y0 + dy, x0 + dx];
                            flagCounts[f] = flagCounts.GetValueOrDefault(f) + 1;
                        }
                    }
                }

                if (validCount == 0)
                {
                    outHeight[r, c] = float.NaN;
                    outFlags[r, c] = 0;
                    outCov[r, c] = 0f;
                }
                else
                {
                    Array.Sort(cellHeights, 0, validCount);
                    int mid = validCount / 2;
                    outHeight[r, c] = (validCount & 1) == 1
                        ? cellHeights[mid]
                        : 0.5f * (cellHeights[mid - 1] + cellHeights[mid]);
                    outCov[r, c] = validCount / (float)totalSamples;

                    ushort bestFlag = 0;
                    int bestCnt = -1;
                    foreach (var kv in flagCounts)
                    {
                        if (kv.Value > bestCnt) { bestCnt = kv.Value; bestFlag = kv.Key; }
                    }
                    outFlags[r, c] = bestFlag;
                }
            }
        }

        return new NavGrid(outHeight, outFlags, outCov);
    }

    private static bool TryFitPlane(
        (double X, double Y)[] xy,
        (float X, float Y, float Z)[] verts,
        out double a, out double b, out double c)
    {
        int n = xy.Length;
        using var matA = new Mat(n, 3, MatType.CV_64FC1);
        using var vecB = new Mat(n, 1, MatType.CV_64FC1);
        using var sol = new Mat(3, 1, MatType.CV_64FC1);

        for (int i = 0; i < n; i++)
        {
            matA.Set(i, 0, xy[i].X);
            matA.Set(i, 1, xy[i].Y);
            matA.Set(i, 2, 1.0);
            vecB.Set(i, 0, (double)verts[i].Y);
        }

        if (!Cv2.Solve(matA, vecB, sol, DecompTypes.SVD))
        {
            a = b = c = 0;
            return false;
        }
        a = sol.Get<double>(0, 0);
        b = sol.Get<double>(1, 0);
        c = sol.Get<double>(2, 0);
        return double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c);
    }
}
