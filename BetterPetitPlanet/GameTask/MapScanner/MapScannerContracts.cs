using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.MapScanner.Reconstruct;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.MapScanner;

public readonly record struct NormalizedRect(double X1, double Y1, double X2, double Y2);

public readonly record struct NormalizedPoint(double X, double Y);

public readonly record struct MapClientRect(int Left, int Top, int Width, int Height)
{
    public (int X, int Y) ToScreenPoint(NormalizedPoint pt) =>
        (Left + (int)Math.Round(pt.X * Width), Top + (int)Math.Round(pt.Y * Height));
}

public sealed record MapUiConfig
{
    public NormalizedRect RegionLoadLabelRoi { get; init; } = new(0.760, 0.030, 0.865, 0.080);
    public NormalizedRect MapTabBarRoi { get; init; } = new(0.045, 0.695, 0.375, 0.775);
    public NormalizedRect RegionLoadToggleRoi { get; init; } = new(0.865, 0.032, 0.922, 0.080);
    public NormalizedPoint RegionLoadToggleClick { get; init; } = new(0.892, 0.056);
    public double RegionLoadYellowThreshold { get; init; } = 0.22;
    public NormalizedPoint ZoomTrackTop { get; init; } = new(0.036, 0.369);
    public NormalizedPoint ZoomPlusClick { get; init; } = new(0.036, 0.312);
    public NormalizedPoint ZoomMinusClick { get; init; } = new(0.036, 0.606);
    public NormalizedRect SafeMapCrop { get; init; } = new(0.08, 0.12, 0.92, 0.68);
}

public sealed record MapScannerOptions
{
    public string OpenMapKey { get; init; } = "M";
    public string PanUpKey { get; init; } = "W";
    public string PanDownKey { get; init; } = "S";
    public string PanLeftKey { get; init; } = "A";
    public string PanRightKey { get; init; } = "D";
    public int HorizontalHoldMs { get; init; } = 55;
    public int VerticalHoldMs { get; init; } = 50;
    public int PostMoveSettleMs { get; init; } = 400;
    public int CornerSeekHoldMs { get; init; } = 500;
    public int CornerSeekMaxSteps { get; init; } = 14;
    public int ClickHoverMs { get; init; } = 50;
    public int TargetZoomClicks { get; init; } = 8;
    public int MaxRows { get; init; } = 24;
    public int MaxCols { get; init; } = 26;
    public double StallMadThreshold { get; init; } = 2.0;
    public int StallConfirmSteps { get; init; } = 2;
    public double PhaseResponseMin { get; init; } = 0.55;
    public int GridCellPx { get; init; } = 24;
    public bool EnableChunkGridRectification { get; init; } = true;
    public bool UseGameCacheTerrainFusion { get; init; } = false;
    public bool ExportTerrainAndPetitMaker { get; init; } = false;
    public bool KeepScanCaptureImages { get; init; } = true;
    public string? GameExecutablePath { get; init; }
    public string? CacheSnapshotDirectory { get; init; }
    public string? CacheUid { get; init; }
    public MapKey? CacheMapKey { get; init; }
    public MapUiConfig Ui { get; init; } = new();
}

public sealed record MapUiState(
    bool IsMapScreen,
    bool RegionLoadEnabled,
    double ToggleYellowRatio,
    double OceanRatio,
    double GrassRatio,
    double SandRatio,
    double PlazaRatio,
    double CliffEdgeRatio)
{
    public bool HasWorldHud { get; init; }
    public double LandRatio => GrassRatio + SandRatio + PlazaRatio;
}

public readonly record struct TileMatch(double Dx, double Dy, double Score);

