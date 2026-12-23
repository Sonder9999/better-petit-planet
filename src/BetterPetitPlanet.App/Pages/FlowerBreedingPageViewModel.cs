using System.Collections.ObjectModel;
using System.Windows;
using BetterPetitPlanet.App.Infrastructure;
using BetterPetitPlanet.Integrations.Contracts;
using BetterPetitPlanet.Integrations.Flowers;

namespace BetterPetitPlanet.App.Pages;

public partial class FlowerFilterTabViewModel : ObservableObject
{
    public string Slug { get; init; } = string.Empty;
    [ObservableProperty]
    private string _label = string.Empty;
    public string IconURL { get; init; } = string.Empty;
    public bool HasIcon => !string.IsNullOrWhiteSpace(IconURL);

    [ObservableProperty]
    private bool _isSelected;
}

public partial class PlannerBrushOptionViewModel : ObservableObject
{
    public GardenCellKind Kind { get; init; } = GardenCellKind.Flower;
    public string ColorId { get; init; } = string.Empty;
    [ObservableProperty]
    private string _label = string.Empty;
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
    private string _cellToolTip;

    public bool IsFlower => Kind == GardenCellKind.Flower;
    public bool IsObstacle => Kind == GardenCellKind.Obstacle;
    public bool IsEmpty => Kind == GardenCellKind.Empty;
    public bool HasValidChecks => IsEmpty && ValidPairCount > 0;
    public string CheckBadgeText => ValidPairCount > 0 ? $"x{ValidPairCount}" : string.Empty;
    public string TargetProbText => TargetProbability > 0 ? $"{Math.Round(TargetProbability * 100):0}%" : string.Empty;

