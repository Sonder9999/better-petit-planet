using BetterPetitPlanet.Core.Helper;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.ViewModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using System.Windows;
using BetterPetitPlanet.Core.DataSources.Contracts;
using BetterPetitPlanet.Core.DataSources.Gameta;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public sealed partial class CompendiumPageViewModel : ObservableObject
{
    public const string StatusAll = "all";
    public const string StatusUncollected = "uncollected";
    public const string StatusCollected = "collected";
    private const string FilterAnyKey = "__ANY__";
    private const int PageSize = 60;

    private readonly IGametaRichWikiService _wikiService;
    private readonly WikiUnlockStore _unlockStore;
    private readonly Action<string>? _navigateAction;

    private readonly Dictionary<string, GametaCollectionCatalog> _loadedCatalogs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<CollectionItemCardViewModel>> _loadedCards = new(StringComparer.OrdinalIgnoreCase);
    private readonly Stack<(string Kind, string Slug, string HighlightName)> _detailHistory = new();

    private CancellationTokenSource? _catalogLoadCts;
    private CancellationTokenSource? _detailLoadCts;
    private CancellationTokenSource? _searchDebounceCts;
    private bool _initialized;
    private bool _suppressFilterEvents;
    private string _selectedDetailHighlightName = string.Empty;

    public event Action? ScrollToTopRequested;

    public ObservableCollection<CollectionDomainTabViewModel> DomainTabs { get; } = [];
    public ObservableCollection<CollectionSubTabViewModel> SubTabs { get; } = [];
    public RangeObservableCollection<CollectionFilterOptionViewModel> Filter1Options { get; } = [];
    public RangeObservableCollection<CollectionFilterOptionViewModel> Filter2Options { get; } = [];
    public RangeObservableCollection<CollectionFilterOptionViewModel> Filter3Options { get; } = [];
    public RangeObservableCollection<CollectionSectionViewModel> VisibleSections { get; } = [];

    public ObservableCollection<CollectionFlowerVariantViewModel> DetailFlowerVariants { get; } = [];
    public ObservableCollection<CollectionPieceViewModel> DetailOutfitPieces { get; } = [];

    [ObservableProperty]
    private string _selectedDomainKey = "creatures";

    [ObservableProperty]
    private string _selectedKind = GametaCollectionKinds.Fish;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStatusAll))]
    [NotifyPropertyChangedFor(nameof(IsStatusUncollected))]
    [NotifyPropertyChangedFor(nameof(IsStatusCollected))]
    private string _statusFilter = StatusAll;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private string _searchPlaceholder = "搜索鱼类…";

    [ObservableProperty]
    private CollectionFilterOptionViewModel? _selectedFilter1;

    [ObservableProperty]
    private CollectionFilterOptionViewModel? _selectedFilter2;

    [ObservableProperty]
    private CollectionFilterOptionViewModel? _selectedFilter3;

    [ObservableProperty]
    private bool _hasFilter1;

    [ObservableProperty]
    private bool _hasFilter2;

    [ObservableProperty]
    private bool _hasFilter3;

    [ObservableProperty]
    private bool _showNeighborWearableToggle;

    [ObservableProperty]
    private bool _onlyNeighborWearable;

    [ObservableProperty]
    private string _neighborWearableLabel = "友邻可穿";

    [ObservableProperty]
    private bool _showFlowerBreedingShortcut;

    [ObservableProperty]
    private bool _hasSubTabs = true;

    [ObservableProperty]
    private bool _hasActiveFilters;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SyncCommand))]
    private bool _isLoading;

    [ObservableProperty]
    private bool _isSyncing;

    [ObservableProperty]
    private string _syncSummary = "等待加载…";

    [ObservableProperty]
    private string _progressSummary = "已获得 0 / 0";

    [ObservableProperty]
    private double _progressPercent;

    [ObservableProperty]
    private string _categoryTitle = "鱼类";

    [ObservableProperty]
    private string _categoryDescription = string.Empty;

    [ObservableProperty]
    private int _cardColumns = 5;

    [ObservableProperty]
    private int _currentPage = 1;

    [ObservableProperty]
    private int _totalPages = 1;

    [ObservableProperty]
    private int _totalFilteredCount;

    [ObservableProperty]
    private bool _hasPagination;

    [ObservableProperty]
    private bool _canPrevPage;

    [ObservableProperty]
    private bool _canNextPage;

    [ObservableProperty]
    private string _pageSummary = string.Empty;

    [ObservableProperty]
    private bool _isEmpty;

    public bool IsStatusAll => StatusFilter == StatusAll;
    public bool IsStatusUncollected => StatusFilter == StatusUncollected;
    public bool IsStatusCollected => StatusFilter == StatusCollected;
    public CompendiumPageViewModel(
        IGametaRichWikiService wikiService,
        WikiUnlockStore unlockStore,
        MainWindowViewModel? mainWindowViewModel = null)
    {
        _wikiService = wikiService;
        _unlockStore = unlockStore;
        _navigateAction = mainWindowViewModel is not null ? key => mainWindowViewModel.NavigateByKeyCommand.Execute(key) : null;

        InitDomainTabs();
        RebuildSubTabsForDomain(SelectedDomainKey);

        _unlockStore.UnlockChanged += OnUnlockChanged;
    }

    private void InitDomainTabs()
    {
        DomainTabs.Clear();
        DomainTabs.Add(new CollectionDomainTabViewModel
        {
            Key = "creatures",
            Label = "生物",
            DefaultKind = GametaCollectionKinds.Fish,
            Kinds = [GametaCollectionKinds.Fish, GametaCollectionKinds.Bugs, GametaCollectionKinds.ShoreCreatures],
            IsSelected = true
        });
        DomainTabs.Add(new CollectionDomainTabViewModel
        {
            Key = "plants",
            Label = "植物",
            DefaultKind = GametaCollectionKinds.Crops,
            Kinds = [GametaCollectionKinds.Crops, GametaCollectionKinds.Flowers, GametaCollectionKinds.Trees]
        });
        DomainTabs.Add(new CollectionDomainTabViewModel
        {
            Key = "furniture",
            Label = "家具",
            DefaultKind = GametaCollectionKinds.Furniture,
            Kinds = [GametaCollectionKinds.Furniture]
        });
        DomainTabs.Add(new CollectionDomainTabViewModel
        {
            Key = "apparel",
            Label = "服饰",
            DefaultKind = GametaCollectionKinds.Clothes,
            Kinds = [GametaCollectionKinds.Clothes, GametaCollectionKinds.Outfits]
        });
        DomainTabs.Add(new CollectionDomainTabViewModel
        {
            Key = "misc",
            Label = "杂物",
            DefaultKind = GametaCollectionKinds.Materials,
            Kinds = [GametaCollectionKinds.Materials]
        });
    }

    private void RebuildSubTabsForDomain(string domainKey)
    {
        var domain = DomainTabs.FirstOrDefault(d => d.Key == domainKey) ?? DomainTabs[0];
        SubTabs.Clear();
        foreach (string kind in domain.Kinds)
        {
            int total = 0;
            int collected = 0;
            if (_loadedCards.TryGetValue(kind, out var cards))
            {
                total = cards.Count;
                collected = cards.Count(c => c.IsCollected);
            }

            SubTabs.Add(new CollectionSubTabViewModel
            {
                Kind = kind,
                DomainKey = domain.Key,
                Label = GametaCollectionKinds.GetDisplayName(kind),
                TotalCount = total,
                CollectedCount = collected,
                IsSelected = string.Equals(kind, SelectedKind, StringComparison.OrdinalIgnoreCase)
            });
        }

        HasSubTabs = SubTabs.Count > 1;
        ShowFlowerBreedingShortcut = domain.Key == "plants";
    }

    public async Task EnsureInitializedAsync()
    {
        if (_initialized) return;
        _initialized = true;
        await LoadKindAsync(SelectedKind, forceRefresh: false);
    }

    private async Task LoadKindAsync(string kind, bool forceRefresh, CancellationToken cancellation = default)
    {
        _catalogLoadCts?.Cancel();
        _catalogLoadCts?.Dispose();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        _catalogLoadCts = cts;
        var ct = cts.Token;

        SelectedKind = kind;
        CategoryTitle = GametaCollectionKinds.GetDisplayName(kind);
        SearchPlaceholder = GetSearchPlaceholder(kind);
        UpdateSubTabSelection();

        IsLoading = true;
        IsEmpty = false;
        SyncSummary = forceRefresh ? $"正在同步{CategoryTitle}数据…" : $"正在后台读取{CategoryTitle}图鉴…";

        try
        {
            if (forceRefresh || !_loadedCatalogs.TryGetValue(kind, out var catalog) || !_loadedCards.TryGetValue(kind, out var cards))
            {
                catalog = await Task.Run(() => _wikiService.GetCollectionCatalogAsync(kind, forceRefresh, ct), ct);
                ct.ThrowIfCancellationRequested();
                SyncSummary = "正在整理图鉴…";
                cards = await Task.Run(() =>
                {
                    var collected = _unlockStore.GetCollectedItemsSnapshot();
                    return catalog.Items.Select(item => new CollectionItemCardViewModel(item, collected.Contains(item.Name))).ToList();
                }, ct);
            }

            var options = await Task.Run(() => BuildFilters(kind, cards), ct);
            CatalogPage page;
            while (true)
            {
                var filter = (SearchText, StatusFilter);
                page = await Task.Run(() => BuildPage(cards, kind, filter.SearchText?.Trim() ?? string.Empty, filter.StatusFilter, 1), ct);
                ct.ThrowIfCancellationRequested();
                if (filter == (SearchText, StatusFilter)) break;
            }

            _loadedCatalogs[kind] = catalog;
            _loadedCards[kind] = cards;
            ApplyCatalogToUI(catalog, cards, options, page);

            // 生物三类共享同一份本地 fauna 缓存，静默补齐兄弟标签的数量（仅读缓存/极快）
            if (GametaCollectionKinds.IsCreature(kind))
            {
                _ = HydrateSiblingCreatureTabsAsync(kind, ct);
            }
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_catalogLoadCts, cts)) SyncSummary = ct.IsCancellationRequested ? "已取消同步" : "同步超时";
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                SyncSummary = $"加载失败：{ex.Message}";
                IsEmpty = VisibleSections.Count == 0;
            }
        }
        finally
        {
            if (ReferenceEquals(_catalogLoadCts, cts))
            {
                IsLoading = false;
            }
        }
    }

    private async Task HydrateSiblingCreatureTabsAsync(string currentKind, CancellationToken ct)
    {
        string[] siblings = [GametaCollectionKinds.Fish, GametaCollectionKinds.Bugs, GametaCollectionKinds.ShoreCreatures];
        foreach (string sib in siblings)
        {
            if (sib == currentKind || _loadedCards.ContainsKey(sib)) continue;
            try
            {
                var cat = await Task.Run(() => _wikiService.GetCollectionCatalogAsync(sib, forceRefresh: false, ct), ct);
                if (ct.IsCancellationRequested || cat.Items.Count == 0) continue;
                var cards = await Task.Run(() =>
                {
                    var collected = _unlockStore.GetCollectedItemsSnapshot();
                    return cat.Items.Select(i => new CollectionItemCardViewModel(i, collected.Contains(i.Name))).ToList();
                }, ct);
                if (ct.IsCancellationRequested) return;

                _loadedCatalogs[sib] = cat;
                _loadedCards[sib] = cards;
                UpdateSubTabCounts();
            }
            catch
            {
                // 非关键预热失败不影响主视图
            }
        }
    }

    private void ApplyCatalogToUI(GametaCollectionCatalog catalog, List<CollectionItemCardViewModel> cards, FilterOptions options, CatalogPage page)
    {
        CategoryTitle = string.IsNullOrWhiteSpace(catalog.Title) ? GametaCollectionKinds.GetDisplayName(catalog.Kind) : catalog.Title;
        CategoryDescription = catalog.Description;
        SyncSummary = $"{(catalog.FromCache ? "本地缓存" : "已同步")} · 共 {cards.Count} 项 · {catalog.UpdatedAt.ToLocalTime():HH:mm}";

        PublishFilters(options);
        UpdateProgressCounters();
        UpdateSubTabCounts();
        PublishPage(page);
    }

    private void OnUnlockChanged(string kind, string key, bool collected)
    {
        if (!string.Equals(kind, "item", StringComparison.OrdinalIgnoreCase))
            return;

        void Apply()
        {
            foreach (var list in _loadedCards.Values)
            {
                foreach (var card in list)
                {
                    if (string.Equals(card.CollectKey, key, StringComparison.OrdinalIgnoreCase))
                        card.IsCollected = collected;
                }
            }

            if (SelectedDetail is not null)
            {
                string detailKey = string.IsNullOrWhiteSpace(_selectedDetailHighlightName)
                    ? SelectedDetail.Name
                    : _selectedDetailHighlightName;
                if (string.Equals(detailKey, key, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(SelectedDetail.Name, key, StringComparison.OrdinalIgnoreCase))
                {
                    IsSelectedDetailCollected = collected;
                }

                foreach (var fv in DetailFlowerVariants)
                {
                    if (string.Equals(fv.Name, key, StringComparison.OrdinalIgnoreCase))
                        fv.IsCollected = collected;
                }

                foreach (var piece in DetailOutfitPieces)
                {
                    if (string.Equals(piece.Name, key, StringComparison.OrdinalIgnoreCase))
                        piece.IsCollected = collected;
                }
            }

            UpdateProgressCounters();
            UpdateSubTabCounts();
            if (StatusFilter != StatusAll)
                ApplyFiltersAndPagination(resetPage: false);
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            Apply();
        else
            dispatcher.BeginInvoke(Apply);
    }

    partial void OnSearchTextChanged(string value)
    {
        if (_suppressFilterEvents) return;
        _searchDebounceCts?.Cancel();
        _searchDebounceCts?.Dispose();
        var cts = new CancellationTokenSource();
        _searchDebounceCts = cts;
        _ = DebounceSearchAsync(cts.Token);
    }

    [RelayCommand]
    private async Task SelectDomainAsync(CollectionDomainTabViewModel? domain)
    {
        if (domain is null) return;
        CloseDetailInternal();

        SelectedDomainKey = domain.Key;
        foreach (var d in DomainTabs)
            d.IsSelected = ReferenceEquals(d, domain);

        _suppressFilterEvents = true;
        SearchText = string.Empty;
        StatusFilter = StatusAll;
        _suppressFilterEvents = false;

        SelectedKind = domain.DefaultKind;
        RebuildSubTabsForDomain(domain.Key);
        await LoadKindAsync(domain.DefaultKind, forceRefresh: false);
        ScrollToTopRequested?.Invoke();
    }

    [RelayCommand]
    private async Task SelectSubTabAsync(CollectionSubTabViewModel? subTab)
    {
        if (subTab is null || string.Equals(subTab.Kind, SelectedKind, StringComparison.OrdinalIgnoreCase))
            return;

        CloseDetailInternal();
        _suppressFilterEvents = true;
        SearchText = string.Empty;
        _suppressFilterEvents = false;

        await LoadKindAsync(subTab.Kind, forceRefresh: false);
        ScrollToTopRequested?.Invoke();
    }

    [RelayCommand]
    private void SetStatusFilter(string? status)
    {
        if (string.IsNullOrWhiteSpace(status)) return;
        StatusFilter = status;
        ApplyFiltersAndPagination(resetPage: true);
    }

    [RelayCommand]
    private void ToggleNeighborWearable()
    {
        OnlyNeighborWearable = !OnlyNeighborWearable;
        ApplyFiltersAndPagination(resetPage: true);
    }

    [RelayCommand]
    private void ResetFilters()
    {
        _suppressFilterEvents = true;
        SearchText = string.Empty;
        StatusFilter = StatusAll;
        OnlyNeighborWearable = false;
        if (Filter1Options.Count > 0) SelectedFilter1 = Filter1Options[0];
        if (Filter2Options.Count > 0) SelectedFilter2 = Filter2Options[0];
        if (Filter3Options.Count > 0) SelectedFilter3 = Filter3Options[0];
        _suppressFilterEvents = false;
        ApplyFiltersAndPagination(resetPage: true);
    }

    [RelayCommand]
    private void PrevPage()
    {
        if (!CanPrevPage) return;
        CurrentPage--;
        ApplyFiltersAndPagination(resetPage: false);
        ScrollToTopRequested?.Invoke();
    }

    [RelayCommand]
    private void NextPage()
    {
        if (!CanNextPage) return;
        CurrentPage++;
        ApplyFiltersAndPagination(resetPage: false);
        ScrollToTopRequested?.Invoke();
    }

    [RelayCommand]
    private void ToggleCollected(CollectionItemCardViewModel? item)
    {
        if (item is null) return;
        _unlockStore.SetItemCollected(item.CollectKey, !item.IsCollected);
    }

    [RelayCommand]
    private void MarkCurrentPageCollected()
    {
        var names = VisibleSections
            .SelectMany(s => s.Items)
            .Where(i => !i.IsCollected)
            .Select(i => i.CollectKey)
            .ToList();
        if (names.Count > 0)
            _unlockStore.SetItemsCollected(names, true);
    }

    private bool CanSync() => !IsLoading;

    [RelayCommand(CanExecute = nameof(CanSync))]
    private async Task SyncAsync(CancellationToken ct)
    {
        if (IsSyncing || IsLoading) return;
        IsSyncing = true;
        try
        {
            await LoadKindAsync(SelectedKind, forceRefresh: true, ct);
        }
        finally
        {
            IsSyncing = false;
        }
    }
}
