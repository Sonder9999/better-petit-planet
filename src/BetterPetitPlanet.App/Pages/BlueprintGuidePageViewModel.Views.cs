using System.Windows.Media.Imaging;
using BetterPetitPlanet.Automation.Modules.BlueprintGuide;

namespace BetterPetitPlanet.App.Pages;

public sealed record BlueprintLayerChoice(BlueprintLayerFilter Filter, string Label, string Color);
public sealed record BlueprintRegion(string Title, string Detail, string Hint, GridRect Bounds,
    BlueprintZoneItem? Zone = null, WaterBodyOverlayItem? Water = null);

public sealed partial class BlueprintGuidePageViewModel
{
    private BlueprintDiffResult? _previousDiff;
    private BlueprintZoneItem? _zone;
    private WaterBodyOverlayItem? _water;
    private IReadOnlyList<WaterBodyOverlayItem> _waters = [];

    [ObservableProperty] private BlueprintViewMode _mode;
    [ObservableProperty] private BlueprintDiffResult? _diff;
    [ObservableProperty] private IReadOnlyList<BlueprintLayerChoice> _layers = [];
    [ObservableProperty] private BlueprintLayerChoice? _layer;
    [ObservableProperty] private IReadOnlyList<BlueprintRegion> _regions = [];
    [ObservableProperty] private BitmapSource? _image;
    [ObservableProperty] private BitmapSource? _miniImage;
    [ObservableProperty] private string _hover = "";

    public event Action<GridRect?>? FocusRequested;
    public GridRect? MiniCrop { get; private set; }
    public bool IsBuild => Mode == BlueprintViewMode.BuildDiff;
    public bool IsLive => Mode == BlueprintViewMode.LiveCache;
    public bool IsPlan => Mode == BlueprintViewMode.BlueprintOnly;
    public bool IsEmpty => Image is null;
    public bool NoRegions => Regions.Count == 0;
    public string RegionTitle => T(IsLive ? "Bodies" : "Zones");
    public string EmptyHint => T(IsLive ? "ReadHint" : FrameMismatch && IsBuild ? "Mismatch" : "ImportHint");
    public string EmptyList => T(IsLive ? "NoWater" : "NoZones");
    public string Heading => IsLive ? T("LiveCache") : _target?.Name ?? T("BlueprintOnly");
    public string FocusLabel => _zone is null ? T("Whole") : ZoneTitle(_zone);
    public string Pulse => _live is null ? T("Waiting") : _live.SyncedAt.ToString("T", _text.Culture) + "  " +
        (_pulse is { } pulse ? T("Pulse", ("done", pulse.NewlyCompleted), ("lost", pulse.Regressed),
            ("left", pulse.RemainingIssues)) : T("Synced"));
    public string Summary => IsLive ? WaterSummary() : _target is null ? T("ImportHint") :
        T("Size", ("w", _target.Width), ("h", _target.Height), ("count", _target.ObjectCount));
    public string Progress => Diff is not { } d ? "" : !d.HasLiveData ? T("Preview") :
        T("Progress", ("done", d.CompletedTargetFeatureCells), ("total", d.TotalTargetFeatureCells),
            ("percent", d.CompletionPercent), ("left", d.TotalMismatchCount));
    public double Completion => Diff is { HasLiveData: true } d ? d.CompletionPercent : 0;
    public BlueprintGrid? ActiveGrid => IsLive ? _live?.LiveGrid : _target;
    private bool FrameMismatch => _target is not null && _live is not null &&
        (_target.Width != _live.LiveGrid.Width || _target.Height != _live.LiveGrid.Height);

    public void LoadBlueprintGrid(BlueprintGrid target)
    {
        _previousDiff = null;
        _target = target;
        _zone = null;
        Diff = null;
        Recompute();
        Mode = BlueprintViewMode.BuildDiff;
        FocusRequested?.Invoke(null);
    }

    public void ApplyLiveCacheResult(LiveCacheLoadResult result)
    {
        if (!_cache.IsCurrent(result.RevisionId))
            throw new InvalidOperationException("MapRevisionStale");
        bool first = _live is null;
        _live = result;
        Recompute();
        if (first && _target is null) Mode = BlueprintViewMode.LiveCache;
        OnPropertyChanged(nameof(CanExport));
    }

