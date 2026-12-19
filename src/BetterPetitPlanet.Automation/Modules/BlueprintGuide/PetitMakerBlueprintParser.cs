using System;
using System.Collections.Generic;
using System.IO;
using BetterPetitPlanet.Automation.Modules.MapScanner;
using BetterPetitPlanet.Automation.Modules.MapScanner.Reconstruct;
using System.Text.Json.Nodes;

namespace BetterPetitPlanet.Automation.Modules.BlueprintGuide;

/// <summary>
/// Parses PetitMaker v3 JSON blueprints (RLE cells over Hexia 169x140 or custom templates)
/// and converts live fused NVDB/BTID/UBLK cache models into aligned BlueprintGrid instances.
/// </summary>
public static class PetitMakerBlueprintParser
{
    private const int MaxCells = 262144;
    public const int HexiaWidth = IslandTerrainDiagnostics.HexiaWidth;    // 169
    public const int HexiaHeight = IslandTerrainDiagnostics.HexiaHeight;  // 140
    public static readonly GridRect HexiaPlazaRect = new(
        IslandTerrainDiagnostics.PlazaHexiaX,
        IslandTerrainDiagnostics.PlazaHexiaY,
        IslandTerrainDiagnostics.PlazaWidth + 1,   // x=79..99 inclusive border
        IslandTerrainDiagnostics.PlazaHeight + 1); // y=64..91 inclusive border

    public static BlueprintGrid ParseJSONFile(string filePath)
    {
        if (new FileInfo(filePath).Length > 16 * 1024 * 1024)
            throw new InvalidDataException("BlueprintFileTooLarge");
        string json = File.ReadAllText(filePath);
        string defaultName = Path.GetFileNameWithoutExtension(filePath);
        return ParseJSON(json, defaultName, filePath);
    }

    public static BlueprintGrid ParseJSON(string json, string? fallbackName = null, string? sourcePath = null)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidDataException("BlueprintInvalid");

        var root = JsonNode.Parse(json)?.AsObject() ?? throw new InvalidDataException("BlueprintInvalid");
        int version = root["version"]?.GetValue<int>() ?? 0;
        if (version != PetitMakerExporter.SaveVersion)
            throw new InvalidDataException("BlueprintVersion");

        string templateId = root["templateId"]?.GetValue<string>() ?? "hexia";
        var templateObj = root["template"] as JsonObject;
        var terrainObj = root["terrain"] as JsonObject;

        string? cellsRLE = root["cells"]?.GetValue<string>() ?? terrainObj?["cells"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(cellsRLE))
            throw new InvalidDataException("BlueprintInvalid");

        var tokens = PetitMakerExporter.RLEDecode(cellsRLE, MaxCells);
        if (tokens.Count == 0)
            throw new InvalidDataException("BlueprintInvalid");

        int width = templateObj?["width"]?.GetValue<int>()
            ?? terrainObj?["width"]?.GetValue<int>()
            ?? (string.Equals(templateId, "hexia", StringComparison.OrdinalIgnoreCase) ? HexiaWidth : 0);
        int height = templateObj?["height"]?.GetValue<int>()
            ?? terrainObj?["height"]?.GetValue<int>()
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
                throw new InvalidDataException("BlueprintInvalid");
            }
        }

        if (width > 2048 || height > 2048 || tokens.Count != (long)width * height)
            throw new InvalidDataException("BlueprintInvalid");

        // Optional zones mask from custom template (0=void, 1=beach, 2=grass)
        List<string>? zoneTokens = null;
        string? zonesRLE = templateObj?["zones"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(zonesRLE))
        {
            var decodedZones = PetitMakerExporter.RLEDecode(zonesRLE, tokens.Count);
            if (decodedZones.Count != tokens.Count)
                throw new InvalidDataException("BlueprintZoneSize");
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

        int objCount = root["objects"] is JsonArray arr ? arr.Count : 0;
        string name = templateObj?["name"]?.GetValue<string>()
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
    /// when Hexia-aligned, or the native grid otherwise.
    /// </summary>
    public static BlueprintGrid FromLiveCache(
        GameCacheFusionResult fused,
        IslandDiagnosticsReport report,
        bool preferHexiaFrame = true)
    {
        int srcH = fused.InlandWaterMask.GetLength(0);
        int srcW = fused.InlandWaterMask.GetLength(1);
        bool useHexia = preferHexiaFrame && report.IsHexiaAligned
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
            Name: report.MapKeyPrefix,
            Cells: cells,
            PlazaRect: useHexia ? HexiaPlazaRect : null,
            ObjectCount: report.Buildings.Count);
    }
}
