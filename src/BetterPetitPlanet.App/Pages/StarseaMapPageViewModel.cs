using System.Collections.ObjectModel;
using System.Windows;
using BetterPetitPlanet.App.Infrastructure;
using BetterPetitPlanet.Integrations.Contracts;
using BetterPetitPlanet.Integrations.Gameta;

namespace BetterPetitPlanet.App.Pages;

public partial class StarseaZoneTabViewModel : ObservableObject
{
    public required GametaStarseaZone Zone { get; init; }
    public string Name => Zone.Name;
    public string ShortName => Zone.ShortName;
    public string StationImageURL => Zone.StationImageURL;

    [ObservableProperty]
    private bool _isSelected;
}

public sealed partial class StarseaBadgeItemViewModel : ObservableObject
{
    private readonly UILocalization _text;
    public GametaStarseaAssetBadge Badge { get; }
    public string Name => Badge.Name;
    public string IconURL => Badge.IconURL;
    public int Rarity => Badge.Rarity;
    public bool IsCommonBasic { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ItemOpacity))]
    [NotifyPropertyChangedFor(nameof(StatusHint))]
    private bool _isCollected;

    public double ItemOpacity => IsCollected ? 0.42 : 1.0;

    public string StatusHint => IsCollected
        ? _text.Get("UI.Starsea.CollectedHint", ("name", Name))
        : _text.Get("UI.Starsea.UncollectedHint", ("name", Name));

    public StarseaBadgeItemViewModel(GametaStarseaAssetBadge badge, bool isCollected, UILocalization text)
    {
        _text = text;
        Badge = badge;
        IsCommonBasic = badge.IsCommonBasic;
        _isCollected = isCollected;
    }
}

public sealed class StarseaCreatureGroupViewModel
{
    private readonly UILocalization _text;
    public string CategoryName { get; }
    public ObservableCollection<StarseaBadgeItemViewModel> Items { get; }
    public int UncollectedCount { get; }
    public string HeaderSummary => UncollectedCount > 0
        ? _text.Get("UI.Starsea.CategoryUncollected",
            ("category", CategoryName), ("uncollected", UncollectedCount), ("total", Items.Count))
        : _text.Get("UI.Starsea.CategoryCollected", ("category", CategoryName), ("total", Items.Count));

    public StarseaCreatureGroupViewModel(string categoryName, ObservableCollection<StarseaBadgeItemViewModel> items, UILocalization text)
    {
        _text = text;
        CategoryName = categoryName;
        Items = items;
        UncollectedCount = items.Count(i => !i.IsCollected);
    }
}

public partial class StarseaIsletItemViewModel : ObservableObject
{
    private readonly Action<string, bool> _onUnlockToggled;
    private readonly UILocalization _text;
    private bool _suppressCallback;

