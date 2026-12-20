using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.BlueprintGuide;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;
using BetterPetitPlanet.GameTask.MapScanner.Reconstruct;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public sealed partial class BlueprintLayerTabItem : ObservableObject
{
    public int LayerNumber { get; }
    public string Label { get; }
    public string SwatchHex { get; }
    public IRelayCommand SelectLayerCommand { get; }

    [ObservableProperty] private bool _isSelected;

    public BlueprintLayerTabItem(int layerNumber, string swatchHex, IRelayCommand selectLayerCommand, bool isSelected)
    {
        LayerNumber = layerNumber;
        Label = $"{layerNumber}层";
        SwatchHex = swatchHex;
        SelectLayerCommand = selectLayerCommand;
        _isSelected = isSelected;
    }
}

public partial class BlueprintGuidePageViewModel : ObservableObject
{
    private readonly IBlueprintGuideService _service;
    private readonly IIslandCacheSessionService _cache;
    private IslandCacheState? _observedState;
    private Task _loadingTerrain = Task.CompletedTask;
    private readonly IConfigService _configService;
    private BlueprintGrid? _targetBlueprint;
    private BlueprintGrid? _liveGrid;
    private LiveCacheLoadResult? _latestLiveCache;
    private BlueprintDiffResult? _previousDiff;
    private BlueprintDiffResult? _currentDiff;

    public ObservableCollection<DiscoveredCacheSet> AvailableCacheSets { get; } = [];
    public ObservableCollection<BlueprintLayerTabItem> LayerTabs { get; } = [];

    [ObservableProperty] private int _maxElevationLayer = BlueprintDiffEngine.DefaultMaxElevationLayer;

    [ObservableProperty] private DiscoveredCacheSet? _selectedCacheSet;
    [ObservableProperty] private string _manualCacheDirOverride = string.Empty;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isWatching;
    [ObservableProperty] private bool _exportIncludeFootprints = true;

    [ObservableProperty] private string _blueprintTitleText = "未导入蓝图";
    [ObservableProperty] private string _cacheStatusText = "未读取本地缓存";
    [ObservableProperty] private string _savePulseText = "等待同步游戏存档";
    [ObservableProperty] private bool _hasSavePulse;
    [ObservableProperty] private bool _hasBlueprint;
    [ObservableProperty] private bool _hasLiveCache;

    [ObservableProperty] private BlueprintViewMode _activeViewMode = BlueprintViewMode.BuildDiff;
    [ObservableProperty] private BlueprintLayerFilter _activeLayerFilter = BlueprintLayerFilter.DeltaOverview;
    [ObservableProperty] private WriteableBitmap? _diffImage;
    [ObservableProperty] private WriteableBitmap? _miniOverlayImage;

    [ObservableProperty] private IReadOnlyList<BlueprintZoneItem> _zones = [];
    [ObservableProperty] private BlueprintZoneItem? _selectedZone;

    [ObservableProperty] private IReadOnlyList<WaterBodyOverlayItem> _waterBodies = [];
    [ObservableProperty] private WaterBodyOverlayItem? _selectedWaterBody;
    [ObservableProperty] private WaterBodyOverlayItem? _hoveredWaterBody;
    [ObservableProperty] private int _groundPondCount;
    [ObservableProperty] private int _waterfallPoolCount;
    [ObservableProperty] private int _highlandPondCount;
    [ObservableProperty] private int _totalWaterBodyCount;
    [ObservableProperty] private string _cacheEcologySummaryText = "同步本地缓存后显示水体生态与地形特征";
    [ObservableProperty] private string _blueprintStructureSummaryText = "导入 PetitMaker 蓝图后显示结构概览";

    [ObservableProperty] private double _completionPercent;
    [ObservableProperty] private int _tooLowCount;
    [ObservableProperty] private int _tooHighCount;
    [ObservableProperty] private int _missingWaterCount;
    [ObservableProperty] private int _extraWaterCount;
    [ObservableProperty] private int _totalMismatchCount;

    [ObservableProperty] private string _hoverCoordText = "移动光标查看格位详情";
    [ObservableProperty] private string _hoverCompareText = string.Empty;
    [ObservableProperty] private string _hoverZoneText = string.Empty;

    [ObservableProperty] private bool _isMiniOverlayOpen;
    [ObservableProperty] private double _miniOverlayOpacity = 0.88;
    [ObservableProperty] private bool _miniOverlayClickThrough;

    [ObservableProperty] private bool _isDisclaimerVisible;
    [ObservableProperty] private bool _isDisclaimerChecked;

    public event EventHandler<BlueprintZoneItem>? FocusZoneRequested;
    public event EventHandler<GridRect>? FocusRectRequested;
    public event EventHandler? ResetViewRequested;
    public event EventHandler<bool>? MiniOverlayToggleRequested;
    public event EventHandler? NavigateHomeRequested;
    public event EventHandler? HighlightOverlayChanged;

