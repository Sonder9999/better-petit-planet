using BetterPetitPlanet.Integrations.Contracts;

namespace BetterPetitPlanet.App.Pages;

public sealed partial class CompendiumPageViewModel
{
    private string GetKindTitle(string kind) => _text.Get(GametaCollectionKinds.GetTitleKey(kind));

    private string GetCatalogTitle(GametaCollectionCatalog catalog)
    {
        string key = GametaCollectionKinds.GetTitleKey(catalog.Kind);
        return string.IsNullOrWhiteSpace(catalog.Title) || _text.MatchesDefault(key, catalog.Title)
            ? _text.Get(key)
            : CollectionText.Resolve(_text, catalog.Title);
    }

    public string DetailQuality => SelectedDetail is { } detail
        ? CollectionText.Quality(_text, detail.QualityTag, detail.QualityLabel)
        : string.Empty;

    public string DetailGroup => SelectedDetail is { } detail
        ? CollectionText.Resolve(_text, detail.GroupName)
        : string.Empty;

    public IReadOnlyList<GametaCollectionFact> DetailFacts => SelectedDetail is { } detail
        ? detail.Facts.Select(fact => fact with { Value = CollectionText.Resolve(_text, fact.Value) }).ToArray()
        : [];

    public string DetailCodexTitle => SelectedDetail is { } detail ? _text.Get(detail.CodexSectionKey) : string.Empty;
    public string DetailRelatedTitle => SelectedDetail is { } detail
        ? _text.Get(detail.RelatedSectionKey, ("count", detail.RelatedItems.Count))
        : string.Empty;

    public IReadOnlyList<CollectionCropHarvestViewModel> DetailCropHarvests => SelectedDetail is { } detail
        ? detail.CropHarvests.Select(row => new CollectionCropHarvestViewModel(row, _text)).ToArray()
        : [];

    public IReadOnlyList<CollectionCropCrownViewModel> DetailCropCrowns => SelectedDetail is { } detail
        ? detail.CropCrowns.Select(row => new CollectionCropCrownViewModel(row, _text)).ToArray()
        : [];

    private void OnLocaleChanged(object? sender, EventArgs e)
    {
        CategoryTitle = _loadedCatalogs.TryGetValue(SelectedKind, out var catalog)
            ? GetCatalogTitle(catalog)
            : GetKindTitle(SelectedKind);
        foreach (var tab in DomainTabs)
            tab.Label = _text.Get($"UI.Compendium.Domain.{tab.Key}");
        foreach (var tab in SubTabs)
        {
            tab.Label = GetKindTitle(tab.Kind);
            tab.RefreshText();
        }

        SearchPlaceholder = _initialized ? GetSearchPlaceholder(SelectedKind) : _text.Get("UI.Compendium.SearchInitial");
        NeighborWearableLabel = _text.Get("UI.Compendium.NeighborWearableBadge");
        if (_loadedCards.TryGetValue(SelectedKind, out var cards))
        {
            foreach (var card in cards)
                card.RefreshText();
            RebuildDynamicFilters(SelectedKind, cards, preserveSelection: true);
            ApplyFiltersAndPagination(resetPage: false);
        }
        UpdateProgressCounters();

        if (_syncSummary.Key is "UI.Compendium.Syncing" or "UI.Compendium.Loading")
            SetSyncSummary(_syncSummary.Key, ("category", CategoryTitle));

        OnPropertyChanged(nameof(SyncSummary));
        OnPropertyChanged(nameof(DetailStatusText));
        OnPropertyChanged(nameof(DetailCollectedButtonText));

        foreach (var row in DetailFlowerVariants)
            row.RefreshText();
        foreach (var row in DetailOutfitPieces)
            row.RefreshText();
        OnPropertyChanged(nameof(DetailBreadcrumb));
        OnPropertyChanged(nameof(DetailQuality));
        OnPropertyChanged(nameof(DetailGroup));
        OnPropertyChanged(nameof(DetailFacts));
        OnPropertyChanged(nameof(DetailCropHarvests));
        OnPropertyChanged(nameof(DetailCropCrowns));
        OnPropertyChanged(nameof(DetailCodexTitle));
        OnPropertyChanged(nameof(DetailRelatedTitle));
    }
}
