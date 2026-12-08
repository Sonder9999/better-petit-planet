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

public partial class StarseaIsletItemViewModel : ObservableObject
{
    private readonly Action<string, bool> _onUnlockToggled;
    private bool _suppressCallback;

    public GametaStarseaIslet Islet { get; }
    public string Slug => Islet.Slug;
    public string Name => Islet.Name;
    public string PinIconUrl => Islet.PinIconUrl;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _isUnlocked;

    public StarseaIsletItemViewModel(GametaStarseaIslet islet, bool isUnlocked, Action<string, bool> onUnlockToggled)
    {
        Islet = islet;
        _isUnlocked = isUnlocked;
        _onUnlockToggled = onUnlockToggled;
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
    private bool _initialized;
    private bool _suppressDetailUnlock;

    public WikiDisplaySettingsStore DisplaySettings { get; }
    public ObservableCollection<StarseaZoneTabViewModel> ZoneTabs { get; } = [];
    public ObservableCollection<StarseaIsletItemViewModel> CurrentIslets { get; } = [];

    [ObservableProperty]
    private GametaStarseaZone? _selectedZone;

    [ObservableProperty]
    private GametaStarseaIslet? _selectedIslet;

    [ObservableProperty]
    private bool _isDetailOpen;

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

    public bool IsMapVisible => !IsDetailOpen;
    public string ZoneUnlockedLabel => $"已解锁 {CurrentIslets.Count(i => i.IsUnlocked)}/{CurrentIslets.Count}";

    public bool IsSpecialtiesSectionVisible => IsConfigPreviewMode || DisplaySettings.ShowIsletSpecialties;
    public bool IsCreaturesSectionVisible => IsConfigPreviewMode || DisplaySettings.ShowIsletCreatures;
    public bool IsSkillsSectionVisible => IsConfigPreviewMode || DisplaySettings.ShowIsletSkills;

    public StarseaMapPageViewModel(
        IGametaRichWikiService wikiService,
        WikiUnlockStore unlockStore,
        WikiDisplaySettingsStore displaySettings)
    {
        _wikiService = wikiService;
        _unlockStore = unlockStore;
        DisplaySettings = displaySettings;
        DisplaySettings.PropertyChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(IsSpecialtiesSectionVisible));
            OnPropertyChanged(nameof(IsCreaturesSectionVisible));
            OnPropertyChanged(nameof(IsSkillsSectionVisible));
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
            CurrentIslets.Add(new StarseaIsletItemViewModel(
                islet,
                _unlockStore.IsIsletUnlocked(islet.Slug),
                OnIsletUnlockToggled));
        }

        IsDetailOpen = false;
        SelectedIslet = CurrentIslets.FirstOrDefault()?.Islet;
        UpdateSelectedIsletHighlight();
        OnPropertyChanged(nameof(ZoneUnlockedLabel));
    }

    /// <summary>
    /// 点击地图上的星屿锚点或星屿列表项 → 直接打开星屿详情视图。
    /// </summary>
    [RelayCommand]
    private void SelectIslet(GametaStarseaIslet? islet)
    {
        if (islet is null) return;
        SelectedIslet = islet;
        UpdateSelectedIsletHighlight();
        _suppressDetailUnlock = true;
        IsSelectedIsletUnlocked = _unlockStore.IsIsletUnlocked(islet.Slug);
        _suppressDetailUnlock = false;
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
