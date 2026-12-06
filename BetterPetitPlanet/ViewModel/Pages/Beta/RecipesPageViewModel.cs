using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public partial class RecipesPageViewModel : ObservableObject
{
    private readonly IRecipeCatalogService _service;
    private readonly IThemeService _themeService;

    public IReadOnlyList<string> CategoryFilters { get; } = ["全部食谱 (87)", "简易食谱 (44)", "招牌食谱 Lv.5 (43)", "星跃订单推荐"];

    public ObservableCollection<RecipeItem> FilteredRecipes { get; } = [];

    [ObservableProperty] private string _selectedCategory = "全部食谱 (87)";
    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private RecipeItem? _selectedRecipe;
    [ObservableProperty] private string _statusMessage = "已预留 IRecipeCatalogService 接口 · 支持深浅色自动同步";

    public string CurrentThemeLabel => _themeService.EffectiveThemeDisplayLabel;
    public string CookingPlanButtonText => SelectedRecipe != null && _service.IsInCookingPlan(SelectedRecipe.Id)
        ? "已加入今日烹饪计划"
        : "加入今日烹饪计划";
    public string UnlockButtonText => SelectedRecipe is { IsUnlocked: true } ? "取消已解锁标记" : "标记已解锁";

    public RecipesPageViewModel(IRecipeCatalogService service, IThemeService themeService)
    {
        _service = service;
        _themeService = themeService;
        _themeService.ThemeChanged += (_, _) => OnPropertyChanged(nameof(CurrentThemeLabel));
        RefreshList();
    }

    partial void OnSelectedCategoryChanged(string value) => RefreshList();
    partial void OnSearchQueryChanged(string value) => RefreshList();

    partial void OnSelectedRecipeChanged(RecipeItem? value)
    {
        OnPropertyChanged(nameof(CookingPlanButtonText));
        OnPropertyChanged(nameof(UnlockButtonText));
    }

    [RelayCommand]
    private void SelectCategory(string category) => SelectedCategory = category;

    [RelayCommand]
    private void ToggleCookingPlan()
    {
        if (SelectedRecipe == null) return;
        bool added = _service.ToggleCookingPlan(SelectedRecipe.Id);
        StatusMessage = added
            ? $"已将「{SelectedRecipe.Name}」加入今日烹饪计划"
            : $"已将「{SelectedRecipe.Name}」移出今日烹饪计划";
        OnPropertyChanged(nameof(CookingPlanButtonText));
    }

    [RelayCommand]
    private void ToggleUnlocked()
    {
        if (SelectedRecipe == null) return;
        var id = SelectedRecipe.Id;
        _service.ToggleUnlocked(id);
        RefreshList(id);
        StatusMessage = SelectedRecipe is { IsUnlocked: true }
            ? $"已标记「{SelectedRecipe.Name}」为已解锁 (+1 XP)"
            : $"已标记「{SelectedRecipe?.Name}」为未解锁 (首次 +10 XP)";
    }

    private void RefreshList(string? keepSelectedId = null)
    {
        var previousId = keepSelectedId ?? SelectedRecipe?.Id;
        var items = _service.GetRecipes().Where(r =>
        {
            bool catOk = SelectedCategory switch
            {
                "简易食谱 (44)" => !r.IsSignature,
                "招牌食谱 Lv.5 (43)" => r.IsSignature,
                "星跃订单推荐" => r.IsStarDashRecommended,
                _ => true
            };
            if (!catOk) return false;

            if (string.IsNullOrWhiteSpace(SearchQuery)) return true;
            return r.Name.Contains(SearchQuery, StringComparison.OrdinalIgnoreCase)
                   || r.SummaryNote.Contains(SearchQuery, StringComparison.OrdinalIgnoreCase)
                   || r.Slots.Any(s => s.SlotTitle.Contains(SearchQuery, StringComparison.OrdinalIgnoreCase));
        }).ToList();

        FilteredRecipes.Clear();
        foreach (var item in items)
        {
            FilteredRecipes.Add(item);
        }

        SelectedRecipe = items.FirstOrDefault(r => r.Id == previousId) ?? items.FirstOrDefault();
    }
}
