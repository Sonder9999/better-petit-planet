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
using BetterPetitPlanet.GameTask.MapScanner.Reconstruct;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public partial class BlueprintGuidePageViewModel : ObservableObject
{
    private readonly IBlueprintGuideService _service;
    private readonly IConfigService _configService;
    private BlueprintGrid? _targetBlueprint;
    private BlueprintGrid? _liveGrid;
    private BlueprintDiffResult? _previousDiff;
    private BlueprintDiffResult? _currentDiff;

    public ObservableCollection<DiscoveredCacheSet> AvailableCacheSets { get; } = [];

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

    [ObservableProperty] private BlueprintLayerFilter _activeLayerFilter = BlueprintLayerFilter.DeltaOverview;
    [ObservableProperty] private WriteableBitmap? _diffImage;
    [ObservableProperty] private WriteableBitmap? _miniOverlayImage;

    [ObservableProperty] private IReadOnlyList<BlueprintZoneItem> _zones = [];
    [ObservableProperty] private BlueprintZoneItem? _selectedZone;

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
    public event EventHandler? ResetViewRequested;
    public event EventHandler<bool>? MiniOverlayToggleRequested;
    public event EventHandler? NavigateHomeRequested;

    public bool HasDiffImage => DiffImage is not null;
    public bool HasZones => Zones.Count > 0;
    public bool CanSyncCache => !IsBusy && !IsDisclaimerVisible;
    public bool CanExportJson => HasLiveCache && !IsBusy && !IsDisclaimerVisible;
    public bool CanToggleWatch => SelectedCacheSet is not null && !IsBusy && !IsDisclaimerVisible;
    public bool HasManualCacheDir => !string.IsNullOrWhiteSpace(ManualCacheDirOverride);
    public string WatchButtonText => IsWatching ? "停止监听" : "实时监听";
    public string FocusedZoneLabel => SelectedZone is not null ? SelectedZone.Name : "全岛总览";
    public string ActiveLayerLabel => ActiveLayerFilter switch
    {
        BlueprintLayerFilter.Layer1 => "1层",
        BlueprintLayerFilter.Layer2 => "2层",
        BlueprintLayerFilter.Layer3 => "3层",
        BlueprintLayerFilter.Layer4 => "4层",
        BlueprintLayerFilter.Water => "水体",
        _ => "总览差值",
    };

    public bool IsDeltaOverview => ActiveLayerFilter == BlueprintLayerFilter.DeltaOverview;
    public bool IsLayer1 => ActiveLayerFilter == BlueprintLayerFilter.Layer1;
    public bool IsLayer2 => ActiveLayerFilter == BlueprintLayerFilter.Layer2;
    public bool IsLayer3 => ActiveLayerFilter == BlueprintLayerFilter.Layer3;
    public bool IsLayer4 => ActiveLayerFilter == BlueprintLayerFilter.Layer4;
    public bool IsWater => ActiveLayerFilter == BlueprintLayerFilter.Water;

    public BlueprintDiffResult? CurrentDiff => _currentDiff;
    public GridRect? MiniOverlayCropRect { get; private set; }

    public BlueprintGuidePageViewModel(IBlueprintGuideService service, IConfigService configService)
    {
        _service = service;
        _configService = configService;
        _service.LiveCacheUpdated += OnLiveCacheUpdated;
        _service.WatcherError += OnWatcherError;

        bool accepted = _configService.Config.General.BlueprintGuideDisclaimerAccepted;
        _isDisclaimerVisible = !accepted;
        _isDisclaimerChecked = false;

        if (accepted)
        {
            RefreshCacheSets();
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

    partial void OnSelectedZoneChanged(BlueprintZoneItem? value)
    {
        OnPropertyChanged(nameof(FocusedZoneLabel));
        ReRenderVisuals();
    }

    partial void OnActiveLayerFilterChanged(BlueprintLayerFilter value)
    {
        OnPropertyChanged(nameof(ActiveLayerLabel));
        OnPropertyChanged(nameof(IsDeltaOverview));
        OnPropertyChanged(nameof(IsLayer1));
        OnPropertyChanged(nameof(IsLayer2));
        OnPropertyChanged(nameof(IsLayer3));
        OnPropertyChanged(nameof(IsLayer4));
        OnPropertyChanged(nameof(IsWater));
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
        if (IsBusy || IsDisclaimerVisible) return;
        IsBusy = true;
        try
        {
            if (SelectedCacheSet is null)
                RefreshCacheSets();

            var target = SelectedCacheSet;
            string? overrideDir = !string.IsNullOrWhiteSpace(ManualCacheDirOverride)
                ? ManualCacheDirOverride
                : target?.RootPath;

            var result = await _service.LoadLiveCacheAsync(
                customRootOverride: overrideDir,
                uidFilter: target?.Uid,
                mapKeyFilter: target?.MapKey);

            ApplyLiveCacheResult(result);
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

        if (!HasLiveCache)
            await SyncLiveCacheAsync();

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
            _targetBlueprint = grid;
            _previousDiff = null;
            SelectedZone = null;
            HasBlueprint = true;
            BlueprintTitleText = $"{grid.Name} ({grid.Width}x{grid.Height})";
            RecomputeDiff(DateTime.Now);
            ResetViewRequested?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            BlueprintTitleText = $"蓝图导入失败: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ExportPetitMakerJsonAsync(string? mode)
    {
        if (!CanExportJson) return;
        bool includeFootprints = !string.Equals(mode, "terrain", StringComparison.OrdinalIgnoreCase) && ExportIncludeFootprints;
        string suffix = includeFootprints ? "full" : "terrain";
        string mapTag = _service.LatestLiveCache?.Diagnostics.MapKeyPrefix ?? "island";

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
            await _service.ExportPetitMakerJsonAsync(dialog.FileName, includeFootprints);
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
    private void SelectLayerFilter(string? filterName)
    {
        ActiveLayerFilter = filterName switch
        {
            "L1" => BlueprintLayerFilter.Layer1,
            "L2" => BlueprintLayerFilter.Layer2,
            "L3" => BlueprintLayerFilter.Layer3,
            "L4" => BlueprintLayerFilter.Layer4,
            "Water" => BlueprintLayerFilter.Water,
            _ => BlueprintLayerFilter.DeltaOverview,
        };
    }

    [RelayCommand]
    private void CycleLayerFilter()
    {
        ActiveLayerFilter = ActiveLayerFilter switch
        {
            BlueprintLayerFilter.DeltaOverview => BlueprintLayerFilter.Layer1,
            BlueprintLayerFilter.Layer1 => BlueprintLayerFilter.Layer2,
            BlueprintLayerFilter.Layer2 => BlueprintLayerFilter.Layer3,
            BlueprintLayerFilter.Layer3 => BlueprintLayerFilter.Layer4,
            BlueprintLayerFilter.Layer4 => BlueprintLayerFilter.Water,
            _ => BlueprintLayerFilter.DeltaOverview,
        };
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
    private void ToggleMiniOverlay()
    {
        MiniOverlayToggleRequested?.Invoke(this, !IsMiniOverlayOpen);
    }

    public void UpdateHoverCell(int gx, int gy)
    {
        var diff = _currentDiff;
        if (diff is null || (uint)gx >= (uint)diff.Width || (uint)gy >= (uint)diff.Height)
        {
            HoverCoordText = "移动光标查看格位详情";
            HoverCompareText = string.Empty;
            HoverZoneText = string.Empty;
            return;
        }

        string plazaRel = string.Empty;
        if (diff.PlazaRect is { } p)
        {
            int relX = gx - p.X;
            int relY = gy - p.Y;
            string sx = relX >= 0 ? $"+{relX}" : relX.ToString();
            string sy = relY >= 0 ? $"+{relY}" : relY.ToString();
            plazaRel = $" · 距广场({sx}, {sy})";
        }

        HoverCoordText = $"坐标 ({gx}, {gy}){plazaRel}";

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

    private void OnLiveCacheUpdated(object? sender, LiveCacheLoadResult result)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            ApplyLiveCacheResult(result);
        else
            dispatcher.BeginInvoke(() => ApplyLiveCacheResult(result));
    }

    private void OnWatcherError(object? sender, string message)
    {
        var dispatcher = Application.Current?.Dispatcher;
        void Apply() => CacheStatusText = $"同步重试中: {message}";
        if (dispatcher is null || dispatcher.CheckAccess()) Apply();
        else dispatcher.BeginInvoke(Apply);
    }

    private void ApplyLiveCacheResult(LiveCacheLoadResult result)
    {
        _liveGrid = result.LiveGrid;
        HasLiveCache = true;
        CacheStatusText = $"UID {result.Diagnostics.Uid} · {result.Diagnostics.MapKeyPrefix} ({result.SyncedAt:HH:mm:ss})";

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

    private void ReRenderVisuals()
    {
        var diff = _currentDiff;
        if (diff is null)
        {
            DiffImage = null;
            MiniOverlayImage = null;
            return;
        }

        DiffImage = BlueprintDiffRenderer.RenderDiffBitmap(diff, ActiveLayerFilter, SelectedZone);

        if (SelectedZone is not null)
        {
            var crop = BlueprintDiffRenderer.ComputeZoneCropRect(diff, SelectedZone, paddingCells: 5);
            MiniOverlayCropRect = crop;
            int miniCellPx = Math.Clamp(240 / Math.Max(crop.Width, crop.Height), 5, 14);
            MiniOverlayImage = BlueprintDiffRenderer.RenderDiffBitmap(diff, ActiveLayerFilter, SelectedZone, miniCellPx, crop);
        }
        else
        {
            MiniOverlayCropRect = null;
            MiniOverlayImage = DiffImage;
        }
    }
}
