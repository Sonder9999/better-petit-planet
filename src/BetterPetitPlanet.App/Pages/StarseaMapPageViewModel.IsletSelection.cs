using System.Collections.ObjectModel;
using BetterPetitPlanet.Integrations.Contracts;
using BetterPetitPlanet.Integrations.Gameta;

namespace BetterPetitPlanet.App.Pages;

public partial class StarseaMapPageViewModel
{
    /// <summary>
    /// 点击地图上的星屿图标：不直接跳转界面，而是在右侧面板就地展示该星屿预览。
    /// </summary>
    [RelayCommand]
    private void PreviewIslet(GametaStarseaIslet? islet)
    {
        if (islet is null) return;
        IsConfigPreviewMode = false;
        SetSelectedIsletCore(islet);
        IsRightPanelPreviewOpen = true;
        IsDetailOpen = false;
    }

    [RelayCommand]
    private void PreviewIsletItem(StarseaIsletItemViewModel? item)
    {
        if (item is not null)
        {
            PreviewIslet(item.Islet);
        }
    }

    [RelayCommand]
    private void CloseRightPreview()
    {
        IsRightPanelPreviewOpen = false;
    }

    [RelayCommand]
    private void OpenSelectedIsletDetail()
    {
        if (SelectedIslet is null) return;
        IsConfigPreviewMode = false;
        IsDetailOpen = true;
    }

    /// <summary>
    /// 直接打开星屿完整详情视图（用于详情页顶部胶囊栏、双击地图图标或右侧预览「展开完整详情」）。
    /// </summary>
    [RelayCommand]
    private void SelectIslet(GametaStarseaIslet? islet)
    {
        if (islet is null) return;
        SetSelectedIsletCore(islet);
        IsDetailOpen = true;
    }

    [RelayCommand]
    private void SelectIsletItem(StarseaIsletItemViewModel? item)
    {
        if (item is not null)
        {
            IsConfigPreviewMode = false;
            SelectIslet(item.Islet);
        }
    }

    [RelayCommand]
    private void SelectPreviousIslet()
    {
        var prev = GetAdjacentIslet(-1);
        if (prev is null) return;
        SetSelectedIsletCore(prev);
    }

    [RelayCommand]
    private void SelectNextIslet()
    {
        var next = GetAdjacentIslet(1);
        if (next is null) return;
        SetSelectedIsletCore(next);
    }

    [RelayCommand]
    private void ToggleItemCollected(StarseaBadgeItemViewModel? badgeVm)
    {
        if (badgeVm is null || string.IsNullOrWhiteSpace(badgeVm.Name)) return;
        bool next = !_unlockStore.IsItemCollected(badgeVm.Name);
        _unlockStore.SetItemCollected(badgeVm.Name, next);
    }

    [RelayCommand]
    private void OpenDisplaySettings()
    {
        var sample = SelectedIslet ?? CurrentIslets.FirstOrDefault()?.Islet;
        if (sample is null) return;
        IsConfigPreviewMode = true;
        SelectIslet(sample);
    }

    [RelayCommand]
    private void CloseDetail()
    {
        IsConfigPreviewMode = false;
        IsDetailOpen = false;
    }

    partial void OnIsConfigPreviewModeChanged(bool value)
    {
        OnPropertyChanged(nameof(IsSpecialtiesSectionVisible));
        OnPropertyChanged(nameof(IsCreaturesSectionVisible));
        OnPropertyChanged(nameof(IsSkillsSectionVisible));
    }

    private void SetSelectedIsletCore(GametaStarseaIslet? islet)
    {
        SelectedIslet = islet;
        UpdateSelectedIsletHighlight();
        _suppressDetailUnlock = true;
        IsSelectedIsletUnlocked = islet is not null && _unlockStore.IsIsletUnlocked(islet.Slug);
        _suppressDetailUnlock = false;
        RebuildSelectedIsletBadges();
        NotifyAdjacentIsletLabels();
    }

    private void RefreshAllIsletProgress()
    {
        foreach (var item in CurrentIslets)
        {
            item.RefreshProgress(_unlockStore.IsItemCollected, DisplaySettings.HideCommonIsletItems);
        }
    }

