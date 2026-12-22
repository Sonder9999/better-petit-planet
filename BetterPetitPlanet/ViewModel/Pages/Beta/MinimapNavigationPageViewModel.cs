using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.Common;
using BetterPetitPlanet.GameTask.Navigation.V2.Diagnostics;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public partial class MinimapNavigationPageViewModel : ObservableObject
{
    private readonly IIslandCacheSessionService _cache;
    private readonly IMinimapNavigationService? _minimap;
    private readonly MinimapOverlayCoordinator? _hudCoordinator;
    private readonly NavRunCoordinator? _navCoordinator;
    private bool _active;
    private bool _rendering;
    private int _version;
    private bool _pendingTrail;
    private bool _syncingOptions;

    public MinimapNavigationPageViewModel(
        IIslandCacheSessionService cache,
        IMinimapNavigationService? minimap = null,
        MinimapOverlayCoordinator? hudCoordinator = null,
        NavRunCoordinator? navCoordinator = null)
    {
        _cache = cache;
        _minimap = minimap;
        _hudCoordinator = hudCoordinator;
        _navCoordinator = navCoordinator;
        if (_navCoordinator is not null)
        {
            _latestRunSnapshot = _navCoordinator.CurrentSnapshot;
            _latestMinimap = _navCoordinator.LatestMinimap;
        }
        SyncOptionsFromService();
    }

    public string[] Layers => ["全部", .. State.Summary?.Layers.Select(l => $"L{l}") ?? []];
    public string[] BaseLayerOptions { get; } = ["缓存层", "扫描层"];
    public string[] ViewModeOptions { get; } = ["全图模式", "追踪模式"];

    internal int? SelectedLayer => State.Summary is { } s && LayerIndex > 0 && LayerIndex <= s.Layers.Length
        ? s.Layers[LayerIndex - 1] : null;
    public MinimapBaseLayer SelectedBaseLayer => SelectedBaseLayerIndex == 1
        ? MinimapBaseLayer.ScanAtlas : MinimapBaseLayer.Cache;
    public MinimapViewMode SelectedViewMode => SelectedViewModeIndex == 1
        ? MinimapViewMode.FollowPlayer : MinimapViewMode.FullIsland;
    public bool FollowPlayerZoom => SelectedViewMode == MinimapViewMode.FollowPlayer;
    public string RadarBaseMapLabel => SelectedBaseLayer == MinimapBaseLayer.ScanAtlas && !HasLayerFallbackHint
        ? "扫描层" : "缓存层";
    public MinimapSnapshot? ActiveMinimap => ShowTrail && LatestMinimap is { } snap &&
        (State.Summary is null || snap.Map == State.Summary.Key) ? snap : null;

    public string TrailHint => !ShowTrail || !HasMap || ActiveMinimap is not null ? string.Empty
        : _cache.HasTrail(SelectedLayer) ? "绿圈起点 · 红点当前位置或终点"
        : _cache.HasTrail(null) ? "本层暂无轨迹，请切换至全部" : "暂无轨迹，开始巡逻或导航后显示";

    public string LayerFallbackHint
    {
        get
        {
            if (SelectedBaseLayer != MinimapBaseLayer.ScanAtlas || !HasMap)
                return string.Empty;
            if (!State.HasAtlas)
                return "暂无对齐扫图，已回退缓存层";
            if (State.Map?.AtlasPath is { Length: > 0 } path && !File.Exists(path))
                return "扫图文件缺失，已回退缓存层";
            return string.Empty;
        }
    }

    public bool HasLayerFallbackHint => !string.IsNullOrEmpty(LayerFallbackHint);
    public IslandCacheState State => _cache.State;
    public bool HasMap => State.Summary is not null;
    public bool CanRead => !HasMap && !State.Loading;
    public bool CanRefresh => HasMap && !State.Loading;
    public string Elevations => State.Summary is { } s ? string.Join("  ", s.Layers.Select(l => $"L{l}")) : "—";
    public string FishingCount => State.Summary is { } s ? (s.CoastalSpots + s.InlandSpots).ToString() : "—";
    public string FishingDetail => State.Summary is { } s ? $"海岸 {s.CoastalSpots} · 内陆 {s.InlandSpots}" : "海岸与内陆候选钓点";
    public string TreeCount => State.Summary?.TreeAnchors.ToString() ?? "—";
    public string AtlasStatusText => !HasMap ? "—" : State.HasAtlas ? "已对齐" : "未对齐";
    public string AtlasStatusDetail => !HasMap
        ? "读取缓存后自动检测扫图对齐状态"
        : State.HasAtlas
            ? State.Map?.AtlasAlignmentMode == "SouthCoastDockFallback"
                ? "已对齐（南岸港口兜底模式）"
                : "已对齐（全岛四边联合模式）"
            : State.Map?.AtlasStatus == AtlasAlignmentStatus.AlignmentFailed
                ? "扫图与缓存未能对齐，当前仅使用缓存层"
                : "未找到对齐扫图，当前仅使用缓存层";
    public string Updated => State.Summary?.UpdatedUtc.ToLocalTime().ToString("MM-dd HH:mm") ?? "—";
    public string IslandOverviewHint => State.Summary is { } summary
        ? $"地图编号：{summary.Key.Id}。刷新缓存可更新高程层、钓点和树木统计。"
        : "读取岛屿缓存后可查看地图编号、高程层、钓点和树木数量。";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(TrailHint))] private int _layerIndex;
    [ObservableProperty] private bool _showFishing = true;
    [ObservableProperty] private bool _showTrees = true;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(TrailHint), nameof(ActiveMinimap))] private bool _showTrail = true;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SelectedBaseLayer), nameof(LayerFallbackHint), nameof(HasLayerFallbackHint), nameof(RadarBaseMapLabel))]
    private int _selectedBaseLayerIndex;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SelectedViewMode), nameof(FollowPlayerZoom))]
    private int _selectedViewModeIndex;
    [ObservableProperty] private bool _showFloatingHud;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ActiveMinimap))] private MinimapSnapshot? _latestMinimap;
    [ObservableProperty] private NavRunSnapshot? _latestRunSnapshot;
    [ObservableProperty] private bool _confirming;
    [ObservableProperty] private BitmapSource? _preview;
    [ObservableProperty] private string _emptyText = "尚未读取岛屿缓存";

    public void SetActive(bool active)
    {
        if (_active == active) return;
        _active = active;
        if (active)
        {
            _cache.Changed += StateChanged;
            _cache.TrailChanged += TrailChanged;
            if (_minimap is not null) _minimap.OptionsChanged += OnServiceOptionsChanged;
            if (_navCoordinator is not null)
            {
                _navCoordinator.MinimapUpdated += OnNavMinimapUpdated;
                _navCoordinator.SnapshotChanged += OnNavSnapshotChanged;
                LatestMinimap = _navCoordinator.LatestMinimap;
                LatestRunSnapshot = _navCoordinator.CurrentSnapshot;
            }
            SyncOptionsFromService();
            StateChanged();
        }
        else
        {
            _cache.Changed -= StateChanged;
            _cache.TrailChanged -= TrailChanged;
            if (_minimap is not null) _minimap.OptionsChanged -= OnServiceOptionsChanged;
            if (_navCoordinator is not null)
            {
                _navCoordinator.MinimapUpdated -= OnNavMinimapUpdated;
                _navCoordinator.SnapshotChanged -= OnNavSnapshotChanged;
            }
            _version++;
            Preview = null;
            Confirming = false;
        }
    }

    [RelayCommand]
    private async Task ReadAsync()
    {
        if (!CanRead) return;
        if (!State.Consented) Confirming = true;
        else await _cache.ReadAsync();
    }

    [RelayCommand]
    private async Task ConfirmAsync()
    {
        if (!Confirming || State.Consented) return;
        Confirming = false;
        await _cache.ReadAsync(confirm: true);
    }

    [RelayCommand]
    private void Cancel() => Confirming = false;

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (CanRefresh) await _cache.ReadAsync();
    }

    private void SyncOptionsFromService()
    {
        if (_minimap is null) return;
        _syncingOptions = true;
        try
        {
            SelectedBaseLayerIndex = _minimap.BaseLayer == MinimapBaseLayer.ScanAtlas ? 1 : 0;
            SelectedViewModeIndex = _minimap.ViewMode == MinimapViewMode.FollowPlayer ? 1 : 0;
            ShowFloatingHud = _minimap.ShowFloatingHud;
        }
        finally
        {
            _syncingOptions = false;
        }
    }

    private void OnServiceOptionsChanged() => Dispatch(() =>
    {
        if (!_active) return;
        SyncOptionsFromService();
        OnPropertyChanged(nameof(LayerFallbackHint));
        OnPropertyChanged(nameof(HasLayerFallbackHint));
        OnPropertyChanged(nameof(RadarBaseMapLabel));
        RequestRender();
    });

    private void OnNavMinimapUpdated(MinimapSnapshot snap) => Dispatch(() =>
    {
        if (!_active) return;
        LatestMinimap = snap;
    });

    private void OnNavSnapshotChanged(NavRunSnapshot snap) => Dispatch(() =>
    {
        if (!_active) return;
        LatestRunSnapshot = snap;
    });

    private void StateChanged() => Dispatch(() =>
    {
        if (!_active) return;
        if (State.Consented) Confirming = false;
        EmptyText = State.Loading ? "正在读取岛屿缓存" : HasMap ? "正在绘制" : "尚未读取岛屿缓存";
        Preview = null;
        LayerIndex = 0;
        OnPropertyChanged(string.Empty);
        OnPropertyChanged(nameof(LayerIndex));
        RequestRender();
    });

    private void TrailChanged() => Dispatch(() =>
    {
        if (!_active || (!ShowTrail && SelectedViewMode != MinimapViewMode.FollowPlayer)) return;
        OnPropertyChanged(nameof(TrailHint));
        if (_rendering) _pendingTrail = true;
        else RequestRender();
    });

    private static void Dispatch(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess()) dispatcher.BeginInvoke(action);
        else action();
    }

    partial void OnLayerIndexChanged(int value) => RequestRender();
    partial void OnShowFishingChanged(bool value) => RequestRender();
    partial void OnShowTreesChanged(bool value) => RequestRender();
    partial void OnShowTrailChanged(bool value) => RequestRender();

    partial void OnSelectedBaseLayerIndexChanged(int value)
    {
        if (!_syncingOptions && _minimap is not null)
            _minimap.BaseLayer = SelectedBaseLayer;
        RequestRender();
    }

    partial void OnSelectedViewModeIndexChanged(int value)
    {
        if (!_syncingOptions && _minimap is not null)
            _minimap.ViewMode = SelectedViewMode;
        RequestRender();
    }

    partial void OnShowFloatingHudChanged(bool value)
    {
        if (_syncingOptions) return;
        if (_minimap is not null)
            _minimap.ShowFloatingHud = value;
        _hudCoordinator?.SetEnabled(value);
    }

    private async void RequestRender()
    {
        _version++;
        if (_rendering || !_active || !HasMap) return;
        _rendering = true;
        try
        {
            while (_active && HasMap)
            {
                _pendingTrail = false;
                int version = _version;
                bool renderStaticTrail = ShowTrail && ActiveMinimap is null;
                var options = new IslandPreview(
                    SelectedLayer,
                    ShowFishing,
                    ShowTrees,
                    renderStaticTrail,
                    BaseLayer: SelectedBaseLayer,
                    ViewMode: MinimapViewMode.FullIsland,
                    FocusPoint: _cache.LatestTrailPoint,
                    FollowRadiusCells: _minimap?.FollowRadiusCells ?? 30.0);
                var bitmap = await Task.Run(() =>
                {
                    using var image = _cache.Render(options);
                    return image is null ? null : AutomationFrameHelper.ToPreviewBitmapSource(image);
                });
                if (version != _version) continue;
                Preview = bitmap;
                if (!_pendingTrail) break;
                await Task.Delay(120);
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Island preview failed");
            EmptyText = "预览失败，请刷新";
            Preview = null;
        }
        finally { _rendering = false; }
    }
}