    public GardenCellViewModel(int row, int col, string initialToolTip)
    {
        _cellToolTip = initialToolTip;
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
    private readonly UILocalization _text;
    private readonly FlowerHybridizationCalculator _calculator;
    private readonly GardenGrid _gardenGrid = new(6, 6);
    private IReadOnlyList<GametaFlowerBreedingGroup> _allGroups = [];
    private bool _initialized;
    private int _columnCount = 2;

    public ObservableCollection<FlowerFilterTabViewModel> FilterTabs { get; } = [];
    public RangeObservableCollection<GametaFlowerBreedingGroup> VisibleGroups { get; } = [];
    public RangeObservableCollection<CardRow<GametaFlowerBreedingGroup>> VisibleGroupRows { get; } = [];

    // 排阵模拟器状态
    public IReadOnlyList<LocalizedChoice<FlowerSpeciesRule>> PlannerSpecies { get; }
    public RangeObservableCollection<LocalizedChoice<FlowerColorRule>> TargetColorOptions { get; } = [];
    public RangeObservableCollection<PlannerBrushOptionViewModel> BrushOptions { get; } = [];
    public RangeObservableCollection<GardenCellViewModel> GridCells { get; } = [];

    [ObservableProperty]
    private bool _isPlannerMode;

    [ObservableProperty]
    private string _selectedSlug = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Subtitle))]
    private string? _sourceSubtitle;

    public string Subtitle => SourceSubtitle ?? _text.Get("UI.Flower.Intro");

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _isSyncing;

    private LocalizedMessage _syncSummary = new("UI.Wiki.Waiting");

    public string SyncSummary => _text.Get(_syncSummary);

    private void SetSyncSummary(string key, params (string Name, object? Value)[] values) =>
        SetProperty(ref _syncSummary, new LocalizedMessage(key, values), nameof(SyncSummary));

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
    private string _recommendedParentsHint;

    public bool IsGuideMode => !IsPlannerMode;
    public string TargetExpectedLabel => $"{TargetExpectedYield:0.00}";
    public string ContaminationStatusLabel => TotalBreedingChecks == 0
        ? _text.Get("UI.Flower.Planner.NoParentPair")
        : (ContaminationCellCount == 0 ? _text.Get("UI.Flower.Planner.NoRisk") : _text.Get("UI.Flower.Planner.RiskCount", ("count", ContaminationCellCount)));

    public FlowerBreedingPageViewModel(IGametaRichWikiService wikiService, BetterPetitPlanet.Core.AppPathResolver paths, UILocalization text)
        : this(wikiService, FlowerHybridizationCalculator.LoadDefault(paths), text)
    {
    }

    internal FlowerBreedingPageViewModel(IGametaRichWikiService wikiService, FlowerHybridizationCalculator calculator, UILocalization text)
    {
        _text = text;
        _recommendedParentsHint = text.Get("UI.Flower.Planner.SelectTarget");
        _wikiService = wikiService;
        _calculator = calculator;
        PlannerSpecies = calculator.Species
            .Select(species => text.Choice(species, $"UI.Flower.Species.{species.Id}", species.Name))
            .ToArray();
        InitializePlannerDefaults();
        WeakEventManager<UILocalization, EventArgs>.AddHandler(text, nameof(UILocalization.Changed), OnLocaleChanged);
    }

    private void OnLocaleChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(SyncSummary));
        OnPropertyChanged(nameof(Subtitle));
        if (FilterTabs.FirstOrDefault() is { } allFlowers)
            allFlowers.Label = _text.Get("UI.Flower.AllFlowers", ("count", _allGroups.Count));
        foreach (var brush in BrushOptions)
        {
            if (brush.Kind == GardenCellKind.Empty)
                brush.Label = _text.Get("UI.Flower.Planner.Empty");
            else if (brush.Kind == GardenCellKind.Obstacle)
                brush.Label = _text.Get("UI.Flower.Planner.Obstacle");
            else if (SelectedPlannerSpecies?.Colors.FirstOrDefault(color => color.Id == brush.ColorId) is { } color)
                brush.Label = GetColorName(color);
        }
        UpdateRecommendedParentsHint();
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
            availableWidth, CardMinWidth, CardHorizontalGap, maxColumns: CardMaxColumns);
        if (nextCols == _columnCount)
        {
            return;
        }

        _columnCount = nextCols;
        RebuildGuideRows();
    }

    private async Task LoadCatalogAsync(bool forceRefresh)
    {
        IsLoading = true;
        try
        {
            var catalog = await _wikiService.GetFlowerBreedingAsync(forceRefresh);
            // 按花名字数升序排列（先 2 字、再 3 字、再多字），避免长短交错
            _allGroups = catalog.Groups
                .OrderBy(g => g.ShortName.Length)
                .ThenBy(g => g.ShortName, StringComparer.CurrentCulture)
                .ToList();
            if (!string.IsNullOrWhiteSpace(catalog.Subtitle))
            {
                SourceSubtitle = catalog.Subtitle;
            }

            FilterTabs.Clear();
            FilterTabs.Add(new FlowerFilterTabViewModel
            {
                Slug = string.Empty,
                Label = _text.Get("UI.Flower.AllFlowers", ("count", _allGroups.Count)),
                IsSelected = string.IsNullOrEmpty(SelectedSlug)
            });

            foreach (var g in _allGroups)
            {
                FilterTabs.Add(new FlowerFilterTabViewModel
                {
                    Slug = g.Slug,
                    Label = g.ShortName,
                    IconURL = g.IconURL,
                    IsSelected = string.Equals(SelectedSlug, g.Slug, StringComparison.OrdinalIgnoreCase)
                });
            }

            SetSyncSummary(catalog.FromCache ? "UI.Flower.SyncSummary.Cached" : "UI.Flower.SyncSummary.Synced",
                ("count", catalog.Groups.Count), ("time", catalog.UpdatedAt.ToLocalTime().ToString("HH:mm", _text.Culture)));
            ApplyFilter();
        }
        catch (Exception ex)
        {
            SetSyncSummary("UI.Wiki.LoadError", ("message", ex.Message));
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

    [RelayCommand]
    private async Task SyncAsync()
    {
        if (IsSyncing) return;
        IsSyncing = true;
        SetSyncSummary("UI.Flower.Syncing");
        try
        {
            await LoadCatalogAsync(forceRefresh: true);
        }
        finally
        {
            IsSyncing = false;
        }
    }

    private void ApplyFilter()
    {
        IEnumerable<GametaFlowerBreedingGroup> query = string.IsNullOrWhiteSpace(SelectedSlug)
            ? _allGroups
            : _allGroups.Where(g => string.Equals(g.Slug, SelectedSlug, StringComparison.OrdinalIgnoreCase));

        VisibleGroups.ReplaceRange(query.ToList());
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
