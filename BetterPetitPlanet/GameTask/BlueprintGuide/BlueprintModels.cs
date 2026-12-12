using System;
using System.Collections.Generic;
using BetterPetitPlanet.GameTask.MapScanner.Reconstruct;

namespace BetterPetitPlanet.GameTask.BlueprintGuide;

public enum BlueprintViewMode
{
    BuildDiff = 0,
    LiveCache = 1,
    BlueprintOnly = 2,
}

public enum BlueprintLayerFilter
{
    DeltaOverview = 0,
    Layer1 = 1,
    Layer2 = 2,
    Layer3 = 3,
    Layer4 = 4,
    Water = 5,
}

public enum DiffCellKind : byte
{
    OutOfBounds = 0,
    AlignedEmpty = 1,
    AlignedFeature = 2,
    TooLow = 3,
    TooHigh = 4,
    MissingWater = 5,
    ExtraWater = 6,
    WaterElevationMismatch = 7,
}

/// <summary>
/// Single grid cell in PetitMaker terrain space.
/// TerrainType: 0 = flat ground ('_'), 1 = mountain/raised ('t1:e'), 2 = water ('t2:e').
/// Elevation: 0..4 (0.6m steps in Petit Planet; t1:1 = L2/0.6m, t1:2 = L3/1.2m, t1:3 = L4/1.8m, t1:4 = L5/2.4m).
/// </summary>
public readonly record struct BlueprintCell(byte TerrainType, byte Elevation, bool IsBuildable = true)
{
    public bool IsWater => TerrainType == 2;
    public bool IsMountain => TerrainType == 1 && Elevation > 0;
    public bool IsGround => TerrainType == 0 || (TerrainType == 1 && Elevation == 0);
    public int EffectiveLandElevation => TerrainType == 1 ? Elevation : 0;

    public string FormatShortLabel()
    {
        if (!IsBuildable) return "不可建造";
        if (IsWater) return Elevation > 0 ? $"高地水体 ({Elevation}层)" : "水体 (0层)";
        if (IsMountain) return $"{Elevation}层 (t1:{Elevation})";
        return "平地 (0层)";
    }
}

public readonly record struct GridRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool Contains(int px, int py) => px >= X && px < Right && py >= Y && py < Bottom;
}

public sealed record BlueprintGrid(
    int Width,
    int Height,
    string TemplateId,
    string Name,
    BlueprintCell[,] Cells,
    GridRect? PlazaRect,
    int ObjectCount = 0,
    string? SourcePath = null);

public readonly record struct DiffCell(
    DiffCellKind Kind,
    sbyte ElevationDelta,
    BlueprintCell Live,
    BlueprintCell Target,
    int ZoneId)
{
    public bool IsMismatch => Kind is DiffCellKind.TooLow
        or DiffCellKind.TooHigh
        or DiffCellKind.MissingWater
        or DiffCellKind.ExtraWater
        or DiffCellKind.WaterElevationMismatch;
}

public sealed record BlueprintZoneItem(
    int Id,
    string Name,
    string LayerTag,
    BlueprintLayerFilter LayerFilter,
    int MinX,
    int MinY,
    int MaxX,
    int MaxY,
    int TotalCells,
    int DoneCells,
    int DiffCells)
{
    public int Width => MaxX - MinX + 1;
    public int Height => MaxY - MinY + 1;
    public double CenterX => (MinX + MaxX + 1) * 0.5;
    public double CenterY => (MinY + MaxY + 1) * 0.5;
    public double ProgressPercent => TotalCells > 0 ? Math.Round(DoneCells * 100.0 / TotalCells, 1) : 100.0;
    public bool IsCompleted => DiffCells == 0 && TotalCells > 0;
    public string ProgressText => $"{DoneCells}/{TotalCells}";
    public string SizeText => $"{Width}x{Height}";
    public string BoundsText => $"({MinX},{MinY}) {Width}x{Height}";
}

public sealed record SavePulseDelta(
    DateTime SyncedAt,
    int NewlyCompleted,
    int Regressed,
    int TotalDone,
    int TotalTarget,
    int RemainingIssues,
    string SummaryText);

public sealed record BlueprintDiffResult(
    int Width,
    int Height,
    DiffCell[,] Cells,
    IReadOnlyList<BlueprintZoneItem> Zones,
    int TotalTargetFeatureCells,
    int CompletedTargetFeatureCells,
    int TooLowCount,
    int TooHighCount,
    int MissingWaterCount,
    int ExtraWaterCount,
    int WaterMismatchCount,
    GridRect? PlazaRect,
    bool HasLiveData)
{
    public int TotalMismatchCount => TooLowCount + TooHighCount + MissingWaterCount + ExtraWaterCount + WaterMismatchCount;
    public double CompletionPercent => TotalTargetFeatureCells > 0
        ? Math.Round(CompletedTargetFeatureCells * 100.0 / TotalTargetFeatureCells, 1)
        : (TotalMismatchCount == 0 ? 100.0 : 0.0);
}

