using System.Windows;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.GameTask.Common;
using BetterPetitPlanet.GameTask.Navigation.V2.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public partial class MinimapNavigationPageViewModel : ObservableObject
{
    private readonly IMinimapNavigationService _service;

    [ObservableProperty] private bool _minimapOverlayEnabled;
    [ObservableProperty] private bool _layeredAStarEnabled;
    [ObservableProperty] private int _minimapSizePx;
    [ObservableProperty] private int _minimapOpacityPercent;
    [ObservableProperty] private string _statusMessage;
    [ObservableProperty] private string _mapIdText = "未加载";
    [ObservableProperty] private string _layerText = "L0";
    [ObservableProperty] private string _driftText = "0.00 格";
    [ObservableProperty] private string _lastFixText = "无";
    [ObservableProperty] private string _traceText = "Seq 0 · 0 点";

    public int FishingSpotsCount => _service.FishingSpotsCount;
    public int BeachZonesCount => _service.BeachZonesCount;
    public int TreesAndOresCount => _service.TreesAndOresCount;
    public int FarmAndFlowerTilesCount => _service.FarmAndFlowerTilesCount;

    public MinimapNavigationPageViewModel(IMinimapNavigationService service)
    {
        _service = service;
        _minimapOverlayEnabled = service.MinimapOverlayEnabled;
        _layeredAStarEnabled = service.LayeredAStarEnabled;
        _minimapSizePx = service.MinimapSizePx;
        _minimapOpacityPercent = service.MinimapOpacityPercent;
        _statusMessage = service.StatusText;

        if (_service is LiveMinimapNavigationService live)
        {
            live.SnapshotUpdated += OnSnapshotUpdated;
            if (live.LatestSnapshot is { } snap) ApplySnapshot(snap);
        }
    }

    private void OnSnapshotUpdated(MinimapSnapshot snap)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
            dispatcher.BeginInvoke(() => ApplySnapshot(snap));
        else
            ApplySnapshot(snap);
    }

    private void ApplySnapshot(MinimapSnapshot snap)
    {
        StatusMessage = _service.StatusText;
        MapIdText = $"{snap.Map.Id} ({snap.Map.Revision[..System.Math.Min(8, snap.Map.Revision.Length)]})";
        LayerText = $"L{snap.DisplayLayer}";
        DriftText = $"{snap.Pose.State.EstimatedDriftCells:F2} 格";
        LastFixText = snap.ObservedFixes.IsDefaultOrEmpty
            ? "无"
            : $"({snap.ObservedFixes[^1].Observed.Col:F1},{snap.ObservedFixes[^1].Observed.Row:F1}) ±{snap.ObservedFixes[^1].ErrorCells:F2}";
        TraceText = $"Seq {snap.Seq} · 计划 {snap.PlannedPath.Length} 点 · 观测 {snap.ObservedFixes.Length} 次";
        OnPropertyChanged(nameof(FishingSpotsCount));
        OnPropertyChanged(nameof(BeachZonesCount));
        OnPropertyChanged(nameof(TreesAndOresCount));
        OnPropertyChanged(nameof(FarmAndFlowerTilesCount));
    }

    partial void OnMinimapOverlayEnabledChanged(bool value) => _service.MinimapOverlayEnabled = value;
    partial void OnLayeredAStarEnabledChanged(bool value) => _service.LayeredAStarEnabled = value;
    partial void OnMinimapSizePxChanged(int value) => _service.MinimapSizePx = value;
    partial void OnMinimapOpacityPercentChanged(int value) => _service.MinimapOpacityPercent = value;
}
