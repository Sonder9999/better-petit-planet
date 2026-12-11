using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.MapScanner.Reconstruct;

/// <summary>
/// Exports a fused BTID/NVDB island cache and its diagnostics report into a rule-compliant
/// PetitMaker v3 SaveFile JSON (native "hexia" when aligned, otherwise "custom-{fnv1a}").
/// Enforces PetitMaker's V-WTR-02 highland water containment, V-MTN-03 3x3 mountain support,
/// and __plaza__ half-grid terrain footing so imported saves load with zero cleared cells.
/// </summary>
public static class PetitMakerCacheExporter
{
    private const int ZoneVoid = 0;
    private const int ZoneBeach = 1;
    private const int ZoneGrass = 2;
    private const int MaxAnnotationCellsPerZone = 4500;

    public static Dictionary<string, object> BuildSavePayload(
        GameCacheFusionResult fused,
        IslandDiagnosticsReport report,
        bool includeFootprintsAndBuildings = true)
    {
        bool useHexia = report.IsHexiaAligned;
        int outW = useHexia ? IslandTerrainDiagnostics.HexiaWidth : fused.InlandWaterMask.GetLength(1);
        int outH = useHexia ? IslandTerrainDiagnostics.HexiaHeight : fused.InlandWaterMask.GetLength(0);
        int ox = useHexia ? IslandTerrainDiagnostics.HexiaOffsetX : 0;
        int oy = useHexia ? IslandTerrainDiagnostics.HexiaOffsetY : 0;

        var zones = new int[outH, outW];
        var isWater = new bool[outH, outW];
        var waterElev = new int[outH, outW];
        var landElev = new int[outH, outW];

        int px0 = IslandTerrainDiagnostics.PlazaHexiaX;
        int py0 = IslandTerrainDiagnostics.PlazaHexiaY;
        int px1 = px0 + IslandTerrainDiagnostics.PlazaWidth;
        int py1 = py0 + IslandTerrainDiagnostics.PlazaHeight;

        for (int y = 0; y < outH; y++)
        {
            int r = oy + y;
            for (int x = 0; x < outW; x++)
            {
                int c = ox + x;
                byte g = fused.CoastGround[r, c];
                zones[y, x] = g switch
                {
                    GameCacheTerrainFuser.ZoneGrass => ZoneGrass,
                    GameCacheTerrainFuser.ZoneBeach => ZoneBeach,
                    _ => ZoneVoid,
                };

                if (zones[y, x] != ZoneGrass) continue;

                // __plaza__ on terrain grid (offset -0.5, -0.5) touches [px0..px1] x [py0..py1] inclusive
                if (useHexia && x >= px0 && x <= px1 && y >= py0 && y <= py1)
                {
                    landElev[y, x] = 1;
                    continue;
                }

                if (fused.InlandWaterMask[r, c])
                {
                    isWater[y, x] = true;
                    waterElev[y, x] = fused.WaterElevationGrid[r, c];
                }
                else
                {
                    landElev[y, x] = fused.LandElevationGrid[r, c];
                }
            }
        }

        // Rule compliance 1 (V-WTR-02): highland water (t2:e, e >= 1) requires cardinal banks >= e
        ReadOnlySpan<(int Dy, int Dx)> dirs4 = [(-1, 0), (1, 0), (0, -1), (0, 1)];
        for (int y = 0; y < outH; y++)
        {
            for (int x = 0; x < outW; x++)
            {
                if (!isWater[y, x] || waterElev[y, x] < 1) continue;
                int we = waterElev[y, x];
                foreach (var (dy, dx) in dirs4)
                {
                    int ny = y + dy, nx = x + dx;
                    if ((uint)ny >= (uint)outH || (uint)nx >= (uint)outW) continue;
                    if (zones[ny, nx] == ZoneGrass && !isWater[ny, nx] && landElev[ny, nx] < we)
                        landElev[ny, nx] = we;
                }
            }
        }

        // Rule compliance 2 (V-MTN-03): elevation N >= 4 requires a full 3x3 base >= max(1, N - 3)
        bool changed = true;
        while (changed)
        {
            changed = false;
            for (int y = 0; y < outH; y++)
            {
                for (int x = 0; x < outW; x++)
                {
                    if (isWater[y, x] || landElev[y, x] < 4) continue;
                    int lv = landElev[y, x];
                    int minBase = Math.Max(1, lv - 3);
                    if (!Has3x3Base(zones, isWater, waterElev, landElev, outW, outH, x, y, minBase))
                    {
                        landElev[y, x] = lv - 1;
                        changed = true;
                    }
                }
            }
        }

        // Encode cell tokens
        var cellTokens = new List<string>(outW * outH);
        var zoneTokens = new List<string>(outW * outH);
        for (int y = 0; y < outH; y++)
        {
            for (int x = 0; x < outW; x++)
            {
                zoneTokens.Add(zones[y, x].ToString());
                if (zones[y, x] != ZoneGrass)
                {
                    cellTokens.Add("_");
                }
                else if (isWater[y, x])
                {
                    cellTokens.Add(PetitMakerExporter.FormatTerrainToken(2, waterElev[y, x]));
                }
                else if (landElev[y, x] > 0)
                {
                    cellTokens.Add(PetitMakerExporter.FormatTerrainToken(1, landElev[y, x]));
                }
                else
                {
                    cellTokens.Add("_");
                }
            }
        }

        var objects = new List<Dictionary<string, object>>();
        Dictionary<string, object>? annotations = null;

        if (includeFootprintsAndBuildings)
        {
            BuildObjectsAndAnnotations(
                fused, report, useHexia, ox, oy, outW, outH, zones, isWater, landElev,
                objects, out annotations);
        }

        string savedAt = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        var save = new Dictionary<string, object>
        {
            ["version"] = PetitMakerExporter.SaveVersion,
            ["cells"] = PetitMakerExporter.RleEncode(cellTokens),
            ["objects"] = objects,
            ["metadata"] = new Dictionary<string, string> { ["savedAt"] = savedAt },
        };

        if (useHexia)
        {
            save["templateId"] = "hexia";
        }
        else
        {
            string tid = PetitMakerExporter.ComputePlanetTemplateId(outW, outH, zones);
            int chunksX = Math.Max(1, (outW + 15) / 16);
            int chunksY = Math.Max(1, (outH + 15) / 16);
            string name = $"Cache {report.MapKeyPrefix}";
            save["templateId"] = tid;
            save["template"] = new Dictionary<string, object>
            {
                ["id"] = tid,
                ["name"] = name.Length > 24 ? name[..24] : name,
                ["width"] = outW,
                ["height"] = outH,
                ["zones"] = PetitMakerExporter.RleEncode(zoneTokens),
                ["landmarks"] = Array.Empty<object>(),
                ["chunkGrid"] = new Dictionary<string, object>
                {
                    ["origin"] = new Dictionary<string, int> { ["x"] = 0, ["y"] = 0 },
                    ["columns"] = chunksX,
                    ["rows"] = chunksY,
                },
            };
        }

        if (annotations is not null)
            save["annotations"] = annotations;

        return save;
    }

