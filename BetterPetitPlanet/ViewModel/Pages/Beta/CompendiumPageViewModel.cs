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

public sealed partial class CompendiumCategoryTabViewModel : ObservableObject
{
    public required string Key { get; init; }
    public required string Label { get; init; }

    [ObservableProperty]
    private int _collectedCount;

    [ObservableProperty]
    private int _totalCount;

    [ObservableProperty]
    private bool _isSelected;

    public string DisplayText => $"{Label} {CollectedCount}/{TotalCount}";

    partial void OnCollectedCountChanged(int value) => OnPropertyChanged(nameof(DisplayText));
    partial void OnTotalCountChanged(int value) => OnPropertyChanged(nameof(DisplayText));
}

public sealed partial class CompendiumItemViewModel : ObservableObject
{
    public StarseaCompendiumEntry Entry { get; }
    public string Name => Entry.Name;
    public string Category => Entry.Category;
    public string IconUrl => Entry.IconUrl;
    public int Rarity => Entry.Rarity;
    public bool IsCommonBasic => Entry.IsCommonBasic;
    public string SourceSummary => Entry.SourceSummary;
    public string SourceTooltip => Entry.SourceTooltip;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CardOpacity))]
    [NotifyPropertyChangedFor(nameof(StatusLabel))]
    private bool _isCollected;

    public double CardOpacity => IsCollected ? 0.56 : 1.0;
    public string StatusLabel => IsCollected ? "已收录" : "未收录";

    public CompendiumItemViewModel(StarseaCompendiumEntry entry, bool isCollected)
    {
        Entry = entry;
        _isCollected = isCollected;
    }
}

public sealed partial class CompendiumPageViewModel : ObservableObject
{
    public const string CategoryAll = "__ALL__";
    public const string StatusAll = "all";
    public const string StatusUncollected = "uncollected";
    public const string StatusCollected = "collected";

    private readonly IGametaRichWikiService _wikiService;
    private readonly WikiUnlockStore _unlockStore;
    private readonly List<CompendiumItemViewModel> _allItems = [];
    private bool _initialized;

    public ObservableCollection<CompendiumCategoryTabViewModel> CategoryTabs { get; } = [];
    public ObservableCollection<CompendiumItemViewModel> FilteredItems { get; } = [];

