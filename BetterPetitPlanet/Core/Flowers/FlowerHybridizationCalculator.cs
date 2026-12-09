using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.Core.Flowers;

public enum GardenCellKind
{
    Empty = 0,
    Flower = 1,
    Obstacle = 2
}

public readonly record struct GridCoord(int Row, int Col);

public sealed class FlowerColorRule
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("hexColor")]
    public string HexColor { get; set; } = "#A39E92";

    [JsonPropertyName("tier")]
    public string Tier { get; set; } = "base";

    [JsonPropertyName("isBase")]
    public bool IsBase { get; set; }
}

public sealed class FlowerHybridOutcome
{
    [JsonPropertyName("colorId")]
    public string ColorId { get; set; } = string.Empty;

    [JsonPropertyName("probability")]
    public double Probability { get; set; }
}

public sealed class FlowerHybridRecipe
{
    [JsonPropertyName("parentA")]
    public string ParentA { get; set; } = string.Empty;

    [JsonPropertyName("parentB")]
    public string ParentB { get; set; } = string.Empty;

    [JsonPropertyName("outputs")]
    public List<FlowerHybridOutcome> Outputs { get; set; } = [];
}

public sealed class FlowerSpeciesRule
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("colors")]
    public List<FlowerColorRule> Colors { get; set; } = [];

    [JsonPropertyName("recipes")]
    public List<FlowerHybridRecipe> Recipes { get; set; } = [];
}

public sealed class FlowerBreedingRulesDocument
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = "1.0";

    [JsonPropertyName("species")]
    public List<FlowerSpeciesRule> Species { get; set; } = [];
}

public sealed class GardenCell
{
    public int Row { get; }
    public int Col { get; }
    public GardenCellKind Kind { get; set; } = GardenCellKind.Empty;
    public string? SpeciesId { get; set; }
    public string? ColorId { get; set; }

    public GardenCell(int row, int col)
    {
        Row = row;
        Col = col;
    }

    public void SetEmpty()
    {
        Kind = GardenCellKind.Empty;
        SpeciesId = null;
        ColorId = null;
    }

    public void SetObstacle()
    {
        Kind = GardenCellKind.Obstacle;
        SpeciesId = null;
        ColorId = null;
    }

    public void SetFlower(string speciesId, string colorId)
    {
        Kind = GardenCellKind.Flower;
        SpeciesId = speciesId;
        ColorId = colorId;
    }
}

public sealed class GardenGrid
{
    private GardenCell[,] _cells;

    public int Rows { get; private set; }
    public int Columns { get; private set; }

    public GardenGrid(int rows = 6, int columns = 6)
    {
        Rows = Math.Clamp(rows, 2, 16);
        Columns = Math.Clamp(columns, 2, 16);
        _cells = CreateCells(Rows, Columns);
    }

    public GardenCell this[int row, int col] => _cells[row, col];

    public bool InBounds(int row, int col) =>
        row >= 0 && row < Rows && col >= 0 && col < Columns;

    public void SetFlower(int row, int col, string speciesId, string colorId)
    {
        if (!InBounds(row, col)) return;
        _cells[row, col].SetFlower(speciesId, colorId);
    }

    public void SetObstacle(int row, int col)
    {
        if (!InBounds(row, col)) return;
        _cells[row, col].SetObstacle();
    }

    public void SetEmpty(int row, int col)
    {
        if (!InBounds(row, col)) return;
        _cells[row, col].SetEmpty();
    }

    public void Clear()
    {
        for (int r = 0; r < Rows; r++)
        {
            for (int c = 0; c < Columns; c++)
            {
                _cells[r, c].SetEmpty();
            }
        }
    }

    public void Resize(int rows, int columns, bool preserveExisting = true)
    {
        int newRows = Math.Clamp(rows, 2, 16);
        int newCols = Math.Clamp(columns, 2, 16);
        var next = CreateCells(newRows, newCols);

        if (preserveExisting)
        {
            int copyR = Math.Min(Rows, newRows);
            int copyC = Math.Min(Columns, newCols);
            for (int r = 0; r < copyR; r++)
            {
                for (int c = 0; c < copyC; c++)
                {
                    var old = _cells[r, c];
                    if (old.Kind == GardenCellKind.Flower && old.SpeciesId is not null && old.ColorId is not null)
                    {
                        next[r, c].SetFlower(old.SpeciesId, old.ColorId);
                    }
                    else if (old.Kind == GardenCellKind.Obstacle)
                    {
                        next[r, c].SetObstacle();
                    }
                }
            }
        }

        Rows = newRows;
        Columns = newCols;
        _cells = next;
    }

    private static GardenCell[,] CreateCells(int rows, int columns)
    {
        var arr = new GardenCell[rows, columns];
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < columns; c++)
            {
                arr[r, c] = new GardenCell(r, c);
            }
        }
        return arr;
    }
}

