using BetterPetitPlanet.Integrations.Flowers;

namespace BetterPetitPlanet.App.Pages;

public partial class FlowerBreedingPageViewModel
{
    private void InitializePlannerDefaults()
    {
        SelectedPlannerSpecies = PlannerSpecies.FirstOrDefault()?.Value;
        RebuildGridCellViewModels();
        RecalculateGardenAnalysis();
    }

    [RelayCommand]
    private void SelectBrush(PlannerBrushOptionViewModel? brush)
    {
        if (brush is null) return;
        SelectedBrush = brush;
        foreach (var b in BrushOptions)
        {
            b.IsSelected = ReferenceEquals(b, brush);
        }
    }

    [RelayCommand]
    private void ClickGridCell(GardenCellViewModel? cellVm)
    {
        if (cellVm is null || SelectedBrush is null) return;

        if (SelectedBrush.Kind == GardenCellKind.Empty)
        {
            _gardenGrid.SetEmpty(cellVm.Row, cellVm.Col);
        }
        else if (SelectedBrush.Kind == GardenCellKind.Obstacle)
        {
            _gardenGrid.SetObstacle(cellVm.Row, cellVm.Col);
        }
        else if (SelectedPlannerSpecies is not null && !string.IsNullOrWhiteSpace(SelectedBrush.ColorId))
        {
            var current = _gardenGrid[cellVm.Row, cellVm.Col];
            if (current.Kind == GardenCellKind.Flower
                && string.Equals(current.SpeciesId, SelectedPlannerSpecies.Id, StringComparison.OrdinalIgnoreCase)
                && string.Equals(current.ColorId, SelectedBrush.ColorId, StringComparison.OrdinalIgnoreCase))
            {
                _gardenGrid.SetEmpty(cellVm.Row, cellVm.Col);
            }
            else
            {
                _gardenGrid.SetFlower(cellVm.Row, cellVm.Col, SelectedPlannerSpecies.Id, SelectedBrush.ColorId);
            }
        }

        RecalculateGardenAnalysis();
    }

    [RelayCommand]
    private void SetGridSize(string? sizeSpec)
    {
        if (string.IsNullOrWhiteSpace(sizeSpec)) return;
        var parts = sizeSpec.Split('x', 'X');
        if (parts.Length != 2
            || !int.TryParse(parts[0], out int rows)
            || !int.TryParse(parts[1], out int cols))
        {
            return;
        }

        _gardenGrid.Resize(rows, cols, preserveExisting: true);
        GridRows = _gardenGrid.Rows;
        GridColumns = _gardenGrid.Columns;
        SelectedGridSizeLabel = $"{GridRows}x{GridColumns}";
        RebuildGridCellViewModels();
        RecalculateGardenAnalysis();
    }

    [RelayCommand]
    private void ApplyStaggered2x10Preset()
    {
        var (speciesId, parentA, parentB) = ResolveActivePresetParents();
        if (speciesId is null) return;

        FlowerHybridizationCalculator.ApplyStaggered2x10Preset(_gardenGrid, speciesId, parentA, parentB);
        GridRows = _gardenGrid.Rows;
        GridColumns = _gardenGrid.Columns;
        SelectedGridSizeLabel = $"{GridRows}x{GridColumns}";
        RebuildGridCellViewModels();
        RecalculateGardenAnalysis();
    }

    [RelayCommand]
    private void ApplyDiamond6x6Preset()
    {
        var (speciesId, parentA, parentB) = ResolveActivePresetParents();
        if (speciesId is null) return;

        FlowerHybridizationCalculator.ApplyDiamond6x6Preset(_gardenGrid, speciesId, parentA, parentB);
        GridRows = _gardenGrid.Rows;
        GridColumns = _gardenGrid.Columns;
        SelectedGridSizeLabel = $"{GridRows}x{GridColumns}";
        RebuildGridCellViewModels();
        RecalculateGardenAnalysis();
    }

    [RelayCommand]
    private void ClearGardenGrid()
    {
        _gardenGrid.Clear();
        RecalculateGardenAnalysis();
    }

