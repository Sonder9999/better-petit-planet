using System.Collections.Immutable;

namespace BetterPetitPlanet.Automation.Modules.MapScanner;

public readonly record struct TileMatch(double Dx, double Dy, double Score);

public sealed record ChunkGrid(double[] XLines, double[] YLines, double ChunkWidthPx, double ChunkHeightPx, int ChunkSize = 16)
{
    public int ChunksX => Math.Max(0, XLines.Length - 1);
    public int ChunksY => Math.Max(0, YLines.Length - 1);
    public int CellsX => ChunksX * ChunkSize;
    public int CellsY => ChunksY * ChunkSize;
    public double AspectRatioYOverX => ChunkHeightPx / Math.Max(ChunkWidthPx, 1e-6);
}

public sealed record TerrainModel(int CellPx, int Rows, int Cols, IReadOnlyDictionary<int, string> ClassLegend,
    int[,] TerrainGrid, int[,] ElevationGrid, int[,] CliffMaskGrid, int[,] WalkableGrid,
    IReadOnlyDictionary<string, object> Stats)
{
    public Dictionary<string, object> ToSerializableDict() => new()
    {
        ["schema_version"] = "0.1.0",
        ["cell_px"] = CellPx,
        ["rows"] = Rows,
        ["cols"] = Cols,
        ["class_legend"] = ClassLegend,
        ["stats"] = Stats,
        ["terrain_grid"] = ToJagged(TerrainGrid),
        ["elevation_grid"] = ToJagged(ElevationGrid),
        ["cliff_mask_grid"] = ToJagged(CliffMaskGrid),
        ["walkable_grid"] = ToJagged(WalkableGrid)
    };

    private static int[][] ToJagged(int[,] grid)
    {
        int rowCount = grid.GetLength(0), colCount = grid.GetLength(1);
        var result = new int[rowCount][];
        for (int row = 0; row < rowCount; row++)
        {
            result[row] = new int[colCount];
            for (int col = 0; col < colCount; col++)
                result[row][col] = grid[row, col];
        }
        return result;
    }
}

public sealed record RegistrationEdge(int From, int To, string Kind, double Dx, double Dy, double Score, double ResidualPx);

public sealed record RegistrationSummary(double GlobalDx, double GlobalDy, double ProjectionSlope, double MedianResidualPx,
    int TileWidth, int TileHeight, int[] CropBox, double[][] Positions, int[][] RowIds, int[] ExcludedOceanFringeTiles,
    double? CameraIncrementPx, IReadOnlyList<RegistrationEdge> Edges, ChunkGrid? ChunkGrid = null,
    MapWorldAlignment? WorldAlignment = null);

public sealed record MapWorldAlignment(ChunkGrid Grid, double MetersPerCell, int ResidualX, int ResidualY,
    double Score, double LandIoU, double Coverage);

public sealed record MapComparisonHeadings(string Rectified, string Terrain);

public sealed record MapScanReport(int FramesSampled, int FramesStitched, int CanvasWidth, int CanvasHeight,
    double MedianResidualPx, string CapturesDirectory, string StitchedImagePath, string RegistrationJSONPath,
    string? SquareStitchedPath, string? TerrainPreviewPath, string? TerrainJSONPath, string? GridComparisonPath,
    string? PetitMakerSavePath, ChunkGrid? ChunkGrid, ImmutableArray<int> ExcludedOceanFringeTiles);

public enum MapScannerStage { PreparingMap, SeekingCorner, CapturingTiles, Stitching, RectifyingGrid, ModelingTerrain, Exporting, Completed }

public sealed record MapScannerTelemetry(MapScannerStage Stage, int CapturedTiles = 0, int CurrentRow = 0, int CurrentCol = 0,
    ImmutableArray<byte> PreviewPng = default, MapScanReport? Report = null) : AutomationTelemetry;
