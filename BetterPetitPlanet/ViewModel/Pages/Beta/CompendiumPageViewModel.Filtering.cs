using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.ViewModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using BetterPetitPlanet.Core.DataSources.Contracts;
using BetterPetitPlanet.Core.DataSources.Gameta;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public sealed partial class CompendiumPageViewModel
{
    private void RebuildDynamicFilters(string kind, List<CollectionItemCardViewModel> cards)
    {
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
                    Filter1Options.Add(new(FilterAnyKey, "任意时间", cards.Count));
                    foreach (var g in cards.Where(c => !string.IsNullOrWhiteSpace(c.TimeLabel))
                        .GroupBy(c => c.TimeLabel).OrderByDescending(g => g.Count()))
                    {
                        Filter1Options.Add(new(g.Key, g.Key, g.Count()));
                    }
                    SelectedFilter1 = Filter1Options[0];
                    HasFilter1 = Filter1Options.Count > 1;

                    // 筛选 2：季节
                    Filter2Options.Add(new(FilterAnyKey, "任意季节", cards.Count));
                    Filter2Options.Add(new("spring", "春季", cards.Count(c => c.SpringOn)));
                    Filter2Options.Add(new("summer", "夏季", cards.Count(c => c.SummerOn)));
                    Filter2Options.Add(new("autumn", "秋季", cards.Count(c => c.AutumnOn)));
                    Filter2Options.Add(new("winter", "冬季", cards.Count(c => c.WinterOn)));
                    SelectedFilter2 = Filter2Options[0];
                    HasFilter2 = true;

                    // 筛选 3：栖息地点
                    Filter3Options.Add(new(FilterAnyKey, "任意地点", cards.Count));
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
                    Filter1Options.Add(new(FilterAnyKey, "任意采摘次数", cards.Count));
                    foreach (var g in cards.GroupBy(c => c.Entry.HarvestCount).OrderBy(g => g.Key))
                    {
                        Filter1Options.Add(new(g.Key.ToString(), $"{g.Key}次采摘", g.Count()));
                    }
                    SelectedFilter1 = Filter1Options[0];
                    HasFilter1 = Filter1Options.Count > 1;
                    HasFilter2 = false;
                    HasFilter3 = false;
                    break;
                }

                case GametaCollectionKinds.Flowers:
                {
                    Filter1Options.Add(new(FilterAnyKey, "任意花种", cards.Count));
                    foreach (var g in cards.GroupBy(c => c.Entry.SearchKeywords).Where(g => !string.IsNullOrWhiteSpace(g.Key)))
                    {
                        Filter1Options.Add(new(g.Key, g.Key, g.Count()));
                    }
                    SelectedFilter1 = Filter1Options[0];
                    HasFilter1 = Filter1Options.Count > 1;

                    Filter2Options.Add(new(FilterAnyKey, "任意色系", cards.Count));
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
                    Filter1Options.Add(new(FilterAnyKey, "任意类型", cards.Count));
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
                    Filter1Options.Add(new(FilterAnyKey, "全部家具", cards.Count));
                    foreach (var g in cards.GroupBy(c => c.GroupName))
                    {
                        Filter1Options.Add(new(g.Key, g.Key, g.Count()));
                    }
                    SelectedFilter1 = Filter1Options[0];
                    HasFilter1 = Filter1Options.Count > 1;

                    Filter2Options.Add(new(FilterAnyKey, "任意获取方式", cards.Count));
                    Filter2Options.Add(new("craft", "手工制作", cards.Count(c => c.Entry.AcquireWay == "craft")));
                    Filter2Options.Add(new("buy", "商店购买", cards.Count(c => c.Entry.AcquireWay == "buy")));
                    Filter2Options.Add(new("other", "其他途径", cards.Count(c => c.Entry.AcquireWay == "other")));
                    SelectedFilter2 = Filter2Options[0];
                    HasFilter2 = true;

                    Filter3Options.Add(new(FilterAnyKey, "任意颜色", cards.Count));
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
                    Filter1Options.Add(new(FilterAnyKey, "全部服装", cards.Count));
                    foreach (var g in cards.GroupBy(c => c.GroupName))
                    {
                        Filter1Options.Add(new(g.Key, g.Key, g.Count()));
                    }
                    SelectedFilter1 = Filter1Options[0];
                    HasFilter1 = Filter1Options.Count > 1;

                    Filter2Options.Add(new(FilterAnyKey, "任意品质", cards.Count));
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
                    NeighborWearableLabel = $"友邻也能穿 ({nbCount})";
                    break;
                }

                case GametaCollectionKinds.Outfits:
                {
                    Filter1Options.Add(new(FilterAnyKey, "任意品质", cards.Count));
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
        PageSummary = $"第 {CurrentPage} / {TotalPages} 页（共 {TotalFilteredCount} 项）";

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
            ProgressSummary = "已获得 0 / 0";
            ProgressPercent = 0;
            return;
        }

        int total = cards.Count;
        int collected = cards.Count(c => c.IsCollected);
        ProgressSummary = $"已获得 {collected} / {total}";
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

    private static string GetSearchPlaceholder(string kind) => kind switch
    {
        GametaCollectionKinds.Fish => "搜索鱼类名称、编号或栖息地…",
        GametaCollectionKinds.Bugs => "搜索虫类名称、编号或栖息地…",
        GametaCollectionKinds.ShoreCreatures => "搜索海滨生物名称或编号…",
        GametaCollectionKinds.Crops => "查找作物名称…",
        GametaCollectionKinds.Flowers => "搜索鲜花名称或颜色…",
        GametaCollectionKinds.Trees => "搜索树木、果实或地区…",
        GametaCollectionKinds.Furniture => "搜索家具名称、分类或颜色…",
        GametaCollectionKinds.Clothes => "搜索服装单品、风格或来源…",
        GametaCollectionKinds.Outfits => "搜索套装或包含单品…",
        GametaCollectionKinds.Materials => "搜索材料名称或获取方式…",
        _ => "搜索图鉴…"
    };
}
