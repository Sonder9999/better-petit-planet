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
using BetterPetitPlanet.Core.DataSources.Contracts;
using BetterPetitPlanet.Core.DataSources.Gameta;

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
    public RangeObservableCollection<StarseaZoneTabViewModel> ZoneTabs { get; } = [];
    public RangeObservableCollection<StarseaIsletItemViewModel> CurrentIslets { get; } = [];
    public RangeObservableCollection<StarseaBadgeItemViewModel> SelectedSpecialties { get; } = [];
    public RangeObservableCollection<StarseaCreatureGroupViewModel> SelectedCreatureGroups { get; } = [];

    [ObservableProperty]
    private GametaStarseaZone? _selectedZone;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedIsletOpenTimingText))]
    private GametaStarseaIslet? _selectedIslet;

    public string SelectedIsletOpenTimingText => SelectedIslet?.OpenTiming switch
    {
        "Wiki.Starsea.FirstTrip" => "第一次旅行起",
        "Wiki.Starsea.Later" => "后续星海旅行解锁",
        null => string.Empty,
        var text => text
    };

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
    [NotifyCanExecuteChangedFor(nameof(SyncCommand))]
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
            mainWindowViewModel is not null ? (Action<string>)(key => mainWindowViewModel.NavigateByKeyCommand.Execute(key)) : null)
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

    private async Task LoadCatalogAsync(bool forceRefresh, CancellationToken ct = default)
    {
        if (IsLoading) return;
        IsLoading = true;
        SyncSummary = forceRefresh ? "正在同步数据…" : "正在读取数据…";
        try
        {
            var catalog = await Task.Run(() => _wikiService.GetStarseaZonesAsync(forceRefresh, ct), ct);
            SyncSummary = "正在整理星域…";
            var hideCommon = DisplaySettings.HideCommonIsletItems;
            var hideCollected = DisplaySettings.HideCollectedIsletItems;
            var (tabs, items, badges) = await Task.Run(() =>
            {
                var zones = catalog.Zones.Select(z => new StarseaZoneTabViewModel { Zone = z }).ToList();
                var islets = BuildIslets(zones.FirstOrDefault()?.Zone, hideCommon);
                return (zones, islets, BuildBadges(islets.FirstOrDefault()?.Islet, hideCollected, hideCommon));
            }, ct);
            ct.ThrowIfCancellationRequested();
            ZoneTabs.ReplaceRange(tabs);
            PublishZone(tabs.FirstOrDefault(), items, badges);
            SyncSummary = $"{(catalog.FromCache ? "本地缓存" : "已同步")} · {catalog.Zones.Count} 星域 · {catalog.UpdatedAt.ToLocalTime():HH:mm}";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            SyncSummary = "已取消同步";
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
        PublishZone(tab, BuildIslets(tab.Zone, DisplaySettings.HideCommonIsletItems));
    }

    private List<StarseaIsletItemViewModel> BuildIslets(GametaStarseaZone? zone, bool hideCommon) =>
        zone?.Islets.Select(islet =>
        {
            var item = new StarseaIsletItemViewModel(islet, _unlockStore.IsIsletUnlocked(islet.Slug), OnIsletUnlockToggled);
            item.RefreshProgress(_unlockStore.IsItemCollected, hideCommon);
            return item;
        }).ToList() ?? [];

    private void PublishZone(StarseaZoneTabViewModel? tab, List<StarseaIsletItemViewModel> items, Badges? badges = null)
    {
        foreach (var z in ZoneTabs) z.IsSelected = ReferenceEquals(z, tab);
        SelectedZone = tab?.Zone;
        CurrentIslets.ReplaceRange(items);
        IsDetailOpen = false;
        IsRightPanelPreviewOpen = false;
        SetSelectedIsletCore(CurrentIslets.FirstOrDefault()?.Islet, badges);
        OnPropertyChanged(nameof(ZoneUnlockedLabel));
        OnPropertyChanged(nameof(HasMultipleIslets));
    }

    [RelayCommand]
    private void OpenCompendium()
    {
        _navigateAction?.Invoke("Compendium");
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

    private bool CanSync() => !IsLoading;

    [RelayCommand(CanExecute = nameof(CanSync))]
    private async Task SyncAsync(CancellationToken ct)
    {
        if (IsSyncing || IsLoading) return;
        IsSyncing = true;
        try
        {
            await LoadCatalogAsync(forceRefresh: true, ct);
        }
        finally
        {
            IsSyncing = false;
        }
    }
}
