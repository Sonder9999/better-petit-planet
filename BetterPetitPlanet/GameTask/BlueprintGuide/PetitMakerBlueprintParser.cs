using System;
using System.Collections.Generic;
using System.IO;
using BetterPetitPlanet.GameTask.MapScanner;
using BetterPetitPlanet.GameTask.MapScanner.Reconstruct;
using Newtonsoft.Json.Linq;

namespace BetterPetitPlanet.GameTask.BlueprintGuide;

/// <summary>
/// Parses PetitMaker v3 JSON blueprints (RLE cells over Hexia 169x140 or custom templates)
/// and converts live fused NVDB/BTID/UBLK cache models into aligned BlueprintGrid instances.
/// </summary>
public static class PetitMakerBlueprintParser
{
    public const int HexiaWidth = IslandTerrainDiagnostics.HexiaWidth;    // 169
    public const int HexiaHeight = IslandTerrainDiagnostics.HexiaHeight;  // 140
    public static readonly GridRect HexiaPlazaRect = new(
        IslandTerrainDiagnostics.PlazaHexiaX,
        IslandTerrainDiagnostics.PlazaHexiaY,
        IslandTerrainDiagnostics.PlazaWidth + 1,   // x=79..99 inclusive border
        IslandTerrainDiagnostics.PlazaHeight + 1); // y=64..91 inclusive border

    public static BlueprintGrid ParseJsonFile(string filePath)
    {
        string json = File.ReadAllText(filePath);
        string defaultName = Path.GetFileNameWithoutExtension(filePath);
        return ParseJson(json, defaultName, filePath);
    }

    public static BlueprintGrid ParseJson(string json, string? fallbackName = null, string? sourcePath = null)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidDataException("蓝图 JSON 内容为空。");

        var root = JObject.Parse(json);
        int version = root.Value<int?>("version") ?? 0;
        if (version != PetitMakerExporter.SaveVersion)
            throw new InvalidDataException($"仅支持 PetitMaker v{PetitMakerExporter.SaveVersion} 蓝图（当前版本：{version}）。");

        string templateId = root.Value<string>("templateId") ?? "hexia";
        var templateObj = root["template"] as JObject;
        var terrainObj = root["terrain"] as JObject;

        string? cellsRle = root.Value<string>("cells") ?? terrainObj?.Value<string>("cells");
        if (string.IsNullOrWhiteSpace(cellsRle))
            throw new InvalidDataException("蓝图缺少 cells 地形编码字段。");

        var tokens = PetitMakerExporter.RleDecode(cellsRle);
        if (tokens.Count == 0)
            throw new InvalidDataException("蓝图 cells 解码结果为空。");

        int width = templateObj?.Value<int?>("width")
            ?? terrainObj?.Value<int?>("width")
            ?? (string.Equals(templateId, "hexia", StringComparison.OrdinalIgnoreCase) ? HexiaWidth : 0);
        int height = templateObj?.Value<int?>("height")
            ?? terrainObj?.Value<int?>("height")
            ?? (string.Equals(templateId, "hexia", StringComparison.OrdinalIgnoreCase) ? HexiaHeight : 0);

        if (width <= 0 || height <= 0)
        {
            if (tokens.Count == HexiaWidth * HexiaHeight)
            {
                width = HexiaWidth;
                height = HexiaHeight;
            }
            else
            {
                throw new InvalidDataException($"无法推断蓝图尺寸（cells={tokens.Count}, templateId={templateId}）。");
            }
        }

        if (tokens.Count != width * height)
            throw new InvalidDataException($"蓝图网格尺寸不匹配：期望 {width}x{height}={width * height}，实际解码 {tokens.Count} 格。");

        // Optional zones mask from custom template (0=void, 1=beach, 2=grass)
        List<string>? zoneTokens = null;
        string? zonesRle = templateObj?.Value<string>("zones");
        if (!string.IsNullOrWhiteSpace(zonesRle))
        {
            var decodedZones = PetitMakerExporter.RleDecode(zonesRle);
            if (decodedZones.Count == width * height)
                zoneTokens = decodedZones;
        }

        var cells = new BlueprintCell[height, width];
        for (int y = 0; y < height; y++)
        {
            int rowBase = y * width;
            for (int x = 0; x < width; x++)
            {
                int idx = rowBase + x;
                bool buildable = zoneTokens is null || zoneTokens[idx] == "2";
                var (terrainType, elev) = ParseCellToken(tokens[idx]);
                cells[y, x] = new BlueprintCell(terrainType, elev, buildable);
            }
        }

