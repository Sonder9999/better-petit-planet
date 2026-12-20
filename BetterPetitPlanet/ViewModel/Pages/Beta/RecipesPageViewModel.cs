using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.DataSources.Contracts;
using BetterPetitPlanet.Core.DataSources.Gameta;
using BetterPetitPlanet.Core.Helper;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public partial class RecipeGroupTabViewModel : ObservableObject
{
    public string Slug { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public int Count { get; init; }
    public string IconUrl { get; init; } = string.Empty;
    public bool HasIcon => !string.IsNullOrWhiteSpace(IconUrl);

    [ObservableProperty]
    private bool _isSelected;
}

public partial class PantryIngredientOptionViewModel : ObservableObject
{
    public string Name { get; init; } = string.Empty;
    public string IconUrl { get; init; } = string.Empty;
    public int UsageCount { get; init; }
    public bool HasIcon => !string.IsNullOrWhiteSpace(IconUrl);

    [ObservableProperty]
    private bool _isSelected;
}

public partial class RecipeCardViewModel : ObservableObject
{
    private readonly Action<string, bool>? _onUnlockToggled;
    private bool _suppressCallback;

    public bool IsSettingsCard { get; }
    public bool IsRecipeCard => !IsSettingsCard;

    public GametaRecipeSummary? Summary { get; }
    public string Slug => Summary?.Slug ?? string.Empty;
    public string Name => Summary?.Name ?? "菜谱展示设置";
    public string GroupSlug => Summary?.GroupSlug ?? string.Empty;
    public string GroupName => Summary?.GroupName ?? string.Empty;
    public string TypeName => Summary?.TypeName ?? string.Empty;
    public string CardBgUrl => Summary?.CardBgUrl ?? string.Empty;
    public string DishImageUrl => Summary?.DishImageUrl ?? string.Empty;
    public IReadOnlyList<GametaRecipeIngredient> Ingredients => Summary?.Ingredients ?? [];
    public string EffectName => Summary?.EffectName ?? string.Empty;
    public string EffectIconUrl => Summary?.EffectIconUrl ?? string.Empty;
    public bool HasEffect => Summary?.HasEffect ?? false;
    public int QualityRank => Summary?.QualityRank ?? 0;

    /// <summary>
    /// 标准化去重后的所需食材名集合（用于手头食材反查）。
    /// </summary>
    public IReadOnlyList<string> NormalizedIngredientNames { get; }

    [ObservableProperty]
    private bool _isUnlocked;

    /// <summary>
    /// 手头食材反查匹配等级：-1=未启用，0=可立即制作，1=缺 1 种食材。
    /// </summary>
    [ObservableProperty]
    private int _pantryMatchTier = -1;

    [ObservableProperty]
    private string _missingIngredientName = string.Empty;

    public bool HasPantryStatus => PantryMatchTier >= 0;
    public bool IsPantryReady => PantryMatchTier == 0;
    public bool IsPantryMissingOne => PantryMatchTier == 1;
    public string PantryStatusLabel => PantryMatchTier switch
    {
        0 => "可立即制作",
        1 => $"缺: {MissingIngredientName}",
        _ => string.Empty
    };

    public RecipeCardViewModel(GametaRecipeSummary summary, bool isUnlocked, Action<string, bool> onUnlockToggled)
    {
        IsSettingsCard = false;
        Summary = summary;
        _isUnlocked = isUnlocked;
        _onUnlockToggled = onUnlockToggled;
        NormalizedIngredientNames = summary.Ingredients
            .Select(i => i.DisplayName)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private RecipeCardViewModel()
    {
        IsSettingsCard = true;
        NormalizedIngredientNames = [];
    }

    public static RecipeCardViewModel CreateSettingsCard() => new();

    public void SyncUnlockedSilent(bool value)
    {
        if (IsUnlocked == value) return;
        _suppressCallback = true;
        IsUnlocked = value;
        _suppressCallback = false;
    }

    public void SetPantryMatch(int matchTier, string? missingName)
    {
        string normalizedMissing = missingName ?? string.Empty;
        if (PantryMatchTier == matchTier && MissingIngredientName == normalizedMissing)
        {
            return;
        }

        PantryMatchTier = matchTier;
        MissingIngredientName = normalizedMissing;
        OnPropertyChanged(nameof(HasPantryStatus));
        OnPropertyChanged(nameof(IsPantryReady));
        OnPropertyChanged(nameof(IsPantryMissingOne));
        OnPropertyChanged(nameof(PantryStatusLabel));
    }

    partial void OnIsUnlockedChanged(bool value)
    {
        if (!_suppressCallback && !IsSettingsCard)
        {
            _onUnlockToggled?.Invoke(Slug, value);
        }
    }
}

public partial class RecipesPageViewModel : ObservableObject
{
    private const double CardMinWidth = 276.0;
    private const double CardHorizontalGap = 10.0;
    private const int CardMaxColumns = 5;
    private const int CollapsedPantryLimit = 24;
    private const int ExpandedPantryLimit = 64;

    private readonly IGametaRichWikiService _wikiService;
    private readonly WikiUnlockStore _unlockStore;
    private GametaRecipesCatalog? _catalog;
    private List<RecipeCardViewModel> _allCards = [];
    private List<PantryIngredientOptionViewModel> _allPantryIngredients = [];
    private readonly HashSet<string> _selectedPantryIngredients = new(StringComparer.OrdinalIgnoreCase);
    private readonly RecipeCardViewModel _settingsCard = RecipeCardViewModel.CreateSettingsCard();
    private CancellationTokenSource? _searchDebounceCts;
    private bool _initialized;
    private bool _suppressDetailUnlock;
    private int _columnCount = 3;

    public int SearchDebounceMs { get; set; } = 180;
    public int ClearDebounceMs { get; set; } = 50;
    public int FilterExecutionCount { get; private set; }

    public WikiDisplaySettingsStore DisplaySettings { get; }
    public RangeObservableCollection<RecipeGroupTabViewModel> GroupTabs { get; } = [];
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
    [NotifyCanExecuteChangedFor(nameof(SyncCommand))]
    private bool _isLoading;

    [ObservableProperty]
    private bool _isSyncing;

    [ObservableProperty]
    private string _syncSummary = "等待加载...";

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
    public string CountLabel => $"共 {ActualRecipeCount} 道菜谱";
    public string UnlockedSummaryLabel => $"已解锁 {_allCards.Count(c => c.IsUnlocked)}/{_allCards.Count}";
    public int SelectedPantryCount => _selectedPantryIngredients.Count;
    public bool HasSelectedPantryIngredients => _selectedPantryIngredients.Count > 0;
    public bool CanExpandPantry => _allPantryIngredients.Count > CollapsedPantryLimit;
    public string PantryExpandLabel => IsPantryExpanded ? "收起" : "更多食材";
    public string PantryStatusSummary => SelectedPantryCount == 0
        ? "勾选手头食材反查"
        : $"已选{SelectedPantryCount}种 · 可做{PantryReadyCount} / 缺一{PantryMissingOneCount}";

    public bool IsFilterAll => UnlockFilter == "All";
    public bool IsFilterUnlocked => UnlockFilter == "Unlocked";
    public bool IsFilterLocked => UnlockFilter == "Locked";
    public bool IsQualitySorted => SortMode != "Default";
    public string SortModeLabel => SortMode switch
    {
        "QualityAsc" => "品质: 蓝→紫→金",
        "QualityDesc" => "品质: 金→紫→蓝",
        _ => "排序: 默认"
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
        WikiDisplaySettingsStore displaySettings)
    {
        _wikiService = wikiService;
        _unlockStore = unlockStore;
        DisplaySettings = displaySettings;
        DisplaySettings.PropertyChanged += (_, _) => NotifySectionVisibilityChanged();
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
            availableWidth, CardMinWidth, CardHorizontalGap, CardMaxColumns);
        if (nextCols == _columnCount)
        {
            return;
        }

        _columnCount = nextCols;
        RebuildRows();
    }

    // Record equality alone compares the ingredient arrays by reference. Avoid rebuilding
    // the WPF templates when a refresh only changed the timestamp.
    private static bool SameContent(GametaRecipesCatalog? previous, GametaRecipesCatalog current) =>
        previous is not null && previous.Groups.SequenceEqual(current.Groups) &&
        previous.Recipes.Count == current.Recipes.Count && previous.Recipes.Zip(current.Recipes).All(pair =>
            pair.First with { Ingredients = pair.Second.Ingredients } == pair.Second &&
            pair.First.Ingredients.SequenceEqual(pair.Second.Ingredients));

    private async Task LoadCatalogAsync(bool forceRefresh, CancellationToken ct = default)
    {
        if (IsLoading) return;
        IsLoading = true;
        SyncSummary = forceRefresh ? "正在同步数据…" : "正在读取数据…";
        OnPropertyChanged(nameof(IsEmpty));
        try
        {
            var previous = _catalog;
            var (catalog, unchanged, incomplete) = await Task.Run(async () =>
            {
                var data = await _wikiService.GetRecipesAsync(forceRefresh, ct).ConfigureAwait(false);
                return (data, SameContent(previous, data), data.FromCache && !GametaRichWikiService.HasRecipeGroups(data));
            }, ct);
            ct.ThrowIfCancellationRequested();
            string summary = $"{(catalog.FromCache ? "本地缓存" : "已同步")} · {catalog.UpdatedAt.ToLocalTime():HH:mm}";
            if (incomplete)
                summary = "分类数据不完整，请联网重新同步";
            if (unchanged)
            {
                SyncSummary = summary;
                return;
            }
            SyncSummary = "正在整理菜谱…";
            var groups = catalog.Groups;
            var cards = await Task.Run(() =>
            {
                var byName = groups.ToDictionary(g => g.Name, StringComparer.OrdinalIgnoreCase);
                return catalog.Recipes.Select(recipe =>
                {
                    ct.ThrowIfCancellationRequested();
                    var r = string.IsNullOrWhiteSpace(recipe.GroupSlug) && byName.TryGetValue(recipe.GroupName, out var group)
                        ? recipe with { GroupSlug = group.Slug } : recipe;
                    return new RecipeCardViewModel(r, _unlockStore.IsRecipeUnlocked(r.Slug), OnCardUnlockToggled);
                }).ToList();
            }, ct);

            // Only detached cards are mutated on the worker. Retry if controls changed while preparing.
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var filter = CaptureFilter();
                var selected = _selectedPantryIngredients.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var pantryFilter = (PantryIngredientFilter, IsPantryExpanded);
                var result = await Task.Run(() =>
                {
                    var counts = cards.ToLookup(c => c.GroupSlug, StringComparer.OrdinalIgnoreCase);
                    var tabs = groups.Where(g => counts.Contains(g.Slug)).Select(g => new RecipeGroupTabViewModel
                    {
                        Slug = g.Slug, Name = g.Name, IconUrl = g.IconUrl, Count = counts[g.Slug].Count()
                    }).Prepend(new() { Name = "全部菜谱", Count = cards.Count }).ToArray();
                    var active = tabs.FirstOrDefault(t => string.Equals(t.Slug, filter.Group, StringComparison.OrdinalIgnoreCase)) ?? tabs[0];
                    active.IsSelected = true;
                    var pantry = BuildPantry(cards, selected);
                    var visible = VisiblePantry(pantry, pantryFilter.PantryIngredientFilter, pantryFilter.IsPantryExpanded);
                    var matches = Match(cards, filter with { Group = active.Slug }, selected);
                    return (tabs, active, pantry, visible, matches);
                }, ct);
                ct.ThrowIfCancellationRequested();
                if (filter != CaptureFilter() || !selected.SetEquals(_selectedPantryIngredients)
                    || pantryFilter != (PantryIngredientFilter, IsPantryExpanded)) continue;

                _allCards = cards;
                _allPantryIngredients = result.pantry;
                SelectedGroupSlug = result.active.Slug;
                GroupTabs.ReplaceRange(result.tabs);
                VisiblePantryIngredients.ReplaceRange(result.visible);
                OnPropertyChanged(nameof(CanExpandPantry));
                Publish(result.matches);
                break;
            }

            _catalog = catalog;
            SyncSummary = summary;
            OnPropertyChanged(nameof(UnlockedSummaryLabel));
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
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    private static List<PantryIngredientOptionViewModel> BuildPantry(
        List<RecipeCardViewModel> cards, HashSet<string> selected)
    {
        var freq = new Dictionary<string, (int Count, string IconUrl)>(StringComparer.OrdinalIgnoreCase);
        foreach (var card in cards)
        {
            var seenInRecipe = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var ing in card.Ingredients)
            {
                string displayName = ing.DisplayName;
                if (string.IsNullOrWhiteSpace(displayName) || !seenInRecipe.Add(displayName))
                {
                    continue;
                }

                if (freq.TryGetValue(displayName, out var existing))
                {
                    string icon = string.IsNullOrWhiteSpace(existing.IconUrl) ? ing.IconUrl : existing.IconUrl;
                    freq[displayName] = (existing.Count + 1, icon);
                }
                else
                {
                    freq[displayName] = (1, ing.IconUrl);
                }
            }
        }

        var pantry = new List<PantryIngredientOptionViewModel>();
        foreach (var kv in freq.OrderByDescending(x => x.Value.Count).ThenBy(x => x.Key, StringComparer.CurrentCulture))
        {
            pantry.Add(new PantryIngredientOptionViewModel
            {
                Name = kv.Key,
                IconUrl = kv.Value.IconUrl,
                UsageCount = kv.Value.Count,
                IsSelected = selected.Contains(kv.Key)
            });
        }

        return pantry;
    }

    private void RefreshVisiblePantryIngredients() =>
        VisiblePantryIngredients.ReplaceRange(VisiblePantry(_allPantryIngredients, PantryIngredientFilter, IsPantryExpanded));

    private static List<PantryIngredientOptionViewModel> VisiblePantry(
        IEnumerable<PantryIngredientOptionViewModel> source, string keyword, bool expanded)
    {
        if (!string.IsNullOrWhiteSpace(keyword))
            source = source.Where(i => i.Name.Contains(keyword.Trim(), StringComparison.OrdinalIgnoreCase));

        int limit = expanded ? ExpandedPantryLimit : CollapsedPantryLimit;
        var ordered = source
            .OrderByDescending(i => i.IsSelected)
            .ThenByDescending(i => i.UsageCount)
            .ThenBy(i => i.Name, StringComparer.CurrentCulture)
            .Take(limit)
            .ToList();

        return ordered;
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

    [RelayCommand]
    private void TogglePantryMode()
    {
        IsPantryMode = !IsPantryMode;
    }

    [RelayCommand]
    private void TogglePantryIngredient(PantryIngredientOptionViewModel? option)
    {
        if (option is null || string.IsNullOrWhiteSpace(option.Name)) return;
        SetPantryIngredientSelected(option.Name, !option.IsSelected);
    }

    public void SetPantryIngredientSelected(string ingredientName, bool selected)
    {
        if (string.IsNullOrWhiteSpace(ingredientName)) return;
        string key = ingredientName.Trim();
        bool changed = selected
            ? _selectedPantryIngredients.Add(key)
            : _selectedPantryIngredients.Remove(key);

        var opt = _allPantryIngredients.FirstOrDefault(i => string.Equals(i.Name, key, StringComparison.OrdinalIgnoreCase));
        if (opt is not null)
        {
            opt.IsSelected = selected;
        }

        if (!changed) return;
        OnPropertyChanged(nameof(SelectedPantryCount));
        OnPropertyChanged(nameof(HasSelectedPantryIngredients));
        RefreshVisiblePantryIngredients();
        if (IsPantryMode)
        {
            ApplyFilter();
        }
    }

    [RelayCommand]
    private void ClearPantrySelection()
    {
        if (_selectedPantryIngredients.Count == 0) return;
        _selectedPantryIngredients.Clear();
        foreach (var opt in _allPantryIngredients)
        {
            opt.IsSelected = false;
        }

        OnPropertyChanged(nameof(SelectedPantryCount));
        OnPropertyChanged(nameof(HasSelectedPantryIngredients));
        RefreshVisiblePantryIngredients();
        ApplyFilter();
    }

    [RelayCommand]
    private void TogglePantryExpand()
    {
        IsPantryExpanded = !IsPantryExpanded;
        OnPropertyChanged(nameof(PantryExpandLabel));
        RefreshVisiblePantryIngredients();
    }

    [RelayCommand]
    private void SelectGroup(RecipeGroupTabViewModel? tab)
    {
        if (tab is null) return;
        SelectedGroupSlug = tab.Slug;
        foreach (var t in GroupTabs)
        {
            t.IsSelected = string.Equals(t.Slug, tab.Slug, StringComparison.OrdinalIgnoreCase);
        }
        IsConfigPreviewMode = false;
        SelectedDetail = null;
        ApplyFilter();
    }

    [RelayCommand]
    private void SetUnlockFilter(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode)) return;
        UnlockFilter = mode;
        OnPropertyChanged(nameof(IsFilterAll));
        OnPropertyChanged(nameof(IsFilterUnlocked));
        OnPropertyChanged(nameof(IsFilterLocked));
        ApplyFilter();
    }

    [RelayCommand]
    private void CycleSortMode()
    {
        SortMode = SortMode switch
        {
            "Default" => "QualityAsc",
            "QualityAsc" => "QualityDesc",
            _ => "Default"
        };
        OnPropertyChanged(nameof(IsQualitySorted));
        OnPropertyChanged(nameof(SortModeLabel));
        ApplyFilter();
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
            var detail = await Task.Run(() => _wikiService.GetRecipeDetailAsync(summary.Slug));
            SelectedDetail = detail ?? new GametaRecipeDetail(
                Slug: summary.Slug,
                Name: summary.Name,
                GroupName: summary.GroupName,
                TypeName: summary.TypeName,
                DishImageUrl: summary.DishImageUrl,
                CardBgUrl: summary.CardBgUrl,
                Lead: string.Empty,
                QuoteLine: string.Empty,
                CookwareName: string.Empty,
                CookwareIconUrl: string.Empty,
                Facts: [new("种类", summary.GroupName), new("类型", summary.TypeName)],
                Ingredients: summary.Ingredients,
                Effects: summary.HasEffect ? [new(summary.EffectName, string.Empty, null, summary.EffectIconUrl)] : [],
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

    private void ScheduleSearchFilter(string keyword)
    {
        _searchDebounceCts?.Cancel();
        _searchDebounceCts?.Dispose();
        var cts = new CancellationTokenSource();
        _searchDebounceCts = cts;
        int delayMs = string.IsNullOrWhiteSpace(keyword) ? ClearDebounceMs : SearchDebounceMs;
        _ = RunDebouncedFilterAsync(delayMs, cts);
    }

    private async Task RunDebouncedFilterAsync(int delayMs, CancellationTokenSource cts)
    {
        try
        {
            if (delayMs > 0)
            {
                await Task.Delay(delayMs, cts.Token);
            }

            if (cts.IsCancellationRequested || !ReferenceEquals(_searchDebounceCts, cts))
            {
                return;
            }

            ApplyFilter();
        }
        catch (OperationCanceledException)
        {
            // 防抖取消，忽略过期输入
        }
    }

    private readonly record struct RecipeFilter(string Group, string Unlock, string Keyword, string Sort, bool Pantry, bool Effects);
    private RecipeFilter CaptureFilter() => new(SelectedGroupSlug, UnlockFilter, SearchKeyword, SortMode, IsPantryMode, OnlyWithEffect);

    public void ApplyFilter() => Publish(Match(_allCards, CaptureFilter(), _selectedPantryIngredients));

    private static (List<RecipeCardViewModel>, int, int) Match(
        List<RecipeCardViewModel> cards, RecipeFilter filter, HashSet<string> selected)
    {
        IEnumerable<RecipeCardViewModel> query = cards;

        if (!string.IsNullOrWhiteSpace(filter.Group))
        {
            query = query.Where(r => string.Equals(r.GroupSlug, filter.Group, StringComparison.OrdinalIgnoreCase));
        }

        if (filter.Unlock == "Unlocked")
        {
            query = query.Where(r => r.IsUnlocked);
        }
        else if (filter.Unlock == "Locked")
        {
            query = query.Where(r => !r.IsUnlocked);
        }

        if (filter.Effects)
        {
            query = query.Where(r => r.HasEffect);
        }

        if (!string.IsNullOrWhiteSpace(filter.Keyword))
        {
            string kw = filter.Keyword.Trim();
            query = query.Where(r =>
                r.Name.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || r.TypeName.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || r.GroupName.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || r.EffectName.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || r.Ingredients.Any(i => i.Name.Contains(kw, StringComparison.OrdinalIgnoreCase)));
        }

        bool pantryActive = filter.Pantry && selected.Count > 0;
        int readyCount = 0;
        int missingOneCount = 0;

        List<RecipeCardViewModel> matched;
        if (pantryActive)
        {
            var candidates = new List<(RecipeCardViewModel Card, int Tier)>();
            foreach (var card in query)
            {
                if (card.NormalizedIngredientNames.Count == 0)
                {
                    card.SetPantryMatch(-1, null);
                    continue;
                }

                string? missingName = null;
                int missingCount = 0;
                foreach (var req in card.NormalizedIngredientNames)
                {
                    if (!selected.Contains(req))
                    {
                        missingCount++;
                        missingName ??= req;
                        if (missingCount > 1) break;
                    }
                }

                if (missingCount == 0)
                {
                    card.SetPantryMatch(0, null);
                    candidates.Add((card, 0));
                    readyCount++;
                }
                else if (missingCount == 1)
                {
                    card.SetPantryMatch(1, missingName);
                    candidates.Add((card, 1));
                    missingOneCount++;
                }
                else
                {
                    card.SetPantryMatch(-1, null);
                }
            }

            IOrderedEnumerable<(RecipeCardViewModel Card, int Tier)> ordered = candidates.OrderBy(x => x.Tier);
            ordered = filter.Sort switch
            {
                "QualityAsc" => ordered.ThenBy(x => x.Card.QualityRank),
                "QualityDesc" => ordered.ThenByDescending(x => x.Card.QualityRank),
                _ => ordered.ThenByDescending(x => x.Card.NormalizedIngredientNames.Count)
            };
            matched = ordered.Select(x => x.Card).ToList();
        }
        else
        {
            foreach (var card in cards)
            {
                card.SetPantryMatch(-1, null);
            }

            if (filter.Sort == "QualityAsc")
            {
                query = query.OrderBy(r => r.QualityRank);
            }
            else if (filter.Sort == "QualityDesc")
            {
                query = query.OrderByDescending(r => r.QualityRank);
            }

            matched = query.ToList();
        }

        return (matched, readyCount, missingOneCount);
    }

    private void Publish((List<RecipeCardViewModel>, int, int) result)
    {
        FilterExecutionCount++;
        var (matched, readyCount, missingOneCount) = result;
        PantryReadyCount = readyCount;
        PantryMissingOneCount = missingOneCount;
        OnPropertyChanged(nameof(PantryStatusSummary));

        var finalItems = new List<RecipeCardViewModel>(matched.Count + 1)
        {
            _settingsCard
        };
        finalItems.AddRange(matched);

        FilteredRecipes.ReplaceRange(finalItems);
        RebuildRows();

        OnPropertyChanged(nameof(ActualRecipeCount));
        OnPropertyChanged(nameof(CountLabel));
        OnPropertyChanged(nameof(IsEmpty));
    }

    private void RebuildRows()
    {
        var rows = CardRow<RecipeCardViewModel>.BuildRows(FilteredRecipes, _columnCount);
        RecipeRows.ReplaceRange(rows);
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

    partial void OnSearchKeywordChanged(string value)
    {
        if (_initialized)
        {
            ScheduleSearchFilter(value);
        }
    }

    partial void OnOnlyWithEffectChanged(bool value)
    {
        if (_initialized) ApplyFilter();
    }

    partial void OnIsPantryModeChanged(bool value)
    {
        if (_initialized) ApplyFilter();
    }

    partial void OnPantryIngredientFilterChanged(string value)
    {
        RefreshVisiblePantryIngredients();
    }

    partial void OnIsConfigPreviewModeChanged(bool value)
    {
        NotifySectionVisibilityChanged();
    }

    partial void OnSelectedDetailChanged(GametaRecipeDetail? value)
    {
        OnPropertyChanged(nameof(HasDetail));
        OnPropertyChanged(nameof(IsListVisible));
        NotifySectionVisibilityChanged();
    }
}
