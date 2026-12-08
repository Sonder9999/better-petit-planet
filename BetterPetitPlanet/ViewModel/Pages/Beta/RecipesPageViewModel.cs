using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.DataSources.Contracts;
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

public partial class RecipesPageViewModel : ObservableObject
{
    private readonly IGametaRichWikiService _wikiService;
    private IReadOnlyList<GametaRecipeSummary> _allRecipes = [];
    private bool _initialized;

    public ObservableCollection<RecipeGroupTabViewModel> GroupTabs { get; } = [];
    public ObservableCollection<GametaRecipeSummary> FilteredRecipes { get; } = [];

    [ObservableProperty]
    private string _selectedGroupSlug = string.Empty;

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

    public bool HasDetail => SelectedDetail is not null;
    public bool IsListVisible => SelectedDetail is null;
    public bool IsEmpty => !IsLoading && FilteredRecipes.Count == 0;
    public string CountLabel => $"共 {FilteredRecipes.Count} 道菜谱";

    public RecipesPageViewModel(IGametaRichWikiService wikiService)
    {
        _wikiService = wikiService;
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
            _allRecipes = catalog.Recipes;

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

    [RelayCommand]
    private void SelectGroup(RecipeGroupTabViewModel? tab)
    {
        if (tab is null) return;
        SelectedGroupSlug = tab.Slug;
        foreach (var t in GroupTabs)
        {
            t.IsSelected = string.Equals(t.Slug, tab.Slug, StringComparison.OrdinalIgnoreCase);
        }
        SelectedDetail = null;
        ApplyFilter();
    }

    [RelayCommand]
    private async Task OpenDetailAsync(GametaRecipeSummary? summary)
    {
        if (summary is null) return;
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
        }
        finally
        {
            IsDetailLoading = false;
        }
    }

    [RelayCommand]
    private void CloseDetail()
    {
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
        IEnumerable<GametaRecipeSummary> query = _allRecipes;

        if (!string.IsNullOrWhiteSpace(SelectedGroupSlug))
        {
            query = query.Where(r => string.Equals(r.GroupSlug, SelectedGroupSlug, StringComparison.OrdinalIgnoreCase));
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

        FilteredRecipes.Clear();
        foreach (var item in query)
        {
            FilteredRecipes.Add(item);
        }

        OnPropertyChanged(nameof(CountLabel));
        OnPropertyChanged(nameof(IsEmpty));
    }

    partial void OnSearchKeywordChanged(string value)
    {
        if (_initialized) ApplyFilter();
    }

    partial void OnOnlyWithEffectChanged(bool value)
    {
        if (_initialized) ApplyFilter();
    }

    partial void OnSelectedDetailChanged(GametaRecipeDetail? value)
    {
        OnPropertyChanged(nameof(HasDetail));
        OnPropertyChanged(nameof(IsListVisible));
    }
}
