using BetterPetitPlanet.Automation.IslandCache;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenCvSharp;
using Drawing = System.Drawing;
using Imaging = System.Drawing.Imaging;

namespace BetterPetitPlanet.Automation.Modules.MapScanner;

/// <summary>
/// Lightweight summary parsed from a PetitMaker v3 SaveFile JSON payload for UI badges and bridge validation.
/// </summary>
public sealed record PetitMakerSaveSummary(
    int Version,
    string TemplateId,
    string PlanetName,
    int Width,
    int Height,
    int ObjectCount,
    int FarmlandCount);

/// <summary>
/// Exports a chunk-aligned TerrainModel to a PetitMaker v3 SaveFile JSON payload
/// and renders a side-by-side square-chunk visual comparison image.
/// </summary>
public static class PetitMakerExporter
{
    public const int SaveVersion = 3;
    public const string FarmlandCatalogId = "path-tilled-soil";
    private static readonly JsonSerializerOptions IndentedJSON = new() { WriteIndented = true };
    private const string PlanetTemplatePrefix = "custom-";
    private const uint FnvBasis = 0x811C9DC5u;
    private const uint FnvPrime = 0x01000193u;

    private const int ZoneVoid = 0;
    private const int ZoneBeach = 1;
    private const int ZoneGrass = 2;

    private const int TerrainNone = 0;
    private const int TerrainMountain = 1;
    private const int TerrainWater = 2;

    public static uint Fnv1a32(string text, uint basis = FnvBasis)
    {
        uint h = basis;
        foreach (char ch in text)
        {
            h = (h ^ ch) * FnvPrime;
        }
        return h;
    }

    public static string Fnv1aHex(string text) => Fnv1a32(text).ToString("x8");

    public static string ComputePlanetTemplateId(int width, int height, int[,] zones2d)
    {
        var sb = new StringBuilder();
        for (int y = 0; y < height; y++)
        {
            if (y > 0) sb.Append('/');
            for (int x = 0; x < width; x++) sb.Append(zones2d[y, x]);
        }
        string payload = string.Join('|', width.ToString(), height.ToString(), "0", "0", "0", "0", "0", sb.ToString(), "");
        return PlanetTemplatePrefix + Fnv1aHex(payload);
    }

    public static string RleEncode(IReadOnlyList<string> tokens)
    {
        if (tokens.Count == 0) return string.Empty;
        var runs = new List<string>();
        string curr = tokens[0];
        int count = 1;
        for (int i = 1; i < tokens.Count; i++)
        {
            if (tokens[i] == curr)
            {
                count++;
            }
            else
            {
                runs.Add(count > 1 ? $"{count}*{curr}" : curr);
                curr = tokens[i];
                count = 1;
            }
        }
        runs.Add(count > 1 ? $"{count}*{curr}" : curr);
        return string.Join(',', runs);
    }

    public static List<string> RleDecode(string encoded) => RLEDecode(encoded, int.MaxValue);

    internal static List<string> RLEDecode(string encoded, int maxCells)
    {
        var output = new List<string>();
        if (string.IsNullOrEmpty(encoded)) return output;
        foreach (var part in encoded.Split(','))
        {
            int star = part.IndexOf('*');
            if (star >= 0)
            {
                if (!int.TryParse(part.AsSpan(0, star), out int cnt) || cnt < 1 || cnt > maxCells - output.Count)
                    throw new InvalidDataException("InvalidRLECount");
                string tok = part[(star + 1)..];
                for (int i = 0; i < cnt; i++) output.Add(tok);
            }
            else
            {
                if (output.Count >= maxCells) throw new InvalidDataException("InvalidRLECount");
                output.Add(part);
            }
        }
        return output;
    }

    public static string FormatTerrainToken(int terrainType, int elevation, string? corners = null)
    {
        if (terrainType == TerrainNone) return "_";
        string tok = $"t{terrainType}:{elevation}";
        if (!string.IsNullOrEmpty(corners) && corners != "SSSS")
            tok += ":" + corners;
        return tok;
    }

