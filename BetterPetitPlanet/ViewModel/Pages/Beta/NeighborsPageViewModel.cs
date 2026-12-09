using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.DataSources.Contracts;
using BetterPetitPlanet.Core.DataSources.Gameta;
using BetterPetitPlanet.Core.Helper;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public sealed class NeighborCardItemViewModel
{
    public bool IsSettingsCard { get; }
    public bool IsNeighborCard => !IsSettingsCard;

    public GametaNeighborSummary? Summary { get; }
    public string Slug => Summary?.Slug ?? string.Empty;
    public string Name => Summary?.Name ?? "友邻展示设置";
    public string Nickname => Summary?.Nickname ?? "自定义详情栏目";
    public string Birthday => Summary?.Birthday ?? "设置";
    public string Planet => Summary?.Planet ?? "点击预览并勾选显示内容";
    public string ArtUrl => Summary?.ArtUrl ?? string.Empty;

    public NeighborCardItemViewModel(GametaNeighborSummary summary)
    {
        IsSettingsCard = false;
        Summary = summary;
    }

    private NeighborCardItemViewModel()
    {
        IsSettingsCard = true;
    }

    public static NeighborCardItemViewModel CreateSettingsCard() => new();
}

public partial class NeighborsPageViewModel : ObservableObject
{
    private const double CardMinWidth = 182.0;
    private const double CardHorizontalGap = 12.0;
    private const int CardMaxColumns = 6;

    private readonly IGametaRichWikiService _wikiService;
    private readonly List<GametaNeighborSummary> _allNeighbors = [];
    private readonly NeighborCardItemViewModel _settingsCard = NeighborCardItemViewModel.CreateSettingsCard();
    private CancellationTokenSource? _searchDebounceCts;
    private bool _initialized;
    private int _columnCount = 5;

    public int SearchDebounceMs { get; set; } = 180;
    public int ClearDebounceMs { get; set; } = 50;

    public WikiDisplaySettingsStore DisplaySettings { get; }
    public RangeObservableCollection<NeighborCardItemViewModel> FilteredNeighbors { get; } = [];
    public RangeObservableCollection<CardRow<NeighborCardItemViewModel>> NeighborRows { get; } = [];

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

    [ObservableProperty]
    private bool _isConfigPreviewMode;

    public bool HasDetail => SelectedDetail is not null;
    public bool IsListVisible => SelectedDetail is null;
    public int ActualNeighborCount => FilteredNeighbors.Count(n => !n.IsSettingsCard);
    public bool IsEmpty => !IsLoading && ActualNeighborCount == 0;
    public string CountLabel => $"共 {ActualNeighborCount} 位友邻";

    // 各栏目可见性（预览模式全部展示+勾选框，正常模式严格按用户勾选）
    public bool IsBondSectionVisible => IsConfigPreviewMode || DisplaySettings.ShowNeighborBondLevels;
    public bool IsLovesSectionVisible => IsConfigPreviewMode || DisplaySettings.ShowNeighborLovesAndLikes;
    public bool IsGiftsSectionVisible => IsConfigPreviewMode || DisplaySettings.ShowNeighborGifts;
    public bool IsLovesOrGiftsVisible => IsLovesSectionVisible || IsGiftsSectionVisible;
    public bool IsKeepsakesSectionVisible => (IsConfigPreviewMode || DisplaySettings.ShowNeighborKeepsakes)
                                             && SelectedDetail?.Keepsakes is { Count: > 0 };
    public bool IsJourneySectionVisible => (IsConfigPreviewMode || DisplaySettings.ShowNeighborJourney)
                                           && SelectedDetail?.JourneyGroups is { Count: > 0 };
    public bool IsHousesSectionVisible => (IsConfigPreviewMode || DisplaySettings.ShowNeighborHouses)
                                          && SelectedDetail?.Houses is { Count: > 0 };

    public NeighborsPageViewModel(
        IGametaRichWikiService wikiService,
        WikiDisplaySettingsStore displaySettings)
    {
        _wikiService = wikiService;
        DisplaySettings = displaySettings;
        DisplaySettings.PropertyChanged += (_, _) => NotifySectionVisibilityChanged();
    }

