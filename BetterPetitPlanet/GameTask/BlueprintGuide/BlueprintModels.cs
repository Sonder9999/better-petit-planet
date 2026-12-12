using System;
using System.Collections.Generic;

namespace BetterPetitPlanet.GameTask.BlueprintGuide;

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
