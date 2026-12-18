using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace BetterPetitPlanet.GameTask.MapScanner.Reconstruct;

public readonly record struct UblkHeader(
    uint MapId,
    uint Scene,
    uint Uid,
    int PayloadOffset,
    int PayloadLength);

/// <summary>
/// Parsed SceneUgcCache (UBLK) terrain ground truth aligned onto the canonical WorldGrid:
/// - VertexElevation / VertexWater live on the 5x5-per-chunk vertex lattice (r = GzMaxExclusive - vz, c = vx - GxMin),
///   which matches PetitMaker's terrain cell lattice (offset -0.5 relative to BTID/object cells).
/// - CellRoad lives on the 4x4-per-chunk cell lattice (r = GzMaxExclusive - 1 - gz, c = gx - GxMin),
///   which matches BTID layers and PetitMaker object placement coordinates.
/// </summary>
public sealed record UblkTerrainData(
    UblkHeader Header,
    int ChunkCount,
    byte[,] VertexElevation,
    byte[,] VertexWater,
    bool[,] VertexCovered,
    byte[,] CellRoad,
    bool[,] CellCovered,
    int WaterVertexCount,
    int RoadCellCount,
    IReadOnlyDictionary<byte, int> RoadMaterialCounts,
    bool[,]? ElevationCovered = null,
    bool[,]? WaterCovered = null);

