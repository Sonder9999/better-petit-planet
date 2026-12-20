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
    private sealed record FilterOptions(List<CollectionFilterOptionViewModel> First,
        List<CollectionFilterOptionViewModel> Second, List<CollectionFilterOptionViewModel> Third,
        bool ShowFirst, bool ShowSecond, bool ShowThird, int Wearable);

    private static FilterOptions BuildFilters(string kind, List<CollectionItemCardViewModel> cards)
    {
        List<CollectionFilterOptionViewModel> first = [], second = [], third = [];
        bool showFirst, showSecond, showThird;
        int wearable = 0;
        switch (kind)
        {
            case GametaCollectionKinds.Fish:
            case GametaCollectionKinds.Bugs:
            case GametaCollectionKinds.ShoreCreatures:
            {
                // 筛选 1：时间
                first.Add(new(FilterAnyKey, "任意时间", cards.Count));
                foreach (var g in cards.Where(c => !string.IsNullOrWhiteSpace(c.TimeLabel))
                    .GroupBy(c => c.TimeLabel).OrderByDescending(g => g.Count()))
                {
                    first.Add(new(g.Key, g.Key, g.Count()));
                }
                showFirst = first.Count > 1;

                // 筛选 2：季节
                second.Add(new(FilterAnyKey, "任意季节", cards.Count));
                second.Add(new("spring", "春季", cards.Count(c => c.SpringOn)));
                second.Add(new("summer", "夏季", cards.Count(c => c.SummerOn)));
                second.Add(new("autumn", "秋季", cards.Count(c => c.AutumnOn)));
                second.Add(new("winter", "冬季", cards.Count(c => c.WinterOn)));
                showSecond = true;

                // 筛选 3：栖息地点
                third.Add(new(FilterAnyKey, "任意地点", cards.Count));
                foreach (var g in cards.GroupBy(c => c.GroupName))
                {
                    third.Add(new(g.Key, g.Key, g.Count()));
                }
                showThird = third.Count > 2;
                break;
            }

            case GametaCollectionKinds.Crops:
            {
                first.Add(new(FilterAnyKey, "任意采摘次数", cards.Count));
                foreach (var g in cards.GroupBy(c => c.Entry.HarvestCount).OrderBy(g => g.Key))
                {
                    first.Add(new(g.Key.ToString(), $"{g.Key}次采摘", g.Count()));
                }
                showFirst = first.Count > 1;
                showSecond = false;
                showThird = false;
                break;
            }

            case GametaCollectionKinds.Flowers:
            {
                first.Add(new(FilterAnyKey, "任意花种", cards.Count));
                foreach (var g in cards.GroupBy(c => c.Entry.SearchKeywords).Where(g => !string.IsNullOrWhiteSpace(g.Key)))
                {
                    first.Add(new(g.Key, g.Key, g.Count()));
                }
                showFirst = first.Count > 1;

                second.Add(new(FilterAnyKey, "任意色系", cards.Count));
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
                    second.Add(new(kv.Key, kv.Key, kv.Value));
                }
                showSecond = second.Count > 1;
                showThird = false;
                break;
            }

            case GametaCollectionKinds.Trees:
            {
                first.Add(new(FilterAnyKey, "任意类型", cards.Count));
                foreach (var g in cards.GroupBy(c => c.GroupName))
                {
                    first.Add(new(g.Key, g.Key, g.Count()));
                }
                showFirst = first.Count > 2;
                showSecond = false;
                showThird = false;
                break;
            }

            case GametaCollectionKinds.Furniture:
            {
                first.Add(new(FilterAnyKey, "全部家具", cards.Count));
                foreach (var g in cards.GroupBy(c => c.GroupName))
                {
                    first.Add(new(g.Key, g.Key, g.Count()));
                }
                showFirst = first.Count > 1;

                second.Add(new(FilterAnyKey, "任意获取方式", cards.Count));
                second.Add(new("craft", "手工制作", cards.Count(c => c.Entry.AcquireWay == "craft")));
                second.Add(new("buy", "商店购买", cards.Count(c => c.Entry.AcquireWay == "buy")));
                second.Add(new("other", "其他途径", cards.Count(c => c.Entry.AcquireWay == "other")));
                showSecond = true;

                third.Add(new(FilterAnyKey, "任意颜色", cards.Count));
                var colorMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var card in cards)
                {
                    if (card.Entry.ColorTags is null) continue;
                    foreach (string col in card.Entry.ColorTags)
                        colorMap[col] = colorMap.GetValueOrDefault(col) + 1;
                }
                foreach (var kv in colorMap.OrderByDescending(k => k.Value))
                {
                    third.Add(new(kv.Key, kv.Key, kv.Value));
                }
                showThird = third.Count > 1;
                break;
            }

            case GametaCollectionKinds.Clothes:
            {
                first.Add(new(FilterAnyKey, "全部服装", cards.Count));
                foreach (var g in cards.GroupBy(c => c.GroupName))
                {
                    first.Add(new(g.Key, g.Key, g.Count()));
                }
                showFirst = first.Count > 1;

                second.Add(new(FilterAnyKey, "任意品质", cards.Count));
                string[] qOrder = ["prismatic", "gold", "purple", "blue", "grey"];
                foreach (string qt in qOrder)
                {
                    int cnt = cards.Count(c => c.QualityTag == qt);
                    if (cnt > 0)
                    {
                        string qName = cards.First(c => c.QualityTag == qt).QualityLabel;
                        second.Add(new(qt, qName, cnt));
                    }
                }
                showSecond = second.Count > 1;
                showThird = false;

                wearable = cards.Count(c => c.NeighborWearable);
                break;
            }

            case GametaCollectionKinds.Outfits:
            {
                first.Add(new(FilterAnyKey, "任意品质", cards.Count));
                string[] qOrder = ["prismatic", "gold", "purple", "blue", "grey"];
                foreach (string qt in qOrder)
                {
                    int cnt = cards.Count(c => c.QualityTag == qt);
                    if (cnt > 0)
                    {
                        string qName = cards.First(c => c.QualityTag == qt).QualityLabel;
                        first.Add(new(qt, qName, cnt));
                    }
                }
                showFirst = first.Count > 1;
                showSecond = false;
                showThird = false;
                break;
            }

            default:
                showFirst = false;
                showSecond = false;
                showThird = false;
                break;
        }
        return new(first, second, third, showFirst, showSecond, showThird, wearable);
    }

    private void PublishFilters(FilterOptions options)
    {
        _suppressFilterEvents = true;
        try
        {
            Filter1Options.ReplaceRange(options.First);
            Filter2Options.ReplaceRange(options.Second);
            Filter3Options.ReplaceRange(options.Third);
            SelectedFilter1 = options.First.FirstOrDefault();
            SelectedFilter2 = options.Second.FirstOrDefault();
            SelectedFilter3 = options.Third.FirstOrDefault();
            HasFilter1 = options.ShowFirst;
            HasFilter2 = options.ShowSecond;
            HasFilter3 = options.ShowThird;
            OnlyNeighborWearable = false;
            ShowNeighborWearableToggle = options.Wearable > 0;
            NeighborWearableLabel = $"友邻也能穿 ({options.Wearable})";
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

        PublishPage(BuildPage(cards, SelectedKind, SearchText?.Trim() ?? string.Empty, StatusFilter, resetPage ? 1 : CurrentPage,
            SelectedFilter1?.Key ?? FilterAnyKey, SelectedFilter2?.Key ?? FilterAnyKey,
            SelectedFilter3?.Key ?? FilterAnyKey, OnlyNeighborWearable));
    }

    private sealed record CatalogPage(int Count, int Page, int Pages, bool Active, List<CollectionSectionViewModel> Sections);

    private static CatalogPage BuildPage(List<CollectionItemCardViewModel> cards, string kind, string query, string status,
        int page, string f1 = FilterAnyKey, string f2 = FilterAnyKey, string f3 = FilterAnyKey, bool wearable = false)
    {
        bool active = query.Length > 0 || status != StatusAll || f1 != FilterAnyKey
            || f2 != FilterAnyKey || f3 != FilterAnyKey || wearable;

        IEnumerable<CollectionItemCardViewModel> seq = cards;

        if (status == StatusUncollected)
            seq = seq.Where(c => !c.IsCollected);
        else if (status == StatusCollected)
            seq = seq.Where(c => c.IsCollected);

        switch (kind)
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
                if (wearable)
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
        int pages = Math.Max(1, (int)Math.Ceiling(filtered.Count / (double)PageSize));
        page = Math.Clamp(page, 1, pages);
        var pageSlice = filtered.Skip((page - 1) * PageSize).Take(PageSize).ToList();

        // 按原始分组顺序折叠成 Section（与 Gameta.gg 页面结构一致）
        var sections = new List<CollectionSectionViewModel>();
        var groupStats = cards
            .GroupBy(c => c.GroupName, StringComparer.OrdinalIgnoreCase)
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

        return new(filtered.Count, page, pages, active, sections);
    }

    private void PublishPage(CatalogPage result)
    {
        HasActiveFilters = result.Active;
        TotalFilteredCount = result.Count;
        TotalPages = result.Pages;
        CurrentPage = result.Page;
        HasPagination = TotalPages > 1;
        CanPrevPage = CurrentPage > 1;
        CanNextPage = CurrentPage < TotalPages;
        PageSummary = $"第 {CurrentPage} / {TotalPages} 页（共 {TotalFilteredCount} 项）";

        VisibleSections.ReplaceRange(result.Sections);
        IsEmpty = result.Sections.Count == 0;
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