    public static Dictionary<string, object> ExportPetitMakerSave(
        TerrainModel model,
        ChunkGrid? chunkGrid = null,
        string planetName = "Scanned Planet",
        string? templateId = null)
    {
        int chunkSize = chunkGrid?.ChunkSize ?? MapChunkGridDetector.ChunkSize;
        var inlandWater = MapTerrainModeler.FindInlandWaterMask(model.TerrainGrid);

        int rows = model.Rows, cols = model.Cols;
        int chunksX = Math.Max(1, (cols + chunkSize - 1) / chunkSize);
        int chunksY = Math.Max(1, (rows + chunkSize - 1) / chunkSize);
        int width = chunksX * chunkSize;
        int height = chunksY * chunkSize;

        var zoneTokens = new List<string>(width * height);
        var cellTokens = new List<string>(width * height);
        var zones2d = new int[height, width];

        int mountainCells = 0, waterCells = 0, grassCells = 0, beachCells = 0;

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if (y >= rows || x >= cols)
                {
                    zones2d[y, x] = ZoneVoid;
                    zoneTokens.Add(ZoneVoid.ToString());
                    cellTokens.Add("_");
                    continue;
                }

                int clsId = model.TerrainGrid[y, x];
                int elev = model.ElevationGrid[y, x];
                bool isInland = inlandWater[y, x];

                if (isInland)
                {
                    zones2d[y, x] = ZoneGrass;
                    zoneTokens.Add(ZoneGrass.ToString());
                    grassCells++;
                    cellTokens.Add(FormatTerrainToken(TerrainWater, 0));
                    waterCells++;
                }
                else if (clsId is 3 or 4 or 5 or 6)
                {
                    zones2d[y, x] = ZoneGrass;
                    zoneTokens.Add(ZoneGrass.ToString());
                    grassCells++;
                    if (elev >= 2 || clsId == 5)
                    {
                        int pmElev = Math.Clamp(elev >= 2 ? elev - 1 : 1, 1, 9);
                        cellTokens.Add(FormatTerrainToken(TerrainMountain, pmElev));
                        mountainCells++;
                    }
                    else
                    {
                        cellTokens.Add("_");
                    }
                }
                else if (clsId == 2)
                {
                    zones2d[y, x] = ZoneBeach;
                    zoneTokens.Add(ZoneBeach.ToString());
                    beachCells++;
                    cellTokens.Add("_");
                }
                else
                {
                    zones2d[y, x] = ZoneVoid;
                    zoneTokens.Add(ZoneVoid.ToString());
                    cellTokens.Add("_");
                }
            }
        }

        string savedAt = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        string tid = string.IsNullOrEmpty(templateId) ? ComputePlanetTemplateId(width, height, zones2d) : templateId;

        return new Dictionary<string, object>
        {
            ["version"] = SaveVersion,
            ["templateId"] = tid,
            ["template"] = new Dictionary<string, object>
            {
                ["id"] = tid,
                ["name"] = planetName.Length > 24 ? planetName[..24] : planetName,
                ["width"] = width,
                ["height"] = height,
                ["zones"] = RleEncode(zoneTokens),
                ["landmarks"] = Array.Empty<object>(),
                ["chunkGrid"] = new Dictionary<string, object>
                {
                    ["origin"] = new Dictionary<string, int> { ["x"] = 0, ["y"] = 0 },
                    ["columns"] = chunksX,
                    ["rows"] = chunksY,
                },
            },
            ["cells"] = RleEncode(cellTokens),
            ["objects"] = Array.Empty<object>(),
            ["metadata"] = new Dictionary<string, string> { ["savedAt"] = savedAt },
            ["stats"] = new Dictionary<string, object>
            {
                ["source"] = "map_scanner",
                ["chunkSize"] = chunkSize,
                ["chunksX"] = chunksX,
                ["chunksY"] = chunksY,
                ["grassCells"] = grassCells,
                ["beachCells"] = beachCells,
                ["mountainCells"] = mountainCells,
                ["inlandWaterCells"] = waterCells,
            },
        };
    }

    /// <summary>
    /// Serializes a PetitMaker v3 save dictionary directly to JSON for WebView2 bridge transport or disk export.
    /// </summary>
    public static string SerializeSaveToJSON(Dictionary<string, object> save, bool indented = false) =>
        JsonSerializer.Serialize(save, indented ? IndentedJSON : null);

    /// <summary>
    /// Exports a <see cref="TerrainModel"/> directly into a PetitMaker v3 SaveFile JSON string.
    /// </summary>
    public static string ExportPetitMakerSaveJSON(
        TerrainModel model,
        ChunkGrid? chunkGrid = null,
        string planetName = "Scanned Planet",
        string? templateId = null,
        bool indented = false) =>
        SerializeSaveToJSON(ExportPetitMakerSave(model, chunkGrid, planetName, templateId), indented);

    /// <summary>
    /// Validates a PetitMaker v3 SaveFile JSON payload before pushing it across the WebView2 bridge or writing to disk.
    /// </summary>
    public static bool TryValidateSaveFileJSON(string json, out PetitMakerSaveSummary? summary, out string? error)
    {
        summary = null;
        error = null;

        if (string.IsNullOrWhiteSpace(json))
        {
            error = "PetitMakerSaveEmpty";
            return false;
        }

        try
        {
            var root = JsonNode.Parse(json) as JsonObject ?? throw new JsonException();
            int version = ReadValue<int>(root, "version") ?? 0;
            if (version != SaveVersion)
            {
                error = "PetitMakerVersionUnsupported";
                return false;
            }

            string? templateId = ReadString(root, "templateId");
            if (string.IsNullOrWhiteSpace(templateId))
            {
                error = "PetitMakerTemplateIdMissing";
                return false;
            }

            string? cells = ReadString(root, "cells");
            if (string.IsNullOrWhiteSpace(cells))
            {
                error = "PetitMakerCellsMissing";
                return false;
            }

            if (root["objects"] is not JsonArray objectsArray)
            {
                error = "PetitMakerObjectsMissing";
                return false;
            }

            var templateObj = root["template"] as JsonObject;
            int width = ReadValue<int>(templateObj, "width") ?? 0;
            int height = ReadValue<int>(templateObj, "height") ?? 0;
            string planetName = ReadString(templateObj, "name") ?? templateId;

            if (templateId.StartsWith(PlanetTemplatePrefix, StringComparison.Ordinal))
            {
                if (templateObj is null || width <= 0 || height <= 0)
                {
                    error = "PetitMakerTemplateDimensionsInvalid";
                    return false;
                }

                string? zones = ReadString(templateObj, "zones");
                if (string.IsNullOrWhiteSpace(zones))
                {
                    error = "PetitMakerZonesMissing";
                    return false;
                }
            }

            int farmlandCount = 0;
            foreach (var item in objectsArray)
            {
                string? cid = ReadString(item as JsonObject, "catalogId");
                if (string.Equals(cid, FarmlandCatalogId, StringComparison.OrdinalIgnoreCase))
                    farmlandCount++;
            }

            summary = new PetitMakerSaveSummary(
                Version: version,
                TemplateId: templateId,
                PlanetName: planetName,
                Width: width,
                Height: height,
                ObjectCount: objectsArray.Count,
                FarmlandCount: farmlandCount);
            return true;
        }
        catch (JsonException)
        {
            error = "PetitMakerJsonInvalid";
            return false;
        }
    }

    private static T? ReadValue<T>(JsonObject? node, string name) where T : struct =>
        node?[name] is JsonValue value && value.TryGetValue<T>(out var result) ? result : null;

    private static string? ReadString(JsonObject? node, string name) =>
        node?[name] is JsonValue value && value.TryGetValue<string>(out var result) ? result : null;

    /// <summary>
    /// Generates a deterministic 32x32 PetitMaker v3 preview island containing ocean, beach,
    /// inland pond, multi-tier elevation cliffs, and a 42-tile (7x6) farmland block for zero-asset verification.
    /// </summary>
    public static string CreateSampleFarmlandSaveJSON(string planetName = "Petit Preview Island")
    {
        const int size = 32;
        var terrain = new int[size, size];
        var elevation = new int[size, size];
        var cliff = new int[size, size];
        var walkable = new int[size, size];

        for (int r = 3; r < size - 3; r++)
        {
            for (int c = 3; c < size - 3; c++)
            {
                bool isBeach = r == 3 || r == size - 4 || c == 3 || c == size - 4;
                terrain[r, c] = isBeach ? 2 : 3;
                elevation[r, c] = isBeach ? 0 : 1;
                walkable[r, c] = 1;
            }
        }

        // Inland pond
        for (int r = 7; r < 11; r++)
            for (int c = 7; c < 12; c++)
                terrain[r, c] = 1;

        // Tier-2 and Tier-3 elevation plateau
        for (int r = 17; r < 25; r++)
            for (int c = 16; c < 25; c++)
                elevation[r, c] = 2;

        for (int r = 19; r < 23; r++)
            for (int c = 18; c < 23; c++)
                elevation[r, c] = 3;

        var model = new TerrainModel(
            CellPx: 24,
            Rows: size,
            Cols: size,
            ClassLegend: MapTerrainModeler.ClassLegend,
            TerrainGrid: terrain,
            ElevationGrid: elevation,
            CliffMaskGrid: cliff,
            WalkableGrid: walkable,
            Stats: new Dictionary<string, object>());

        var save = ExportPetitMakerSave(model, planetName: planetName);

        // Place a 7x6 = 42-tile farmland block using PetitMaker's native tilled-soil catalog item.
        var farmlandObjects = new List<Dictionary<string, object>>(42);
        int idx = 1;
        for (int y = 14; y < 20; y++)
        {
            for (int x = 6; x < 13; x++)
            {
                farmlandObjects.Add(new Dictionary<string, object>
                {
                    ["id"] = $"farm_{idx:D2}",
                    ["catalogId"] = FarmlandCatalogId,
                    ["x"] = x,
                    ["y"] = y,
                    ["rotation"] = 0,
                    ["elevation"] = 0,
                });
                idx++;
            }
        }

        save["objects"] = farmlandObjects;
        if (save["stats"] is Dictionary<string, object> stats)
        {
            stats["farmlandCells"] = farmlandObjects.Count;
        }

        return SerializeSaveToJSON(save, indented: false);
    }

    public static Mat RenderGridComparison(
        Mat squareBGR,
        TerrainModel model,
        int chunkSize = MapChunkGridDetector.ChunkSize,
        int previewScale = 6,
        MapComparisonHeadings? headings = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkSize);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(previewScale);
        using var right = MapTerrainModeler.RenderModelPreview(model, scale: previewScale, chunkSize: chunkSize);
        int rh = right.Rows, rw = right.Cols;

        using var left = new Mat();
        Cv2.Resize(squareBGR, left, new Size(rw, rh), 0, 0, InterpolationFlags.Area);
        int step = chunkSize * previewScale;
        for (int x = 0; x <= rw; x += step)
            Cv2.Line(left, new Point(Math.Min(x, rw - 1), 0), new Point(Math.Min(x, rw - 1), rh - 1), new Scalar(0, 255, 255), 1);
        for (int y = 0; y <= rh; y += step)
            Cv2.Line(left, new Point(0, Math.Min(y, rh - 1)), new Point(rw - 1, Math.Min(y, rh - 1)), new Scalar(0, 255, 255), 1);

        const int gapW = 12;
        int totalW = rw * 2 + gapW;
        using var header = headings is null ? null : RenderHeadings(headings, rw, gapW);
        int headerH = header?.Rows ?? 0;
        var output = new Mat(headerH + rh, totalW, MatType.CV_8UC3, new Scalar(24, 24, 24));
        try
        {
            using var leftPanel = new Mat(output, new Rect(0, headerH, rw, rh));
            using var rightPanel = new Mat(output, new Rect(rw + gapW, headerH, rw, rh));
            left.CopyTo(leftPanel);
            right.CopyTo(rightPanel);
            if (header is not null)
            {
                using var headerRegion = new Mat(output, new Rect(0, 0, totalW, headerH));
                header.CopyTo(headerRegion);
            }
            return output;
        }
        catch
        {
            output.Dispose();
            throw;
        }
    }

    private static Mat RenderHeadings(MapComparisonHeadings headings, int panelWidth, int gap)
    {
        const int verticalPadding = 8;
        int padding = Math.Min(12, (panelWidth - 1) / 2);
        int textWidth = panelWidth - 2 * padding;
        using var font = new Drawing.Font("Segoe UI", 14, Drawing.GraphicsUnit.Pixel);
        using var measureBitmap = new Drawing.Bitmap(1, 1);
        using var measure = Drawing.Graphics.FromImage(measureBitmap);
        int textHeight = (int)Math.Ceiling(Math.Max(measure.MeasureString(headings.Rectified, font, textWidth).Height,
            measure.MeasureString(headings.Terrain, font, textWidth).Height));

        int width = panelWidth * 2 + gap;
        int height = textHeight + 2 * verticalPadding;
        const Imaging.PixelFormat format = Imaging.PixelFormat.Format24bppRgb;
        using var bitmap = new Drawing.Bitmap(width, height, format);
        using (var graphics = Drawing.Graphics.FromImage(bitmap))
        using (var brush = new Drawing.SolidBrush(Drawing.Color.FromArgb(235, 235, 235)))
        {
            graphics.Clear(Drawing.Color.FromArgb(24, 24, 24));
            graphics.TextRenderingHint = Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            graphics.DrawString(headings.Rectified, font, brush, new Drawing.RectangleF(padding, verticalPadding, textWidth, textHeight));
            graphics.DrawString(headings.Terrain, font, brush,
                new Drawing.RectangleF(panelWidth + gap + padding, verticalPadding, textWidth, textHeight));
        }
        var data = bitmap.LockBits(new Drawing.Rectangle(0, 0, width, height), Imaging.ImageLockMode.ReadOnly, format);
        try
        {
            using var pixels = Mat.FromPixelData(height, width, MatType.CV_8UC3, data.Scan0, data.Stride);
            return pixels.Clone();
        }
        finally { bitmap.UnlockBits(data); }
    }
}