    [ObservableProperty]
    private string _selectedCategoryKey = CategoryAll;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStatusAll))]
    [NotifyPropertyChangedFor(nameof(IsStatusUncollected))]
    [NotifyPropertyChangedFor(nameof(IsStatusCollected))]
    private string _statusFilter = StatusAll;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _isSyncing;

    [ObservableProperty]
    private string _syncSummary = "等待加载...";

    [ObservableProperty]
    private string _progressSummary = "已收录 0 / 0";

    [ObservableProperty]
    private double _progressPercent;

    public bool IsStatusAll => StatusFilter == StatusAll;
    public bool IsStatusUncollected => StatusFilter == StatusUncollected;
    public bool IsStatusCollected => StatusFilter == StatusCollected;

    public CompendiumPageViewModel(
        IGametaRichWikiService wikiService,
        WikiUnlockStore unlockStore)
    {
        _wikiService = wikiService;
        _unlockStore = unlockStore;

        _unlockStore.UnlockChanged += (kind, key, collected) =>
        {
            if (!string.Equals(kind, "item", StringComparison.OrdinalIgnoreCase)) return;
            var matched = _allItems.FirstOrDefault(i => string.Equals(i.Name, key, StringComparison.OrdinalIgnoreCase));
            if (matched is not null)
            {
                matched.IsCollected = collected;
            }
            UpdateProgressCounters();
            ApplyFilters();
        };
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
        try
        {
            var catalog = await _wikiService.GetStarseaZonesAsync(forceRefresh);
            var entries = StarseaCompendiumHelper.BuildCompendiumEntries(catalog);

            _allItems.Clear();
            foreach (var entry in entries)
            {
                _allItems.Add(new CompendiumItemViewModel(entry, _unlockStore.IsItemCollected(entry.Name)));
            }

            RebuildCategoryTabs();
            UpdateProgressCounters();
            ApplyFilters();

            SyncSummary = $"{(catalog.FromCache ? "本地缓存" : "已同步")} · 共 {_allItems.Count} 项 · {catalog.UpdatedAt.ToLocalTime():HH:mm}";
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

    private void RebuildCategoryTabs()
    {
        CategoryTabs.Clear();
        CategoryTabs.Add(new CompendiumCategoryTabViewModel
        {
            Key = CategoryAll,
            Label = "全部",
            IsSelected = SelectedCategoryKey == CategoryAll
        });

        var categories = _allItems
            .Select(i => i.Category)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(StarseaCompendiumHelper.GetCategoryOrder)
            .ThenBy(c => c, StringComparer.Ordinal);

        foreach (var cat in categories)
        {
            CategoryTabs.Add(new CompendiumCategoryTabViewModel
            {
                Key = cat,
                Label = cat,
                IsSelected = string.Equals(SelectedCategoryKey, cat, StringComparison.OrdinalIgnoreCase)
            });
        }
    }

    private void UpdateProgressCounters()
    {
        int total = _allItems.Count;
        int collected = _allItems.Count(i => i.IsCollected);
        ProgressSummary = $"已收录 {collected} / {total}";
        ProgressPercent = total > 0 ? Math.Round(collected * 100.0 / total, 1) : 0;

        foreach (var tab in CategoryTabs)
        {
            if (tab.Key == CategoryAll)
            {
                tab.TotalCount = total;
                tab.CollectedCount = collected;
            }
            else
            {
                tab.TotalCount = _allItems.Count(i => string.Equals(i.Category, tab.Key, StringComparison.OrdinalIgnoreCase));
                tab.CollectedCount = _allItems.Count(i => string.Equals(i.Category, tab.Key, StringComparison.OrdinalIgnoreCase) && i.IsCollected);
            }
        }
    }

    private void ApplyFilters()
    {
        string query = SearchText?.Trim() ?? string.Empty;
        IEnumerable<CompendiumItemViewModel> seq = _allItems;

        if (SelectedCategoryKey != CategoryAll)
        {
            seq = seq.Where(i => string.Equals(i.Category, SelectedCategoryKey, StringComparison.OrdinalIgnoreCase));
        }

        if (StatusFilter == StatusUncollected)
        {
            seq = seq.Where(i => !i.IsCollected);
        }
        else if (StatusFilter == StatusCollected)
        {
            seq = seq.Where(i => i.IsCollected);
        }

        if (!string.IsNullOrEmpty(query))
        {
            seq = seq.Where(i =>
                i.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || i.Category.Contains(query, StringComparison.OrdinalIgnoreCase)
                || i.Entry.SourceIslets.Any(s => s.Contains(query, StringComparison.OrdinalIgnoreCase)));
        }

        // 未收录优先，其次稀有度降序，再按分类与名称排序
        var ordered = seq
            .OrderBy(i => i.IsCollected)
            .ThenByDescending(i => i.Rarity)
            .ThenBy(i => StarseaCompendiumHelper.GetCategoryOrder(i.Category))
            .ThenBy(i => i.Name, StringComparer.Ordinal)
            .ToList();

        FilteredItems.Clear();
        foreach (var item in ordered)
        {
            FilteredItems.Add(item);
        }
    }

    partial void OnSearchTextChanged(string value) => ApplyFilters();

    [RelayCommand]
    private void SelectCategory(CompendiumCategoryTabViewModel? tab)
    {
        if (tab is null) return;
        SelectedCategoryKey = tab.Key;
        foreach (var t in CategoryTabs)
        {
            t.IsSelected = ReferenceEquals(t, tab);
        }
        ApplyFilters();
    }

    [RelayCommand]
    private void SetStatusFilter(string? status)
    {
        if (string.IsNullOrWhiteSpace(status)) return;
        StatusFilter = status;
        ApplyFilters();
    }

    [RelayCommand]
    private void ToggleCollected(CompendiumItemViewModel? item)
    {
        if (item is null) return;
        _unlockStore.SetItemCollected(item.Name, !item.IsCollected);
    }

    [RelayCommand]
    private void MarkCommonBasicCollected()
    {
        var names = _allItems
            .Where(i => i.IsCommonBasic)
            .Select(i => i.Name)
            .ToList();
        if (names.Count > 0)
        {
            _unlockStore.SetItemsCollected(names, true);
        }
    }

    [RelayCommand]
    private void MarkCurrentViewCollected()
    {
        var names = FilteredItems
            .Where(i => !i.IsCollected)
            .Select(i => i.Name)
            .ToList();
        if (names.Count > 0)
        {
            _unlockStore.SetItemsCollected(names, true);
        }
    }

    [RelayCommand]
    private async Task SyncAsync()
    {
        if (IsSyncing) return;
        IsSyncing = true;
        SyncSummary = "正在同步图鉴数据...";
        try
        {
            await LoadCatalogAsync(forceRefresh: true);
        }
        finally
        {
            IsSyncing = false;
        }
    }
}