    private void NotifySectionVisibilityChanged()
    {
        OnPropertyChanged(nameof(IsBondSectionVisible));
        OnPropertyChanged(nameof(IsLovesSectionVisible));
        OnPropertyChanged(nameof(IsGiftsSectionVisible));
        OnPropertyChanged(nameof(IsLovesOrGiftsVisible));
        OnPropertyChanged(nameof(IsKeepsakesSectionVisible));
        OnPropertyChanged(nameof(IsJourneySectionVisible));
        OnPropertyChanged(nameof(IsHousesSectionVisible));
    }

    public async Task EnsureInitializedAsync()
    {
        if (_initialized) return;
        _initialized = true;
        await LoadCatalogAsync(forceRefresh: false);
    }

    public void UpdateColumnsForWidth(double availableWidth)
    {
        int nextCols = CardRow<NeighborCardItemViewModel>.ComputeColumns(
            availableWidth, CardMinWidth, CardHorizontalGap, CardMaxColumns);
        if (nextCols == _columnCount)
        {
            return;
        }

        _columnCount = nextCols;
        RebuildRows();
    }

    private async Task LoadCatalogAsync(bool forceRefresh)
    {
        IsLoading = true;
        OnPropertyChanged(nameof(IsEmpty));
        try
        {
            var catalog = await _wikiService.GetNeighborsAsync(forceRefresh);
            _allNeighbors.Clear();
            _allNeighbors.AddRange(catalog.Neighbors);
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
    private async Task OpenDetailAsync(NeighborCardItemViewModel? card)
    {
        if (card is null) return;
        if (card.IsSettingsCard)
        {
            await OpenDisplaySettingsAsync();
            return;
        }

        IsConfigPreviewMode = false;
        await OpenDetailBySlugAsync(card.Slug);
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task OpenDisplaySettingsAsync()
    {
        IsConfigPreviewMode = true;
        // 默认以字段最全的“云果”作为实时预览模板
        string targetSlug = _allNeighbors.FirstOrDefault(n => string.Equals(n.Slug, "yunguo", StringComparison.OrdinalIgnoreCase))?.Slug
                            ?? _allNeighbors.FirstOrDefault()?.Slug
                            ?? "yunguo";
        await OpenDetailBySlugAsync(targetSlug);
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
        IsConfigPreviewMode = false;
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

    private void ScheduleSearchFilter(string keyword)
    {
        _searchDebounceCts?.Cancel();
        _searchDebounceCts?.Dispose();
        var cts = new CancellationTokenSource();
        _searchDebounceCts = cts;
        int delayMs = string.IsNullOrWhiteSpace(keyword) ? ClearDebounceMs : SearchDebounceMs;
        _ = RunDebouncedFilterAsync(delayMs, cts);
    }

    private async Task RunDebouncedFilterAsync(int delayMs, CancellationTokenSource cts)
    {
        try
        {
            if (delayMs > 0)
            {
                await Task.Delay(delayMs, cts.Token);
            }

            if (cts.IsCancellationRequested || !ReferenceEquals(_searchDebounceCts, cts))
            {
                return;
            }

            ApplyFilter();
        }
        catch (OperationCanceledException)
        {
            // 防抖取消
        }
    }

    public void ApplyFilter()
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

        var nextItems = new List<NeighborCardItemViewModel> { _settingsCard };
        foreach (var item in query)
        {
            nextItems.Add(new NeighborCardItemViewModel(item));
        }

        FilteredNeighbors.ReplaceRange(nextItems);
        RebuildRows();

        OnPropertyChanged(nameof(ActualNeighborCount));
        OnPropertyChanged(nameof(CountLabel));
        OnPropertyChanged(nameof(IsEmpty));
    }

    private void RebuildRows()
    {
        var rows = CardRow<NeighborCardItemViewModel>.BuildRows(FilteredNeighbors, _columnCount);
        NeighborRows.ReplaceRange(rows);
    }

    [RelayCommand]
    private void OpenGametaWeb()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "https://gameta.gg/petit-planet/zh-hans/neighbors/",
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignored
        }
    }

    partial void OnSearchKeywordChanged(string value)
    {
        if (_initialized)
        {
            ScheduleSearchFilter(value);
        }
    }

    partial void OnIsConfigPreviewModeChanged(bool value)
    {
        NotifySectionVisibilityChanged();
    }

    partial void OnSelectedDetailChanged(GametaNeighborDetail? value)
    {
        OnPropertyChanged(nameof(HasDetail));
        OnPropertyChanged(nameof(IsListVisible));
        NotifySectionVisibilityChanged();
    }
}