public sealed record ChunkGrid(
    double[] XLines,
    double[] YLines,
    double ChunkWidthPx,
    double ChunkHeightPx,
    int ChunkSize = 16)
{
    public int ChunksX => Math.Max(0, XLines.Length - 1);
    public int ChunksY => Math.Max(0, YLines.Length - 1);
    public int CellsX => ChunksX * ChunkSize;
    public int CellsY => ChunksY * ChunkSize;
    public double AspectRatioYOverX => ChunkHeightPx / Math.Max(ChunkWidthPx, 1e-6);

    public Dictionary<string, object> ToSerializableDict() => new()
    {
        ["chunk_size"] = ChunkSize,
        ["chunks_x"] = ChunksX,
        ["chunks_y"] = ChunksY,
        ["cells_x"] = CellsX,
        ["cells_y"] = CellsY,
        ["chunk_width_px"] = Math.Round(ChunkWidthPx, 2),
        ["chunk_height_px"] = Math.Round(ChunkHeightPx, 2),
        ["cell_width_px"] = Math.Round(ChunkWidthPx / ChunkSize, 3),
        ["cell_height_px"] = Math.Round(ChunkHeightPx / ChunkSize, 3),
        ["aspect_ratio_y_over_x"] = Math.Round(AspectRatioYOverX, 4),
        ["x_lines"] = Array.ConvertAll(XLines, v => Math.Round(v, 2)),
        ["y_lines"] = Array.ConvertAll(YLines, v => Math.Round(v, 2)),
    };
}

public sealed record TerrainModel(
    int CellPx,
    int Rows,
    int Cols,
    IReadOnlyDictionary<int, string> ClassLegend,
    int[,] TerrainGrid,
    int[,] ElevationGrid,
    int[,] CliffMaskGrid,
    int[,] WalkableGrid,
    IReadOnlyDictionary<string, object> Stats)
{
    public Dictionary<string, object> ToSerializableDict() => new()
    {
        ["schema_version"] = "0.1.0",
        ["cell_px"] = CellPx,
        ["rows"] = Rows,
        ["cols"] = Cols,
        ["class_legend"] = ConvertLegend(ClassLegend),
        ["stats"] = Stats,
        ["terrain_grid"] = ToJagged(TerrainGrid),
        ["elevation_grid"] = ToJagged(ElevationGrid),
        ["cliff_mask_grid"] = ToJagged(CliffMaskGrid),
        ["walkable_grid"] = ToJagged(WalkableGrid),
    };

    private static Dictionary<string, string> ConvertLegend(IReadOnlyDictionary<int, string> legend)
    {
        var result = new Dictionary<string, string>(legend.Count);
        foreach (var kv in legend) result[kv.Key.ToString()] = kv.Value;
        return result;
    }

    private static int[][] ToJagged(int[,] grid)
    {
        int rows = grid.GetLength(0);
        int cols = grid.GetLength(1);
        var result = new int[rows][];
        for (int r = 0; r < rows; r++)
        {
            var row = new int[cols];
            for (int c = 0; c < cols; c++) row[c] = grid[r, c];
            result[r] = row;
        }
        return result;
    }
}

public sealed record RegistrationEdge(
    int From,
    int To,
    string Kind,
    double Dx,
    double Dy,
    double Score,
    double ResidualPx);

public sealed record RegistrationSummary(
    double GlobalDx,
    double GlobalDy,
    double ProjectionSlope,
    double MedianResidualPx,
    int TileWidth,
    int TileHeight,
    int[] CropBox,
    double[][] Positions,
    int[][] RowIds,
    int[] ExcludedOceanFringeTiles,
    double? CameraIncrementPx,
    IReadOnlyList<RegistrationEdge> Edges,
    ChunkGrid? ChunkGrid = null,
    MapWorldAlignment? WorldAlignment = null);

public sealed record MapWorldAlignment(
    ChunkGrid Grid,
    double MetersPerCell,
    int ResidualX,
    int ResidualY,
    double Score,
    double LandIoU,
    double Coverage,
    string? MapKeyPrefix = null,
    string AlignmentMode = "FullFourEdge",
    double? AnchorIoU = null);

