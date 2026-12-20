using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using BetterPetitPlanet.GameTask.Common;
using BetterPetitPlanet.GameTask.Navigation.V2.Diagnostics;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public partial class MinimapNavigationPageViewModel : ObservableObject
{
    private readonly IIslandCacheSessionService _cache;
    private bool _active;
    private bool _rendering;
    private int _version;
    private bool _pendingTrail;

    public MinimapNavigationPageViewModel(IIslandCacheSessionService cache) => _cache = cache;

    public string[] Layers => ["全部", .. State.Summary?.Layers.Select(l => $"L{l}") ?? []];
    internal int? SelectedLayer => State.Summary is { } s && LayerIndex > 0 && LayerIndex <= s.Layers.Length
        ? s.Layers[LayerIndex - 1] : null;
    public string TrailHint => !ShowTrail || !HasMap ? string.Empty
        : _cache.HasTrail(SelectedLayer) ? "绿圈起点 · 红点当前位置或终点"
        : _cache.HasTrail(null) ? "本层暂无轨迹，请切换至全部" : "暂无轨迹，开始巡逻或导航后显示";
    public IslandCacheState State => _cache.State;
    public bool HasMap => State.Summary is not null;
    public bool CanRead => !HasMap && !State.Loading;
    public bool CanRefresh => HasMap && !State.Loading;
    public string Elevations => State.Summary is { } s ? string.Join("  ", s.Layers.Select(l => $"L{l}")) : "—";
    public string FishingCount => State.Summary is { } s ? (s.CoastalSpots + s.InlandSpots).ToString() : "—";
    public string FishingDetail => State.Summary is { } s ? $"海岸 {s.CoastalSpots} · 内陆 {s.InlandSpots}" : "海岸与内陆候选钓点";
    public string TreeCount => State.Summary?.TreeAnchors.ToString() ?? "—";
    public string Updated => State.Summary?.UpdatedUtc.ToLocalTime().ToString("MM-dd HH:mm") ?? "—";
    public string IslandOverviewHint => State.Summary is { } summary
        ? $"地图编号：{summary.Key.Id}。刷新缓存可更新高程层、钓点和树木统计。"
        : "读取岛屿缓存后可查看地图编号、高程层、钓点和树木数量。";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(TrailHint))] private int _layerIndex;
    [ObservableProperty] private bool _showFishing = true;
    [ObservableProperty] private bool _showTrees = true;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(TrailHint))] private bool _showTrail = true;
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
            StateChanged();
        }
        else
        {
            _cache.Changed -= StateChanged;
            _cache.TrailChanged -= TrailChanged;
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
        if (!_active || !ShowTrail) return;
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
                var options = new IslandPreview(SelectedLayer, ShowFishing, ShowTrees, ShowTrail);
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
