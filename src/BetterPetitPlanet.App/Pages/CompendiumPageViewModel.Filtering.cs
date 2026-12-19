using System.Collections.ObjectModel;
using BetterPetitPlanet.Integrations.Contracts;
using BetterPetitPlanet.Integrations.Gameta;

namespace BetterPetitPlanet.App.Pages;

public sealed partial class CompendiumPageViewModel
{
    private void RebuildDynamicFilters(string kind, List<CollectionItemCardViewModel> cards, bool preserveSelection = false)
    {
        var firstKey = SelectedFilter1?.Key;
        var secondKey = SelectedFilter2?.Key;
        var thirdKey = SelectedFilter3?.Key;
        bool onlyNeighborWearable = OnlyNeighborWearable;
        _suppressFilterEvents = true;
        try
        {
            Filter1Options.Clear();
            Filter2Options.Clear();
            Filter3Options.Clear();
            OnlyNeighborWearable = false;
            ShowNeighborWearableToggle = false;

            switch (kind)
            {
                case GametaCollectionKinds.Fish:
                case GametaCollectionKinds.Bugs:
                case GametaCollectionKinds.ShoreCreatures:
                {
                    // 筛选 1：时间
                    Filter1Options.Add(new(FilterAnyKey, _text.Get("UI.Compendium.Filter.AnyTime"), cards.Count));
                    foreach (var g in cards.Where(c => !string.IsNullOrWhiteSpace(c.TimeLabel))
                        .GroupBy(c => c.TimeLabel).OrderByDescending(g => g.Count()))
                    {
                        Filter1Options.Add(new(g.Key, g.Key, g.Count()));
                    }
                    SelectedFilter1 = Filter1Options[0];
                    HasFilter1 = Filter1Options.Count > 1;

                    // 筛选 2：季节
                    Filter2Options.Add(new(FilterAnyKey, _text.Get("UI.Compendium.Filter.AnySeason"), cards.Count));
                    Filter2Options.Add(new("spring", _text.Get("UI.Compendium.Filter.Spring"), cards.Count(c => c.SpringOn)));
                    Filter2Options.Add(new("summer", _text.Get("UI.Compendium.Filter.Summer"), cards.Count(c => c.SummerOn)));
                    Filter2Options.Add(new("autumn", _text.Get("UI.Compendium.Filter.Autumn"), cards.Count(c => c.AutumnOn)));
                    Filter2Options.Add(new("winter", _text.Get("UI.Compendium.Filter.Winter"), cards.Count(c => c.WinterOn)));
                    SelectedFilter2 = Filter2Options[0];
                    HasFilter2 = true;

                    // 筛选 3：栖息地点
                    Filter3Options.Add(new(FilterAnyKey, _text.Get("UI.Compendium.Filter.AnyLocation"), cards.Count));
                    foreach (var g in cards.GroupBy(c => c.GroupName))
                    {
                        Filter3Options.Add(new(g.Key, g.Key, g.Count()));
                    }
                    SelectedFilter3 = Filter3Options[0];
                    HasFilter3 = Filter3Options.Count > 2;
                    break;
                }

                case GametaCollectionKinds.Crops:
                {
                    Filter1Options.Add(new(FilterAnyKey, _text.Get("UI.Compendium.Filter.AnyHarvestCount"), cards.Count));
                    foreach (var g in cards.GroupBy(c => c.Entry.HarvestCount).OrderBy(g => g.Key))
                    {
                        Filter1Options.Add(new(g.Key.ToString(), _text.Get("UI.Compendium.Filter.HarvestCount", ("count", g.Key)), g.Count()));
                    }
                    SelectedFilter1 = Filter1Options[0];
                    HasFilter1 = Filter1Options.Count > 1;
                    HasFilter2 = false;
                    HasFilter3 = false;
                    break;
                }

                case GametaCollectionKinds.Flowers:
                {
                    Filter1Options.Add(new(FilterAnyKey, _text.Get("UI.Compendium.Filter.AnyFlower"), cards.Count));
                    foreach (var g in cards.GroupBy(c => c.Entry.SearchKeywords).Where(g => !string.IsNullOrWhiteSpace(g.Key)))
                    {
                        Filter1Options.Add(new(g.Key, g.Key, g.Count()));
                    }
                    SelectedFilter1 = Filter1Options[0];
                    HasFilter1 = Filter1Options.Count > 1;

                    Filter2Options.Add(new(FilterAnyKey, _text.Get("UI.Compendium.Filter.AnyColorFamily"), cards.Count));
                    var colorMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    foreach (var card in cards)
                    {
                        if (card.Entry.ColorTags is null) continue;
                        foreach (string col in card.Entry.ColorTags)
                        {
                            colorMap[col] = colorMap.GetValueOrDefault(col) + 1;
                        }
                    }
                    foreach (var kv in colorMap.OrderByDescending(k => k.Value))
                    {
                        Filter2Options.Add(new(kv.Key, kv.Key, kv.Value));
                    }
                    SelectedFilter2 = Filter2Options[0];
                    HasFilter2 = Filter2Options.Count > 1;
                    HasFilter3 = false;
                    break;
                }

                case GametaCollectionKinds.Trees:
                {
                    Filter1Options.Add(new(FilterAnyKey, _text.Get("UI.Compendium.Filter.AnyType"), cards.Count));
                    foreach (var g in cards.GroupBy(c => c.GroupName))
                    {
                        Filter1Options.Add(new(g.Key, g.Key, g.Count()));
                    }
                    SelectedFilter1 = Filter1Options[0];
                    HasFilter1 = Filter1Options.Count > 2;
                    HasFilter2 = false;
                    HasFilter3 = false;
                    break;
                }

                case GametaCollectionKinds.Furniture:
                {
                    Filter1Options.Add(new(FilterAnyKey, _text.Get("UI.Compendium.Filter.AllFurniture"), cards.Count));
                    foreach (var g in cards.GroupBy(c => c.GroupName))
                    {
                        Filter1Options.Add(new(g.Key, g.Key, g.Count()));
                    }
                    SelectedFilter1 = Filter1Options[0];
                    HasFilter1 = Filter1Options.Count > 1;

                    Filter2Options.Add(new(FilterAnyKey, _text.Get("UI.Compendium.Filter.AnySource"), cards.Count));
                    Filter2Options.Add(new("craft", _text.Get("UI.Compendium.Filter.Craft"), cards.Count(c => c.Entry.AcquireWay == "craft")));
                    Filter2Options.Add(new("buy", _text.Get("UI.Compendium.Filter.Buy"), cards.Count(c => c.Entry.AcquireWay == "buy")));
                    Filter2Options.Add(new("other", _text.Get("UI.Compendium.Filter.Other"), cards.Count(c => c.Entry.AcquireWay == "other")));
                    SelectedFilter2 = Filter2Options[0];
                    HasFilter2 = true;

                    Filter3Options.Add(new(FilterAnyKey, _text.Get("UI.Compendium.Filter.AnyColor"), cards.Count));
                    var colorMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    foreach (var card in cards)
                    {
                        if (card.Entry.ColorTags is null) continue;
                        foreach (string col in card.Entry.ColorTags)
                            colorMap[col] = colorMap.GetValueOrDefault(col) + 1;
                    }
                    foreach (var kv in colorMap.OrderByDescending(k => k.Value))
                    {
                        Filter3Options.Add(new(kv.Key, kv.Key, kv.Value));
                    }
                    SelectedFilter3 = Filter3Options[0];
                    HasFilter3 = Filter3Options.Count > 1;
                    break;
                }

                case GametaCollectionKinds.Clothes:
                {
                    Filter1Options.Add(new(FilterAnyKey, _text.Get("UI.Compendium.Filter.AllClothes"), cards.Count));
                    foreach (var g in cards.GroupBy(c => c.GroupName))
                    {
                        Filter1Options.Add(new(g.Key, g.Key, g.Count()));
                    }
                    SelectedFilter1 = Filter1Options[0];
                    HasFilter1 = Filter1Options.Count > 1;

                    Filter2Options.Add(new(FilterAnyKey, _text.Get("UI.Compendium.Filter.AnyQuality"), cards.Count));
                    string[] qOrder = ["prismatic", "gold", "purple", "blue", "grey"];
                    foreach (string qt in qOrder)
                    {
                        int cnt = cards.Count(c => c.QualityTag == qt);
                        if (cnt > 0)
                        {
                            string qName = cards.First(c => c.QualityTag == qt).QualityLabel;
                            Filter2Options.Add(new(qt, qName, cnt));
                        }
                    }
                    SelectedFilter2 = Filter2Options[0];
                    HasFilter2 = Filter2Options.Count > 1;
                    HasFilter3 = false;

                    int nbCount = cards.Count(c => c.NeighborWearable);
                    ShowNeighborWearableToggle = nbCount > 0;
                    NeighborWearableLabel = _text.Get("UI.Compendium.NeighborWearableCount", ("count", nbCount));
                    break;
                }

                case GametaCollectionKinds.Outfits:
                {
                    Filter1Options.Add(new(FilterAnyKey, _text.Get("UI.Compendium.Filter.AnyQuality"), cards.Count));
                    string[] qOrder = ["prismatic", "gold", "purple", "blue", "grey"];
                    foreach (string qt in qOrder)
                    {
                        int cnt = cards.Count(c => c.QualityTag == qt);
                        if (cnt > 0)
                        {
                            string qName = cards.First(c => c.QualityTag == qt).QualityLabel;
                            Filter1Options.Add(new(qt, qName, cnt));
                        }
                    }
                    SelectedFilter1 = Filter1Options[0];
                    HasFilter1 = Filter1Options.Count > 1;
                    HasFilter2 = false;
                    HasFilter3 = false;
                    break;
                }

                default:
                    HasFilter1 = false;
                    HasFilter2 = false;
                    HasFilter3 = false;
                    break;
            }
            if (preserveSelection)
            {
                SelectedFilter1 = Filter1Options.FirstOrDefault(option => option.Key == firstKey) ?? Filter1Options.FirstOrDefault();
                SelectedFilter2 = Filter2Options.FirstOrDefault(option => option.Key == secondKey) ?? Filter2Options.FirstOrDefault();
                SelectedFilter3 = Filter3Options.FirstOrDefault(option => option.Key == thirdKey) ?? Filter3Options.FirstOrDefault();
                OnlyNeighborWearable = onlyNeighborWearable;
            }
        }
        finally
        {
            _suppressFilterEvents = false;
        }
    }