public sealed record MapScanReport(
    string Mode,
    int FramesSampled,
    int FramesStitched,
    int CanvasWidth,
    int CanvasHeight,
    double MedianResidualPx,
    string CapturesDirectory,
    string OutputDirectory,
    string StitchedImagePath,
    string? TerrainPreviewPath,
    string? TerrainJsonPath,
    string RegistrationJsonPath,
    string? SquareStitchedPath,
    string? GridComparisonPath,
    string? PetitMakerSavePath,
    ChunkGrid? ChunkGrid,
    IReadOnlyList<string> Notes);

public enum MapScannerStage
{
    Idle = 0,
    PreparingMap = 1,
    SeekingCorner = 2,
    CapturingTiles = 3,
    Stitching = 4,
    RectifyingGrid = 5,
    ModelingTerrain = 6,
    Exporting = 7,
    Completed = 8,
    Cancelled = 9,
    Failed = 10
}

public sealed record CacheExportReport(
    IslandDiagnosticsReport Diagnostics,
    string OutputDirectory,
    string DiagnosticsImagePath,
    string DiagnosticsJsonPath,
    string TerrainPreviewPath,
    string PetitMakerSavePath,
    string? CustomSavedJsonPath);

public sealed record MapScannerSnapshot(
    bool IsRunning,
    MapScannerStage Stage,
    string StatusMessage,
    double ProgressPercent,
    int CapturedTiles,
    int StitchedTiles,
    int CurrentRow,
    int CurrentCol,
    double MedianResidualPx,
    int CanvasWidth,
    int CanvasHeight,
    string ChunkGridSummary,
    double ElapsedSeconds,
    string? ActiveCapturesDirectory,
    string? StitchedImagePath,
    string? SquareStitchedPath,
    string? TerrainPreviewPath,
    string? GridComparisonPath,
    string? PetitMakerSavePath,
    byte[]? LivePreviewPng,
    IReadOnlyList<string> RecentLogs,
    string? DiagnosticsPreviewPath = null,
    string? DiagnosticsReportPath = null,
    IslandDiagnosticsReport? DiagnosticsReport = null);

/// <summary>
/// Abstraction over game window discovery and client-area frame capture.
/// </summary>
public interface IMapWindowAdapter
{
    bool TryFindWindow(out MapClientRect rect);
    bool EnsureForeground(int timeoutMs);
    bool IsForeground();
    MapClientRect GetClientRect();
    Mat CaptureClientFrame();
}

/// <summary>
/// Abstraction over keyboard/mouse input during live map scanning.
/// </summary>
public interface IMapInputAdapter
{
    Task TapKeyAsync(string keyName, int holdMs, CancellationToken cancellationToken);
    Task PressAndHoldAsync(string keyName, int holdMs, CancellationToken cancellationToken);
    Task ClickNormalizedAsync(MapClientRect rect, NormalizedPoint point, int hoverMs, CancellationToken cancellationToken);
    void ReleaseAllKeys();

    /// <summary>
    /// Waits briefly for user mouse buttons to be released and cursor motion to settle
    /// before automated clicks begin (prevents launch-button hand drift from hijacking clicks).
    /// </summary>
    Task WaitForMouseSettledAsync(int maxWaitMs, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Sends a vertical mouse-wheel scroll at a normalized point inside the game client area.
    /// Returns true if the wheel event was delivered.
    /// </summary>
    Task<bool> ScrollWheelNormalizedAsync(MapClientRect rect, NormalizedPoint point, int wheelDelta, CancellationToken cancellationToken)
        => Task.FromResult(false);

    /// <summary>
    /// Parks the cursor at a neutral non-interactive position inside the game client area.
    /// </summary>
    Task ParkCursorNormalizedAsync(MapClientRect rect, NormalizedPoint point, CancellationToken cancellationToken)
        => Task.CompletedTask;
}
