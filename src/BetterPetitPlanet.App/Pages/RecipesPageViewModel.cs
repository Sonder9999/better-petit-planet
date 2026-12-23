using System.Collections.ObjectModel;
using System.Windows;
using BetterPetitPlanet.App.Infrastructure;
using BetterPetitPlanet.Integrations.Contracts;
using BetterPetitPlanet.Integrations.Gameta;

namespace BetterPetitPlanet.App.Pages;

public partial class RecipesPageViewModel : ObservableObject
{
    private const double CardMinWidth = 316.0;
    private const double CardHorizontalGap = 10.0;
    private const int CardMaxColumns = 5;
    private const int CollapsedPantryLimit = 24;
    private const int ExpandedPantryLimit = 64;

    private readonly IGametaRichWikiService _wikiService;
    private readonly WikiUnlockStore _unlockStore;
    private readonly List<RecipeCardViewModel> _allCards = [];
    private readonly List<PantryIngredientOptionViewModel> _allPantryIngredients = [];
    private readonly HashSet<string> _selectedPantryIngredients = new(StringComparer.OrdinalIgnoreCase);
    private readonly UILocalization _text;
    private readonly RecipeCardViewModel _settingsCard;
    private CancellationTokenSource? _searchDebounceCts;
    private bool _initialized;
    private bool _suppressDetailUnlock;
    private int _columnCount = 3;

    public int SearchDebounceMs { get; set; } = 180;
    public int ClearDebounceMs { get; set; } = 50;
    public int FilterExecutionCount { get; private set; }

    public WikiDisplaySettingsStore DisplaySettings { get; }
    public ObservableCollection<RecipeGroupTabViewModel> GroupTabs { get; } = [];
    public RangeObservableCollection<RecipeCardViewModel> FilteredRecipes { get; } = [];
    public RangeObservableCollection<CardRow<RecipeCardViewModel>> RecipeRows { get; } = [];
    public RangeObservableCollection<PantryIngredientOptionViewModel> VisiblePantryIngredients { get; } = [];

    [ObservableProperty]
    private string _selectedGroupSlug = string.Empty;

    [ObservableProperty]
    private string _unlockFilter = "All";

    [ObservableProperty]
    private string _sortMode = "Default";

    [ObservableProperty]
    private string _searchKeyword = string.Empty;

    [ObservableProperty]
    private bool _onlyWithEffect;

    [ObservableProperty]
    private bool _isPantryMode;

    [ObservableProperty]
    private bool _isPantryExpanded;

    [ObservableProperty]
    private string _pantryIngredientFilter = string.Empty;

    [ObservableProperty]
    private int _pantryReadyCount;

    [ObservableProperty]
    private int _pantryMissingOneCount;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _isSyncing;

    private LocalizedMessage _syncSummary = new("UI.Wiki.Waiting");

    public string SyncSummary => _text.Get(_syncSummary);

    private void SetSyncSummary(string key, params (string Name, object? Value)[] values) =>
        SetProperty(ref _syncSummary, new LocalizedMessage(key, values), nameof(SyncSummary));

    [ObservableProperty]
    private bool _isDetailLoading;

    [ObservableProperty]
    private GametaRecipeDetail? _selectedDetail;

    [ObservableProperty]
    private bool _isSelectedRecipeUnlocked;

    /// <summary>
    /// 是否处于“卡片展示设置与实时预览”模式（从列表第 1 张设置卡进入）。
    /// </summary>
    [ObservableProperty]
    private bool _isConfigPreviewMode;

