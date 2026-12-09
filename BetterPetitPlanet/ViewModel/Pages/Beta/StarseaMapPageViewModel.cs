using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.DataSources.Contracts;
using BetterPetitPlanet.Core.DataSources.Gameta;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public partial class StarseaZoneTabViewModel : ObservableObject
{
    public required GametaStarseaZone Zone { get; init; }
    public string Name => Zone.Name;
    public string ShortName => Zone.ShortName;
    public string StationImageUrl => Zone.StationImageUrl;

    [ObservableProperty]
    private bool _isSelected;
}

public sealed partial class StarseaBadgeItemViewModel : ObservableObject
{
    public GametaStarseaAssetBadge Badge { get; }
    public string Name => Badge.Name;
    public string IconUrl => Badge.IconUrl;
    public int Rarity => Badge.Rarity;
    public bool IsCommonBasic { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ItemOpacity))]
    [NotifyPropertyChangedFor(nameof(StatusHint))]
    private bool _isCollected;

    public double ItemOpacity => IsCollected ? 0.42 : 1.0;

    public string StatusHint => IsCollected
        ? $"{Name}（已收录，点击可取消收录）"
        : $"{Name}（未收录，点击标记已收录）";

    public StarseaBadgeItemViewModel(GametaStarseaAssetBadge badge, bool isCollected)
    {
        Badge = badge;
        IsCommonBasic = StarseaCompendiumHelper.IsCommonBasicItem(badge.Name);
        _isCollected = isCollected;
    }
}

public sealed class StarseaCreatureGroupViewModel
{
    public string CategoryName { get; }
    public ObservableCollection<StarseaBadgeItemViewModel> Items { get; }
    public int UncollectedCount { get; }
    public string HeaderSummary => UncollectedCount > 0
        ? $"{CategoryName}（待收录 {UncollectedCount}/{Items.Count}）"
        : $"{CategoryName}（已全收录 {Items.Count}）";

    public StarseaCreatureGroupViewModel(string categoryName, ObservableCollection<StarseaBadgeItemViewModel> items)
    {
        CategoryName = categoryName;
        Items = items;
        UncollectedCount = items.Count(i => !i.IsCollected);
    }
}

public partial class StarseaIsletItemViewModel : ObservableObject
{
    private readonly Action<string, bool> _onUnlockToggled;
    private bool _suppressCallback;

    public GametaStarseaIslet Islet { get; }
    public string Slug => Islet.Slug;
    public string Name => Islet.Name;
    public string Style => Islet.Style;
    public string PinIconUrl => Islet.PinIconUrl;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _isUnlocked;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUncollected))]
    [NotifyPropertyChangedFor(nameof(ProgressBadgeText))]
    private int _uncollectedCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressBadgeText))]
    private int _trackableTotalCount;

    public bool HasUncollected => UncollectedCount > 0;

    public string ProgressBadgeText => TrackableTotalCount == 0
        ? string.Empty
        : (UncollectedCount > 0 ? $"缺 {UncollectedCount}" : "全收录");

    public StarseaIsletItemViewModel(
        GametaStarseaIslet islet,
        bool isUnlocked,
        Action<string, bool> onUnlockToggled)
    {
        Islet = islet;
        _isUnlocked = isUnlocked;
        _onUnlockToggled = onUnlockToggled;
    }

    public void RefreshProgress(Func<string, bool> isCollected, bool ignoreCommonBasic)
    {
        var (uncollected, total) = StarseaCompendiumHelper.CountIsletProgress(Islet, isCollected, ignoreCommonBasic);
        UncollectedCount = uncollected;
        TrackableTotalCount = total;
    }

    public void SyncUnlockedSilent(bool value)
    {
        if (IsUnlocked == value) return;
        _suppressCallback = true;
        IsUnlocked = value;
        _suppressCallback = false;
    }

    partial void OnIsUnlockedChanged(bool value)
    {
        if (!_suppressCallback)
        {
            _onUnlockToggled(Slug, value);
        }
    }
}

public partial class StarseaMapPageViewModel : ObservableObject
{
    private readonly IGametaRichWikiService _wikiService;
    private readonly WikiUnlockStore _unlockStore;
    private readonly Action<string>? _navigateAction;
    private bool _initialized;
    private bool _suppressDetailUnlock;

