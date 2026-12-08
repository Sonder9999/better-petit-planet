using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.DataSources.Contracts;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public partial class NeighborsPageViewModel : ObservableObject
{
    private readonly IGametaRichWikiService _wikiService;
    private IReadOnlyList<GametaNeighborSummary> _allNeighbors = [];
    private bool _initialized;

    public ObservableCollection<GametaNeighborSummary> FilteredNeighbors { get; } = [];

    [ObservableProperty]
    private string _searchKeyword = string.Empty;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _isSyncing;

    [ObservableProperty]
    private string _syncSummary = "等待加载...";

    [ObservableProperty]
    private GametaNeighborDetail? _selectedDetail;

    public bool HasDetail => SelectedDetail is not null;
    public bool IsListVisible => SelectedDetail is null;
    public bool IsEmpty => !IsLoading && FilteredNeighbors.Count == 0;
    public string CountLabel => $"共 {FilteredNeighbors.Count} 位友邻";

    // 代码级显隐开关（由 WikiDisplayConfig 控制，默认隐藏，全量数据已拉取缓存）
    public bool ShowKeepsakes => WikiDisplayConfig.ShowNeighborKeepsakes && SelectedDetail?.Keepsakes is { Count: > 0 };
    public bool ShowJourney => WikiDisplayConfig.ShowNeighborJourney && SelectedDetail?.JourneyGroups is { Count: > 0 };
    public bool ShowHouses => WikiDisplayConfig.ShowNeighborHouses && SelectedDetail?.Houses is { Count: > 0 };
    public bool ShowDream => WikiDisplayConfig.ShowNeighborDream && !string.IsNullOrWhiteSpace(SelectedDetail?.Dream);

    public NeighborsPageViewModel(IGametaRichWikiService wikiService)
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
        OnPropertyChanged(nameof(IsEmpty));
        try
        {
            var catalog = await _wikiService.GetNeighborsAsync(forceRefresh);
            _allNeighbors = catalog.Neighbors;
            SyncSummary = $"{(catalog.FromCache ? "本地缓存" : "已同步")} · {catalog.UpdatedAt.ToLocalTime():HH:mm}";
            ApplyFilter();
        }
        catch (Exception ex)
        {
            SyncSummary = $"加载失败：{ex.Message}";
        }
        finally
        {
            IsLoading = false;
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task OpenDetailAsync(GametaNeighborSummary? summary)
    {
        if (summary is null) return;
        await OpenDetailBySlugAsync(summary.Slug);
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task OpenDetailBySlugAsync(string? slug)
    {
        if (string.IsNullOrWhiteSpace(slug)) return;
        var detail = await _wikiService.GetNeighborDetailAsync(slug);
        if (detail is not null)
        {
            SelectedDetail = detail;
        }
    }

    [RelayCommand]
    private void CloseDetail()
    {
        SelectedDetail = null;
    }

    [RelayCommand]
    private async Task SyncAsync()
    {
        if (IsSyncing) return;
        IsSyncing = true;
        SyncSummary = "正在同步友邻...";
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
        IEnumerable<GametaNeighborSummary> query = _allNeighbors;
        if (!string.IsNullOrWhiteSpace(SearchKeyword))
        {
            string kw = SearchKeyword.Trim();
            query = query.Where(n =>
                n.Name.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || n.Nickname.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || n.Planet.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || n.Birthday.Contains(kw, StringComparison.OrdinalIgnoreCase));
        }

        FilteredNeighbors.Clear();
        foreach (var item in query)
        {
            FilteredNeighbors.Add(item);
        }

        OnPropertyChanged(nameof(CountLabel));
        OnPropertyChanged(nameof(IsEmpty));
    }

    partial void OnSearchKeywordChanged(string value)
    {
        if (_initialized) ApplyFilter();
    }

    partial void OnSelectedDetailChanged(GametaNeighborDetail? value)
    {
        OnPropertyChanged(nameof(HasDetail));
        OnPropertyChanged(nameof(IsListVisible));
        OnPropertyChanged(nameof(ShowKeepsakes));
        OnPropertyChanged(nameof(ShowJourney));
        OnPropertyChanged(nameof(ShowHouses));
        OnPropertyChanged(nameof(ShowDream));
    }
}