    public bool HasDiffImage => DiffImage is not null;
    public bool HasZones => Zones.Count > 0;
    public bool HasWaterBodies => WaterBodies.Count > 0;
    public bool IsBuildDiffView => ActiveViewMode == BlueprintViewMode.BuildDiff;
    public bool IsLiveCacheView => ActiveViewMode == BlueprintViewMode.LiveCache;
    public bool IsBlueprintOnlyView => ActiveViewMode == BlueprintViewMode.BlueprintOnly;
    public bool ShowBlueprintSidebar => !IsLiveCacheView;
    public WaterBodyOverlayItem? ActiveHighlightWaterBody => IsLiveCacheView ? (HoveredWaterBody ?? SelectedWaterBody) : null;
    public bool HasActiveHighlightWaterBody => ActiveHighlightWaterBody is not null;

    public int ActiveGridWidth => ActiveViewMode switch
    {
        BlueprintViewMode.LiveCache => _liveGrid?.Width ?? _currentDiff?.Width ?? 0,
        BlueprintViewMode.BlueprintOnly => _targetBlueprint?.Width ?? _currentDiff?.Width ?? 0,
        _ => _currentDiff?.Width ?? _liveGrid?.Width ?? _targetBlueprint?.Width ?? 0,
    };

    public int ActiveGridHeight => ActiveViewMode switch
    {
        BlueprintViewMode.LiveCache => _liveGrid?.Height ?? _currentDiff?.Height ?? 0,
        BlueprintViewMode.BlueprintOnly => _targetBlueprint?.Height ?? _currentDiff?.Height ?? 0,
        _ => _currentDiff?.Height ?? _liveGrid?.Height ?? _targetBlueprint?.Height ?? 0,
    };

    public string ActiveViewEmptyTitle => ActiveViewMode switch
    {
        BlueprintViewMode.LiveCache => "尚未读取本地缓存",
        BlueprintViewMode.BlueprintOnly => "尚未导入工坊蓝图",
        _ => "导入 PetitMaker 蓝图或同步本地缓存",
    };

    public string ActiveViewEmptyHint => ActiveViewMode switch
    {
        BlueprintViewMode.LiveCache => "点击顶部「同步缓存」以只读方式加载本地地形与水体生态诊断",
        BlueprintViewMode.BlueprintOnly => "点击顶部「导入蓝图」以纯地形模式预览 PetitMaker v3 蓝图",
        _ => "蓝色=偏低需填高 · 橙红=偏高需挖低 · 青色=缺水 · 紫色=多水 · 黄框=广场",
    };
    public bool CanSyncCache => !IsBusy && !IsDisclaimerVisible && !_cache.State.Loading;
    public bool CanExportJson => HasLiveCache && CanSyncCache;
    public bool CanToggleWatch => (IsWatching || SelectedCacheSet is not null) && CanSyncCache;
    public bool HasManualCacheDir => !string.IsNullOrWhiteSpace(ManualCacheDirOverride);
    public string WatchButtonText => IsWatching ? "停止监听" : "实时监听";
    public string FocusedZoneLabel => SelectedZone is not null ? SelectedZone.Name : "全岛总览";
    public string ActiveLayerLabel => ActiveLayerFilter.Label;

    public bool IsDeltaOverview => ActiveLayerFilter.IsOverview;
    public bool IsWater => ActiveLayerFilter.IsWater;

    public BlueprintDiffResult? CurrentDiff => _currentDiff;
    public GridRect? MiniOverlayCropRect { get; private set; }

    public BlueprintGuidePageViewModel(IBlueprintGuideService service, IConfigService configService,
        IIslandCacheSessionService cache)
    {
        _service = service;
        _configService = configService;
        _cache = cache;

        RebuildLayerTabs(MaxElevationLayer);

        bool accepted = cache.State.Consented || _configService.Config.General.BlueprintGuideDisclaimerAccepted;
        _isDisclaimerVisible = !accepted;
        _isDisclaimerChecked = false;

        cache.Changed += OnCacheChanged;
        if (accepted)
        {
            RefreshCacheSets();
            OnCacheChanged();
        }
        else
        {
            CacheStatusText = "待确认只读缓存说明";
            SavePulseText = "请先确认本地缓存读取说明";
        }
    }

    partial void OnIsDisclaimerVisibleChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSyncCache));
        OnPropertyChanged(nameof(CanExportJson));
        OnPropertyChanged(nameof(CanToggleWatch));
    }

    [RelayCommand]
    private void ConfirmDisclaimer()
    {
        if (!IsDisclaimerChecked) return;
        _configService.Config.General.BlueprintGuideDisclaimerAccepted = true;
        _configService.Save();
        IsDisclaimerVisible = false;
        SavePulseText = "等待同步游戏存档";
        RefreshCacheSets();
    }

    [RelayCommand]
    private void CancelDisclaimer()
    {
        IsDisclaimerChecked = false;
        NavigateHomeRequested?.Invoke(this, EventArgs.Empty);
    }

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSyncCache));
        OnPropertyChanged(nameof(CanExportJson));
        OnPropertyChanged(nameof(CanToggleWatch));
    }

    partial void OnHasLiveCacheChanged(bool value) => OnPropertyChanged(nameof(CanExportJson));

    partial void OnSelectedCacheSetChanged(DiscoveredCacheSet? value)
    {
        OnPropertyChanged(nameof(CanToggleWatch));
        if (IsWatching && value is not null)
        {
            _service.StartWatching(value);
        }
    }

    partial void OnManualCacheDirOverrideChanged(string value) => OnPropertyChanged(nameof(HasManualCacheDir));

    partial void OnIsWatchingChanged(bool value) => OnPropertyChanged(nameof(WatchButtonText));

    partial void OnDiffImageChanged(WriteableBitmap? value) => OnPropertyChanged(nameof(HasDiffImage));

    partial void OnZonesChanged(IReadOnlyList<BlueprintZoneItem> value) => OnPropertyChanged(nameof(HasZones));

    partial void OnWaterBodiesChanged(IReadOnlyList<WaterBodyOverlayItem> value) => OnPropertyChanged(nameof(HasWaterBodies));

    partial void OnSelectedWaterBodyChanged(WaterBodyOverlayItem? value)
    {
        OnPropertyChanged(nameof(ActiveHighlightWaterBody));
        OnPropertyChanged(nameof(HasActiveHighlightWaterBody));
        HighlightOverlayChanged?.Invoke(this, EventArgs.Empty);
    }

    partial void OnHoveredWaterBodyChanged(WaterBodyOverlayItem? value)
    {
        OnPropertyChanged(nameof(ActiveHighlightWaterBody));
        OnPropertyChanged(nameof(HasActiveHighlightWaterBody));
        HighlightOverlayChanged?.Invoke(this, EventArgs.Empty);
    }

    partial void OnActiveViewModeChanged(BlueprintViewMode value)
    {
        OnPropertyChanged(nameof(IsBuildDiffView));
        OnPropertyChanged(nameof(IsLiveCacheView));
        OnPropertyChanged(nameof(IsBlueprintOnlyView));
        OnPropertyChanged(nameof(ShowBlueprintSidebar));
        OnPropertyChanged(nameof(ActiveHighlightWaterBody));
        OnPropertyChanged(nameof(HasActiveHighlightWaterBody));
        OnPropertyChanged(nameof(ActiveViewEmptyTitle));
        OnPropertyChanged(nameof(ActiveViewEmptyHint));
        if (value != BlueprintViewMode.LiveCache)
            HoveredWaterBody = null;
        ReRenderVisuals();
        HighlightOverlayChanged?.Invoke(this, EventArgs.Empty);
    }

    partial void OnSelectedZoneChanged(BlueprintZoneItem? value)
    {
        OnPropertyChanged(nameof(FocusedZoneLabel));
        ReRenderVisuals();
    }

    partial void OnActiveLayerFilterChanged(BlueprintLayerFilter value)
    {
        OnPropertyChanged(nameof(ActiveLayerLabel));
        OnPropertyChanged(nameof(IsDeltaOverview));
        OnPropertyChanged(nameof(IsWater));
        SyncLayerTabSelection();
        ReRenderVisuals();
    }

    [RelayCommand]
    private void RefreshCacheSets()
    {
        if (IsDisclaimerVisible) return;
        string? prevUid = SelectedCacheSet?.Uid;
        string? prevPrefix = SelectedCacheSet?.MapKey.Prefix;
        string? overrideDir = string.IsNullOrWhiteSpace(ManualCacheDirOverride) ? null : ManualCacheDirOverride;

        var discovered = _service.DiscoverCacheSets(overrideDir);
        AvailableCacheSets.Clear();
        foreach (var item in discovered)
            AvailableCacheSets.Add(item);

        SelectedCacheSet = discovered.FirstOrDefault(x => x.Uid == prevUid && x.MapKey.Prefix == prevPrefix)
            ?? discovered.FirstOrDefault();

        CacheStatusText = discovered.Count > 0
            ? $"发现 {discovered.Count} 组缓存 · {SelectedCacheSet!.DisplayLabel}"
            : "未发现本地缓存，可手动指定目录";
    }

    [RelayCommand]
    private void BrowseCacheFolder()
    {
        if (IsDisclaimerVisible) return;
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "选择星布谷地本地缓存目录（含 Navmesh 与 BlockTerrainInfo）",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false,
            InitialDirectory = Directory.Exists(ManualCacheDirOverride)
                ? ManualCacheDirOverride
                : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        };
        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dialog.SelectedPath))
            return;

        ManualCacheDirOverride = dialog.SelectedPath;
        RefreshCacheSets();
    }

    [RelayCommand]
    private void ClearCacheFolderOverride()
    {
        ManualCacheDirOverride = string.Empty;
        RefreshCacheSets();
    }

    [RelayCommand]
    private async Task SyncLiveCacheAsync()
    {
        if (!CanSyncCache) return;
        IsBusy = true;
        try
        {
            if (SelectedCacheSet is null)
                RefreshCacheSets();

            if (SelectedCacheSet is null && HasManualCacheDir) return;
            await _cache.ReadAsync(confirm: true, target: SelectedCacheSet);
            OnCacheChanged();
            await _loadingTerrain;
        }
        catch (Exception ex)
        {
            CacheStatusText = $"读取失败: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ToggleLiveWatcherAsync()
    {
        if (IsDisclaimerVisible) return;
        if (IsWatching)
        {
            _service.StopWatching();
            IsWatching = false;
            CacheStatusText = "已停止实时存档监听";
            return;
        }

        if (SelectedCacheSet is null)
            RefreshCacheSets();

        if (SelectedCacheSet is null)
        {
            CacheStatusText = "未找到可监听的本地缓存目录";
            return;
        }

        if (!HasLiveCache || SelectedCacheSet != _cache.State.Source)
            await SyncLiveCacheAsync();
        if (!HasLiveCache || SelectedCacheSet is null) return;

        _service.StartWatching(SelectedCacheSet);
        IsWatching = _service.IsWatching;
        CacheStatusText = IsWatching
            ? $"监听中 · {SelectedCacheSet.DisplayLabel}"
            : "监听启动失败，请检查缓存目录";
    }

    [RelayCommand]
    private void ImportBlueprint()
    {
        using var dialog = new System.Windows.Forms.OpenFileDialog
        {
            Title = "导入 PetitMaker v3 蓝图 JSON",
            Filter = "PetitMaker 蓝图 (*.json)|*.json|所有文件 (*.*)|*.*",
            InitialDirectory = Directory.Exists(_service.OutputDirectoryPath)
                ? _service.OutputDirectoryPath
                : AppContext.BaseDirectory,
        };

        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dialog.FileName))
            return;

        try
        {
            var grid = PetitMakerBlueprintParser.ParseJsonFile(dialog.FileName);
            LoadBlueprintGrid(grid);
        }
        catch (Exception ex)
        {
            BlueprintTitleText = $"蓝图导入失败: {ex.Message}";
        }
    }

    public void LoadBlueprintGrid(BlueprintGrid grid)
    {
        _targetBlueprint = grid;
        _previousDiff = null;
        SelectedZone = null;
        HasBlueprint = true;
        BlueprintTitleText = $"{grid.Name} ({grid.Width}x{grid.Height})";
        UpdateMaxElevationLayer();
        RecomputeDiff(DateTime.Now);
        ResetViewRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private async Task ExportPetitMakerJsonAsync(string? mode)
    {
        if (!CanExportJson || _latestLiveCache is not { } live) return;
        bool includeFootprints = !string.Equals(mode, "terrain", StringComparison.OrdinalIgnoreCase) && ExportIncludeFootprints;
        string suffix = includeFootprints ? "full" : "terrain";
        string mapTag = live.Diagnostics.MapKeyPrefix;

        using var dialog = new System.Windows.Forms.SaveFileDialog
        {
            Title = includeFootprints ? "导出 PetitMaker 完整存档 JSON" : "导出 PetitMaker 纯地形 JSON",
            Filter = "PetitMaker JSON (*.json)|*.json|所有文件 (*.*)|*.*",
            FileName = $"petitmaker_{mapTag}_{suffix}.json",
            InitialDirectory = Directory.Exists(_service.OutputDirectoryPath)
                ? _service.OutputDirectoryPath
                : AppContext.BaseDirectory,
        };

        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dialog.FileName))
            return;

        IsBusy = true;
        try
        {
            await _service.ExportPetitMakerJsonAsync(live, dialog.FileName, includeFootprints);
            CacheStatusText = $"已导出 {Path.GetFileName(dialog.FileName)}";
        }
        catch (Exception ex)
        {
            CacheStatusText = $"导出失败: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void SelectViewMode(string? modeName)
    {
        ActiveViewMode = modeName switch
        {
            "LiveCache" => BlueprintViewMode.LiveCache,
            "BlueprintOnly" => BlueprintViewMode.BlueprintOnly,
            _ => BlueprintViewMode.BuildDiff,
        };
    }

    [RelayCommand]
    private void SelectLayerFilter(string? filterName)
    {
        if (string.IsNullOrWhiteSpace(filterName) ||
            string.Equals(filterName, "Delta", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(filterName, "Overview", StringComparison.OrdinalIgnoreCase))
        {
            ActiveLayerFilter = BlueprintLayerFilter.DeltaOverview;
            return;
        }

        if (string.Equals(filterName, "Water", StringComparison.OrdinalIgnoreCase))
        {
            ActiveLayerFilter = BlueprintLayerFilter.Water;
            return;
        }

        ReadOnlySpan<char> span = filterName.AsSpan().Trim();
        if (span.Length > 1 && (span[0] == 'L' || span[0] == 'l'))
            span = span[1..];

        if (int.TryParse(span, out int layerNum) && layerNum >= 1)
        {
            SelectElevationLayer(layerNum);
            return;
        }

        ActiveLayerFilter = BlueprintLayerFilter.DeltaOverview;
    }

    public void SelectElevationLayer(int layerNumber)
    {
        int clamped = Math.Clamp(layerNumber, 1, Math.Max(1, MaxElevationLayer));
        ActiveLayerFilter = BlueprintLayerFilter.Layer(clamped);
    }

    [RelayCommand]
    private void CycleLayerFilter()
    {
        int maxLayer = Math.Max(1, MaxElevationLayer);
        if (ActiveLayerFilter.IsOverview)
        {
            ActiveLayerFilter = BlueprintLayerFilter.Layer(1);
        }
        else if (ActiveLayerFilter.IsElevation)
        {
            ActiveLayerFilter = ActiveLayerFilter.LayerNumber < maxLayer
                ? BlueprintLayerFilter.Layer(ActiveLayerFilter.LayerNumber + 1)
                : BlueprintLayerFilter.Water;
        }
        else
        {
            ActiveLayerFilter = BlueprintLayerFilter.DeltaOverview;
        }
    }

    public string FormatOverlayHoverText(int gx, int gy)
    {
        var diff = _currentDiff;
        if (diff is null || (uint)gx >= (uint)diff.Width || (uint)gy >= (uint)diff.Height)
            return string.Empty;

        if (diff.PlazaRect is { } p && p.Contains(gx, gy))
            return $"({gx}, {gy}) 广场锚点";

        var cell = diff.Cells[gy, gx];
        if (cell.Kind == DiffCellKind.OutOfBounds)
            return $"({gx}, {gy}) 边界外";

        return $"({gx}, {gy}) {cell.Live.FormatShortLabel()} -> {cell.Target.FormatShortLabel()}";
    }

    [RelayCommand]
    private void FocusZone(BlueprintZoneItem? zone)
    {
        if (zone is null) return;
        SelectedZone = zone;
        FocusZoneRequested?.Invoke(this, zone);
    }

    [RelayCommand]
    private void ClearZoneFocus()
    {
        SelectedZone = null;
        ResetViewRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void FocusWaterBody(WaterBodyOverlayItem? waterBody)
    {
        if (waterBody is null) return;
        SelectedWaterBody = waterBody;
        FocusRectRequested?.Invoke(this, waterBody.BoundsRect);
    }

    [RelayCommand]
    private void ClearWaterBodyFocus()
    {
        SelectedWaterBody = null;
        HoveredWaterBody = null;
        ResetViewRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void ToggleMiniOverlay()
    {
        MiniOverlayToggleRequested?.Invoke(this, !IsMiniOverlayOpen);
    }

    public void ClearHoverCell()
    {
        HoverCoordText = "移动光标查看格位详情";
        HoverCompareText = string.Empty;
        HoverZoneText = string.Empty;
        if (HoveredWaterBody is not null)
            HoveredWaterBody = null;
    }

    public void UpdateHoverCell(int gx, int gy)
    {
        if (ActiveViewMode == BlueprintViewMode.LiveCache)
        {
            UpdateHoverLiveCacheCell(gx, gy);
            return;
        }

        if (ActiveViewMode == BlueprintViewMode.BlueprintOnly)
        {
            UpdateHoverBlueprintOnlyCell(gx, gy);
            return;
        }

        if (HoveredWaterBody is not null)
            HoveredWaterBody = null;

        var diff = _currentDiff;
        if (diff is null || (uint)gx >= (uint)diff.Width || (uint)gy >= (uint)diff.Height)
        {
            ClearHoverCell();
            return;
        }

        HoverCoordText = FormatCoordWithPlaza(gx, gy, diff.PlazaRect);

        var cell = diff.Cells[gy, gx];
        if (diff.PlazaRect is { } p2 && p2.Contains(gx, gy))
        {
            HoverCompareText = "广场锚点区 (不可施工)";
            HoverZoneText = $"广场 {p2.Width}x{p2.Height}";
            return;
        }

        string actionHint = cell.Kind switch
        {
            DiffCellKind.TooLow => $"需填高 +{cell.ElevationDelta} 层",
            DiffCellKind.TooHigh => $"需挖低 {cell.ElevationDelta} 层",
            DiffCellKind.MissingWater => "需挖水体",
            DiffCellKind.ExtraWater => "需填平多余水体",
            DiffCellKind.WaterElevationMismatch => $"水体高度差 {(cell.ElevationDelta > 0 ? "+" : "")}{cell.ElevationDelta}",
            DiffCellKind.AlignedFeature => "已对齐",
            DiffCellKind.AlignedEmpty => "平地一致",
            _ => "边界外",
        };

        HoverCompareText = $"当前: {cell.Live.FormatShortLabel()} -> 目标: {cell.Target.FormatShortLabel()} [{actionHint}]";

        if (cell.ZoneId > 0)
        {
            var zone = diff.Zones.FirstOrDefault(z => z.Id == cell.ZoneId);
            HoverZoneText = zone is not null ? $"{zone.Name} ({zone.SizeText}, {zone.ProgressText})" : string.Empty;
        }
        else
        {
            HoverZoneText = string.Empty;
        }
    }

    private void UpdateHoverLiveCacheCell(int gx, int gy)
    {
        var live = _liveGrid;
        if (live is null || (uint)gx >= (uint)live.Width || (uint)gy >= (uint)live.Height)
        {
            ClearHoverCell();
            return;
        }

        HoverCoordText = FormatCoordWithPlaza(gx, gy, live.PlazaRect);

        if (live.PlazaRect is { } p && p.Contains(gx, gy))
        {
            HoveredWaterBody = null;
            HoverCompareText = "缓存地形: 广场锚点区";
            HoverZoneText = $"广场 {p.Width}x{p.Height}";
            return;
        }

        var cell = live.Cells[gy, gx];
        var hitWater = BlueprintWaterBodyMapper.HitTest(WaterBodies, gx, gy);
        if (!ReferenceEquals(HoveredWaterBody, hitWater))
            HoveredWaterBody = hitWater;

        if (hitWater is not null)
        {
            HoverCompareText = $"{hitWater.KindLabel} {hitWater.Id} · {hitWater.Width}x{hitWater.Height} ({hitWater.TotalCells}格) · {hitWater.ElevationTier}层 · {hitWater.FishingBadgeText}";
            HoverZoneText = hitWater.Advice;
            return;
        }

        string extra = string.Empty;
        var cache = _latestLiveCache;
        if (cache is not null)
        {
            int ox = cache.Diagnostics.IsHexiaAligned && live.Width == PetitMakerBlueprintParser.HexiaWidth
                ? IslandTerrainDiagnostics.HexiaOffsetX : 0;
            int oy = cache.Diagnostics.IsHexiaAligned && live.Height == PetitMakerBlueprintParser.HexiaHeight
                ? IslandTerrainDiagnostics.HexiaOffsetY : 0;
            int sr = gy + oy;
            int sc = gx + ox;
            int srcH = cache.Fused.InlandWaterMask.GetLength(0);
            int srcW = cache.Fused.InlandWaterMask.GetLength(1);
            if ((uint)sr < (uint)srcH && (uint)sc < (uint)srcW)
            {
                var tags = new List<string>(3);
                if (cache.Fused.WaterfallSpoutMask is not null && cache.Fused.WaterfallSpoutMask[sr, sc])
                    tags.Add("瀑布落水口");
                if (cache.Fused.Layers.TryGetValue("Cliff", out var cliff) && cliff[sr, sc])
                    tags.Add("崖壁");
                if (cache.Fused.Layers.TryGetValue("Farmland", out var farm) && farm[sr, sc])
                    tags.Add("农田");
                if (cache.Fused.PhysicalColliderMask is not null && cache.Fused.PhysicalColliderMask[sr, sc])
                    tags.Add("障碍/建筑");
                if (tags.Count > 0)
                    extra = $" [{string.Join("/", tags)}]";
            }
        }

        HoverCompareText = $"缓存地形: {cell.FormatShortLabel()}{extra}";
        HoverZoneText = string.Empty;
    }

    private void UpdateHoverBlueprintOnlyCell(int gx, int gy)
    {
        if (HoveredWaterBody is not null)
            HoveredWaterBody = null;

        var bp = _targetBlueprint;
        if (bp is null || (uint)gx >= (uint)bp.Width || (uint)gy >= (uint)bp.Height)
        {
            ClearHoverCell();
            return;
        }

        HoverCoordText = FormatCoordWithPlaza(gx, gy, bp.PlazaRect);

        if (bp.PlazaRect is { } p && p.Contains(gx, gy))
        {
            HoverCompareText = "蓝图地形: 广场锚点区";
            HoverZoneText = $"广场 {p.Width}x{p.Height}";
            return;
        }

        var cell = bp.Cells[gy, gx];
        HoverCompareText = $"蓝图目标: {cell.FormatShortLabel()}";

        var diff = _currentDiff;
        if (diff is not null && (uint)gx < (uint)diff.Width && (uint)gy < (uint)diff.Height)
        {
            int zid = diff.Cells[gy, gx].ZoneId;
            if (zid > 0)
            {
                var zone = diff.Zones.FirstOrDefault(z => z.Id == zid);
                HoverZoneText = zone is not null ? $"{zone.Name} ({zone.SizeText})" : string.Empty;
                return;
            }
        }

        HoverZoneText = string.Empty;
    }

    private static string FormatCoordWithPlaza(int gx, int gy, GridRect? plaza)
    {
        if (plaza is not { } p) return $"坐标 ({gx}, {gy})";
        int relX = gx - p.X;
        int relY = gy - p.Y;
        string sx = relX >= 0 ? $"+{relX}" : relX.ToString();
        string sy = relY >= 0 ? $"+{relY}" : relY.ToString();
        return $"坐标 ({gx}, {gy}) · 距广场({sx}, {sy})";
    }

    private void OnCacheChanged()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(OnCacheChanged);
            return;
        }

        var state = _cache.State;
        if (!state.Consented || ReferenceEquals(_observedState, state)) return;
        _observedState = state;
        IsDisclaimerVisible = false;
        HasLiveCache = false;
        OnPropertyChanged(nameof(CanSyncCache));
        OnPropertyChanged(nameof(CanToggleWatch));
        _loadingTerrain = LoadSharedTerrainAsync(state);
    }

    private async Task LoadSharedTerrainAsync(IslandCacheState state)
    {
        if (state.Loading)
        {
            CacheStatusText = "正在读取岛屿缓存";
            return;
        }
        if (state.Snapshot is not { } snapshot)
        {
            ClearLiveCache(state.Error ?? "未读取本地缓存");
            return;
        }

        try
        {
            if (state.Source is { } source)
            {
                if (!AvailableCacheSets.Contains(source))
                {
                    var previous = AvailableCacheSets.FirstOrDefault(item => item.Uid == source.Uid &&
                        item.MapKey == source.MapKey && item.RootPath == source.RootPath);
                    if (previous is not null) AvailableCacheSets.Remove(previous);
                    AvailableCacheSets.Add(source);
                }
                SelectedCacheSet = source;
            }

            CacheStatusText = "正在分析岛屿地形与水体";
            var result = await _service.LoadLiveCacheAsync(snapshot);
            if (!ReferenceEquals(_cache.State, state)) return;
            if (_latestLiveCache?.Diagnostics is { } prior &&
                (prior.Uid != snapshot.Uid || prior.MapKeyPrefix != snapshot.MapKey.Prefix))
            {
                _previousDiff = null;
                SelectedZone = null;
                SelectedWaterBody = null;
            }
            HoveredWaterBody = null;
            ApplyLiveCacheResult(result);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Blueprint terrain analysis failed");
            if (ReferenceEquals(_cache.State, state))
                ClearLiveCache($"地形分析失败：{ex.Message}");
        }
    }

    private void ClearLiveCache(string message)
    {
        _latestLiveCache = null;
        _liveGrid = null;
        _previousDiff = null;
        _currentDiff = null;
        HasLiveCache = false;
        SelectedWaterBody = HoveredWaterBody = null;
        WaterBodies = [];
        GroundPondCount = WaterfallPoolCount = HighlandPondCount = TotalWaterBodyCount = 0;
        CacheEcologySummaryText = "同步本地缓存后显示水体生态与地形特征";
        SelectedZone = null;
        Zones = [];
        CompletionPercent = 0;
        TooLowCount = TooHighCount = MissingWaterCount = ExtraWaterCount = TotalMismatchCount = 0;
        UpdateMaxElevationLayer();
        if (_targetBlueprint is not null)
            RecomputeDiff(DateTime.Now);
        else
            ReRenderVisuals();
        CacheStatusText = SavePulseText = message;
        HasSavePulse = false;
    }

    public void ApplyLiveCacheResult(LiveCacheLoadResult result)
    {
        _latestLiveCache = result;
        _liveGrid = result.LiveGrid;
        HasLiveCache = true;
        UpdateMaxElevationLayer();
        CacheStatusText = $"UID {result.Diagnostics.Uid} · {result.Diagnostics.MapKeyPrefix} ({result.SyncedAt:HH:mm:ss})";

        var diag = result.Diagnostics;
        var mappedWater = BlueprintWaterBodyMapper.BuildOverlayItems(result.Fused, diag, preferHexiaFrame: true);
        WaterBodies = mappedWater;
        TotalWaterBodyCount = diag.TotalWaterBodies;
        GroundPondCount = diag.GroundPondCount;
        WaterfallPoolCount = diag.WaterfallPoolCount;
        HighlandPondCount = diag.HighlandPondCount;
        CacheEcologySummaryText =
            $"水体 {diag.TotalWaterBodies} 处 (平地 {diag.GroundPondCount} / 瀑布 {diag.WaterfallPoolCount} / 高地 {diag.HighlandPondCount}) · 空地 {diag.BugHabitat.OpenGrassPercent:F0}% · 崖壁 {result.Fused.CliffCells}";

        if (SelectedWaterBody is not null)
        {
            SelectedWaterBody = mappedWater.FirstOrDefault(w => w.Id == SelectedWaterBody.Id)
                ?? mappedWater.FirstOrDefault(w => w.MinX == SelectedWaterBody.MinX && w.MinY == SelectedWaterBody.MinY);
        }

        if (_targetBlueprint is not null)
        {
            RecomputeDiff(result.SyncedAt);
        }
        else
        {
            // No blueprint yet: show live terrain preview cleanly
            var liveOnlyDiff = BlueprintDiffEngine.ComputeDiff(result.LiveGrid, result.LiveGrid);
            _currentDiff = liveOnlyDiff;
            Zones = liveOnlyDiff.Zones;
            CompletionPercent = 100.0;
            TooLowCount = 0;
            TooHighCount = 0;
            MissingWaterCount = 0;
            ExtraWaterCount = 0;
            TotalMismatchCount = 0;
            SavePulseText = $"已同步 {result.SyncedAt:HH:mm:ss} | 已载入实时岛屿地形，请导入目标蓝图";
            HasSavePulse = true;
            ReRenderVisuals();
        }
    }

    private void RecomputeDiff(DateTime syncedAt)
    {
        if (_targetBlueprint is null) return;

        var diff = BlueprintDiffEngine.ComputeDiff(_targetBlueprint, _liveGrid);
        var pulse = BlueprintDiffEngine.ComputeSaveDelta(_previousDiff, diff, syncedAt);
        _previousDiff = diff;
        _currentDiff = diff;

        CompletionPercent = diff.CompletionPercent;
        TooLowCount = diff.TooLowCount;
        TooHighCount = diff.TooHighCount;
        MissingWaterCount = diff.MissingWaterCount;
        ExtraWaterCount = diff.ExtraWaterCount;
        TotalMismatchCount = diff.TotalMismatchCount;
        Zones = diff.Zones;
        BlueprintStructureSummaryText =
            $"尺寸 {_targetBlueprint.Width}x{_targetBlueprint.Height} · 特征格 {diff.TotalTargetFeatureCells} · 摆件/标注 {_targetBlueprint.ObjectCount}";

        // Re-bind selected zone by matching bounding overlap/id after refresh
        if (SelectedZone is not null)
        {
            SelectedZone = diff.Zones.FirstOrDefault(z => z.Id == SelectedZone.Id)
                ?? diff.Zones.FirstOrDefault(z => z.MinX == SelectedZone.MinX && z.MinY == SelectedZone.MinY);
        }

        SavePulseText = pulse.SummaryText;
        HasSavePulse = true;
        ReRenderVisuals();
    }

    private void UpdateMaxElevationLayer()
    {
        int nextMax = BlueprintDiffEngine.DetectMaxElevationLayer(
            _liveGrid,
            _targetBlueprint,
            BlueprintDiffEngine.DefaultMaxElevationLayer);
        MaxElevationLayer = nextMax;
        RebuildLayerTabs(nextMax);

        if (ActiveLayerFilter.IsElevation && ActiveLayerFilter.LayerNumber > nextMax)
        {
            ActiveLayerFilter = BlueprintLayerFilter.Layer(nextMax);
        }
        else
        {
            SyncLayerTabSelection();
        }
    }

    private void RebuildLayerTabs(int maxLayer)
    {
        int targetCount = Math.Max(1, maxLayer);
        if (LayerTabs.Count == targetCount)
        {
            SyncLayerTabSelection();
            return;
        }

        LayerTabs.Clear();
        for (int n = 1; n <= targetCount; n++)
        {
            int layer = n;
            bool selected = ActiveLayerFilter.IsElevation && ActiveLayerFilter.LayerNumber == layer;
            LayerTabs.Add(new BlueprintLayerTabItem(
                layerNumber: layer,
                swatchHex: BlueprintDiffRenderer.GetLandElevationHex(layer),
                selectLayerCommand: new RelayCommand(() => SelectElevationLayer(layer)),
                isSelected: selected));
        }
    }

    private void SyncLayerTabSelection()
    {
        foreach (var tab in LayerTabs)
        {
            tab.IsSelected = ActiveLayerFilter.IsElevation && ActiveLayerFilter.LayerNumber == tab.LayerNumber;
        }
    }

    private void ReRenderVisuals()
    {
        if (ActiveViewMode == BlueprintViewMode.LiveCache)
        {
            if (_latestLiveCache is not null && _liveGrid is not null)
            {
                DiffImage = BlueprintDiffRenderer.RenderLiveCacheBitmap(
                    _latestLiveCache.Fused,
                    _latestLiveCache.Diagnostics,
                    _liveGrid,
                    ActiveLayerFilter);
            }
            else
            {
                DiffImage = null;
            }
        }
        else if (ActiveViewMode == BlueprintViewMode.BlueprintOnly)
        {
            DiffImage = _targetBlueprint is not null
                ? BlueprintDiffRenderer.RenderBlueprintOnlyBitmap(_targetBlueprint, ActiveLayerFilter, SelectedZone)
                : null;
        }
        else
        {
            var diff = _currentDiff;
            DiffImage = diff is not null
                ? BlueprintDiffRenderer.RenderDiffBitmap(diff, ActiveLayerFilter, SelectedZone)
                : null;
        }

        // Mini overlay always tracks BuildDiff (or falls back to current canvas)
        var diffForMini = _currentDiff;
        if (diffForMini is null)
        {
            MiniOverlayCropRect = null;
            MiniOverlayImage = DiffImage;
            return;
        }

        if (SelectedZone is not null)
        {
            var crop = BlueprintDiffRenderer.ComputeZoneCropRect(diffForMini, SelectedZone, paddingCells: 5);
            MiniOverlayCropRect = crop;
            int miniCellPx = Math.Clamp(240 / Math.Max(crop.Width, crop.Height), 5, 14);
            MiniOverlayImage = BlueprintDiffRenderer.RenderDiffBitmap(diffForMini, ActiveLayerFilter, SelectedZone, miniCellPx, crop);
        }
        else
        {
            MiniOverlayCropRect = null;
            MiniOverlayImage = BlueprintDiffRenderer.RenderDiffBitmap(diffForMini, ActiveLayerFilter, null);
        }
    }
}