    private void Recompute()
    {
        var previous = _live is null ? Diff : _previousDiff ?? Diff;
        if (_live is not null) _previousDiff = null;
        Diff = _target is null || FrameMismatch ? null : BlueprintDiffEngine.ComputeDiff(_target, _live?.LiveGrid);
        _pulse = Diff is { HasLiveData: true } d && _live is not null
            ? BlueprintDiffEngine.ComputeSaveDelta(previous?.HasLiveData == true ? previous : null, d, _live.SyncedAt)
            : null;
        // Zone IDs are sorted by remaining work and can change after every save.
        if (_zone is { } old)
            _zone = Diff?.Zones.FirstOrDefault(z => z.MinX == old.MinX && z.MinY == old.MinY &&
                z.MaxX == old.MaxX && z.MaxY == old.MaxY && z.LayerFilter == old.LayerFilter);
        _waters = _live is null ? [] : BlueprintWaterBodyMapper.BuildOverlayItems(_live.Fused, _live.Diagnostics);
        if (_water is { } water)
            _water = _waters.FirstOrDefault(w => w.MinX == water.MinX && w.MinY == water.MinY);
        RefreshLabels();
        Render();
    }

    private void RefreshLabels()
    {
        var filter = Layer?.Filter ?? BlueprintLayerFilter.DeltaOverview;
        var elevations = BlueprintDiffEngine.DetectElevationLayers(_live?.LiveGrid, _target);
        var choices = new List<BlueprintLayerChoice>
        {
            new(BlueprintLayerFilter.DeltaOverview, T("Overview"), "#8BBF71")
        };
        foreach (int i in elevations)
            choices.Add(new(BlueprintLayerFilter.Layer(i), T("Tier", ("n", i)), BlueprintDiffRenderer.GetLandElevationHex(i)));
        choices.Add(new(BlueprintLayerFilter.Water, T("Water"), "#2C86C4"));
        Layers = choices;
        Layer = choices.FirstOrDefault(c => c.Filter == filter)
            ?? choices.Where(c => c.Filter.IsElevation).MinBy(c => Math.Abs((long)c.Filter.LayerNumber - filter.LayerNumber))
            ?? choices[0];
        Hover = "";
        RefreshRegions();
        OnPropertyChanged(string.Empty);
    }

    private string WaterSummary() => _live?.Diagnostics is not { } d ? T("ReadHint") :
        T("BodiesSummary", ("ground", d.GroundPondCount), ("falls", d.WaterfallPoolCount),
            ("high", d.HighlandPondCount)) + Environment.NewLine +
        (d.HasFishingLayer ? _text.Get("UI.Map.CacheWater", ("valid", d.ValidFishingBodies),
            ("total", d.TotalWaterBodies), ("fish", d.TotalFishingSpawnCells)) : _text.Get("UI.Map.CacheMissingFishing"));

    private string ZoneTitle(BlueprintZoneItem z) =>
        $"{T(z.Compass)} · {T(z.Category)} #{z.Id}";

    private string Advice(WaterBodyOverlayItem w) => _live?.Diagnostics.HasFishingLayer != true
        ? _text.Get("UI.Map.CacheMissingFishing") : w.IsFishingValid
        ? _text.Get("UI.Map.CacheSpawn", ("n", w.FishingSpawnCells))
        : _text.Get(w.HasWaterfallSpout ? "UI.Map.CheckFall" : "UI.Map.CheckWater");

    private void RefreshRegions()
    {
        Regions = IsLive
            ? _waters.Select(w => new BlueprintRegion($"{_text.Get($"UI.Map.{w.Kind}")} {w.Id} · {w.ChunkLabel}",
                $"{w.Width}×{w.Height} · {T("Tier", ("n", w.ElevationTier))} · {T("Cells", ("n", w.TotalCells))}",
                Advice(w), w.BoundsRect, Water: w)).ToArray()
            : Diff?.Zones.Select(z => new BlueprintRegion(ZoneTitle(z),
                $"{(z.LayerFilter.IsWater ? T("Water") : T("Tier", ("n", z.LayerFilter.LayerNumber)))} · {z.BoundsText}",
                $"{z.ProgressText} · {z.ProgressPercent}%", new(z.MinX, z.MinY, z.Width, z.Height), Zone: z)).ToArray() ?? [];
    }