    private void ApplyFiltersAndPagination(bool resetPage)
    {
        if (!_loadedCards.TryGetValue(SelectedKind, out var cards))
        {
            VisibleSections.Clear();
            IsEmpty = !IsLoading;
            HasPagination = false;
            return;
        }

        if (resetPage) CurrentPage = 1;

        string query = SearchText?.Trim() ?? string.Empty;
        string f1 = SelectedFilter1?.Key ?? FilterAnyKey;
        string f2 = SelectedFilter2?.Key ?? FilterAnyKey;
        string f3 = SelectedFilter3?.Key ?? FilterAnyKey;

        HasActiveFilters = !string.IsNullOrEmpty(query)
            || StatusFilter != StatusAll
            || f1 != FilterAnyKey
            || f2 != FilterAnyKey
            || f3 != FilterAnyKey
            || OnlyNeighborWearable;

        IEnumerable<CollectionItemCardViewModel> seq = cards;

        if (StatusFilter == StatusUncollected)
            seq = seq.Where(c => !c.IsCollected);
        else if (StatusFilter == StatusCollected)
            seq = seq.Where(c => c.IsCollected);

        switch (SelectedKind)
        {
            case GametaCollectionKinds.Fish:
            case GametaCollectionKinds.Bugs:
            case GametaCollectionKinds.ShoreCreatures:
                if (f1 != FilterAnyKey)
                    seq = seq.Where(c => string.Equals(c.TimeLabel, f1, StringComparison.OrdinalIgnoreCase));
                if (f2 == "spring") seq = seq.Where(c => c.SpringOn);
                else if (f2 == "summer") seq = seq.Where(c => c.SummerOn);
                else if (f2 == "autumn") seq = seq.Where(c => c.AutumnOn);
                else if (f2 == "winter") seq = seq.Where(c => c.WinterOn);
                if (f3 != FilterAnyKey)
                    seq = seq.Where(c => string.Equals(c.GroupName, f3, StringComparison.OrdinalIgnoreCase));
                break;

            case GametaCollectionKinds.Crops:
                if (f1 != FilterAnyKey && int.TryParse(f1, out int hCount))
                    seq = seq.Where(c => c.Entry.HarvestCount == hCount);
                break;

            case GametaCollectionKinds.Flowers:
                if (f1 != FilterAnyKey)
                    seq = seq.Where(c => string.Equals(c.Entry.SearchKeywords, f1, StringComparison.OrdinalIgnoreCase));
                if (f2 != FilterAnyKey)
                    seq = seq.Where(c => c.Entry.ColorTags?.Contains(f2, StringComparer.OrdinalIgnoreCase) == true);
                break;

            case GametaCollectionKinds.Trees:
                if (f1 != FilterAnyKey)
                    seq = seq.Where(c => string.Equals(c.GroupName, f1, StringComparison.OrdinalIgnoreCase));
                break;

            case GametaCollectionKinds.Furniture:
                if (f1 != FilterAnyKey)
                    seq = seq.Where(c => string.Equals(c.GroupName, f1, StringComparison.OrdinalIgnoreCase));
                if (f2 != FilterAnyKey)
                    seq = seq.Where(c => string.Equals(c.Entry.AcquireWay, f2, StringComparison.OrdinalIgnoreCase));
                if (f3 != FilterAnyKey)
                    seq = seq.Where(c => c.Entry.ColorTags?.Contains(f3, StringComparer.OrdinalIgnoreCase) == true);
                break;

            case GametaCollectionKinds.Clothes:
                if (f1 != FilterAnyKey)
                    seq = seq.Where(c => string.Equals(c.GroupName, f1, StringComparison.OrdinalIgnoreCase));
                if (f2 != FilterAnyKey)
                    seq = seq.Where(c => string.Equals(c.QualityTag, f2, StringComparison.OrdinalIgnoreCase));
                if (OnlyNeighborWearable)
                    seq = seq.Where(c => c.NeighborWearable);
                break;

            case GametaCollectionKinds.Outfits:
                if (f1 != FilterAnyKey)
                    seq = seq.Where(c => string.Equals(c.QualityTag, f1, StringComparison.OrdinalIgnoreCase));
                break;
        }

        if (!string.IsNullOrEmpty(query))
        {
            seq = seq.Where(c =>
                c.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || c.GroupName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || c.Subtitle.Contains(query, StringComparison.OrdinalIgnoreCase)
                || c.CatalogNo.Contains(query, StringComparison.OrdinalIgnoreCase)
                || c.Entry.SearchKeywords.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        var filtered = seq.ToList();
        TotalFilteredCount = filtered.Count;
        TotalPages = Math.Max(1, (int)Math.Ceiling(filtered.Count / (double)PageSize));
        if (CurrentPage > TotalPages) CurrentPage = TotalPages;
        if (CurrentPage < 1) CurrentPage = 1;

        HasPagination = TotalPages > 1;
        CanPrevPage = CurrentPage > 1;
        CanNextPage = CurrentPage < TotalPages;
        PageSummary = _text.Get("UI.Compendium.PageSummary", ("page", CurrentPage), ("pages", TotalPages), ("total", TotalFilteredCount));

        var pageSlice = filtered.Skip((CurrentPage - 1) * PageSize).Take(PageSize).ToList();

        // 按原始分组顺序折叠成 Section（与 Gameta.gg 页面结构一致）
        var sections = new List<CollectionSectionViewModel>();
        var groupStats = cards
            .GroupBy(c => c.GroupName)
            .ToDictionary(g => g.Key, g => (Total: g.Count(), Collected: g.Count(x => x.IsCollected)), StringComparer.OrdinalIgnoreCase);

        foreach (var grp in pageSlice.GroupBy(c => c.GroupName))
        {
            var first = grp.First();
            (int totalInGroup, int collectedInGroup) = groupStats.TryGetValue(grp.Key, out var s)
                ? s
                : (grp.Count(), grp.Count(x => x.IsCollected));
            sections.Add(new CollectionSectionViewModel
            {
                Key = first.GroupKey,
                Title = grp.Key,
                IconURL = first.GroupIconURL,
                TotalInGroup = totalInGroup,
                CollectedInGroup = collectedInGroup,
                Items = grp.ToList()
            });
        }

        VisibleSections.ReplaceRange(sections);
        IsEmpty = !IsLoading && sections.Count == 0;
    }

    private void UpdateProgressCounters()
    {
        if (!_loadedCards.TryGetValue(SelectedKind, out var cards))
        {
            ProgressSummary = _text.Get("UI.Compendium.Progress");
            ProgressPercent = 0;
            return;
        }

        int total = cards.Count;
        int collected = cards.Count(c => c.IsCollected);
        ProgressSummary = _text.Get("UI.Compendium.ProgressCount", ("collected", collected), ("total", total));
        ProgressPercent = total > 0 ? Math.Round(collected * 100.0 / total, 1) : 0;
    }

    private void UpdateSubTabSelection()
    {
        foreach (var tab in SubTabs)
            tab.IsSelected = string.Equals(tab.Kind, SelectedKind, StringComparison.OrdinalIgnoreCase);
    }

    private void UpdateSubTabCounts()
    {
        foreach (var tab in SubTabs)
        {
            if (_loadedCards.TryGetValue(tab.Kind, out var cards))
            {
                tab.TotalCount = cards.Count;
                tab.CollectedCount = cards.Count(c => c.IsCollected);
            }
        }
    }

    private async Task DebounceSearchAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(150, ct);
            if (!ct.IsCancellationRequested)
                ApplyFiltersAndPagination(resetPage: true);
        }
        catch (OperationCanceledException)
        {
        }
    }