    public static string ExportJson(
        GameCacheFusionResult fused,
        IslandDiagnosticsReport report,
        bool includeFootprintsAndBuildings = true,
        bool indented = false) =>
        JsonConvert.SerializeObject(
            BuildSavePayload(fused, report, includeFootprintsAndBuildings),
            indented ? Formatting.Indented : Formatting.None);

    private static void BuildObjectsAndAnnotations(
        GameCacheFusionResult fused,
        IslandDiagnosticsReport report,
        bool useHexia,
        int ox,
        int oy,
        int outW,
        int outH,
        int[,] zones,
        bool[,] isWater,
        int[,] landElev,
        List<Dictionary<string, object>> objects,
        out Dictionary<string, object>? annotations)
    {
        var bldgCover = new bool[outH, outW];

        // 1. Detected building placeholders
        foreach (var b in report.Buildings)
        {
            int bx = b.WorldCol - ox;
            int by = b.WorldRow - oy;
            if (bx < 0 || by < 0 || bx + b.Width > outW || by + b.Height > outH)
                continue;

            objects.Add(new Dictionary<string, object>
            {
                ["id"] = b.Id,
                ["catalogId"] = b.SuggestedCatalogId,
                ["x"] = bx,
                ["y"] = by,
                ["rotation"] = 0,
                ["elevation"] = b.ElevationTier,
            });

            int y0 = Math.Max(0, by - 1), y1 = Math.Min(outH, by + b.Height + 2);
            int x0 = Math.Max(0, bx - 1), x1 = Math.Min(outW, bx + b.Width + 1);
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                    bldgCover[y, x] = true;
        }

        // 2. UBLK Field 8 paved roads -> native PetitMaker road objects (path-*)
        var seenRoadOrFarm = new HashSet<(int X, int Y)>();
        var roadGrid = fused.RoadGrid;
        if (roadGrid is not null)
        {
            int roadIdx = 1;
            for (int y = 0; y < outH; y++)
            {
                int r = oy + y;
                for (int x = 0; x < outW; x++)
                {
                    int c = ox + x;
                    byte roadMat = roadGrid[r, c];
                    if (roadMat == 0) continue;
                    if (bldgCover[y, x]) continue;
                    if (useHexia &&
                        x >= IslandTerrainDiagnostics.PlazaHexiaX && x < IslandTerrainDiagnostics.PlazaHexiaX + IslandTerrainDiagnostics.PlazaWidth &&
                        y >= IslandTerrainDiagnostics.PlazaHexiaY && y < IslandTerrainDiagnostics.PlazaHexiaY + IslandTerrainDiagnostics.PlazaHeight)
                        continue;

                    // PetitMaker road objects (1x1 surfaceCoating) require uniform flat dry grass under their 4 terrain corners
                    if (!TryGetUniformDryElevation(zones, isWater, landElev, outW, outH, x, y, out int roadElev))
                        continue;

                    if (!seenRoadOrFarm.Add((x, y))) continue;
                    string catalogId = roadMat switch
                    {
                        9 => "path-cobblestone",
                        10 => "path-park-stone",
                        19 => "path-garden-stone",
                        _ => "path-simple-brick",
                    };
                    objects.Add(new Dictionary<string, object>
                    {
                        ["id"] = $"road_{roadIdx:D4}",
                        ["catalogId"] = catalogId,
                        ["x"] = x,
                        ["y"] = y,
                        ["rotation"] = 0,
                        ["elevation"] = roadElev,
                    });
                    roadIdx++;
                }
            }
        }

        // 3. BTID Farmland cells -> path-tilled-soil objects
        var farmlandCells = BtidNvdbParser.LoadBtidLayerCells(fused.Snapshot, "Farmland", fused.Snapshot.MapKey);
        int farmIdx = 1;
        foreach (var (gx, gz) in farmlandCells)
        {
            var (col, row) = fused.Grid.GridPosition(gx, gz);
            int x = (int)Math.Round(col) - ox;
            int y = (int)Math.Round(row) - oy;
            if ((uint)x >= (uint)outW || (uint)y >= (uint)outH) continue;
            if (bldgCover[y, x] || !seenRoadOrFarm.Add((x, y))) continue;
            if (useHexia &&
                x >= IslandTerrainDiagnostics.PlazaHexiaX && x <= IslandTerrainDiagnostics.PlazaHexiaX + IslandTerrainDiagnostics.PlazaWidth &&
                y >= IslandTerrainDiagnostics.PlazaHexiaY && y <= IslandTerrainDiagnostics.PlazaHexiaY + IslandTerrainDiagnostics.PlazaHeight)
                continue;
            if (!TryGetUniformDryElevation(zones, isWater, landElev, outW, outH, x, y, out int farmElev))
                continue;

            objects.Add(new Dictionary<string, object>
            {
                ["id"] = $"farm_{farmIdx:D3}",
                ["catalogId"] = PetitMakerExporter.FarmlandCatalogId,
                ["x"] = x,
                ["y"] = y,
                ["rotation"] = 0,
                ["elevation"] = farmElev,
            });
            farmIdx++;
        }

        // 4. Occupied footprint, physical collider, passable flower, & invalid-water annotation zones
        int rows = fused.InlandWaterMask.GetLength(0);
        int cols = fused.InlandWaterMask.GetLength(1);
        var openArea = fused.Layers.TryGetValue("OpenArea", out var oa) ? oa : new bool[rows, cols];
        var riverBank = fused.Layers.TryGetValue("RiverBank", out var rb) ? rb : new bool[rows, cols];
        var cliff = fused.Layers.TryGetValue("Cliff", out var cl) ? cl : new bool[rows, cols];
        var flowers = fused.PassableFlowerMask;
        var flowerBuf = fused.FlowerBufferMask;
        var colliders = fused.PhysicalColliderMask;
        var spouts = fused.WaterfallSpoutMask;

        var plazaMask = IslandTerrainDiagnostics.BuildPlazaMask(rows, cols, useHexia);
        var slopeMask = IslandTerrainDiagnostics.BuildSlopeMask(fused.LandElevationGrid, cliff);

        using var slopeMat = new Mat(rows, cols, MatType.CV_8UC1);
        using var waterMat = new Mat(rows, cols, MatType.CV_8UC1);
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
            {
                slopeMat.Set(r, c, slopeMask[r, c] ? (byte)1 : (byte)0);
                waterMat.Set(r, c, fused.InlandWaterMask[r, c] ? (byte)1 : (byte)0);
            }
        using var box3 = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        using var slopeDil = new Mat();
        using var waterDil = new Mat();
        Cv2.Dilate(slopeMat, slopeDil, box3);
        Cv2.Dilate(waterMat, waterDil, box3);

        var f16Cells = new List<Dictionary<string, int>>();
        var obsCells = new List<Dictionary<string, int>>();
        var othCells = new List<Dictionary<string, int>>();
        var badWaterCells = new List<Dictionary<string, int>>();

        // Collect invalid (0-spawn) pond cells
        foreach (var wb in report.WaterBodies.Where(w => !w.IsFishingValid))
        {
            for (int r = wb.WorldRow; r < wb.WorldRow + wb.Height; r++)
            {
                for (int c = wb.WorldCol; c < wb.WorldCol + wb.Width; c++)
                {
                    if (!fused.InlandWaterMask[r, c]) continue;
                    int x = c - ox, y = r - oy;
                    if ((uint)x < (uint)outW && (uint)y < (uint)outH)
                        badWaterCells.Add(new Dictionary<string, int> { ["x"] = x, ["y"] = y });
                }
            }
        }

        for (int y = 0; y < outH; y++)
        {
            int r = oy + y;
            for (int x = 0; x < outW; x++)
            {
                int c = ox + x;
                if (zones[y, x] != ZoneGrass || isWater[y, x] || waterDil.Get<byte>(r, c) > 0 ||
                    (spouts is not null && spouts[r, c]) ||
                    plazaMask[r, c] || slopeMask[r, c] || bldgCover[y, x])
                    continue;

                bool isFlower = flowers is not null ? flowers[r, c] : (fused.Nav.Flags[r, c] == 16 && fused.Nav.Coverage[r, c] >= 0.35f);
                bool isCollider = colliders is not null
                    ? colliders[r, c]
                    : (float.IsNaN(fused.Nav.Height[r, c]) || fused.Nav.Coverage[r, c] < 0.35f);
                bool isFlowerBuf = flowerBuf is not null ? flowerBuf[r, c] : (!isCollider && fused.Nav.Flags[r, c] == 8);
                bool isRoad = roadGrid is not null && roadGrid[r, c] != 0;

                if (isFlower)
                    f16Cells.Add(new Dictionary<string, int> { ["x"] = x, ["y"] = y });
                else if (isCollider)
                    obsCells.Add(new Dictionary<string, int> { ["x"] = x, ["y"] = y });
                else if (!isFlowerBuf && !isRoad && !openArea[r, c] && !riverBank[r, c] && slopeDil.Get<byte>(r, c) == 0)
                    othCells.Add(new Dictionary<string, int> { ["x"] = x, ["y"] = y });
            }
        }

        var customTags = new List<Dictionary<string, string>>();
        var items = new List<Dictionary<string, object>>();
        int zoneNum = 1;

        void AddZone(List<Dictionary<string, int>> cells, string color, string tagId, string tagText, string idPrefix)
        {
            if (cells.Count == 0) return;
            customTags.Add(new Dictionary<string, string> { ["id"] = tagId, ["text"] = tagText });
            for (int start = 0; start < cells.Count; start += MaxAnnotationCellsPerZone)
            {
                int len = Math.Min(MaxAnnotationCellsPerZone, cells.Count - start);
                items.Add(new Dictionary<string, object>
                {
                    ["kind"] = "zone",
                    ["id"] = $"{idPrefix}_{zoneNum}",
                    ["cells"] = cells.GetRange(start, len),
                    ["color"] = color,
                    ["tag"] = tagId,
                    ["num"] = zoneNum,
                    ["size"] = "none",
                });
                zoneNum++;
            }
        }

        AddZone(badWaterCells, "#EC4899", "custom:t_bad_water", "异常无刷鱼水域", "zn_badw");
        AddZone(f16Cells, "#A855F7", "custom:t_flower_area", "花朵/种植区(可穿过)", "zn_flw");
        AddZone(obsCells, "#EF4444", "custom:t_collider", "硬碰撞障碍(树干/围栏/摆件)", "zn_col");
        AddZone(othCells, "#F59E0B", "custom:t_occupied", "其他软占用格", "zn_oth");

        annotations = items.Count > 0
            ? new Dictionary<string, object>
            {
                ["items"] = items,
                ["customTags"] = customTags,
                ["visible"] = true,
                ["locked"] = false,
            }
            : null;
    }