    public bool HasDetail => SelectedDetail is not null;
    public bool IsListVisible => SelectedDetail is null;
    public bool IsEmpty => !IsLoading && ActualRecipeCount == 0;
    public int ActualRecipeCount => FilteredRecipes.Count(c => !c.IsSettingsCard);
    public string CountLabel => _text.Get("UI.Recipes.Count", ("count", ActualRecipeCount));
    public string UnlockedSummaryLabel => _text.Get("UI.Wiki.UnlockedCount", ("unlocked", _allCards.Count(c => c.IsUnlocked)), ("total", _allCards.Count));
    public int SelectedPantryCount => _selectedPantryIngredients.Count;
    public bool HasSelectedPantryIngredients => _selectedPantryIngredients.Count > 0;
    public bool CanExpandPantry => _allPantryIngredients.Count > CollapsedPantryLimit;
    public string PantryExpandLabel => IsPantryExpanded ? _text.Get("UI.Recipes.PantryCollapse") : _text.Get("UI.Recipes.PantryExpand");
    public string PantryStatusSummary => SelectedPantryCount == 0
        ? _text.Get("UI.Recipes.SelectPantry")
        : _text.Get("UI.Recipes.PantrySummary", ("selected", SelectedPantryCount), ("ready", PantryReadyCount), ("missing", PantryMissingOneCount));

    public bool IsFilterAll => UnlockFilter == "All";
    public bool IsFilterUnlocked => UnlockFilter == "Unlocked";
    public bool IsFilterLocked => UnlockFilter == "Locked";
    public bool IsQualitySorted => SortMode != "Default";
    public string SortModeLabel => SortMode switch
    {
        "QualityAsc" => _text.Get("UI.Recipes.Sort.QualityAsc"),
        "QualityDesc" => _text.Get("UI.Recipes.Sort.QualityDesc"),
        _ => _text.Get("UI.Recipes.Sort.Default")
    };

    // 各栏目最终可见性：设置预览模式下全部显示（配合勾选框实时预览），正常模式下按设置开关控制
    public bool IsIngredientsSectionVisible => IsConfigPreviewMode || DisplaySettings.ShowRecipeIngredients;
    public bool IsEffectsSectionVisible => (IsConfigPreviewMode || DisplaySettings.ShowRecipeEffects)
                                           && SelectedDetail?.Effects is { Count: > 0 };
    public bool IsMasterySectionVisible => (IsConfigPreviewMode || DisplaySettings.ShowRecipeMasteryLevels)
                                           && SelectedDetail?.MasteryLevels is { Count: > 0 };
    public bool IsObtainWaysSectionVisible => (IsConfigPreviewMode || DisplaySettings.ShowRecipeObtainWays)
                                              && SelectedDetail?.ObtainWays is { Count: > 0 };

    public RecipesPageViewModel(
        IGametaRichWikiService wikiService,
        WikiUnlockStore unlockStore,
        WikiDisplaySettingsStore displaySettings, UILocalization text)
    {
        _text = text;
        _settingsCard = RecipeCardViewModel.CreateSettingsCard(text);
        _wikiService = wikiService;
        _unlockStore = unlockStore;
        DisplaySettings = displaySettings;
        DisplaySettings.PropertyChanged += (_, _) => NotifySectionVisibilityChanged();
        WeakEventManager<UILocalization, EventArgs>.AddHandler(text, nameof(UILocalization.Changed), OnLocaleChanged);
    }

