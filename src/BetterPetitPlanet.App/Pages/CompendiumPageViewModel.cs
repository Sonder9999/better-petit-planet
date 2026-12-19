using System.Collections.ObjectModel;
using System.Windows;
using BetterPetitPlanet.Integrations.Contracts;
using BetterPetitPlanet.Integrations.Gameta;

namespace BetterPetitPlanet.App.Pages;

public sealed partial class CompendiumPageViewModel : ObservableObject
{
    public const string StatusAll = "all";
    public const string StatusUncollected = "uncollected";
    public const string StatusCollected = "collected";
    private const string FilterAnyKey = "__ANY__";
    private const int PageSize = 60;

    private readonly IGametaRichWikiService _wikiService;
    private readonly WikiUnlockStore _unlockStore;
    private readonly UILocalization _text;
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
    public ObservableCollection<CollectionFilterOptionViewModel> Filter1Options { get; } = [];
    public ObservableCollection<CollectionFilterOptionViewModel> Filter2Options { get; } = [];
    public ObservableCollection<CollectionFilterOptionViewModel> Filter3Options { get; } = [];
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
    private string _searchPlaceholder;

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
    private string _neighborWearableLabel;

    [ObservableProperty]
    private bool _showFlowerBreedingShortcut;

    [ObservableProperty]
    private bool _hasSubTabs = true;

    [ObservableProperty]
    private bool _hasActiveFilters;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _isSyncing;

    private LocalizedMessage _syncSummary = new("UI.Compendium.Waiting");

    public string SyncSummary => _text.Get(_syncSummary);

    private void SetSyncSummary(string key, params (string Name, object? Value)[] values) =>
        SetProperty(ref _syncSummary, new LocalizedMessage(key, values), nameof(SyncSummary));

    [ObservableProperty]
    private string _progressSummary;

    [ObservableProperty]
    private double _progressPercent;

