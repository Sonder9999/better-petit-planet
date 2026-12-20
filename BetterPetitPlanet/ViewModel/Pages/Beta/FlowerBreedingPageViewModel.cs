using System.Threading;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.DataSources.Contracts;
using BetterPetitPlanet.Core.Flowers;
using BetterPetitPlanet.Core.Helper;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public partial class FlowerFilterTabViewModel : ObservableObject
{
    public string Slug { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public string IconUrl { get; init; } = string.Empty;
    public bool HasIcon => !string.IsNullOrWhiteSpace(IconUrl);

    [ObservableProperty]
    private bool _isSelected;
}

public partial class PlannerBrushOptionViewModel : ObservableObject
{
    public GardenCellKind Kind { get; init; } = GardenCellKind.Flower;
    public string ColorId { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public string HexColor { get; init; } = "#8F8A75";

    [ObservableProperty]
    private bool _isSelected;
}

public partial class GardenCellViewModel : ObservableObject
{
    public int Row { get; }
    public int Col { get; }

    [ObservableProperty]
    private GardenCellKind _kind = GardenCellKind.Empty;

    [ObservableProperty]
    private string _label = string.Empty;

    [ObservableProperty]
    private string _fillHex = "#2E2A24";

    [ObservableProperty]
    private string _textHex = "#FAF7EC";

    [ObservableProperty]
    private int _validPairCount;

    [ObservableProperty]
    private double _targetProbability;

    [ObservableProperty]
    private bool _hasContaminationWarning;

    [ObservableProperty]
    private bool _isConflictingParent;

    [ObservableProperty]
    private string _cellToolTip = "点击放置当前画笔";

    public bool IsFlower => Kind == GardenCellKind.Flower;
    public bool IsObstacle => Kind == GardenCellKind.Obstacle;
    public bool IsEmpty => Kind == GardenCellKind.Empty;
    public bool HasValidChecks => IsEmpty && ValidPairCount > 0;
    public string CheckBadgeText => ValidPairCount > 0 ? $"x{ValidPairCount}" : string.Empty;
    public string TargetProbText => TargetProbability > 0 ? $"{Math.Round(TargetProbability * 100):0}%" : string.Empty;

    public GardenCellViewModel(int row, int col)
    {
        Row = row;
        Col = col;
    }

    public void UpdateVisual(
        GardenCellKind kind,
        string label,
        string fillHex,
        string textHex,
        int validPairCount,
        double targetProbability,
        bool hasContaminationWarning,
        bool isConflictingParent,
        string toolTip)
    {
        Kind = kind;
        Label = label;
        FillHex = fillHex;
        TextHex = textHex;
        ValidPairCount = validPairCount;
        TargetProbability = targetProbability;
        HasContaminationWarning = hasContaminationWarning;
        IsConflictingParent = isConflictingParent;
        CellToolTip = toolTip;

        OnPropertyChanged(nameof(IsFlower));
        OnPropertyChanged(nameof(IsObstacle));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(HasValidChecks));
        OnPropertyChanged(nameof(CheckBadgeText));
        OnPropertyChanged(nameof(TargetProbText));
    }
}

public partial class FlowerBreedingPageViewModel : ObservableObject
{
    private const double CardMinWidth = 440.0;
    private const double CardHorizontalGap = 14.0;
    private const int CardMaxColumns = 2;

    private readonly IGametaRichWikiService _wikiService;
    private readonly FlowerHybridizationCalculator _calculator;
    private readonly GardenGrid _gardenGrid = new(6, 6);
    private IReadOnlyList<GametaFlowerBreedingGroup> _allGroups = [];
    private bool _initialized;
    private int _columnCount = 2;

    public RangeObservableCollection<FlowerFilterTabViewModel> FilterTabs { get; } = [];
    public RangeObservableCollection<GametaFlowerBreedingGroup> VisibleGroups { get; } = [];
    public RangeObservableCollection<CardRow<GametaFlowerBreedingGroup>> VisibleGroupRows { get; } = [];

    // 排阵模拟器状态
    public IReadOnlyList<FlowerSpeciesRule> PlannerSpecies => _calculator.Species;
    public RangeObservableCollection<FlowerColorRule> TargetColorOptions { get; } = [];
    public RangeObservableCollection<PlannerBrushOptionViewModel> BrushOptions { get; } = [];
    public RangeObservableCollection<GardenCellViewModel> GridCells { get; } = [];

    [ObservableProperty]
    private bool _isPlannerMode;

    [ObservableProperty]
    private string _selectedSlug = string.Empty;

    [ObservableProperty]
    private string _subtitle = "并排种下两朵花并浇水，空格可能长出新颜色。";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SyncCommand))]
    private bool _isLoading;

    [ObservableProperty]
    private bool _isSyncing;

    [ObservableProperty]
    private string _syncSummary = "等待加载...";

    [ObservableProperty]
    private FlowerSpeciesRule? _selectedPlannerSpecies;

    [ObservableProperty]
    private FlowerColorRule? _selectedTargetColor;

    [ObservableProperty]
    private PlannerBrushOptionViewModel? _selectedBrush;

    [ObservableProperty]
    private int _gridRows = 6;

    [ObservableProperty]
    private int _gridColumns = 6;

    [ObservableProperty]
    private string _selectedGridSizeLabel = "6x6";

    [ObservableProperty]
    private int _occupiedFlowerCount;

    [ObservableProperty]
    private int _totalBreedingChecks;

    [ObservableProperty]
    private double _targetExpectedYield;

    [ObservableProperty]
    private int _contaminationCellCount;

    [ObservableProperty]
    private bool _hasContamination;

    [ObservableProperty]
    private string _recommendedParentsHint = "请先选择目标色";

    public bool IsGuideMode => !IsPlannerMode;
    public string TargetExpectedLabel => $"{TargetExpectedYield:0.00}";
    public string ContaminationStatusLabel => TotalBreedingChecks == 0
        ? "未形成亲本对"
        : (ContaminationCellCount == 0 ? "无串色冲突" : $"{ContaminationCellCount} 格串色警告");

    public FlowerBreedingPageViewModel(IGametaRichWikiService wikiService)
        : this(wikiService, FlowerHybridizationCalculator.LoadDefault())
    {
    }

    internal FlowerBreedingPageViewModel(IGametaRichWikiService wikiService, FlowerHybridizationCalculator calculator)
    {
        _wikiService = wikiService;
        _calculator = calculator;
        InitializePlannerDefaults();
    }

    private void InitializePlannerDefaults()
    {
        SelectedPlannerSpecies = PlannerSpecies.FirstOrDefault();
        RebuildGridCellViewModels();
        RecalculateGardenAnalysis();
    }

    public async Task EnsureInitializedAsync()
    {
        if (_initialized) return;
        _initialized = true;
        await LoadCatalogAsync(forceRefresh: false);
    }

    public void UpdateColumnsForWidth(double availableWidth)
    {
        int nextCols = CardRow<GametaFlowerBreedingGroup>.ComputeColumns(
            availableWidth, CardMinWidth, CardHorizontalGap, CardMaxColumns);
        if (nextCols == _columnCount)
        {
            return;
        }

        _columnCount = nextCols;
        RebuildGuideRows();
    }

    private async Task LoadCatalogAsync(bool forceRefresh, CancellationToken ct = default)
    {
        if (IsLoading) return;
        IsLoading = true;
        SyncSummary = forceRefresh ? "正在同步数据…" : "正在读取数据…";
        try
        {
            var catalog = await Task.Run(() => _wikiService.GetFlowerBreedingAsync(forceRefresh, ct), ct);
            SyncSummary = "正在整理花种…";
            var groups = await Task.Run(() => catalog.Groups.OrderBy(g => g.ShortName.Length)
                .ThenBy(g => g.ShortName, StringComparer.CurrentCulture).ToList(), ct);
            while (true)
            {
                var slug = SelectedSlug;
                var result = await Task.Run(() =>
                {
                    var tabs = groups.Select(g => new FlowerFilterTabViewModel
                    {
                        Slug = g.Slug, Label = g.ShortName, IconUrl = g.IconUrl
                    }).Prepend(new() { Slug = string.Empty, Label = $"全部鲜花 ({groups.Count})" }).ToList();
                    var active = tabs.FirstOrDefault(t => string.Equals(slug, t.Slug, StringComparison.OrdinalIgnoreCase)) ?? tabs[0];
                    active.IsSelected = true;
                    return (tabs, active, visible: Match(groups, active.Slug));
                }, ct);
                ct.ThrowIfCancellationRequested();
                if (slug != SelectedSlug) continue;
                _allGroups = groups;
                SelectedSlug = result.active.Slug;
                FilterTabs.ReplaceRange(result.tabs);
                VisibleGroups.ReplaceRange(result.visible);
                RebuildGuideRows();
                break;
            }
            if (!string.IsNullOrWhiteSpace(catalog.Subtitle)) Subtitle = catalog.Subtitle;
            SyncSummary = $"{(catalog.FromCache ? "本地缓存" : "已同步")} · {catalog.Groups.Count} 种 · {catalog.UpdatedAt.ToLocalTime():HH:mm}";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            SyncSummary = "已取消同步";
        }
        catch (Exception ex)
        {
            SyncSummary = $"加载失败：{ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    private void SelectGuideMode()
    {
        IsPlannerMode = false;
    }

    [RelayCommand]
    private void SelectPlannerMode()
    {
        IsPlannerMode = true;
    }

    [RelayCommand]
    private void SelectFlower(FlowerFilterTabViewModel? tab)
    {
        if (tab is null) return;
        SelectedSlug = tab.Slug;
        foreach (var t in FilterTabs)
        {
            t.IsSelected = string.Equals(t.Slug, tab.Slug, StringComparison.OrdinalIgnoreCase);
        }
        ApplyFilter();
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
        TargetColorOptions.ReplaceRange(targets);
        SelectedTargetColor = targets.FirstOrDefault();

        var brushes = new List<PlannerBrushOptionViewModel>();
        foreach (var c in sp.Colors)
        {
            brushes.Add(new PlannerBrushOptionViewModel
            {
                Kind = GardenCellKind.Flower,
                ColorId = c.Id,
                Label = c.Name,
                HexColor = c.HexColor
            });
        }

        brushes.Add(new PlannerBrushOptionViewModel
        {
            Kind = GardenCellKind.Empty,
            ColorId = string.Empty,
            Label = "空位",
            HexColor = "#3B362F"
        });
        brushes.Add(new PlannerBrushOptionViewModel
        {
            Kind = GardenCellKind.Obstacle,
            ColorId = string.Empty,
            Label = "障碍",
            HexColor = "#5E564C"
        });

        BrushOptions.ReplaceRange(brushes);
        SelectBrush(brushes.FirstOrDefault());
    }

    private void RebuildGridCellViewModels()
    {
        var list = new List<GardenCellViewModel>(_gardenGrid.Rows * _gardenGrid.Columns);
        for (int r = 0; r < _gardenGrid.Rows; r++)
        {
            for (int c = 0; c < _gardenGrid.Columns; c++)
            {
                list.Add(new GardenCellViewModel(r, c));
            }
        }
        GridCells.ReplaceRange(list);
    }

    private void UpdateRecommendedParentsHint()
    {
        var sp = SelectedPlannerSpecies;
        var target = SelectedTargetColor;
        if (sp is null || target is null)
        {
            RecommendedParentsHint = "请选择花系与目标色";
            return;
        }

        var parents = _calculator.FindBestParentsForTarget(sp.Id, target.Id);
        if (!parents.HasValue)
        {
            RecommendedParentsHint = "暂无对应杂交配方";
            return;
        }

        string nameA = sp.Colors.FirstOrDefault(c => string.Equals(c.Id, parents.Value.ParentA, StringComparison.OrdinalIgnoreCase))?.Name ?? parents.Value.ParentA;
        string nameB = sp.Colors.FirstOrDefault(c => string.Equals(c.Id, parents.Value.ParentB, StringComparison.OrdinalIgnoreCase))?.Name ?? parents.Value.ParentB;
        RecommendedParentsHint = $"推荐亲本：{nameA} + {nameB}";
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
                    string name = color?.Name ?? cell.ColorId ?? string.Empty;
                    bool isConflict = analysis.ConflictingFlowerCoords.Contains(coord);
                    string textHex = IsLightHex(hex) ? "#2A241B" : "#FAF7EC";
                    string tip = isConflict
                        ? $"{sp?.Name}{name}（串色冲突亲本，建议错开同色邻接）"
                        : $"{sp?.Name}{name}（再次点击可清空）";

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
                        "障",
                        "#544D44",
                        "#C7BEB0",
                        0,
                        0,
                        false,
                        false,
                        "障碍地形：无法产花");
                }
                else
                {
                    if (analysis.EmptyCells.TryGetValue(coord, out var emptyInfo))
                    {
                        string tip = emptyInfo.HasContaminationWarning
                            ? $"判定 {emptyInfo.ValidPairCount} 次 · 目标概率 {Math.Round(emptyInfo.TargetExpectedProbability * 100):0}% · 存在串色风险"
                            : $"判定 {emptyInfo.ValidPairCount} 次 · 目标概率 {Math.Round(emptyInfo.TargetExpectedProbability * 100):0}%";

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
                            "空位：点击放置当前画笔");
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

    [RelayCommand]
    private void OpenGametaWeb()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "https://gameta.gg/petit-planet/zh-hans/flowers/breeding/",
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignored
        }
    }

    private bool CanSync() => !IsLoading;

    [RelayCommand(CanExecute = nameof(CanSync))]
    private async Task SyncAsync(CancellationToken ct)
    {
        if (IsSyncing || IsLoading) return;
        IsSyncing = true;
        try
        {
            await LoadCatalogAsync(forceRefresh: true, ct);
        }
        finally
        {
            IsSyncing = false;
        }
    }

    private static IReadOnlyList<GametaFlowerBreedingGroup> Match(IReadOnlyList<GametaFlowerBreedingGroup> groups, string slug) =>
        string.IsNullOrWhiteSpace(slug) ? groups : groups.Where(g => string.Equals(g.Slug, slug, StringComparison.OrdinalIgnoreCase)).ToList();

    private void ApplyFilter()
    {
        VisibleGroups.ReplaceRange(Match(_allGroups, SelectedSlug));
        RebuildGuideRows();
    }

    private void RebuildGuideRows()
    {
        var rows = CardRow<GametaFlowerBreedingGroup>.BuildRows(VisibleGroups, _columnCount);
        VisibleGroupRows.ReplaceRange(rows);
    }

    partial void OnIsPlannerModeChanged(bool value)
    {
        OnPropertyChanged(nameof(IsGuideMode));
    }

    partial void OnSelectedPlannerSpeciesChanged(FlowerSpeciesRule? value)
    {
        RebuildSpeciesOptions();
        UpdateRecommendedParentsHint();
        RecalculateGardenAnalysis();
    }

    partial void OnSelectedTargetColorChanged(FlowerColorRule? value)
    {
        UpdateRecommendedParentsHint();
        RecalculateGardenAnalysis();
    }
}