    private (string? SpeciesId, string ParentA, string ParentB) ResolveActivePresetParents()
    {
        var sp = SelectedPlannerSpecies;
        if (sp is null) return (null, string.Empty, string.Empty);

        if (SelectedTargetColor is not null)
        {
            var parents = _calculator.FindBestParentsForTarget(sp.Id, SelectedTargetColor.Id);
            if (parents.HasValue)
            {
                return (sp.Id, parents.Value.ParentA, parents.Value.ParentB);
            }
        }

        var firstRecipe = sp.Recipes.FirstOrDefault();
        if (firstRecipe is not null)
        {
            return (sp.Id, firstRecipe.ParentA, firstRecipe.ParentB);
        }

        string fallback = sp.Colors.FirstOrDefault()?.Id ?? string.Empty;
        return (sp.Id, fallback, fallback);
    }

    private void RebuildSpeciesOptions()
    {
        var sp = SelectedPlannerSpecies;
        if (sp is null)
        {
            TargetColorOptions.ReplaceRange([]);
            BrushOptions.ReplaceRange([]);
            SelectedTargetColor = null;
            SelectedBrush = null;
            return;
        }

        var hybridColors = sp.Colors.Where(c => !c.IsBase).ToList();
        var targets = hybridColors.Count > 0 ? hybridColors : sp.Colors.ToList();
        TargetColorOptions.ReplaceRange(targets.Select(color =>
            _text.Choice(color, $"UI.Flower.Color.{color.Id}", color.Name)));
        SelectedTargetColor = targets.FirstOrDefault();

        var brushes = new List<PlannerBrushOptionViewModel>();
        foreach (var c in sp.Colors)
        {
            brushes.Add(new PlannerBrushOptionViewModel
            {
                Kind = GardenCellKind.Flower,
                ColorId = c.Id,
                Label = GetColorName(c),
                HexColor = c.HexColor
            });
        }

        brushes.Add(new PlannerBrushOptionViewModel
        {
            Kind = GardenCellKind.Empty,
            ColorId = string.Empty,
            Label = _text.Get("UI.Flower.Planner.Empty"),
            HexColor = "#3B362F"
        });
        brushes.Add(new PlannerBrushOptionViewModel
        {
            Kind = GardenCellKind.Obstacle,
            ColorId = string.Empty,
            Label = _text.Get("UI.Flower.Planner.Obstacle"),
            HexColor = "#5E564C"
        });

        BrushOptions.ReplaceRange(brushes);
        SelectBrush(brushes.FirstOrDefault());
    }

    private void RebuildGridCellViewModels()
    {
        string initialToolTip = _text.Get("UI.Flower.Planner.PlaceBrush");
        var list = new List<GardenCellViewModel>(_gardenGrid.Rows * _gardenGrid.Columns);
        for (int r = 0; r < _gardenGrid.Rows; r++)
        {
            for (int c = 0; c < _gardenGrid.Columns; c++)
            {
                list.Add(new GardenCellViewModel(r, c, initialToolTip));
            }
        }
        GridCells.ReplaceRange(list);
    }

    private string GetColorName(FlowerColorRule color) =>
        _text.GetIfDefault($"UI.Flower.Color.{color.Id}", color.Name);

    private string GetParentColorName(FlowerSpeciesRule species, string colorId) =>
        species.Colors.Find(color => string.Equals(color.Id, colorId, StringComparison.OrdinalIgnoreCase)) is { } color
            ? GetColorName(color)
            : colorId;

    private void UpdateRecommendedParentsHint()
    {
        var sp = SelectedPlannerSpecies;
        var target = SelectedTargetColor;
        if (sp is null || target is null)
        {
            RecommendedParentsHint = _text.Get("UI.Flower.Planner.SelectSpeciesAndTarget");
            return;
        }

        var parents = _calculator.FindBestParentsForTarget(sp.Id, target.Id);
        if (!parents.HasValue)
        {
            RecommendedParentsHint = _text.Get("UI.Flower.Planner.NoRecipe");
            return;
        }

        string nameA = GetParentColorName(sp, parents.Value.ParentA);
        string nameB = GetParentColorName(sp, parents.Value.ParentB);
        RecommendedParentsHint = _text.Get("UI.Flower.Planner.RecommendedParents", ("first", nameA), ("second", nameB));
    }