    public WikiDisplaySettingsStore DisplaySettings { get; }
    public ObservableCollection<StarseaZoneTabViewModel> ZoneTabs { get; } = [];
    public ObservableCollection<StarseaIsletItemViewModel> CurrentIslets { get; } = [];
    public ObservableCollection<StarseaBadgeItemViewModel> SelectedSpecialties { get; } = [];
    public ObservableCollection<StarseaCreatureGroupViewModel> SelectedCreatureGroups { get; } = [];

    [ObservableProperty]
    private GametaStarseaZone? _selectedZone;

    [ObservableProperty]
    private GametaStarseaIslet? _selectedIslet;

    [ObservableProperty]
    private bool _isDetailOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRightPanelZoneOverviewVisible))]
    private bool _isRightPanelPreviewOpen;

    [ObservableProperty]
    private bool _isConfigPreviewMode;

    [ObservableProperty]
    private bool _isSelectedIsletUnlocked;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _isSyncing;

    [ObservableProperty]
    private string _syncSummary = "等待加载...";

    [ObservableProperty]
    private string _selectedIsletFilterSummary = string.Empty;

    [ObservableProperty]
    private int _selectedIsletVisibleSpecialtyCount;

    [ObservableProperty]
    private int _selectedIsletVisibleCreatureCount;

    public bool IsMapVisible => !IsDetailOpen;
    public bool IsRightPanelZoneOverviewVisible => !IsRightPanelPreviewOpen;
    public string ZoneUnlockedLabel => $"已解锁 {CurrentIslets.Count(i => i.IsUnlocked)}/{CurrentIslets.Count}";

    public bool HasMultipleIslets => CurrentIslets.Count > 1;

    public string CurrentIsletPositionLabel
    {
        get
        {
            int idx = GetSelectedIsletIndex();
            return idx >= 0 && CurrentIslets.Count > 0 ? $"{idx + 1} / {CurrentIslets.Count}" : string.Empty;
        }
    }

    public string PrevIsletButtonLabel
    {
        get
        {
            var prev = GetAdjacentIslet(-1);
            return prev is null ? "← 上一座" : $"← 上一座：{prev.Name}";
        }
    }

    public string NextIsletButtonLabel
    {
        get
        {
            var next = GetAdjacentIslet(1);
            return next is null ? "下一座 →" : $"下一座：{next.Name} →";
        }
    }

    public bool IsSpecialtiesSectionVisible => IsConfigPreviewMode || DisplaySettings.ShowIsletSpecialties;
    public bool IsCreaturesSectionVisible => IsConfigPreviewMode || DisplaySettings.ShowIsletCreatures;
    public bool IsSkillsSectionVisible => IsConfigPreviewMode || DisplaySettings.ShowIsletSkills;

    public StarseaMapPageViewModel(
        IGametaRichWikiService wikiService,
        WikiUnlockStore unlockStore,
        WikiDisplaySettingsStore displaySettings,
        MainWindowViewModel? mainWindowViewModel = null)
        : this(
            wikiService,
            unlockStore,
            displaySettings,
            mainWindowViewModel is not null ? key => mainWindowViewModel.NavigateByKeyCommand.Execute(key) : null)
    {
    }

    internal StarseaMapPageViewModel(
        IGametaRichWikiService wikiService,
        WikiUnlockStore unlockStore,
        WikiDisplaySettingsStore displaySettings,
        Action<string>? navigateAction)
    {
        _wikiService = wikiService;
        _unlockStore = unlockStore;
        DisplaySettings = displaySettings;
        _navigateAction = navigateAction;

        DisplaySettings.PropertyChanged += (_, e) =>
        {
            OnPropertyChanged(nameof(IsSpecialtiesSectionVisible));
            OnPropertyChanged(nameof(IsCreaturesSectionVisible));
            OnPropertyChanged(nameof(IsSkillsSectionVisible));

            if (e.PropertyName is nameof(WikiDisplaySettingsStore.HideCollectedIsletItems)
                or nameof(WikiDisplaySettingsStore.HideCommonIsletItems))
            {
                RefreshAllIsletProgress();
                RebuildSelectedIsletBadges();
            }
        };

        _unlockStore.UnlockChanged += (kind, _, _) =>
        {
            if (string.Equals(kind, "item", StringComparison.OrdinalIgnoreCase))
            {
                RefreshAllIsletProgress();
                RebuildSelectedIsletBadges();
            }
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
            ZoneTabs.Clear();
            foreach (var z in catalog.Zones)
            {
                ZoneTabs.Add(new StarseaZoneTabViewModel { Zone = z });
            }

            SyncSummary = $"{(catalog.FromCache ? "本地缓存" : "已同步")} · {catalog.Zones.Count} 星域 · {catalog.UpdatedAt.ToLocalTime():HH:mm}";

            if (ZoneTabs.Count > 0)
            {
                SelectZone(ZoneTabs[0]);
            }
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

    private void OnIsletUnlockToggled(string slug, bool unlocked)
    {
        _unlockStore.SetIsletUnlocked(slug, unlocked);
        if (SelectedIslet is not null && string.Equals(SelectedIslet.Slug, slug, StringComparison.OrdinalIgnoreCase))
        {
            _suppressDetailUnlock = true;
            IsSelectedIsletUnlocked = unlocked;
            _suppressDetailUnlock = false;
        }
        OnPropertyChanged(nameof(ZoneUnlockedLabel));
    }

    partial void OnIsSelectedIsletUnlockedChanged(bool value)
    {
        if (_suppressDetailUnlock || SelectedIslet is null) return;
        string slug = SelectedIslet.Slug;
        _unlockStore.SetIsletUnlocked(slug, value);
        var item = CurrentIslets.FirstOrDefault(i => string.Equals(i.Slug, slug, StringComparison.OrdinalIgnoreCase));
        item?.SyncUnlockedSilent(value);
        OnPropertyChanged(nameof(ZoneUnlockedLabel));
    }

    [RelayCommand]
    private void SelectZone(StarseaZoneTabViewModel? tab)
    {
        if (tab is null) return;
        foreach (var z in ZoneTabs)
        {
            z.IsSelected = ReferenceEquals(z, tab);
        }

        SelectedZone = tab.Zone;
        CurrentIslets.Clear();
        foreach (var islet in tab.Zone.Islets)
        {
            var item = new StarseaIsletItemViewModel(
                islet,
                _unlockStore.IsIsletUnlocked(islet.Slug),
                OnIsletUnlockToggled);
            item.RefreshProgress(_unlockStore.IsItemCollected, DisplaySettings.HideCommonIsletItems);
            CurrentIslets.Add(item);
        }

        IsDetailOpen = false;
        IsRightPanelPreviewOpen = false;
        SetSelectedIsletCore(CurrentIslets.FirstOrDefault()?.Islet);
        OnPropertyChanged(nameof(ZoneUnlockedLabel));
        OnPropertyChanged(nameof(HasMultipleIslets));
    }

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
    private void OpenCompendium()
    {
        _navigateAction?.Invoke("Compendium");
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

    [RelayCommand]
    private void OpenGametaWeb()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "https://gameta.gg/petit-planet/zh-hans/starsea-map/",
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignored
        }
    }

    [RelayCommand]
    private async Task SyncAsync()
    {
        if (IsSyncing) return;
        IsSyncing = true;
        SyncSummary = "正在同步星海地图...";
        try
        {
            await LoadCatalogAsync(forceRefresh: true);
        }
        finally
        {
            IsSyncing = false;
        }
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
            SelectedSpecialties.Add(new StarseaBadgeItemViewModel(spec, _unlockStore.IsItemCollected(spec.Name)));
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
                col.Add(new StarseaBadgeItemViewModel(item, _unlockStore.IsItemCollected(item.Name)));
            }
            visibleCreatures += col.Count;
            SelectedCreatureGroups.Add(new StarseaCreatureGroupViewModel(group.CategoryName, col));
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
            ? "无特产/生物记录"
            : (uncollected > 0 ? $"待收录 {uncollected}/{total}" : $"已全部收录（{total} 项）");

        if (totalHiddenCommon > 0)
        {
            summary += $" · 已跳过 {totalHiddenCommon} 项常见基础物产";
        }
        if (totalHiddenCollected > 0)
        {
            summary += $" · 已隐藏 {totalHiddenCollected} 项已收录";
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