    [ObservableProperty]
    private string _categoryTitle = string.Empty;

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
        UILocalization text,
        MainWindowViewModel? mainWindowViewModel = null)
    {
        _wikiService = wikiService;
        _unlockStore = unlockStore;
        _text = text;
        _searchPlaceholder = text.Get("UI.Compendium.SearchInitial");
        _neighborWearableLabel = text.Get("UI.Compendium.NeighborWearableBadge");
        _progressSummary = text.Get("UI.Compendium.Progress");
        CategoryTitle = GetKindTitle(SelectedKind);
        WeakEventManager<UILocalization, EventArgs>.AddHandler(text, nameof(UILocalization.Changed), OnLocaleChanged);
        _navigateAction = mainWindowViewModel is not null ? key => mainWindowViewModel.RequestNavigate(key) : null;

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
            Label = _text.Get("UI.Compendium.Domain.creatures"),
            DefaultKind = GametaCollectionKinds.Fish,
            Kinds = [GametaCollectionKinds.Fish, GametaCollectionKinds.Bugs, GametaCollectionKinds.ShoreCreatures],
            IsSelected = true
        });
        DomainTabs.Add(new CollectionDomainTabViewModel
        {
            Key = "plants",
            Label = _text.Get("UI.Compendium.Domain.plants"),
            DefaultKind = GametaCollectionKinds.Crops,
            Kinds = [GametaCollectionKinds.Crops, GametaCollectionKinds.Flowers, GametaCollectionKinds.Trees]
        });
        DomainTabs.Add(new CollectionDomainTabViewModel
        {
            Key = "furniture",
            Label = _text.Get("UI.Compendium.Domain.furniture"),
            DefaultKind = GametaCollectionKinds.Furniture,
            Kinds = [GametaCollectionKinds.Furniture]
        });
        DomainTabs.Add(new CollectionDomainTabViewModel
        {
            Key = "apparel",
            Label = _text.Get("UI.Compendium.Domain.apparel"),
            DefaultKind = GametaCollectionKinds.Clothes,
            Kinds = [GametaCollectionKinds.Clothes, GametaCollectionKinds.Outfits]
        });
        DomainTabs.Add(new CollectionDomainTabViewModel
        {
            Key = "misc",
            Label = _text.Get("UI.Compendium.Domain.misc"),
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
                Text = _text,
                Label = GetKindTitle(kind),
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

    private async Task LoadKindAsync(string kind, bool forceRefresh)
    {
        _catalogLoadCts?.Cancel();
        _catalogLoadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _catalogLoadCts = cts;
        var ct = cts.Token;

        SelectedKind = kind;
        CategoryTitle = GetKindTitle(kind);
        SearchPlaceholder = GetSearchPlaceholder(kind);
        UpdateSubTabSelection();

        // 若内存中已有数据且非强制刷新，零延迟立即切换
        if (!forceRefresh && _loadedCatalogs.TryGetValue(kind, out var memCatalog) && _loadedCards.ContainsKey(kind))
        {
            ApplyCatalogToUI(memCatalog, _loadedCards[kind]);
            return;
        }

        IsLoading = true;
        IsEmpty = false;
        SetSyncSummary(forceRefresh ? "UI.Compendium.Syncing" : "UI.Compendium.Loading", ("category", CategoryTitle));

        try
        {
            var catalog = await _wikiService.GetCollectionCatalogAsync(kind, forceRefresh, ct);
            if (ct.IsCancellationRequested) return;

            var collectedSnapshot = _unlockStore.GetCollectedItemsSnapshot();
            var cards = await Task.Run(() =>
                catalog.Items
                    .Select(item => new CollectionItemCardViewModel(item, collectedSnapshot.Contains(item.Name), _text))
                    .ToList(), ct);
            if (ct.IsCancellationRequested) return;

            _loadedCatalogs[kind] = catalog;
            _loadedCards[kind] = cards;

            // 生物三类共享同一份本地 fauna 缓存，静默补齐兄弟标签的数量（仅读缓存/极快）
            if (GametaCollectionKinds.IsCreature(kind))
            {
                _ = HydrateSiblingCreatureTabsAsync(kind, ct);
            }

            ApplyCatalogToUI(catalog, cards);
        }
        catch (OperationCanceledException)
        {
            // 已切换到其他分类，静默忽略
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                SetSyncSummary("UI.Wiki.LoadError", ("message", ex.Message));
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
                var cat = await _wikiService.GetCollectionCatalogAsync(sib, forceRefresh: false, ct);
                if (ct.IsCancellationRequested || cat.Items.Count == 0) continue;
                var collected = _unlockStore.GetCollectedItemsSnapshot();
                var cards = await Task.Run(() =>
                    cat.Items.Select(i => new CollectionItemCardViewModel(i, collected.Contains(i.Name), _text)).ToList(), ct);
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

    private void ApplyCatalogToUI(GametaCollectionCatalog catalog, List<CollectionItemCardViewModel> cards)
    {
        CategoryTitle = GetCatalogTitle(catalog);
        CategoryDescription = catalog.Description;
        SetSyncSummary(catalog.FromCache ? "UI.Compendium.SyncSummary.Cached" : "UI.Compendium.SyncSummary.Synced",
            ("count", cards.Count), ("time", catalog.UpdatedAt.ToLocalTime().ToString("HH:mm", _text.Culture)));

        RebuildDynamicFilters(catalog.Kind, cards);
        CurrentPage = 1;
        UpdateProgressCounters();
        UpdateSubTabCounts();
        ApplyFiltersAndPagination(resetPage: true);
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

    [RelayCommand]
    private async Task SyncAsync()
    {
        if (IsSyncing) return;
        IsSyncing = true;
        try
        {
            await LoadKindAsync(SelectedKind, forceRefresh: true);
        }
        finally
        {
            IsSyncing = false;
        }
    }
}
