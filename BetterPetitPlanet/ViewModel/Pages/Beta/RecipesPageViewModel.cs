using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.DataSources.Contracts;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public sealed record WikiCategoryTab(WikiCategory Category, string Label);

public sealed record WikiAttributeRow(string Label, string Value);

public sealed class WikiCardItem
{
    public required WikiItemSummary Summary { get; init; }
    public string Name => Summary.Name;
    public string Slug => Summary.Slug;
    public string Id => Summary.Id;
    public string SubCategory => Summary.SubCategory;
    public string RarityOrTag => string.IsNullOrWhiteSpace(Summary.RarityOrTag) ? Summary.SubCategory : Summary.RarityOrTag;
    public string ShortNote => Summary.ShortNote;
    public string Glyph => string.IsNullOrEmpty(Summary.Name) ? "图" : Summary.Name[..1];
    public string PriceText => Summary.SellPrice.HasValue ? $"{Summary.SellPrice.Value} 星币" : Summary.SubCategory;
}

public partial class RecipesPageViewModel : ObservableObject
{
    private readonly IWikiDataService _wikiService;
    private bool _initialized;

    public IReadOnlyList<WikiCategoryTab> CategoryTabs { get; } =
    [
        new(WikiCategory.Recipes, "菜肴"),
        new(WikiCategory.Flowers, "花卉"),
        new(WikiCategory.Fish, "鱼类"),
        new(WikiCategory.Crops, "作物"),
        new(WikiCategory.Bugs, "昆虫"),
        new(WikiCategory.ShoreCreatures, "海滨"),
        new(WikiCategory.Neighbors, "友邻"),
        new(WikiCategory.Materials, "材料")
    ];

    public ObservableCollection<WikiCardItem> Items { get; } = [];
    public ObservableCollection<WikiAttributeRow> DetailAttributes { get; } = [];
    public ObservableCollection<string> DetailSources { get; } = [];

    [ObservableProperty]
    private WikiCategory _selectedCategory = WikiCategory.Recipes;

    [ObservableProperty]
    private string _searchKeyword = string.Empty;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _isSyncing;

    [ObservableProperty]
    private string _syncSummary = "本地缓存就绪";

    [ObservableProperty]
    private WikiItemDetail? _selectedDetail;

    public bool HasDetail => SelectedDetail is not null;
    public bool IsEmpty => !IsLoading && Items.Count == 0;
    public string CountLabel => $"共 {Items.Count} 条";
    public string DetailTitle => SelectedDetail?.Summary.Name ?? string.Empty;
    public string DetailCode => SelectedDetail?.Summary.Id ?? string.Empty;
    public string DetailTag => SelectedDetail?.Summary.RarityOrTag ?? string.Empty;
    public string DetailGlyph => string.IsNullOrEmpty(DetailTitle) ? "图" : DetailTitle[..1];
    public string DetailDescription => SelectedDetail?.Description ?? string.Empty;

    public RecipesPageViewModel(IWikiDataService wikiService)
    {
        _wikiService = wikiService;
    }

    public async Task EnsureInitializedAsync()
    {
        if (_initialized) return;
        _initialized = true;
        await LoadItemsAsync();
    }

    [RelayCommand]
    private async Task SelectCategoryAsync(WikiCategory category)
    {
        if (SelectedCategory == category && Items.Count > 0) return;
        SelectedCategory = category;
        SelectedDetail = null;
        await LoadItemsAsync();
    }

    [RelayCommand]
    private async Task LoadItemsAsync()
    {
        IsLoading = true;
        try
        {
            var list = await _wikiService.GetItemsAsync(SelectedCategory, SearchKeyword);
            Items.Clear();
            foreach (var item in list)
            {
                Items.Add(new WikiCardItem { Summary = item });
            }

            OnPropertyChanged(nameof(CountLabel));
            OnPropertyChanged(nameof(IsEmpty));
        }
        finally
        {
            IsLoading = false;
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    [RelayCommand]
    private async Task OpenDetailAsync(WikiCardItem? card)
    {
        if (card is null) return;
        var detail = await _wikiService.GetItemDetailAsync(SelectedCategory, card.Slug);
        SelectedDetail = detail;
    }

    [RelayCommand]
    private void CloseDetail()
    {
        SelectedDetail = null;
    }

    [RelayCommand]
    private async Task SyncCurrentCategoryAsync()
    {
        if (IsSyncing) return;
        IsSyncing = true;
        SyncSummary = "同步百科数据...";
        try
        {
            var result = await _wikiService.SyncCategoryAsync(SelectedCategory, forceRefresh: true);
            SyncSummary = $"{(result.FromCache ? "缓存" : "已同步")} {result.ItemCount} 条 · {result.UpdatedAt:HH:mm}";
            await LoadItemsAsync();
        }
        catch (Exception ex)
        {
            SyncSummary = $"同步失败：{ex.Message}";
        }
        finally
        {
            IsSyncing = false;
        }
    }

    partial void OnSearchKeywordChanged(string value)
    {
        if (_initialized)
        {
            _ = LoadItemsAsync();
        }
    }

    partial void OnSelectedDetailChanged(WikiItemDetail? value)
    {
        DetailAttributes.Clear();
        DetailSources.Clear();

        if (value is not null)
        {
            foreach (var kv in value.Attributes)
            {
                DetailAttributes.Add(new WikiAttributeRow(kv.Key, kv.Value));
            }
            foreach (var src in value.IngredientsOrSources)
            {
                DetailSources.Add(src);
            }
        }

        OnPropertyChanged(nameof(HasDetail));
        OnPropertyChanged(nameof(DetailTitle));
        OnPropertyChanged(nameof(DetailCode));
        OnPropertyChanged(nameof(DetailTag));
        OnPropertyChanged(nameof(DetailGlyph));
        OnPropertyChanged(nameof(DetailDescription));
    }
}