/// <summary>
/// Pure binary + Protobuf wire decoder for Petit Planet SceneCache\SceneUgcCache\*.cache (UBLK) files.
/// Extracts exact integer elevation tiers (Field 6), exact 6x6/6x5 inland water &amp; waterfall spouts (Field 7),
/// and exact paved road material IDs (Field 8) with zero external protobuf dependencies.
/// </summary>
public static class UblkTerrainParser
{
    public static string? FindMatchingFile(string root, MapKey key, string uid)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(uid))
            return null;
        string directory = Path.Combine(root, "SceneCache", "SceneUgcCache");
        if (!Directory.Exists(directory)) return null;
        return Directory.EnumerateFiles(directory, "*.cache", SearchOption.AllDirectories)
            .Where(path => TryReadHeaderFromFile(path, out var header) &&
                header.MapId == key.MapId && header.Scene == key.Scene &&
                header.Uid.ToString() == uid)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
    }
    public const int HeaderBytes = 40;
    public const byte WaterNone = 0;
    public const byte WaterInland = 1;
    public const byte WaterCoastalBorder = 3;

    public static bool TryReadHeader(ReadOnlySpan<byte> data, out UblkHeader header)
    {
        header = default;
        if (data.Length < HeaderBytes) return false;
        if (data[0] != (byte)'U' || data[1] != (byte)'B' || data[2] != (byte)'L' || data[3] != (byte)'K')
            return false;

        uint mapId = BinaryPrimitives.ReadUInt32LittleEndian(data[4..8]);
        uint scene = BinaryPrimitives.ReadUInt32LittleEndian(data[8..12]);
        uint uid = BinaryPrimitives.ReadUInt32LittleEndian(data[12..16]);
        uint payloadLen = BinaryPrimitives.ReadUInt32LittleEndian(data[36..40]);

        if (payloadLen > data.Length - HeaderBytes) return false;
        int actualPayloadLen = payloadLen > 0 && HeaderBytes + payloadLen <= (uint)data.Length
            ? (int)payloadLen
            : data.Length - HeaderBytes;
        if (actualPayloadLen <= 0) return false;

        header = new UblkHeader(mapId, scene, uid, HeaderBytes, actualPayloadLen);
        return true;
    }

    public static bool TryReadHeaderFromFile(string path, out UblkHeader header)
    {
        header = default;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length < HeaderBytes) return false;
            Span<byte> buf = stackalloc byte[HeaderBytes];
            int read = fs.Read(buf);
            if (read < HeaderBytes) return false;
            if (buf[0] != (byte)'U' || buf[1] != (byte)'B' || buf[2] != (byte)'L' || buf[3] != (byte)'K')
                return false;

            uint mapId = BinaryPrimitives.ReadUInt32LittleEndian(buf[4..8]);
            uint scene = BinaryPrimitives.ReadUInt32LittleEndian(buf[8..12]);
            uint uid = BinaryPrimitives.ReadUInt32LittleEndian(buf[12..16]);
            uint payloadLen = BinaryPrimitives.ReadUInt32LittleEndian(buf[36..40]);
            if (payloadLen > fs.Length - HeaderBytes) return false;
            int actualPayloadLen = payloadLen > 0 && HeaderBytes + payloadLen <= fs.Length
                ? (int)payloadLen
                : (int)(fs.Length - HeaderBytes);
            if (actualPayloadLen <= 0) return false;

            header = new UblkHeader(mapId, scene, uid, HeaderBytes, actualPayloadLen);
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or OverflowException or ArgumentException)
        {
            return false;
        }
    }

    public static UblkTerrainData? TryParseFile(string? path, WorldGrid grid)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;
        try
        {
            return Parse(GameCacheSnapshotService.ReadAllBytesShared(path), grid);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or OverflowException or ArgumentException)
        {
            return null;
        }
    }

    public static UblkTerrainData Parse(ReadOnlySpan<byte> data, WorldGrid grid)
    {
        if (!TryReadHeader(data, out var header))
            throw new InvalidDataException("Invalid UBLK cache header.");

        var payload = data.Slice(header.PayloadOffset, header.PayloadLength);
        var vertexElev = new byte[grid.Height, grid.Width];
        var vertexWater = new byte[grid.Height, grid.Width];
        var vertexCovered = new bool[grid.Height, grid.Width];
        var elevationCovered = new bool[grid.Height, grid.Width];
        var waterCovered = new bool[grid.Height, grid.Width];
        var cellRoad = new byte[grid.Height, grid.Width];
        var cellCovered = new bool[grid.Height, grid.Width];

        int chunkCount = 0;
        int pos = 0;
        while (pos < payload.Length)
        {
            ulong tag = ReadVarint(payload, ref pos);
            int fieldNumber = (int)(tag >> 3);
            int wireType = (int)(tag & 7);

            if (fieldNumber == 1 && wireType == 2)
            {
                int len = checked((int)ReadVarint(payload, ref pos));
                if (pos + len > payload.Length)
                    throw new InvalidDataException("Truncated UBLK chunk entry.");
                ParseChunk(payload.Slice(pos, len), grid, vertexElev, vertexWater, vertexCovered, cellRoad, cellCovered, elevationCovered, waterCovered);
                pos += len;
                chunkCount++;
            }
            else
            {
                SkipWireField(payload, wireType, ref pos);
            }
        }

        int waterVertexCount = 0;
        int roadCellCount = 0;
        var roadCounts = new Dictionary<byte, int>();

        for (int r = 0; r < grid.Height; r++)
        {
            for (int c = 0; c < grid.Width; c++)
            {
                if (vertexCovered[r, c] && vertexWater[r, c] == WaterInland)
                    waterVertexCount++;
                if (cellCovered[r, c] && cellRoad[r, c] != 0)
                {
                    roadCellCount++;
                    byte mat = cellRoad[r, c];
                    roadCounts[mat] = roadCounts.GetValueOrDefault(mat) + 1;
                }
            }
        }

        return new UblkTerrainData(
            Header: header,
            ChunkCount: chunkCount,
            VertexElevation: vertexElev,
            VertexWater: vertexWater,
            VertexCovered: vertexCovered,
            CellRoad: cellRoad,
            CellCovered: cellCovered,
            WaterVertexCount: waterVertexCount,
            RoadCellCount: roadCellCount,
            RoadMaterialCounts: roadCounts,
            ElevationCovered: elevationCovered,
            WaterCovered: waterCovered);
    }

    /// <summary>
    /// Separates UBLK inland water vertices into calm pool/river water vs steep waterfall
    /// spouts and cliff-wall cascades (where local 4-neighbor elevation spans >= 2 tiers).
    /// This cleanly splits upper 6x6 highland ponds from lower 6x5 waterfall drop pools.
    /// </summary>
    public static (bool[,] PoolWaterMask, bool[,] WaterfallSpoutMask) SeparateWaterAndWaterfalls(UblkTerrainData ublk)
    {
        int rows = ublk.VertexWater.GetLength(0);
        int cols = ublk.VertexWater.GetLength(1);
        var poolWater = new bool[rows, cols];
        var spouts = new bool[rows, cols];
        var waterCovered = ublk.WaterCovered ?? ublk.VertexCovered;
        var elevCovered = ublk.ElevationCovered ?? ublk.VertexCovered;

        ReadOnlySpan<(int Dy, int Dx)> dirs4 = [(-1, 0), (1, 0), (0, -1), (0, 1)];

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                if (!waterCovered[r, c] || ublk.VertexWater[r, c] != WaterInland)
                    continue;

                if (!elevCovered[r, c])
                {
                    poolWater[r, c] = true;
                    continue;
                }

                int e = ublk.VertexElevation[r, c];
                int minE = e, maxE = e;
                foreach (var (dy, dx) in dirs4)
                {
                    int ny = r + dy, nx = c + dx;
                    if ((uint)ny >= (uint)rows || (uint)nx >= (uint)cols || !elevCovered[ny, nx])
                        continue;
                    int ne = ublk.VertexElevation[ny, nx];
                    if (ne < minE) minE = ne;
                    if (ne > maxE) maxE = ne;
                }

                // Waterfall lip (elev=4 touching 3 and 1) and cliff cascade (elev=1 touching 4 and 0)
                // always span >= 2 elevation tiers across their 4-neighborhood.
                if (maxE - minE >= 2)
                    spouts[r, c] = true;
                else
                    poolWater[r, c] = true;
            }
        }

        return (poolWater, spouts);
    }

    private static void ParseChunk(
        ReadOnlySpan<byte> chunk,
        WorldGrid grid,
        byte[,] vertexElev,
        byte[,] vertexWater,
        bool[,] vertexCovered,
        byte[,] cellRoad,
        bool[,] cellCovered,
        bool[,] elevationCovered,
        bool[,] waterCovered)
    {
        bool hasCoord = false;
        int cx = 0, cz = 0;
        ReadOnlySpan<byte> f6Elev = default;
        ReadOnlySpan<byte> f7Water = default;
        ReadOnlySpan<byte> f8Road = default;

        int pos = 0;
        while (pos < chunk.Length)
        {
            ulong tag = ReadVarint(chunk, ref pos);
            int fn = (int)(tag >> 3);
            int wt = (int)(tag & 7);

            if (wt == 2)
            {
                int len = checked((int)ReadVarint(chunk, ref pos));
                if (pos + len > chunk.Length)
                    throw new InvalidDataException("Truncated UBLK chunk field.");
                var slice = chunk.Slice(pos, len);
                pos += len;

                switch (fn)
                {
                    case 1:
                        ParseChunkCoord(slice, out cx, out cz);
                        hasCoord = true;
                        break;
                    case 6:
                        f6Elev = slice;
                        break;
                    case 7:
                        f7Water = slice;
                        break;
                    case 8:
                        f8Road = slice;
                        break;
                }
            }
            else
            {
                SkipWireField(chunk, wt, ref pos);
            }
        }

        if (!hasCoord) return;

        // 5x5 shared terrain vertices -> terrain grid (r = GzMaxExclusive - vz, c = vx - GxMin)
        if (f6Elev.Length == 25 || f7Water.Length == 25)
        {
            for (int dz = 0; dz < 5; dz++)
            {
                int vz = cz * 4 + dz;
                int r = grid.GzMaxExclusive - vz;
                if ((uint)r >= (uint)grid.Height) continue;

                for (int dx = 0; dx < 5; dx++)
                {
                    int vx = cx * 4 + dx;
                    int c = vx - grid.GxMin;
                    if ((uint)c >= (uint)grid.Width) continue;

                    int idx = dz * 5 + dx;
                    vertexCovered[r, c] = true;
                    if (f6Elev.Length == 25)
                    {
                        vertexElev[r, c] = f6Elev[idx];
                        elevationCovered[r, c] = true;
                    }
                    if (f7Water.Length == 25)
                    {
                        vertexWater[r, c] = f7Water[idx];
                        waterCovered[r, c] = true;
                    }
                }
            }
        }

        // 4x4 cell coatings -> BTID/object grid (r = GzMaxExclusive - 1 - gz, c = gx - GxMin)
        if (f8Road.Length == 16)
        {
            for (int dz = 0; dz < 4; dz++)
            {
                int gz = cz * 4 + dz;
                int r = grid.GzMaxExclusive - 1 - gz;
                if ((uint)r >= (uint)grid.Height) continue;

                for (int dx = 0; dx < 4; dx++)
                {
                    int gx = cx * 4 + dx;
                    int c = gx - grid.GxMin;
                    if ((uint)c >= (uint)grid.Width) continue;

                    cellCovered[r, c] = true;
                    cellRoad[r, c] = f8Road[dz * 4 + dx];
                }
            }
        }
    }

    private static void ParseChunkCoord(ReadOnlySpan<byte> buf, out int cx, out int cz)
    {
        cx = 0;
        cz = 0;
        int pos = 0;
        while (pos < buf.Length)
        {
            ulong tag = ReadVarint(buf, ref pos);
            int fn = (int)(tag >> 3);
            int wt = (int)(tag & 7);
            if (wt == 0)
            {
                ulong v = ReadVarint(buf, ref pos);
                if (fn == 1) cx = unchecked((int)v);
                else if (fn == 2) cz = unchecked((int)v);
            }
            else
            {
                SkipWireField(buf, wt, ref pos);
            }
        }
    }

    private static ulong ReadVarint(ReadOnlySpan<byte> buf, ref int pos)
    {
        ulong result = 0;
        int shift = 0;
        while (pos < buf.Length)
        {
            byte b = buf[pos++];
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                return result;
            shift += 7;
            if (shift >= 64)
                throw new InvalidDataException("Malformed protobuf varint in UBLK.");
        }
        throw new InvalidDataException("Unexpected EOF while reading protobuf varint in UBLK.");
    }

    private static void SkipWireField(ReadOnlySpan<byte> buf, int wireType, ref int pos)
    {
        switch (wireType)
        {
            case 0:
                _ = ReadVarint(buf, ref pos);
                break;
            case 1:
                pos += 8;
                break;
            case 2:
                int len = checked((int)ReadVarint(buf, ref pos));
                pos += len;
                break;
            case 5:
                pos += 4;
                break;
            default:
                throw new InvalidDataException($"Unsupported protobuf wire type {wireType} in UBLK.");
        }
        if (pos > buf.Length)
            throw new InvalidDataException("Truncated protobuf field in UBLK.");
    }
}