    public GametaStarseaIslet Islet { get; }
    public string Slug => Islet.Slug;
    public string Name => Islet.Name;
    public string Style => Islet.Style;
    public string PinIconURL => Islet.PinIconURL;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PinToolTip))]
    private bool _isUnlocked;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUncollected))]
    [NotifyPropertyChangedFor(nameof(ProgressBadgeText))]
    [NotifyPropertyChangedFor(nameof(PinToolTip))]
    private int _uncollectedCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressBadgeText))]
    [NotifyPropertyChangedFor(nameof(PinToolTip))]
    private int _trackableTotalCount;

    public bool HasUncollected => UncollectedCount > 0;

    public string ProgressBadgeText => TrackableTotalCount == 0
        ? string.Empty
        : UncollectedCount > 0
            ? _text.Get("UI.Starsea.MissingCount", ("count", UncollectedCount))
            : _text.Get("UI.Starsea.AllCollectedBadge");

    public string PinToolTip
    {
        get
        {
            string unlockText = _text.Get(IsUnlocked ? "UI.Wiki.Unlock.Unlocked" : "UI.Wiki.Unlock.Locked");
            string progressText = TrackableTotalCount == 0
                ? string.Empty
                : UncollectedCount > 0
                    ? _text.Get("UI.Starsea.PinUncollected", ("count", UncollectedCount))
                    : _text.Get("UI.Starsea.PinCollected");
            return _text.Get("UI.Starsea.PinHint", ("name", Name), ("style", Style),
                ("unlock", unlockText), ("progress", progressText));
        }
    }

    public StarseaIsletItemViewModel(
        GametaStarseaIslet islet,
        bool isUnlocked,
        Action<string, bool> onUnlockToggled, UILocalization text)
    {
        _text = text;
        Islet = islet;
        _isUnlocked = isUnlocked;
        _onUnlockToggled = onUnlockToggled;
    }

    internal void RefreshText()
    {
        OnPropertyChanged(nameof(ProgressBadgeText));
        OnPropertyChanged(nameof(PinToolTip));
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
    private readonly UILocalization _text;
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
    [NotifyPropertyChangedFor(nameof(SelectedIsletOpenTimingText))]
    private GametaStarseaIslet? _selectedIslet;

    public string SelectedIsletOpenTimingText => SelectedIslet?.OpenTiming switch
    {
        "Wiki.Starsea.FirstTrip" => _text.Get("Wiki.Starsea.FirstTrip"),
        "Wiki.Starsea.Later" => _text.Get("Wiki.Starsea.Later"),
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
    private bool _isLoading;

    [ObservableProperty]
    private bool _isSyncing;

    private LocalizedMessage _syncSummary = new("UI.Wiki.Waiting");

    public string SyncSummary => _text.Get(_syncSummary);

    private void SetSyncSummary(string key, params (string Name, object? Value)[] values) =>
        SetProperty(ref _syncSummary, new LocalizedMessage(key, values), nameof(SyncSummary));

    [ObservableProperty]
    private string _selectedIsletFilterSummary = string.Empty;

    [ObservableProperty]
    private int _selectedIsletVisibleSpecialtyCount;

    [ObservableProperty]
    private int _selectedIsletVisibleCreatureCount;

    public bool IsMapVisible => !IsDetailOpen;
    public bool IsRightPanelZoneOverviewVisible => !IsRightPanelPreviewOpen;
    public string ZoneUnlockedLabel => _text.Get("UI.Wiki.UnlockedCount",
        ("unlocked", CurrentIslets.Count(i => i.IsUnlocked)), ("total", CurrentIslets.Count));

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
            return prev is null ? _text.Get("UI.Starsea.Previous") : _text.Get("UI.Starsea.PreviousNamed", ("name", prev.Name));
        }
    }

    public string NextIsletButtonLabel
    {
        get
        {
            var next = GetAdjacentIslet(1);
            return next is null ? _text.Get("UI.Starsea.Next") : _text.Get("UI.Starsea.NextNamed", ("name", next.Name));
        }
    }

    public bool IsSpecialtiesSectionVisible => IsConfigPreviewMode || DisplaySettings.ShowIsletSpecialties;
    public bool IsCreaturesSectionVisible => IsConfigPreviewMode || DisplaySettings.ShowIsletCreatures;
    public bool IsSkillsSectionVisible => IsConfigPreviewMode || DisplaySettings.ShowIsletSkills;

    public StarseaMapPageViewModel(
        IGametaRichWikiService wikiService,
        WikiUnlockStore unlockStore,
        WikiDisplaySettingsStore displaySettings,
        UILocalization text,
        MainWindowViewModel? mainWindowViewModel = null)
        : this(
            wikiService,
            unlockStore,
            displaySettings,
            text,
            mainWindowViewModel is not null ? (Action<string>)(key => mainWindowViewModel.RequestNavigate(key)) : null)
    {
    }

    internal StarseaMapPageViewModel(
        IGametaRichWikiService wikiService,
        WikiUnlockStore unlockStore,
        WikiDisplaySettingsStore displaySettings,
        UILocalization text,
        Action<string>? navigateAction)
    {
        _text = text;
        _wikiService = wikiService;
        _unlockStore = unlockStore;
        DisplaySettings = displaySettings;
        _navigateAction = navigateAction;
        WeakEventManager<UILocalization, EventArgs>.AddHandler(text, nameof(UILocalization.Changed), OnLocaleChanged);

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

    private void OnLocaleChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(SyncSummary));
        OnPropertyChanged(nameof(ZoneUnlockedLabel));
        OnPropertyChanged(nameof(SelectedIsletOpenTimingText));
        OnPropertyChanged(nameof(PrevIsletButtonLabel));
        OnPropertyChanged(nameof(NextIsletButtonLabel));
        foreach (var islet in CurrentIslets)
            islet.RefreshText();
        RebuildSelectedIsletBadges();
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

            SetSyncSummary(catalog.FromCache ? "UI.Starsea.SyncSummary.Cached" : "UI.Starsea.SyncSummary.Synced",
                ("count", catalog.Zones.Count), ("time", catalog.UpdatedAt.ToLocalTime().ToString("HH:mm", _text.Culture)));

            if (ZoneTabs.Count > 0)
            {
                SelectZone(ZoneTabs[0]);
            }
        }
        catch (Exception ex)
        {
            SetSyncSummary("UI.Wiki.LoadError", ("message", ex.Message));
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
                OnIsletUnlockToggled, _text);
            item.RefreshProgress(_unlockStore.IsItemCollected, DisplaySettings.HideCommonIsletItems);
            CurrentIslets.Add(item);
        }

        IsDetailOpen = false;
        IsRightPanelPreviewOpen = false;
        SetSelectedIsletCore(CurrentIslets.FirstOrDefault()?.Islet);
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

    [RelayCommand]
    private async Task SyncAsync()
    {
        if (IsSyncing) return;
        IsSyncing = true;
        SetSyncSummary("UI.Starsea.Syncing");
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
