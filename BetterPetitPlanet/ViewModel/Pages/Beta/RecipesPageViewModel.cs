using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.DataSources.Contracts;
using BetterPetitPlanet.Core.DataSources.Gameta;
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

    [ObservableProperty]
    private bool _isUnlocked;

    public RecipeCardViewModel(GametaRecipeSummary summary, bool isUnlocked, Action<string, bool> onUnlockToggled)
    {
        IsSettingsCard = false;
        Summary = summary;
        _isUnlocked = isUnlocked;
        _onUnlockToggled = onUnlockToggled;
    }

    private RecipeCardViewModel()
    {
        IsSettingsCard = true;
    }

    public static RecipeCardViewModel CreateSettingsCard() => new();

    public void SyncUnlockedSilent(bool value)
    {
        if (IsUnlocked == value) return;
        _suppressCallback = true;
        IsUnlocked = value;
        _suppressCallback = false;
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
    private readonly IGametaRichWikiService _wikiService;
    private readonly WikiUnlockStore _unlockStore;
    private readonly List<RecipeCardViewModel> _allCards = [];
    private readonly RecipeCardViewModel _settingsCard = RecipeCardViewModel.CreateSettingsCard();
    private bool _initialized;
    private bool _suppressDetailUnlock;

    public WikiDisplaySettingsStore DisplaySettings { get; }
    public ObservableCollection<RecipeGroupTabViewModel> GroupTabs { get; } = [];
    public ObservableCollection<RecipeCardViewModel> FilteredRecipes { get; } = [];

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

    private async Task LoadCatalogAsync(bool forceRefresh)
    {
        IsLoading = true;
        OnPropertyChanged(nameof(IsEmpty));
        try
        {
            var catalog = await _wikiService.GetRecipesAsync(forceRefresh);
            _allCards.Clear();
            foreach (var r in catalog.Recipes)
            {
                _allCards.Add(new RecipeCardViewModel(r, _unlockStore.IsRecipeUnlocked(r.Slug), OnCardUnlockToggled));
            }

            GroupTabs.Clear();
            GroupTabs.Add(new RecipeGroupTabViewModel
            {
                Slug = string.Empty,
                Name = "全部菜谱",
                Count = catalog.Recipes.Count,
                IsSelected = string.IsNullOrEmpty(SelectedGroupSlug)
            });

            foreach (var g in catalog.Groups)
            {
                GroupTabs.Add(new RecipeGroupTabViewModel
                {
                    Slug = g.Slug,
                    Name = g.Name,
                    Count = g.Count > 0 ? g.Count : catalog.Recipes.Count(r => string.Equals(r.GroupSlug, g.Slug, StringComparison.OrdinalIgnoreCase)),
                    IconUrl = g.IconUrl,
                    IsSelected = string.Equals(SelectedGroupSlug, g.Slug, StringComparison.OrdinalIgnoreCase)
                });
            }

            SyncSummary = $"{(catalog.FromCache ? "本地缓存" : "已同步")} · {catalog.UpdatedAt.ToLocalTime():HH:mm}";
            OnPropertyChanged(nameof(UnlockedSummaryLabel));
            ApplyFilter();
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
            var detail = await _wikiService.GetRecipeDetailAsync(summary.Slug);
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

    [RelayCommand]
    private async Task SyncAsync()
    {
        if (IsSyncing) return;
        IsSyncing = true;
        SyncSummary = "正在从 gameta.gg 同步...";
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
        IEnumerable<RecipeCardViewModel> query = _allCards;

        if (!string.IsNullOrWhiteSpace(SelectedGroupSlug))
        {
            query = query.Where(r => string.Equals(r.GroupSlug, SelectedGroupSlug, StringComparison.OrdinalIgnoreCase));
        }

        if (UnlockFilter == "Unlocked")
        {
            query = query.Where(r => r.IsUnlocked);
        }
        else if (UnlockFilter == "Locked")
        {
            query = query.Where(r => !r.IsUnlocked);
        }

        if (OnlyWithEffect)
        {
            query = query.Where(r => r.HasEffect);
        }

        if (!string.IsNullOrWhiteSpace(SearchKeyword))
        {
            string kw = SearchKeyword.Trim();
            query = query.Where(r =>
                r.Name.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || r.TypeName.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || r.GroupName.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || r.EffectName.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || r.Ingredients.Any(i => i.Name.Contains(kw, StringComparison.OrdinalIgnoreCase)));
        }

        if (SortMode == "QualityAsc")
        {
            query = query.OrderBy(r => r.QualityRank);
        }
        else if (SortMode == "QualityDesc")
        {
            query = query.OrderByDescending(r => r.QualityRank);
        }

        FilteredRecipes.Clear();
        // 置顶第 1 张固定为“卡片展示设置”入口卡
        FilteredRecipes.Add(_settingsCard);
        foreach (var item in query)
        {
            FilteredRecipes.Add(item);
        }

        OnPropertyChanged(nameof(ActualRecipeCount));
        OnPropertyChanged(nameof(CountLabel));
        OnPropertyChanged(nameof(IsEmpty));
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
        if (_initialized) ApplyFilter();
    }

    partial void OnOnlyWithEffectChanged(bool value)
    {
        if (_initialized) ApplyFilter();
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
