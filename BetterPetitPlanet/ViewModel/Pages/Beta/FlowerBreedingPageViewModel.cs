using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.DataSources.Contracts;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public partial class FlowerFilterTabViewModel : ObservableObject
{
    public string Slug { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public string IconUrl { get; init; } = string.Empty;
    public bool HasIcon => !string.IsNullOrWhiteSpace(IconUrl);

    [ObservableProperty]
    private bool _isSelected;
}

public partial class FlowerBreedingPageViewModel : ObservableObject
{
    private readonly IGametaRichWikiService _wikiService;
    private IReadOnlyList<GametaFlowerBreedingGroup> _allGroups = [];
    private bool _initialized;

    public ObservableCollection<FlowerFilterTabViewModel> FilterTabs { get; } = [];
    public ObservableCollection<GametaFlowerBreedingGroup> VisibleGroups { get; } = [];

    [ObservableProperty]
    private string _selectedSlug = string.Empty;

    [ObservableProperty]
    private string _subtitle = "把两朵花并排种下，每天浇水，新颜色就可能长在旁边的空格里。";

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _isSyncing;

    [ObservableProperty]
    private string _syncSummary = "等待加载...";

    public FlowerBreedingPageViewModel(IGametaRichWikiService wikiService)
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
            var catalog = await _wikiService.GetFlowerBreedingAsync(forceRefresh);
            // 按花名字数升序排列（先 2 字、再 3 字、再多字），避免长短交错
            _allGroups = catalog.Groups
                .OrderBy(g => g.ShortName.Length)
                .ThenBy(g => g.ShortName, StringComparer.CurrentCulture)
                .ToList();
            if (!string.IsNullOrWhiteSpace(catalog.Subtitle))
            {
                Subtitle = catalog.Subtitle;
            }

            FilterTabs.Clear();
            FilterTabs.Add(new FlowerFilterTabViewModel
            {
                Slug = string.Empty,
                Label = $"全部鲜花 ({_allGroups.Count})",
                IsSelected = string.IsNullOrEmpty(SelectedSlug)
            });

            foreach (var g in _allGroups)
            {
                FilterTabs.Add(new FlowerFilterTabViewModel
                {
                    Slug = g.Slug,
                    Label = g.ShortName,
                    IconUrl = g.IconUrl,
                    IsSelected = string.Equals(SelectedSlug, g.Slug, StringComparison.OrdinalIgnoreCase)
                });
            }

            SyncSummary = $"{(catalog.FromCache ? "本地缓存" : "已同步")} · {catalog.Groups.Count} 种鲜花 · {catalog.UpdatedAt.ToLocalTime():HH:mm}";
            ApplyFilter();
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
    private void SelectFlower(FlowerFilterTabViewModel? tab)
    {
        if (tab is null) return;
        SelectedSlug = tab.Slug;
        foreach (var t in FilterTabs)
        {
            t.IsSelected = string.Equals(t.Slug, tab.Slug, StringComparison.OrdinalIgnoreCase);
        }
        ApplyFilter();
    }

    [RelayCommand]
    private void OpenGametaWeb()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "https://gameta.gg/petit-planet/zh-hans/flowers/breeding/",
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
        SyncSummary = "正在同步鲜花杂交...";
        try
        {
            await LoadCatalogAsync(forceRefresh: true);
        }
        finally
        {
            IsSyncing = false;
        }
    }

    private void ApplyFilter()
    {
        VisibleGroups.Clear();
        IEnumerable<GametaFlowerBreedingGroup> query = string.IsNullOrWhiteSpace(SelectedSlug)
            ? _allGroups
            : _allGroups.Where(g => string.Equals(g.Slug, SelectedSlug, StringComparison.OrdinalIgnoreCase));

        foreach (var g in query)
        {
            VisibleGroups.Add(g);
        }
    }
}