    [RelayCommand]
    private void SelectView(string mode) => Mode = Enum.Parse<BlueprintViewMode>(mode);

    partial void OnModeChanged(BlueprintViewMode value)
    {
        Hover = "";
        RefreshRegions();
        Render();
        OnPropertyChanged(string.Empty);
        FocusRequested?.Invoke(null);
    }

    partial void OnLayerChanged(BlueprintLayerChoice? value)
    {
        if (value is not null) Render();
    }

    [RelayCommand]
    private void CycleLayer() => Layer = Layers[(Layers.ToList().IndexOf(Layer!) + 1) % Layers.Count];

    [RelayCommand]
    private void Focus(BlueprintRegion? region)
    {
        if (IsLive) _water = region?.Water;
        else _zone = region?.Zone;
        OnPropertyChanged(nameof(FocusLabel));
        Render();
        FocusRequested?.Invoke(region?.Bounds);
    }

    private void Render()
    {
        var filter = Layer?.Filter ?? BlueprintLayerFilter.DeltaOverview;
        Image = Mode switch
        {
            BlueprintViewMode.LiveCache when _live is { } live =>
                BlueprintDiffRenderer.RenderLiveCacheBitmap(live.Fused, live.Diagnostics, live.LiveGrid, filter, _water),
            BlueprintViewMode.BlueprintOnly when _target is not null =>
                BlueprintDiffRenderer.RenderBlueprintOnlyBitmap(_target, filter, _zone),
            BlueprintViewMode.BuildDiff when Diff is not null =>
                BlueprintDiffRenderer.RenderDiffBitmap(Diff, filter, _zone),
            _ => null
        };
        OnPropertyChanged(nameof(IsEmpty));
        MiniCrop = null;
        if (!OverlayOpen || Diff is null || _zone is null && IsBuild)
            MiniImage = OverlayOpen ? Image : null;
        else if (_zone is null)
            MiniImage = BlueprintDiffRenderer.RenderDiffBitmap(Diff, filter);
        else
        {
            var crop = BlueprintDiffRenderer.ComputeZoneCropRect(Diff, _zone, 5);
            MiniCrop = crop;
            int scale = Math.Clamp(240 / Math.Max(crop.Width, crop.Height), 5, 14);
            MiniImage = BlueprintDiffRenderer.RenderDiffBitmap(Diff, filter, _zone, scale, crop);
        }
    }

    public (int Width, int Height) Dimensions(bool mini)
    {
        if (mini && Diff is not null) return (MiniCrop?.Width ?? Diff.Width, MiniCrop?.Height ?? Diff.Height);
        return (ActiveGrid?.Width ?? 0, ActiveGrid?.Height ?? 0);
    }

    public GridRect? HoverCell(int x, int y, bool mini)
    {
        var (width, height) = Dimensions(mini);
        if ((uint)x >= (uint)width || (uint)y >= (uint)height) { Hover = ""; return null; }
        bool diff = (mini || IsBuild) && Diff is not null;
        if (mini && MiniCrop is { } crop) { x += crop.X; y += crop.Y; }
        var grid = diff ? _target : ActiveGrid;
        if (grid is null) return null;
        string coords = $"({x}, {y})";
        if (grid.PlazaRect is { } plaza)
            coords += $" · {T("Plaza")} ({x - plaza.X:+0;-0;0}, {y - plaza.Y:+0;-0;0})";
        if (diff)
        {
            var cell = Diff!.Cells[y, x];
            Hover = $"{coords}  {CellText(cell.Live)} → {CellText(cell.Target)} · {T(cell.Kind.ToString())}";
            return null;
        }
        Hover = $"{coords}  {CellText(grid.Cells[y, x])}";
        if (IsLive && BlueprintWaterBodyMapper.HitTest(_waters, x, y) is { } water)
        {
            Hover += $" · {water.Id} · {Advice(water)}";
            return water.BoundsRect;
        }
        return null;
    }

    private string CellText(BlueprintCell cell) => !cell.IsBuildable ? T("OutOfBounds")
        : (cell.IsWater ? T("Water") + " " : "") + T("Tier", ("n", cell.Elevation));
}
