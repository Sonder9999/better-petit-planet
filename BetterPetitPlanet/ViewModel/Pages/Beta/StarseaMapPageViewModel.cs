using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.DataSources.Contracts;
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
    public required GametaStarseaIslet Islet { get; init; }
    public string Name => Islet.Name;
    public string PinIconUrl => Islet.PinIconUrl;

    [ObservableProperty]
    private bool _isSelected;
}

public partial class StarseaMapPageViewModel : ObservableObject
{
    private readonly IGametaRichWikiService _wikiService;
    private bool _initialized;

    public ObservableCollection<StarseaZoneTabViewModel> ZoneTabs { get; } = [];
    public ObservableCollection<StarseaIsletItemViewModel> CurrentIslets { get; } = [];

    [ObservableProperty]
    private GametaStarseaZone? _selectedZone;

    [ObservableProperty]
    private GametaStarseaIslet? _selectedIslet;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _isSyncing;

    [ObservableProperty]
    private string _syncSummary = "等待加载...";

    public StarseaMapPageViewModel(IGametaRichWikiService wikiService)
    {
        _wikiService = wikiService;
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
            CurrentIslets.Add(new StarseaIsletItemViewModel { Islet = islet });
        }

        if (CurrentIslets.Count > 0)
        {
            SelectIslet(CurrentIslets[0].Islet);
        }
        else
        {
            SelectedIslet = null;
        }
    }

    [RelayCommand]
    private void SelectIslet(GametaStarseaIslet? islet)
    {
        if (islet is null) return;
        SelectedIslet = islet;
        foreach (var item in CurrentIslets)
        {
            item.IsSelected = string.Equals(item.Islet.Slug, islet.Slug, StringComparison.OrdinalIgnoreCase);
        }
    }

    [RelayCommand]
    private void SelectIsletItem(StarseaIsletItemViewModel? item)
    {
        if (item is not null)
        {
            SelectIslet(item.Islet);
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
}