    private void RebuildSelectedIsletBadges()
    {
        SelectedSpecialties.Clear();
        SelectedCreatureGroups.Clear();

        if (SelectedIslet is null)
        {
            SelectedIsletVisibleSpecialtyCount = 0;
            SelectedIsletVisibleCreatureCount = 0;
            SelectedIsletFilterSummary = string.Empty;
            return;
        }

        bool hideCollected = DisplaySettings.HideCollectedIsletItems;
        bool hideCommon = DisplaySettings.HideCommonIsletItems;

        var (visibleSpecs, hiddenSpecCollected, hiddenSpecCommon) =
            StarseaCompendiumHelper.FilterAndPrioritize(
                SelectedIslet.Specialties,
                _unlockStore.IsItemCollected,
                hideCollected,
                hideCommon);

        foreach (var spec in visibleSpecs)
        {
            SelectedSpecialties.Add(new StarseaBadgeItemViewModel(spec, _unlockStore.IsItemCollected(spec.Name), _text));
        }

        int visibleCreatures = 0;
        int hiddenCreatureCollected = 0;
        int hiddenCreatureCommon = 0;

        foreach (var group in SelectedIslet.CreatureGroups)
        {
            var (visibleItems, hCol, hCom) =
                StarseaCompendiumHelper.FilterAndPrioritize(
                    group.Items,
                    _unlockStore.IsItemCollected,
                    hideCollected,
                    hideCommon);

            hiddenCreatureCollected += hCol;
            hiddenCreatureCommon += hCom;

            if (visibleItems.Count == 0) continue;

            var col = new ObservableCollection<StarseaBadgeItemViewModel>();
            foreach (var item in visibleItems)
            {
                col.Add(new StarseaBadgeItemViewModel(item, _unlockStore.IsItemCollected(item.Name), _text));
            }
            visibleCreatures += col.Count;
            string categoryLabel = group.CategoryName switch
            {
                "Wiki.Starsea.Creatures" => _text.Get("Wiki.Starsea.Creatures"),
                "Wiki.Starsea.OtherCreatures" => _text.Get("Wiki.Starsea.OtherCreatures"),
                _ => group.CategoryName
            };
            SelectedCreatureGroups.Add(new StarseaCreatureGroupViewModel(categoryLabel, col, _text));
        }

        SelectedIsletVisibleSpecialtyCount = SelectedSpecialties.Count;
        SelectedIsletVisibleCreatureCount = visibleCreatures;

        var (uncollected, total) = StarseaCompendiumHelper.CountIsletProgress(
            SelectedIslet,
            _unlockStore.IsItemCollected,
            hideCommon);

        int totalHiddenCommon = hiddenSpecCommon + hiddenCreatureCommon;
        int totalHiddenCollected = hiddenSpecCollected + hiddenCreatureCollected;

        string summary = total == 0
            ? _text.Get("UI.Starsea.NoRecords")
            : uncollected > 0
                ? _text.Get("UI.Starsea.UncollectedCount", ("uncollected", uncollected), ("total", total))
                : _text.Get("UI.Starsea.AllCollected", ("total", total));

        if (totalHiddenCommon > 0)
        {
            summary += _text.Get("UI.Starsea.HiddenCommonCount", ("count", totalHiddenCommon));
        }
        if (totalHiddenCollected > 0)
        {
            summary += _text.Get("UI.Starsea.HiddenCollectedCount", ("count", totalHiddenCollected));
        }

        SelectedIsletFilterSummary = summary;
    }

    private int GetSelectedIsletIndex()
    {
        if (SelectedIslet is null || CurrentIslets.Count == 0) return -1;
        for (int i = 0; i < CurrentIslets.Count; i++)
        {
            if (string.Equals(CurrentIslets[i].Slug, SelectedIslet.Slug, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        return -1;
    }

    private GametaStarseaIslet? GetAdjacentIslet(int delta)
    {
        if (CurrentIslets.Count <= 1) return null;
        int idx = GetSelectedIsletIndex();
        if (idx < 0) return CurrentIslets[0].Islet;
        int nextIdx = (idx + delta + CurrentIslets.Count) % CurrentIslets.Count;
        return CurrentIslets[nextIdx].Islet;
    }

    private void NotifyAdjacentIsletLabels()
    {
        OnPropertyChanged(nameof(CurrentIsletPositionLabel));
        OnPropertyChanged(nameof(PrevIsletButtonLabel));
        OnPropertyChanged(nameof(NextIsletButtonLabel));
        OnPropertyChanged(nameof(HasMultipleIslets));
    }

    private void UpdateSelectedIsletHighlight()
    {
        string? slug = SelectedIslet?.Slug;
        foreach (var item in CurrentIslets)
        {
            item.IsSelected = !string.IsNullOrEmpty(slug)
                && string.Equals(item.Slug, slug, StringComparison.OrdinalIgnoreCase);
        }
    }

    partial void OnIsDetailOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(IsMapVisible));
    }
}
