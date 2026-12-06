using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.MapScanner.Reconstruct;

public sealed record WorldGrid(
    int GxMin = 320,
    int GzMin = 128,
    int Width = 208,
    int Height = 144,
    double MetersPerCell = 0.6,
    double OriginGx = 416.0,
    double OriginGz = 208.0)
{
    public (double Col, double Row) GridPosition(double gx, double gz) =>
        (gx - GxMin, GzMin + Height - 1 - gz);

    public (double Col, double Row) WorldPosition(double x, double z) =>
        GridPosition(x / MetersPerCell + OriginGx, z / MetersPerCell + OriginGz);
}

public sealed record NavPolygon((float X, float Y, float Z)[] Vertices, ushort Flags);

public sealed record NavGrid(float[,] Height, ushort[,] Flags, float[,] Coverage);

/// <summary>
/// Pure binary parser for Petit Planet BTID (BlockTerrainInfo) and NVDB (Navmesh) files,
/// plus multi-sample navmesh height rasterization onto the 208x144 WorldGrid.
/// </summary>
public static class BtidNvdbParser
{
    public static (short Gx, short Gz)[] ParseBtid(ReadOnlySpan<byte> data, MapKey? key = null)
    {
        if (data.Length < 24) throw new InvalidDataException("Truncated BTID header.");
        if (data[0] != (byte)'B' || data[1] != (byte)'T' || data[2] != (byte)'I' || data[3] != (byte)'D')
            throw new InvalidDataException("Invalid BTID magic.");

        uint version = BinaryPrimitives.ReadUInt32LittleEndian(data[4..8]);
        uint scene = BinaryPrimitives.ReadUInt32LittleEndian(data[8..12]);
        uint mapId = BinaryPrimitives.ReadUInt32LittleEndian(data[12..16]);
        uint regions = BinaryPrimitives.ReadUInt32LittleEndian(data[20..24]);

        if (version != 2) throw new InvalidDataException($"Unsupported BTID version: {version}");
        if (key is not null && (scene != key.Scene || mapId != key.MapId))
            throw new InvalidDataException($"BTID belongs to {scene}_{mapId}, expected {key.Prefix}.");

        int offset = 24;
        var cells = new List<(short, short)>();
        for (int r = 0; r < regions; r++)
        {
            if (offset + 24 > data.Length) throw new InvalidDataException("Truncated BTID region header.");
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(data[(offset + 20)..(offset + 24)]);
            offset += 24;
            int byteLen = checked((int)count * 4);
            if (offset + byteLen > data.Length) throw new InvalidDataException("Truncated BTID region cells.");

            for (int i = 0; i < count; i++)
            {
                short gx = BinaryPrimitives.ReadInt16LittleEndian(data[(offset + i * 4)..(offset + i * 4 + 2)]);
                short gz = BinaryPrimitives.ReadInt16LittleEndian(data[(offset + i * 4 + 2)..(offset + i * 4 + 4)]);
                cells.Add((gx, gz));
            }
            offset += byteLen;
        }

        if (offset != data.Length) throw new InvalidDataException("Unexpected trailing bytes after BTID regions.");
        return [.. cells];
    }

    public static Dictionary<string, bool[,]> LoadBtidMasks(GameCacheSnapshot snapshot, MapKey key, WorldGrid grid)
    {
        var masks = new Dictionary<string, bool[,]>(StringComparer.Ordinal);
        foreach (var (name, path) in snapshot.LayerPaths)
        {
            byte[] bytes = File.ReadAllBytes(path);
            var cells = ParseBtid(bytes, key);
            var mask = new bool[grid.Height, grid.Width];
            foreach (var (gx, gz) in cells)
            {
                var (cx, ry) = grid.GridPosition(gx, gz);
                int ix = (int)Math.Round(cx);
                int iy = (int)Math.Round(ry);
                if ((uint)ix < (uint)grid.Width && (uint)iy < (uint)grid.Height)
                    mask[iy, ix] = true;
            }
            masks[name] = mask;
        }
        return masks;
    }

    public static List<NavPolygon> ParseNvdb(ReadOnlySpan<byte> data, int surface = 0, MapKey? key = null)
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

    public static NavGrid RasterizeNavmesh(IReadOnlyList<NavPolygon> polygons, WorldGrid grid, int samples = 6)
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
                var (cx, cy) = grid.WorldPosition(vx, vz);
                xy[i] = (cx, cy);
                int px = (int)Math.Round((cx + 0.5) * samples - 0.5);
                int py = (int)Math.Round((cy + 0.5) * samples - 0.5);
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

            // Fit plane y = a*x + b*z + c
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
                    double gy = (py + 0.5) / samples - 0.5;
                    for (int dx = 0; dx < mw; dx++)
                    {
                        if (mRow[dx] == 0) continue;
                        int px = left + dx;
                        float val;
                        if (hasPlane)
                        {
                            double gx = (px + 0.5) / samples - 0.5;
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