public sealed record EmptyCellHybridAnalysis(
    int Row,
    int Col,
    int ValidPairCount,
    IReadOnlyDictionary<string, double> ExpectedByColor,
    double TargetExpectedProbability,
    bool HasContaminationWarning,
    IReadOnlyList<string> ContaminatingColorIds,
    IReadOnlyList<GridCoord> ConflictingParentCoords);

public sealed record GardenHybridAnalysis(
    int OccupiedFlowerCount,
    int ObstacleCount,
    int EmptyCellCount,
    int TotalBreedingChecks,
    IReadOnlyDictionary<string, double> ExpectedOffspringByColor,
    double TargetExpectedYield,
    int ContaminationCellCount,
    bool IsStrictContaminationFree,
    IReadOnlyDictionary<GridCoord, EmptyCellHybridAnalysis> EmptyCells,
    IReadOnlySet<GridCoord> ConflictingFlowerCoords);

/// <summary>
/// 交互式花朵杂交网格计算引擎：从外部 JSON 加载花系规则，计算空位合法亲本组合数、
/// 目标色产出期望以及严格防串色冲突格。
/// </summary>
public sealed class FlowerHybridizationCalculator
{
    public const string DefaultRulesRelativePath = "Assets\\Data\\flower_breeding_rules.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly Dictionary<string, FlowerSpeciesRule> _speciesById;
    private readonly Dictionary<string, Dictionary<(string, string), FlowerHybridRecipe>> _recipeLookup;

    public IReadOnlyList<FlowerSpeciesRule> Species { get; }

    public FlowerHybridizationCalculator(FlowerBreedingRulesDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        Species = document.Species ?? [];
        _speciesById = new Dictionary<string, FlowerSpeciesRule>(StringComparer.OrdinalIgnoreCase);
        _recipeLookup = new Dictionary<string, Dictionary<(string, string), FlowerHybridRecipe>>(StringComparer.OrdinalIgnoreCase);

        foreach (var sp in Species)
        {
            if (string.IsNullOrWhiteSpace(sp.Id)) continue;
            _speciesById[sp.Id] = sp;
            var map = new Dictionary<(string, string), FlowerHybridRecipe>();
            foreach (var recipe in sp.Recipes)
            {
                if (string.IsNullOrWhiteSpace(recipe.ParentA) || string.IsNullOrWhiteSpace(recipe.ParentB))
                {
                    continue;
                }
                map[NormalizePair(recipe.ParentA, recipe.ParentB)] = recipe;
            }
            _recipeLookup[sp.Id] = map;
        }
    }