    private static bool TryGetUniformDryElevation(
        int[,] zones,
        bool[,] isWater,
        int[,] landElev,
        int w,
        int h,
        int x,
        int y,
        out int elev)
    {
        elev = 0;
        if (x < 0 || y < 0 || x + 1 >= w || y + 1 >= h) return false;
        int e0 = landElev[y, x];
        for (int dy = 0; dy <= 1; dy++)
        {
            for (int dx = 0; dx <= 1; dx++)
            {
                int ny = y + dy, nx = x + dx;
                if (zones[ny, nx] != ZoneGrass || isWater[ny, nx] || landElev[ny, nx] != e0)
                    return false;
            }
        }
        elev = e0;
        return true;
    }

    private static bool Has3x3Base(
        int[,] zones,
        bool[,] isWater,
        int[,] waterElev,
        int[,] landElev,
        int w,
        int h,
        int cx,
        int cy,
        int minBase)
    {
        if (cx <= 0 || cx >= w - 1 || cy <= 0 || cy >= h - 1) return false;
        for (int dy = -1; dy <= 1; dy++)
        {
            for (int dx = -1; dx <= 1; dx++)
            {
                int nx = cx + dx, ny = cy + dy;
                if (zones[ny, nx] != ZoneGrass) return false;
                int mass = isWater[ny, nx] ? waterElev[ny, nx] : (landElev[ny, nx] > 0 ? landElev[ny, nx] : -1);
                if (mass < minBase) return false;
            }
        }
        return true;
    }
}