public sealed record WaterBodyOverlayItem(
    string Id,
    string KindLabel,
    WaterBodyKind Kind,
    string StatusLabel,
    string Advice,
    string ChunkLabel,
    int MinX,
    int MinY,
    int Width,
    int Height,
    int TotalCells,
    int ElevationTier,
    int FishingSpawnCells,
    bool IsFishingValid,
    bool HasWaterfallSpout,
    IReadOnlySet<(int X, int Y)> Cells)
{
    public int MaxX => MinX + Width - 1;
    public int MaxY => MinY + Height - 1;
    public double CenterX => MinX + Width * 0.5;
    public double CenterY => MinY + Height * 0.5;
    public GridRect BoundsRect => new(MinX, MinY, Width, Height);
    public string Title => $"{KindLabel} {Id}";
    public string SizeAndElevText => $"({MinX},{MinY}) {Width}x{Height} · {ElevationTier}层 · {TotalCells}格";
    public string FishingBadgeText => IsFishingValid ? $"刷鱼 {FishingSpawnCells}格" : "无刷鱼点";
    public string KindTag => Kind switch
    {
        WaterBodyKind.WaterfallPool => "瀑布池",
        WaterBodyKind.HighlandPond => "高山湖",
        _ => "平地池",
    };

    public bool ContainsCell(int gx, int gy) =>
        Cells.Count > 0 ? Cells.Contains((gx, gy)) : BoundsRect.Contains(gx, gy);
}

public static class BlueprintWaterBodyMapper
{
    public static IReadOnlyList<WaterBodyOverlayItem> BuildOverlayItems(
        GameCacheFusionResult fused,
        IslandDiagnosticsReport report,
        bool preferHexiaFrame = true)
    {
        int srcH = fused.InlandWaterMask.GetLength(0);
        int srcW = fused.InlandWaterMask.GetLength(1);
        bool useHexia = preferHexiaFrame
            && report.IsHexiaAligned
            && srcW >= IslandTerrainDiagnostics.HexiaOffsetX + PetitMakerBlueprintParser.HexiaWidth
            && srcH >= IslandTerrainDiagnostics.HexiaOffsetY + PetitMakerBlueprintParser.HexiaHeight;

        int ox = useHexia ? IslandTerrainDiagnostics.HexiaOffsetX : 0;
        int oy = useHexia ? IslandTerrainDiagnostics.HexiaOffsetY : 0;
        int dstW = useHexia ? PetitMakerBlueprintParser.HexiaWidth : srcW;
        int dstH = useHexia ? PetitMakerBlueprintParser.HexiaHeight : srcH;

        var items = new List<WaterBodyOverlayItem>(report.WaterBodies.Count);
        foreach (var wb in report.WaterBodies)
        {
            int minX = Math.Clamp(wb.WorldCol - ox, 0, Math.Max(0, dstW - 1));
            int minY = Math.Clamp(wb.WorldRow - oy, 0, Math.Max(0, dstH - 1));
            int maxX = Math.Clamp(wb.WorldCol + wb.Width - 1 - ox, minX, Math.Max(0, dstW - 1));
            int maxY = Math.Clamp(wb.WorldRow + wb.Height - 1 - oy, minY, Math.Max(0, dstH - 1));

            var cells = new HashSet<(int X, int Y)>();
            for (int gy = minY; gy <= maxY; gy++)
            {
                int sr = gy + oy;
                if ((uint)sr >= (uint)srcH) continue;
                for (int gx = minX; gx <= maxX; gx++)
                {
                    int sc = gx + ox;
                    if ((uint)sc >= (uint)srcW) continue;
                    if (fused.InlandWaterMask[sr, sc])
                        cells.Add((gx, gy));
                }
            }

            items.Add(new WaterBodyOverlayItem(
                Id: wb.Id,
                KindLabel: wb.KindLabel,
                Kind: wb.Kind,
                StatusLabel: wb.StatusLabel,
                Advice: wb.Advice,
                ChunkLabel: wb.ChunkLabel,
                MinX: minX,
                MinY: minY,
                Width: Math.Max(1, maxX - minX + 1),
                Height: Math.Max(1, maxY - minY + 1),
                TotalCells: wb.TotalCells,
                ElevationTier: wb.ElevationTier,
                FishingSpawnCells: wb.FishingSpawnCells,
                IsFishingValid: wb.IsFishingValid,
                HasWaterfallSpout: wb.HasWaterfallSpout,
                Cells: cells));
        }

        return items;
    }

    public static WaterBodyOverlayItem? HitTest(IReadOnlyList<WaterBodyOverlayItem> waterBodies, int gx, int gy)
    {
        for (int i = 0; i < waterBodies.Count; i++)
        {
            if (waterBodies[i].ContainsCell(gx, gy))
                return waterBodies[i];
        }
        return null;
    }
}
