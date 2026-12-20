namespace BetterPetitPlanet.Automation.IslandCache;

public sealed record TerrainModel(int CellPx, int Rows, int Cols, IReadOnlyDictionary<int, string> ClassLegend,
    int[,] TerrainGrid, int[,] ElevationGrid, int[,] CliffMaskGrid, int[,] WalkableGrid,
    IReadOnlyDictionary<string, object> Stats)
{
    public static readonly IReadOnlyDictionary<int, string> DefaultClassLegend = new Dictionary<int, string>
    {
        [0] = "deep_ocean",
        [1] = "shallow_water",
        [2] = "sand",
        [3] = "grass",
        [4] = "plaza",
        [5] = "cliff_wall",
        [6] = "obstacle",
        [7] = "unknown",
    };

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