    public void RecalculateGardenAnalysis()
    {
        string? targetSpeciesId = SelectedPlannerSpecies?.Id;
        string? targetColorId = SelectedTargetColor?.Id;

        var analysis = _calculator.AnalyzeGrid(_gardenGrid, targetSpeciesId, targetColorId);

        OccupiedFlowerCount = analysis.OccupiedFlowerCount;
        TotalBreedingChecks = analysis.TotalBreedingChecks;
        TargetExpectedYield = analysis.TargetExpectedYield;
        ContaminationCellCount = analysis.ContaminationCellCount;
        HasContamination = analysis.ContaminationCellCount > 0;
        OnPropertyChanged(nameof(TargetExpectedLabel));
        OnPropertyChanged(nameof(ContaminationStatusLabel));

        int idx = 0;
        for (int r = 0; r < _gardenGrid.Rows; r++)
        {
            for (int c = 0; c < _gardenGrid.Columns; c++)
            {
                if (idx >= GridCells.Count) break;
                var vm = GridCells[idx++];
                var cell = _gardenGrid[r, c];
                var coord = new GridCoord(r, c);

                if (cell.Kind == GardenCellKind.Flower)
                {
                    var sp = _calculator.GetSpecies(cell.SpeciesId);
                    var color = sp?.Colors.FirstOrDefault(x => string.Equals(x.Id, cell.ColorId, StringComparison.OrdinalIgnoreCase));
                    string hex = color?.HexColor ?? "#8F8A75";
                    string name = color is null ? cell.ColorId ?? string.Empty : GetColorName(color);
                    string speciesName = sp is null ? string.Empty : _text.GetIfDefault($"UI.Flower.Species.{sp.Id}", sp.Name);
                    bool isConflict = analysis.ConflictingFlowerCoords.Contains(coord);
                    string textHex = IsLightHex(hex) ? "#2A241B" : "#FAF7EC";
                    string tip = isConflict
                        ? _text.Get("UI.Flower.Planner.ParentRisk", ("species", speciesName), ("color", name))
                        : _text.Get("UI.Flower.Planner.ParentPlaced", ("species", speciesName), ("color", name));

                    vm.UpdateVisual(
                        GardenCellKind.Flower,
                        name,
                        hex,
                        textHex,
                        0,
                        0,
                        false,
                        isConflict,
                        tip);
                }
                else if (cell.Kind == GardenCellKind.Obstacle)
                {
                    vm.UpdateVisual(
                        GardenCellKind.Obstacle,
                        _text.Get("UI.Flower.Planner.ObstacleBadge"),
                        "#544D44",
                        "#C7BEB0",
                        0,
                        0,
                        false,
                        false,
                        _text.Get("UI.Flower.Planner.BlockedCell"));
                }
                else
                {
                    if (analysis.EmptyCells.TryGetValue(coord, out var emptyInfo))
                    {
                        string key = emptyInfo.HasContaminationWarning
                            ? "UI.Flower.Planner.ChecksWithRisk"
                            : "UI.Flower.Planner.Checks";
                        string tip = _text.Get(key, ("checks", emptyInfo.ValidPairCount),
                            ("chance", Math.Round(emptyInfo.TargetExpectedProbability * 100).ToString("0", _text.Culture)));

                        vm.UpdateVisual(
                            GardenCellKind.Empty,
                            string.Empty,
                            emptyInfo.HasContaminationWarning ? "#472B27" : "#2D362B",
                            "#FAF7EC",
                            emptyInfo.ValidPairCount,
                            emptyInfo.TargetExpectedProbability,
                            emptyInfo.HasContaminationWarning,
                            false,
                            tip);
                    }
                    else
                    {
                        vm.UpdateVisual(
                            GardenCellKind.Empty,
                            string.Empty,
                            "#2B2722",
                            "#A39E92",
                            0,
                            0,
                            false,
                            false,
                            _text.Get("UI.Flower.Planner.EmptyCell"));
                    }
                }
            }
        }
    }

    private static bool IsLightHex(string hex)
    {
        if (string.IsNullOrWhiteSpace(hex) || hex.Length < 7) return false;
        try
        {
            int r = Convert.ToInt32(hex.Substring(1, 2), 16);
            int g = Convert.ToInt32(hex.Substring(3, 2), 16);
            int b = Convert.ToInt32(hex.Substring(5, 2), 16);
            double luma = 0.299 * r + 0.587 * g + 0.114 * b;
            return luma > 165;
        }
        catch
        {
            return false;
        }
    }
}