    private void OnLocaleChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(SyncSummary));
        OnPropertyChanged(nameof(CountLabel));
        OnPropertyChanged(nameof(UnlockedSummaryLabel));
        OnPropertyChanged(nameof(PantryExpandLabel));
        OnPropertyChanged(nameof(PantryStatusSummary));
        OnPropertyChanged(nameof(SortModeLabel));
        NotifyDetailTextChanged();
        if (GroupTabs.FirstOrDefault() is { } allRecipes)
            allRecipes.Name = _text.Get("UI.Recipes.AllRecipes");
        foreach (var card in _allCards)
            card.RefreshText();
    }

    private void NotifySectionVisibilityChanged()
    {
        OnPropertyChanged(nameof(IsIngredientsSectionVisible));
        OnPropertyChanged(nameof(IsEffectsSectionVisible));
        OnPropertyChanged(nameof(IsMasterySectionVisible));
        OnPropertyChanged(nameof(IsObtainWaysSectionVisible));
    }

    public async Task EnsureInitializedAsync()
    {
        if (_initialized) return;
        _initialized = true;
        await LoadCatalogAsync(forceRefresh: false);
    }

    public void UpdateColumnsForWidth(double availableWidth)
    {
        int nextCols = CardRow<RecipeCardViewModel>.ComputeColumns(
            availableWidth, CardMinWidth, CardHorizontalGap, maxColumns: CardMaxColumns);
        if (nextCols == _columnCount)
        {
            return;
        }

        _columnCount = nextCols;
        RebuildRows();
    }

    private async Task LoadCatalogAsync(bool forceRefresh, CancellationToken ct = default)
    {
        IsLoading = true;
        OnPropertyChanged(nameof(IsEmpty));
        try
        {
            var filter = CaptureFilter();
            var selectedPantry = new HashSet<string>(_selectedPantryIngredients, StringComparer.OrdinalIgnoreCase);
            var (catalog, cards, pantryCatalog, tabs, filtered) = await Task.Run(async () =>
            {
                var cat = await _wikiService.GetRecipesAsync(forceRefresh, ct).ConfigureAwait(false);
                var builtCards = new List<RecipeCardViewModel>(cat.Recipes.Count);
                foreach (var r in cat.Recipes)
                    builtCards.Add(new RecipeCardViewModel(r, _unlockStore.IsRecipeUnlocked(r.Slug), OnCardUnlockToggled, _text));

                var builtPantry = BuildPantryIngredientCatalog(builtCards, selectedPantry);
                var builtTabs = new List<RecipeGroupTabViewModel>(cat.Groups.Count + 1)
                {
                    new()
                    {
                        Slug = string.Empty,
                        Name = _text.Get("UI.Recipes.AllRecipes"),
                        Count = cat.Recipes.Count,
                        IsSelected = string.IsNullOrEmpty(filter.Group)
                    }
                };
                foreach (var g in cat.Groups)
                {
                    builtTabs.Add(new RecipeGroupTabViewModel
                    {
                        Slug = g.Slug,
                        Name = g.Name,
                        Count = g.Count > 0 ? g.Count : cat.Recipes.Count(r => string.Equals(r.GroupSlug, g.Slug, StringComparison.OrdinalIgnoreCase)),
                        IconURL = g.IconURL,
                        IsSelected = string.Equals(filter.Group, g.Slug, StringComparison.OrdinalIgnoreCase)
                    });
                }

                var matchResult = Match(builtCards, filter, selectedPantry);
                return (cat, builtCards, builtPantry, builtTabs, matchResult);
            }, ct);

            _allCards.Clear();
            _allCards.AddRange(cards);

            _allPantryIngredients.Clear();
            _allPantryIngredients.AddRange(pantryCatalog);
            RefreshVisiblePantryIngredients();
            OnPropertyChanged(nameof(CanExpandPantry));
            OnPropertyChanged(nameof(PantryStatusSummary));

            GroupTabs.Clear();
            foreach (var tab in tabs)
                GroupTabs.Add(tab);

            SetSyncSummary(catalog.FromCache ? "UI.Wiki.SyncSummary.Cached" : "UI.Wiki.SyncSummary.Synced",
                ("time", catalog.UpdatedAt.ToLocalTime().ToString("HH:mm", _text.Culture)));
            OnPropertyChanged(nameof(UnlockedSummaryLabel));
            PublishFilterResult(filtered);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Cancelled cleanly.
        }
        catch (Exception ex)
        {
            SetSyncSummary("UI.Wiki.LoadError", ("message", ex.Message));
        }
        finally
        {
            IsLoading = false;
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    private void OnCardUnlockToggled(string slug, bool unlocked)
    {
        _unlockStore.SetRecipeUnlocked(slug, unlocked);
        if (SelectedDetail is not null && string.Equals(SelectedDetail.Slug, slug, StringComparison.OrdinalIgnoreCase))
        {
            _suppressDetailUnlock = true;
            IsSelectedRecipeUnlocked = unlocked;
            _suppressDetailUnlock = false;
        }
        OnPropertyChanged(nameof(UnlockedSummaryLabel));
        if (UnlockFilter != "All")
        {
            ApplyFilter();
        }
    }

    partial void OnIsSelectedRecipeUnlockedChanged(bool value)
    {
        if (_suppressDetailUnlock || SelectedDetail is null) return;
        string slug = SelectedDetail.Slug;
        _unlockStore.SetRecipeUnlocked(slug, value);
        var card = _allCards.FirstOrDefault(c => string.Equals(c.Slug, slug, StringComparison.OrdinalIgnoreCase));
        card?.SyncUnlockedSilent(value);
        OnPropertyChanged(nameof(UnlockedSummaryLabel));
        if (UnlockFilter != "All")
        {
            ApplyFilter();
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task OpenDetailAsync(RecipeCardViewModel? card)
    {
        if (card is null || IsDetailLoading) return;
        if (card.IsSettingsCard)
        {
            await OpenDisplaySettingsAsync();
            return;
        }

        if (card.Summary is null) return;
        IsConfigPreviewMode = false;
        await OpenDetailBySummaryAsync(card.Summary);
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task OpenDisplaySettingsAsync()
    {
        if (IsDetailLoading) return;
        IsConfigPreviewMode = true;
        // 优先加载字段最全的“番茄龙虾汤”（同时含食材、食用效果、4 级烹饪品质、3 条获取途径）作为实时预览样本
        var sampleCard = _allCards.FirstOrDefault(c => string.Equals(c.Slug, "tomato-lobster-bisque", StringComparison.OrdinalIgnoreCase))
                         ?? _allCards.FirstOrDefault(c => c.HasEffect)
                         ?? _allCards.FirstOrDefault();
        if (sampleCard?.Summary is not null)
        {
            await OpenDetailBySummaryAsync(sampleCard.Summary);
        }
    }

    private async Task OpenDetailBySummaryAsync(GametaRecipeSummary summary)
    {
        IsDetailLoading = true;
        try
        {
            var detail = await _wikiService.GetRecipeDetailAsync(summary.Slug);
            SelectedDetail = detail ?? new GametaRecipeDetail(
                Slug: summary.Slug,
                Name: summary.Name,
                GroupName: summary.GroupName,
                TypeName: summary.TypeName,
                DishImageURL: summary.DishImageURL,
                CardBgURL: summary.CardBgURL,
                Lead: string.Empty,
                QuoteLine: string.Empty,
                CookwareName: string.Empty,
                CookwareIconURL: string.Empty,
                Facts: [new("UI.Recipes.FallbackGroup", summary.GroupName), new("UI.Wiki.Type", summary.TypeName)],
                Ingredients: summary.Ingredients,
                Effects: summary.HasEffect ? [new(summary.EffectName, string.Empty, null, summary.EffectIconURL)] : [],
                LovedByNeighbors: []);

            _suppressDetailUnlock = true;
            IsSelectedRecipeUnlocked = _unlockStore.IsRecipeUnlocked(SelectedDetail.Slug);
            _suppressDetailUnlock = false;
        }
        finally
        {
            IsDetailLoading = false;
        }
    }

    [RelayCommand]
    private void CloseDetail()
    {
        IsConfigPreviewMode = false;
        SelectedDetail = null;
    }

    [RelayCommand]
    private async Task SyncAsync(CancellationToken ct)
    {
        if (IsSyncing || IsLoading) return;
        IsSyncing = true;
        SetSyncSummary("UI.Recipes.Syncing");
        try
        {
            await LoadCatalogAsync(forceRefresh: true, ct);
        }
        finally
        {
            IsSyncing = false;
        }
    }

    [RelayCommand]
    private void OpenGametaWeb()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "https://gameta.gg/petit-planet/zh-hans/recipes/",
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignored
        }
    }

    partial void OnIsConfigPreviewModeChanged(bool value)
    {
        NotifySectionVisibilityChanged();
    }

    partial void OnSelectedDetailChanged(GametaRecipeDetail? value)
    {
        OnPropertyChanged(nameof(HasDetail));
        OnPropertyChanged(nameof(IsListVisible));
        NotifyDetailTextChanged();
        NotifySectionVisibilityChanged();
    }
}
