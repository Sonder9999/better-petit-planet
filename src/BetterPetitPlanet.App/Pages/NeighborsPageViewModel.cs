using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using BetterPetitPlanet.App.Infrastructure;
using BetterPetitPlanet.Integrations.Contracts;
using BetterPetitPlanet.Integrations.Gameta;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.App.Pages;

public enum SettlementFilter { All, Settled, Unsettled }

public sealed class NeighborCardItemViewModel
{
    private readonly UILocalization _text;
    public bool IsSettled { get; init; }
    public string SettlementLabel => _text.Get(IsSettled ? "UI.Neighbors.Settled" : "UI.Neighbors.Mark");
    public bool IsSettingsCard { get; }
    public bool IsNeighborCard => !IsSettingsCard;

    public GametaNeighborSummary? Summary { get; }
    public string Slug => Summary?.Slug ?? string.Empty;
    public string Name => Summary?.Name ?? _text.Get("UI.Neighbors.DisplaySettings");
    public string Nickname => Summary?.Nickname ?? _text.Get("UI.Neighbors.ConfigureSections");
    public string Birthday => Summary?.Birthday ?? _text.Get("UI.Neighbors.Settings");
    public string Planet => Summary?.Planet ?? _text.Get("UI.Neighbors.SettingsCardHint");
    public string ArtURL => Summary?.ArtURL ?? string.Empty;

    public NeighborCardItemViewModel(GametaNeighborSummary summary, UILocalization text) : this(text)
    {
        IsSettingsCard = false;
        Summary = summary;
    }

    private NeighborCardItemViewModel(UILocalization text)
    {
        _text = text;
        IsSettingsCard = true;
    }

    public static NeighborCardItemViewModel CreateSettingsCard(UILocalization text) => new(text);
}

public partial class NeighborsPageViewModel : ObservableObject
{
    private const double CardMinWidth = 182.0;
    private const double CardHorizontalGap = 12.0;
    private const int CardMaxColumns = 6;

    private readonly IGametaRichWikiService _wikiService;
    private readonly List<GametaNeighborSummary> _allNeighbors = [];
    private readonly UILocalization _text;
    private readonly NeighborCardItemViewModel _settingsCard;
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

    private LocalizedMessage _syncSummary = new("UI.Wiki.Waiting");

    public string SyncSummary => _text.Get(_syncSummary);

    private void SetSyncSummary(string key, params (string Name, object? Value)[] values) =>
        SetProperty(ref _syncSummary, new LocalizedMessage(key, values), nameof(SyncSummary));

    [ObservableProperty]
    private GametaNeighborDetail? _selectedDetail;

    [ObservableProperty]
    private bool _isConfigPreviewMode;

    public bool HasDetail => SelectedDetail is not null;
    public bool IsListVisible => SelectedDetail is null;
    public int ActualNeighborCount => FilteredNeighbors.Count(n => !n.IsSettingsCard);
    public bool IsEmpty => !IsLoading && ActualNeighborCount == 0;
    public string CountLabel => _text.Get("UI.Neighbors.Count", ("count", ActualNeighborCount));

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
        WikiDisplaySettingsStore displaySettings, UILocalization text, WikiUnlockStore unlocks)
    {
        _text = text;
        _unlocks = unlocks;
        Filters = Enum.GetValues<SettlementFilter>().Select(value => text.Choice(value, $"UI.Neighbors.Filter.{value}")).ToArray();
        unlocks.UnlockChanged += OnUnlockChanged;
        _settingsCard = NeighborCardItemViewModel.CreateSettingsCard(text);
        _wikiService = wikiService;
        DisplaySettings = displaySettings;
        DisplaySettings.PropertyChanged += (_, _) => NotifySectionVisibilityChanged();
        WeakEventManager<UILocalization, EventArgs>.AddHandler(text, nameof(UILocalization.Changed), OnLocaleChanged);
    }

    private readonly WikiUnlockStore _unlocks;
    private readonly System.Windows.Threading.Dispatcher _dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
    public IReadOnlyList<LocalizedChoice<SettlementFilter>> Filters { get; }
    [ObservableProperty] private SettlementFilter _filter;
    partial void OnFilterChanged(SettlementFilter value) => ApplyFilter();
    public string SettledSummary => _text.Get("UI.Neighbors.SettledCount", ("count", _unlocks.SettledNeighborCount));
    public bool CanMarkSettlement => HasDetail && !IsConfigPreviewMode;
    public bool IsSelectedNeighborSettled
    {
        get => _unlocks.IsNeighborSettled(SelectedDetail?.Slug);
        set
        {
            if (CanMarkSettlement && SelectedDetail is { } detail && value != IsSelectedNeighborSettled)
                SetSettlement(detail.Slug, value, detail.Name, detail.Nickname, detail.ArtURL);
        }
    }

    [RelayCommand]
    private void ToggleNeighborSettled(NeighborCardItemViewModel? card)
    {
        if (card?.Summary is { } item)
            SetSettlement(item.Slug, !_unlocks.IsNeighborSettled(item.Slug), item.Name, item.Nickname, item.ArtURL);
    }

    private void SetSettlement(string slug, bool settled, string name, string nickname, string artURL)
    {
        try { _unlocks.SetNeighborSettled(slug, settled, name, nickname, artURL); }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException)
        {
            SetSyncSummary("UI.Wiki.LoadError", ("message", error.Message));
            OnPropertyChanged(nameof(IsSelectedNeighborSettled));
        }
    }

    private void OnUnlockChanged(string kind, string key, bool settled)
    {
        if (kind != "neighbor") return;
        if (!_dispatcher.CheckAccess()) _dispatcher.InvokeAsync(ApplyFilter);
        else ApplyFilter();
    }

    private void OnLocaleChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(SyncSummary));
        ApplyFilter();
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
            availableWidth, CardMinWidth, CardHorizontalGap, maxColumns: CardMaxColumns);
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
            foreach (var item in _allNeighbors.Where(n => _unlocks.IsNeighborSettled(n.Slug)))
                _unlocks.SetNeighborSettled(item.Slug, true, item.Name, item.Nickname, item.ArtURL);
            SetSyncSummary(catalog.FromCache ? "UI.Wiki.SyncSummary.Cached" : "UI.Wiki.SyncSummary.Synced",
                ("time", catalog.UpdatedAt.ToLocalTime().ToString("HH:mm", _text.Culture)));
            ApplyFilter();
        }
        catch (Exception ex)
        {
            SetSyncSummary("UI.Wiki.LoadError", ("message", ex.Message));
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
        SetSyncSummary("UI.Neighbors.Syncing");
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
            bool settled = _unlocks.IsNeighborSettled(item.Slug);
            if (Filter != SettlementFilter.All && (Filter == SettlementFilter.Settled) != settled) continue;
            nextItems.Add(new NeighborCardItemViewModel(item, _text) { IsSettled = settled });
        }

        FilteredNeighbors.ReplaceRange(nextItems);
        RebuildRows();

        OnPropertyChanged(nameof(SettledSummary));
        OnPropertyChanged(nameof(IsSelectedNeighborSettled));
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
        OnPropertyChanged(nameof(CanMarkSettlement));
        NotifySectionVisibilityChanged();
    }

    partial void OnSelectedDetailChanged(GametaNeighborDetail? value)
    {
        OnPropertyChanged(nameof(CanMarkSettlement));
        OnPropertyChanged(nameof(IsSelectedNeighborSettled));
        OnPropertyChanged(nameof(HasDetail));
        OnPropertyChanged(nameof(IsListVisible));
        NotifySectionVisibilityChanged();
    }
}
