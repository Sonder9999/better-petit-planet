using System;
using System.Collections.Generic;
using System.Text;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.MapScanner;

/// <summary>
/// Exports a chunk-aligned TerrainModel to a PetitMaker v3 SaveFile JSON payload
/// and renders a side-by-side square-chunk visual comparison image.
/// </summary>
public static class PetitMakerExporter
{
    public const int SaveVersion = 3;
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

    public static List<string> RleDecode(string encoded)
    {
        var output = new List<string>();
        if (string.IsNullOrEmpty(encoded)) return output;
        foreach (var part in encoded.Split(','))
        {
            int star = part.IndexOf('*');
            if (star >= 0)
            {
                int cnt = int.Parse(part[..star]);
                string tok = part[(star + 1)..];
                for (int i = 0; i < cnt; i++) output.Add(tok);
            }
            else
            {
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

    public static Mat RenderGridComparison(
        Mat squareBgr,
        TerrainModel model,
        int chunkSize = MapChunkGridDetector.ChunkSize,
        int previewScale = 6)
    {
        using var right = MapTerrainModeler.RenderModelPreview(model, scale: previewScale, chunkSize: chunkSize);
        int rh = right.Rows, rw = right.Cols;

        using var left = new Mat();
        Cv2.Resize(squareBgr, left, new Size(rw, rh), 0, 0, InterpolationFlags.Area);
        int step = chunkSize * previewScale;
        for (int x = 0; x <= rw; x += step)
            Cv2.Line(left, new Point(Math.Min(x, rw - 1), 0), new Point(Math.Min(x, rw - 1), rh - 1), new Scalar(0, 255, 255), 1);
        for (int y = 0; y <= rh; y += step)
            Cv2.Line(left, new Point(0, Math.Min(y, rh - 1)), new Point(rw - 1, Math.Min(y, rh - 1)), new Scalar(0, 255, 255), 1);

        int gapW = 12;
        int headerH = 36;
        int totalW = rw * 2 + gapW;
        var output = new Mat(headerH + rh, totalW, MatType.CV_8UC3, new Scalar(24, 24, 24));

        left.CopyTo(output[new Rect(0, headerH, rw, rh)]);
        right.CopyTo(output[new Rect(rw + gapW, headerH, rw, rh)]);

        Cv2.PutText(
            output,
            $"Square-Rectified Map ({model.Cols / chunkSize}x{model.Rows / chunkSize} chunks, {chunkSize}x{chunkSize} cells/chunk)",
            new Point(12, 24),
            HersheyFonts.HersheySimplex,
            0.58,
            new Scalar(235, 235, 235),
            1,
            LineTypes.AntiAlias);

        Cv2.PutText(
            output,
            $"PetitMaker-Aligned 2.5D Model ({model.Cols}x{model.Rows} cells: Mountain + Inland Water)",
            new Point(rw + gapW + 12, 24),
            HersheyFonts.HersheySimplex,
            0.58,
            new Scalar(235, 235, 235),
            1,
            LineTypes.AntiAlias);

        return output;
    }
}