    partial void OnSelectedFilter1Changed(CollectionFilterOptionViewModel? value)
    {
        if (!_suppressFilterEvents) ApplyFiltersAndPagination(resetPage: true);
    }

    partial void OnSelectedFilter2Changed(CollectionFilterOptionViewModel? value)
    {
        if (!_suppressFilterEvents) ApplyFiltersAndPagination(resetPage: true);
    }

    partial void OnSelectedFilter3Changed(CollectionFilterOptionViewModel? value)
    {
        if (!_suppressFilterEvents) ApplyFiltersAndPagination(resetPage: true);
    }

    private string GetSearchPlaceholder(string kind) => kind switch
    {
        GametaCollectionKinds.Fish => _text.Get("UI.Compendium.Search.Fish"),
        GametaCollectionKinds.Bugs => _text.Get("UI.Compendium.Search.Bugs"),
        GametaCollectionKinds.ShoreCreatures => _text.Get("UI.Compendium.Search.Shore"),
        GametaCollectionKinds.Crops => _text.Get("UI.Compendium.Search.Crops"),
        GametaCollectionKinds.Flowers => _text.Get("UI.Compendium.Search.Flowers"),
        GametaCollectionKinds.Trees => _text.Get("UI.Compendium.Search.Trees"),
        GametaCollectionKinds.Furniture => _text.Get("UI.Compendium.Search.Furniture"),
        GametaCollectionKinds.Clothes => _text.Get("UI.Compendium.Search.Clothes"),
        GametaCollectionKinds.Outfits => _text.Get("UI.Compendium.Search.Outfits"),
        GametaCollectionKinds.Materials => _text.Get("UI.Compendium.Search.Materials"),
        _ => _text.Get("UI.Compendium.Search.Default")
    };
}