    public static string? ResolveDefaultRulesPath(string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
        {
            return Path.GetFullPath(explicitPath);
        }

        string? dataDir = AppPathResolver.FindDirectory("Assets\\Data", includeProjectSubdir: true);
        if (!string.IsNullOrEmpty(dataDir))
        {
            string candidate = Path.Combine(dataDir, "flower_breeding_rules.json");
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        foreach (string root in AppPathResolver.GetSearchRoots(includeProjectSubdir: true))
        {
            string candidate = Path.Combine(root, DefaultRulesRelativePath);
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        return null;
    }

    public static FlowerHybridizationCalculator LoadDefault(string? explicitPath = null)
    {
        string? path = ResolveDefaultRulesPath(explicitPath);
        if (path is null || !File.Exists(path))
        {
            return new FlowerHybridizationCalculator(new FlowerBreedingRulesDocument());
        }

        string json = File.ReadAllText(path);
        var doc = JsonSerializer.Deserialize<FlowerBreedingRulesDocument>(json, JsonOptions)
                  ?? new FlowerBreedingRulesDocument();
        return new FlowerHybridizationCalculator(doc);
    }

    public FlowerSpeciesRule? GetSpecies(string? speciesId)
    {
        if (string.IsNullOrWhiteSpace(speciesId)) return null;
        return _speciesById.TryGetValue(speciesId, out var sp) ? sp : null;
    }

    public FlowerHybridRecipe? FindRecipe(string speciesId, string colorA, string colorB)
    {
        if (!_recipeLookup.TryGetValue(speciesId, out var map))
        {
            return null;
        }

        return map.TryGetValue(NormalizePair(colorA, colorB), out var recipe) ? recipe : null;
    }

    /// <summary>
    /// 查找可产出目标色的推荐亲本组合（优先返回目标色概率最高的一组）。
    /// </summary>
    public (string ParentA, string ParentB)? FindBestParentsForTarget(string speciesId, string targetColorId)
    {
        var sp = GetSpecies(speciesId);
        if (sp is null || string.IsNullOrWhiteSpace(targetColorId)) return null;

        FlowerHybridRecipe? best = null;
        double bestProb = -1;
        foreach (var recipe in sp.Recipes)
        {
            var hit = recipe.Outputs.FirstOrDefault(o =>
                string.Equals(o.ColorId, targetColorId, StringComparison.OrdinalIgnoreCase));
            if (hit is not null && hit.Probability > bestProb)
            {
                bestProb = hit.Probability;
                best = recipe;
            }
        }

        return best is null ? null : (best.ParentA, best.ParentB);
    }

    /// <summary>
    /// 分析当前花圃网格中每个空位的合法杂交判定次数、各花色产出期望与严格防串色冲突。
    /// 规则：仅同花系且彼此 8 邻接（切比雪夫距离为 1）的一对亲本可在其共同相邻空位触发杂交判定。
    /// </summary>
    public GardenHybridAnalysis AnalyzeGrid(
        GardenGrid grid,
        string? targetSpeciesId = null,
        string? targetColorId = null)
    {
        ArgumentNullException.ThrowIfNull(grid);

        int occupiedFlowers = 0;
        int obstacles = 0;
        int emptyCount = 0;
        int totalChecks = 0;
        int contaminationCells = 0;
        double totalTargetExpected = 0;

        var totalExpectedByColor = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var emptyAnalyses = new Dictionary<GridCoord, EmptyCellHybridAnalysis>();
        var conflictingFlowers = new HashSet<GridCoord>();

        bool checkTarget = !string.IsNullOrWhiteSpace(targetColorId);

        for (int r = 0; r < grid.Rows; r++)
        {
            for (int c = 0; c < grid.Columns; c++)
            {
                var cell = grid[r, c];
                if (cell.Kind == GardenCellKind.Flower)
                {
                    occupiedFlowers++;
                    continue;
                }

                if (cell.Kind == GardenCellKind.Obstacle)
                {
                    obstacles++;
                    continue;
                }

                emptyCount++;
                var neighbors = CollectAdjacentFlowers(grid, r, c);
                if (neighbors.Count < 2)
                {
                    continue;
                }

                var validPairs = new List<(GardenCell A, GardenCell B, FlowerHybridRecipe Recipe)>();
                for (int i = 0; i < neighbors.Count; i++)
                {
                    for (int j = i + 1; j < neighbors.Count; j++)
                    {
                        var a = neighbors[i];
                        var b = neighbors[j];
                        if (!string.Equals(a.SpeciesId, b.SpeciesId, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (!AreEightAdjacent(a.Row, a.Col, b.Row, b.Col))
                        {
                            continue;
                        }

                        if (a.SpeciesId is null || a.ColorId is null || b.ColorId is null)
                        {
                            continue;
                        }

                        var recipe = FindRecipe(a.SpeciesId, a.ColorId, b.ColorId);
                        if (recipe is not null && recipe.Outputs.Count > 0)
                        {
                            validPairs.Add((a, b, recipe));
                        }
                    }
                }

                if (validPairs.Count == 0)
                {
                    continue;
                }

                totalChecks += validPairs.Count;
                var cellExpected = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                var contaminatingColors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var cellConflictingParents = new HashSet<GridCoord>();
                double pairWeight = 1.0 / validPairs.Count;

                foreach (var (a, b, recipe) in validPairs)
                {
                    foreach (var outcome in recipe.Outputs)
                    {
                        if (outcome.Probability <= 0) continue;
                        double contrib = outcome.Probability * pairWeight;
                        cellExpected[outcome.ColorId] = cellExpected.GetValueOrDefault(outcome.ColorId) + contrib;
                    }

                    if (checkTarget)
                    {
                        bool speciesMismatch = !string.IsNullOrWhiteSpace(targetSpeciesId)
                            && !string.Equals(a.SpeciesId, targetSpeciesId, StringComparison.OrdinalIgnoreCase);

                        bool producesTarget = !speciesMismatch && recipe.Outputs.Any(o =>
                            string.Equals(o.ColorId, targetColorId, StringComparison.OrdinalIgnoreCase) && o.Probability > 0);

                        bool hasOffTargetHybrid = false;
                        foreach (var outcome in recipe.Outputs)
                        {
                            if (outcome.Probability <= 0) continue;
                            bool isTarget = string.Equals(outcome.ColorId, targetColorId, StringComparison.OrdinalIgnoreCase);
                            bool isParentEcho = string.Equals(outcome.ColorId, a.ColorId, StringComparison.OrdinalIgnoreCase)
                                                || string.Equals(outcome.ColorId, b.ColorId, StringComparison.OrdinalIgnoreCase);

                            if (!producesTarget || (!isTarget && !isParentEcho))
                            {
                                hasOffTargetHybrid = true;
                                if (!isTarget)
                                {
                                    contaminatingColors.Add(outcome.ColorId);
                                }
                            }
                        }

                        if (speciesMismatch || !producesTarget || hasOffTargetHybrid)
                        {
                            var coordA = new GridCoord(a.Row, a.Col);
                            var coordB = new GridCoord(b.Row, b.Col);
                            cellConflictingParents.Add(coordA);
                            cellConflictingParents.Add(coordB);
                            conflictingFlowers.Add(coordA);
                            conflictingFlowers.Add(coordB);
                        }
                    }
                }

                foreach (var kv in cellExpected)
                {
                    totalExpectedByColor[kv.Key] = totalExpectedByColor.GetValueOrDefault(kv.Key) + kv.Value;
                }

                double targetProb = checkTarget && targetColorId is not null
                    ? cellExpected.GetValueOrDefault(targetColorId)
                    : 0;
                totalTargetExpected += targetProb;

                bool hasWarning = cellConflictingParents.Count > 0;
                if (hasWarning)
                {
                    contaminationCells++;
                }

                var coord = new GridCoord(r, c);
                emptyAnalyses[coord] = new EmptyCellHybridAnalysis(
                    Row: r,
                    Col: c,
                    ValidPairCount: validPairs.Count,
                    ExpectedByColor: cellExpected,
                    TargetExpectedProbability: targetProb,
                    HasContaminationWarning: hasWarning,
                    ContaminatingColorIds: contaminatingColors.ToList(),
                    ConflictingParentCoords: cellConflictingParents.ToList());
            }
        }

        return new GardenHybridAnalysis(
            OccupiedFlowerCount: occupiedFlowers,
            ObstacleCount: obstacles,
            EmptyCellCount: emptyCount,
            TotalBreedingChecks: totalChecks,
            ExpectedOffspringByColor: totalExpectedByColor,
            TargetExpectedYield: totalTargetExpected,
            ContaminationCellCount: contaminationCells,
            IsStrictContaminationFree: totalChecks > 0 && contaminationCells == 0,
            EmptyCells: emptyAnalyses,
            ConflictingFlowerCoords: conflictingFlowers);
    }

    /// <summary>
    /// 导入经典 2x10 交错阵（上下留空位作为产花带，中间两行斜向交错排布亲本 A/B，避免同色相邻串色）。
    /// </summary>
    public static void ApplyStaggered2x10Preset(GardenGrid grid, string speciesId, string parentAColorId, string parentBColorId)
    {
        ArgumentNullException.ThrowIfNull(grid);
        grid.Resize(4, 10, preserveExisting: false);
        grid.Clear();

        // 第 1 行偶数列放 A，第 2 行奇数列放 B：任意相邻亲本均为 (A, B)，无 (A, A) 或 (B, B) 邻接
        for (int c = 0; c < 10; c++)
        {
            if (c % 2 == 0)
            {
                grid.SetFlower(1, c, speciesId, parentAColorId);
            }
            else
            {
                grid.SetFlower(2, c, speciesId, parentBColorId);
            }
        }
    }

    /// <summary>
    /// 导入 6x6 菱形隔行阵：每对 (A, B) 斜向成对且组间留空，兼顾高判定次数与防串色。
    /// </summary>
    public static void ApplyDiamond6x6Preset(GardenGrid grid, string speciesId, string parentAColorId, string parentBColorId)
    {
        ArgumentNullException.ThrowIfNull(grid);
        grid.Resize(6, 6, preserveExisting: false);
        grid.Clear();

        int[] pairRows = [1, 4];
        foreach (int baseRow in pairRows)
        {
            for (int c = 0; c < 6; c++)
            {
                if (c % 2 == 0)
                {
                    grid.SetFlower(baseRow, c, speciesId, parentAColorId);
                }
                else
                {
                    grid.SetFlower(baseRow + 1, c, speciesId, parentBColorId);
                }
            }
        }
    }

    private static List<GardenCell> CollectAdjacentFlowers(GardenGrid grid, int row, int col)
    {
        var result = new List<GardenCell>(8);
        for (int dr = -1; dr <= 1; dr++)
        {
            for (int dc = -1; dc <= 1; dc++)
            {
                if (dr == 0 && dc == 0) continue;
                int nr = row + dr;
                int nc = col + dc;
                if (grid.InBounds(nr, nc) && grid[nr, nc].Kind == GardenCellKind.Flower)
                {
                    result.Add(grid[nr, nc]);
                }
            }
        }
        return result;
    }

    private static bool AreEightAdjacent(int r1, int c1, int r2, int c2) =>
        Math.Max(Math.Abs(r1 - r2), Math.Abs(c1 - c2)) == 1;

    private static (string, string) NormalizePair(string a, string b)
    {
        string la = a.Trim().ToLowerInvariant();
        string lb = b.Trim().ToLowerInvariant();
        return string.CompareOrdinal(la, lb) <= 0 ? (la, lb) : (lb, la);
    }
}