        GridRect? plaza = null;
        if (string.Equals(templateId, "hexia", StringComparison.OrdinalIgnoreCase) &&
            width == HexiaWidth && height == HexiaHeight)
        {
            plaza = HexiaPlazaRect;
        }

        int objCount = root["objects"] is JArray arr ? arr.Count : 0;
        string name = templateObj?.Value<string>("name")
            ?? (!string.IsNullOrWhiteSpace(fallbackName) ? fallbackName : templateId);

        return new BlueprintGrid(
            Width: width,
            Height: height,
            TemplateId: templateId,
            Name: name,
            Cells: cells,
            PlazaRect: plaza,
            ObjectCount: objCount,
            SourcePath: sourcePath);
    }

    /// <summary>
    /// Parses a single PetitMaker cell token:
    /// "_" -> (0, 0), "t1:2" or "t1:2:SSSS" -> (1, 2), "t2:0" -> (2, 0).
    /// </summary>
    public static (byte TerrainType, byte Elevation) ParseCellToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token) || token == "_")
            return (0, 0);

        if (token.Length >= 4 && (token[0] == 't' || token[0] == 'T'))
        {
            int firstColon = token.IndexOf(':');
            if (firstColon > 1 && int.TryParse(token.AsSpan(1, firstColon - 1), out int tType))
            {
                int secondColon = token.IndexOf(':', firstColon + 1);
                ReadOnlySpan<char> elevSpan = secondColon > firstColon
                    ? token.AsSpan(firstColon + 1, secondColon - firstColon - 1)
                    : token.AsSpan(firstColon + 1);
                if (int.TryParse(elevSpan, out int elev))
                {
                    return ((byte)Math.Clamp(tType, 0, 2), (byte)Math.Clamp(elev, 0, byte.MaxValue));
                }
            }
        }

        return (0, 0);
    }

    /// <summary>
    /// Converts a fused live game cache result into a BlueprintGrid aligned with Hexia (169x140)
    /// when Hexia-aligned (or forced to Hexia dimensions), or native 208x192 otherwise.
    /// </summary>
    public static BlueprintGrid FromLiveCache(
        GameCacheFusionResult fused,
        IslandDiagnosticsReport report,
        bool preferHexiaFrame = true)
    {
        int srcH = fused.InlandWaterMask.GetLength(0);
        int srcW = fused.InlandWaterMask.GetLength(1);
        bool useHexia = (report.IsHexiaAligned || preferHexiaFrame)
            && srcW >= IslandTerrainDiagnostics.HexiaOffsetX + HexiaWidth
            && srcH >= IslandTerrainDiagnostics.HexiaOffsetY + HexiaHeight;

        int outW = useHexia ? HexiaWidth : srcW;
        int outH = useHexia ? HexiaHeight : srcH;
        int ox = useHexia ? IslandTerrainDiagnostics.HexiaOffsetX : 0;
        int oy = useHexia ? IslandTerrainDiagnostics.HexiaOffsetY : 0;

        var cells = new BlueprintCell[outH, outW];
        for (int y = 0; y < outH; y++)
        {
            int r = oy + y;
            for (int x = 0; x < outW; x++)
            {
                int c = ox + x;
                bool isGrass = fused.CoastGround[r, c] == GameCacheTerrainFuser.ZoneGrass;
                if (!isGrass)
                {
                    cells[y, x] = new BlueprintCell(0, 0, IsBuildable: false);
                    continue;
                }

                if (fused.InlandWaterMask[r, c])
                {
                    byte we = (byte)Math.Clamp(fused.WaterElevationGrid[r, c], 0, byte.MaxValue);
                    cells[y, x] = new BlueprintCell(2, we, IsBuildable: true);
                }
                else
                {
                    byte le = (byte)Math.Clamp(fused.LandElevationGrid[r, c], 0, byte.MaxValue);
                    cells[y, x] = le > 0
                        ? new BlueprintCell(1, le, IsBuildable: true)
                        : new BlueprintCell(0, 0, IsBuildable: true);
                }
            }
        }

        return new BlueprintGrid(
            Width: outW,
            Height: outH,
            TemplateId: useHexia ? "hexia" : $"custom-{report.MapKeyPrefix}",
            Name: $"实时缓存 ({report.MapKeyPrefix})",
            Cells: cells,
            PlazaRect: useHexia ? HexiaPlazaRect : null,
            ObjectCount: report.Buildings.Count);
    }
}
