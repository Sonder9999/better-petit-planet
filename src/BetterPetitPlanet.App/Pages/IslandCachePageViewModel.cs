using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BetterPetitPlanet.App.Controls;
using BetterPetitPlanet.Automation.IslandCache;
using BetterPetitPlanet.Automation.Modules.BlueprintGuide;
using BetterPetitPlanet.Core.Config;
using Microsoft.Win32;

namespace BetterPetitPlanet.App.Pages;

public sealed record WaterBodyListItem(
    WaterBodyDiagnostic Body,
    string Id,
    string KindLabel,
    string DetailText,
    string StatusText,
    string AccentHex,
    bool IsInvalid);

public sealed partial class IslandCachePageViewModel : ObservableObject, IBlueprintViewportHost
{
    private readonly BlueprintGuideService _service;
    private readonly IIslandCacheSession _cache;
    private readonly UILocalization _text;
    private readonly AppLifetime _lifetime;
    private readonly IConfigService _config;
    private readonly LiveOverlayCoordinator? _overlay;
    private readonly System.Windows.Threading.Dispatcher _dispatcher;
    private string? _manualDirectory;
    private LiveCacheLoadResult? _live;
    private WaterBodyDiagnostic? _selectedWater;
    private Guid? _syncingRevisionId;
    private bool _initialized;

    [ObservableProperty] private bool _busy;
    [ObservableProperty] private bool _confirming;
    [ObservableProperty] private IReadOnlyList<GameCacheSnapshot> _cacheSets = [];
    [ObservableProperty] private GameCacheSnapshot? _selectedCache;
    [ObservableProperty] private IReadOnlyList<BlueprintLayerChoice> _layers = [];
    [ObservableProperty] private BlueprintLayerChoice? _layer;
    [ObservableProperty] private BitmapSource? _preview;
    [ObservableProperty] private string _hover = "";
    [ObservableProperty] private string _statusDetail = "";
    [ObservableProperty] private bool _showFishingSpots = true;
    [ObservableProperty] private bool _showTrees = true;
    [ObservableProperty] private bool _showWaterBodyBoxes = true;

    private HashSet<(int X, int Y)> _coastalSpotLookup = [];
    private HashSet<(int X, int Y)> _inlandSpotLookup = [];
    private HashSet<(int X, int Y)> _treeLookup = [];

    public event Action<GridRect?>? FocusRequested;

    public IReadOnlyList<LocalizedChoice<MinimapBaseLayer>> BaseLayerOptions { get; }
    public IReadOnlyList<LocalizedChoice<MinimapViewMode>> ViewModeOptions { get; }

    public IslandCachePageViewModel(
        BlueprintGuideService service,
        IIslandCacheSession cache,
        UILocalization text,
        AppLifetime lifetime,
        IConfigService config,
        LiveOverlayCoordinator? overlay = null)
    {
        _service = service;
        _cache = cache;
        _text = text;
        _lifetime = lifetime;
        _config = config;
        _overlay = overlay;
        _dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;

        BaseLayerOptions = text.Choices(Enum.GetValues<MinimapBaseLayer>(), "UI.IslandCache.BaseLayer.");
        ViewModeOptions = text.Choices(Enum.GetValues<MinimapViewMode>(), "UI.IslandCache.ViewMode.");

        cache.Changed += _ => _dispatcher.InvokeAsync(OnSharedSessionChanged);
        text.Changed += (_, _) => RefreshLabels();
        RefreshLabels();
        if (cache.Current is not null)
            OnSharedSessionChanged();
    }

    public bool HasConsent => _cache.HasConsent;
    public bool HasMap => _live is not null && _cache.IsCurrent(_live.RevisionId);
    public bool IsEmpty => Preview is null;
    public bool CanRead => !Busy;
    public bool CanRefresh => !Busy && HasConsent;
    public string? SearchDirectory => _manualDirectory;

    public string StateBadge => _text.Get(_cache.AtlasReady ? "UI.IslandCache.Aligned" : $"UI.IslandCache.State.{_cache.State}");
    public string AtlasStatusText => _text.Get(_cache.AtlasReady ? "UI.IslandCache.Aligned" : "UI.IslandCache.AtlasNotAligned");
    public bool HasScanFallbackHint => BaseLayer != MinimapBaseLayer.Cache && HasMap && !_cache.AtlasReady;

    public bool ShowFloatingHUD
    {
        get => _config.Config.Minimap.ShowFloatingHUD;
        set
        {
            if (value == ShowFloatingHUD) return;
            UpdateMinimap(m => m with { ShowFloatingHUD = value });
            OnPropertyChanged();
        }
    }

    public MinimapBaseLayer BaseLayer
    {
        get => _config.Config.Minimap.BaseLayer;
        set
        {
            if (value == BaseLayer) return;
            UpdateMinimap(m => m with { BaseLayer = value });
            OnPropertiesChanged(nameof(BaseLayer), nameof(HasScanFallbackHint));
            Render();
        }
    }

    public MinimapViewMode ViewMode
    {
        get => _config.Config.Minimap.ViewMode;
        set
        {
            if (value == ViewMode) return;
            UpdateMinimap(m => m with { ViewMode = value });
            OnPropertyChanged();
        }
    }

    [RelayCommand]
    private void ResetRadarPosition()
    {
        try
        {
            _config.Update(c => c with { General = c.General with { RadarXRatio = null, RadarYRatio = null } });
            _overlay?.RefreshEnabled();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Fail("UI.Blueprint.ConfigError", error);
        }
    }

    private void UpdateMinimap(Func<MinimapConfig, MinimapConfig> edit)
    {
        try
        {
            _config.Update(c => c with { Minimap = edit(c.Minimap) });
            _overlay?.RefreshEnabled();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Fail("UI.Blueprint.ConfigError", error);
        }
    }

    [RelayCommand]
    private Task AlignAtlasAsync() => RunAsync(async stop =>
    {
        if (!_cache.CacheLoaded) return;
        var atlas = await _cache.EnsureAtlasAsync(null, stop);
        StatusDetail = _text.Get(atlas is null ? "UI.IslandCache.AlignmentFailed" : "UI.IslandCache.Aligned");
    });

    public string EmptyText => _text.Get(HasConsent ? "UI.IslandCache.EmptyReady" : "UI.IslandCache.EmptyNeedRead");

    public string ElevationsText
    {
        get
        {
            if (_live is null) return "-";
            var elevations = Layers.Where(c => c.Filter.IsElevation).Select(c => $"L{c.Filter.LayerNumber}");
            return string.Join(" / ", elevations.DefaultIfEmpty("-"));
        }
    }

    public string FishingSummaryText => _live?.Diagnostics is not { } d ? "-"
        : d.HasFishingLayer
            ? _text.Get("UI.Map.CacheWater", ("valid", d.ValidFishingBodies), ("total", d.TotalWaterBodies), ("fish", d.TotalFishingSpawnCells))
            : _text.Get("UI.Map.CacheMissingFishing");

    public string ShorelineSpotsText => _live?.Diagnostics?.Features is not { } f ? "-"
        : _text.Get("UI.IslandCache.ShorelineCounts", ("coast", f.CoastalFishingSpots.Count), ("inland", f.InlandFishingSpots.Count));

    public string TreesSummaryText => _live?.Diagnostics?.Features is not { } f ? "-"
        : _text.Get("UI.IslandCache.TreeCounts", ("count", f.Trees.Count));

    public string HabitatSummaryText => _live?.Diagnostics is not { } d ? "-"
        : _text.Get("UI.Map.CacheHabitat",
            ("flowers", d.BugHabitat.PlantArrayCells),
            ("open", d.BugHabitat.OpenGrassPercent),
            ("banks", d.BugHabitat.RiverBankCells),
            ("beach", d.BugHabitat.BeachCells));

    public string ObjectsSummaryText => _live?.Diagnostics is not { } d ? "-"
        : _text.Get("UI.Map.CacheObjects",
            ("buildings", d.Buildings.Count),
            ("roads", d.RoadCells),
            ("blocked", d.PhysicalColliderCells));

    public string UpdatedText => _live is { } live ? live.SyncedAt.ToString("T", _text.Culture) : "-";

    public IReadOnlyList<WaterBodyListItem> WaterBodyItems => _live?.Diagnostics is not { } d ? [] :
        d.WaterBodies.Select(w =>
        {
            bool invalid = d.HasFishingLayer && !w.IsFishingValid;
            string kindLabel = _text.Get($"UI.Map.{w.Kind}");
            string status = !d.HasFishingLayer ? _text.Get("UI.Map.CacheMissingFishing")
                : w.IsFishingValid ? _text.Get("UI.Map.CacheSpawn", ("n", w.FishingSpawnCells))
                : _text.Get("UI.IslandCache.WaterBodyNoSpawn");
            string accent = invalid ? "#FF5252" : w.Kind switch
            {
                WaterBodyKind.HighlandPond => "#56E878",
                WaterBodyKind.WaterfallPool => "#F5C542",
                _ => "#42D6C8"
            };
            string detail = $"{w.ChunkLabel} · {w.Width}×{w.Height} · L{w.ElevationTier}";
            return new WaterBodyListItem(w, w.Id, kindLabel, detail, status, accent, invalid);
        }).ToArray();

    public Task ActivateAsync()
    {
        if (_cache.Current is { } current && _live?.RevisionId != current.RevisionId)
            OnSharedSessionChanged();
        if (!HasConsent || _initialized)
            return Task.CompletedTask;
        _initialized = true;
        return DiscoverAsync();
    }

    [RelayCommand]
    private async Task ReadAsync()
    {
        if (Busy) return;
        if (!HasConsent)
        {
            Confirming = true;
            return;
        }
        await ReadCurrentOrFirstAsync();
    }

    [RelayCommand]
    private async Task ConfirmReadAsync()
    {
        if (Busy) return;
        try
        {
            _cache.AcceptDisclaimer();
            Confirming = false;
            OnPropertyChanged(nameof(HasConsent));
            OnPropertyChanged(nameof(CanRefresh));
            _initialized = true;
            await ReadCurrentOrFirstAsync();
        }
        catch (Exception error)
        {
            Fail("UI.Blueprint.ConfigError", error);
        }
    }

    [RelayCommand]
    private void CancelConfirm() => Confirming = false;

    [RelayCommand]
    private Task RefreshAsync() => HasConsent ? ReadCurrentOrFirstAsync(forceRediscover: true) : Task.CompletedTask;

    [RelayCommand]
    private async Task BrowseFolderAsync()
    {
        if (Busy) return;
        var dialog = new OpenFolderDialog
        {
            Title = _text.Get("UI.Blueprint.FolderTitle"),
            InitialDirectory = _manualDirectory ?? ""
        };
        if (dialog.ShowDialog() != true) return;
        _manualDirectory = dialog.FolderName;
        OnPropertyChanged(nameof(SearchDirectory));
        if (!HasConsent)
        {
            Confirming = true;
            return;
        }
        await ReadCurrentOrFirstAsync(forceRediscover: true);
    }

    [RelayCommand]
    private Task AutoDiscoverAsync()
    {
        _manualDirectory = null;
        OnPropertyChanged(nameof(SearchDirectory));
        return HasConsent ? ReadCurrentOrFirstAsync(forceRediscover: true) : Task.CompletedTask;
    }

    [RelayCommand]
    private void ResetView()
    {
        _selectedWater = null;
        Render();
        FocusRequested?.Invoke(null);
    }

    [RelayCommand]
    private void FocusWaterBody(WaterBodyListItem? item)
    {
        if (item is null)
            return;
        if (_selectedWater is not null && string.Equals(_selectedWater.Id, item.Id, StringComparison.OrdinalIgnoreCase))
        {
            ResetView();
            return;
        }
        _selectedWater = item.Body;
        if (!ShowWaterBodyBoxes)
            ShowWaterBodyBoxes = true;
        else
            Render();
        FocusRequested?.Invoke(new GridRect(item.Body.WorldCol, item.Body.WorldRow, item.Body.Width, item.Body.Height));
    }

    private Task DiscoverAsync() => RunAsync(async stop =>
    {
        var previous = SelectedCache;
        var sets = await Task.Run(() => _service.DiscoverCacheSets(_manualDirectory, stop), stop);
        CacheSets = sets;
        SelectedCache = sets.FirstOrDefault(c => c.UID == previous?.UID && c.MapKey == previous.MapKey &&
            string.Equals(c.SnapshotRoot, previous.SnapshotRoot, StringComparison.OrdinalIgnoreCase))
            ?? sets.FirstOrDefault();
        StatusDetail = SelectedCache is null ? _text.Get("UI.Blueprint.NoCache") : "";
    });

    private Task ReadCurrentOrFirstAsync(bool forceRediscover = false) => RunAsync(async stop =>
    {
        if (forceRediscover || SelectedCache is null)
        {
            var previous = SelectedCache;
            var sets = await Task.Run(() => _service.DiscoverCacheSets(_manualDirectory, stop), stop);
            CacheSets = sets;
            SelectedCache = sets.FirstOrDefault(c => c.UID == previous?.UID && c.MapKey == previous.MapKey &&
                string.Equals(c.SnapshotRoot, previous.SnapshotRoot, StringComparison.OrdinalIgnoreCase))
                ?? sets.FirstOrDefault();
        }
        if (SelectedCache is not { } target)
        {
            StatusDetail = _text.Get("UI.Blueprint.NoCache");
            return;
        }
        var result = await _service.LoadLiveCacheAsync(target, stop);
        ApplyLive(result);
        StatusDetail = _text.Get("UI.IslandCache.SyncedHint");
    });

    private void OnSharedSessionChanged()
    {
        OnPropertiesChanged(nameof(HasConsent), nameof(CanRefresh), nameof(StateBadge), nameof(EmptyText));
        if (_cache.Current is { } current)
        {
            if (_live?.RevisionId == current.RevisionId || _syncingRevisionId == current.RevisionId)
                return;
            _syncingRevisionId = current.RevisionId;
            _ = _lifetime.TrackAsync(AdoptSharedRevisionAsync(current));
            return;
        }

        if (_live is not null && !_cache.IsCurrent(_live.RevisionId))
        {
            _live = null;
            _selectedWater = null;
            _coastalSpotLookup.Clear();
            _inlandSpotLookup.Clear();
            _treeLookup.Clear();
            Preview = null;
            RefreshLabels();
        }
    }

    private async Task AdoptSharedRevisionAsync(MapRevision revision)
    {
        try
        {
            var result = await Task.Run(() => _service.FromRevision(revision), _lifetime.Token);
            if (!_cache.IsCurrent(revision.RevisionId)) return;
            if (!CacheSets.Any(c => c.UID == revision.Snapshot.UID && c.MapKey == revision.Snapshot.MapKey &&
                string.Equals(c.SnapshotRoot, revision.Snapshot.SnapshotRoot, StringComparison.OrdinalIgnoreCase)))
                CacheSets = [.. CacheSets, revision.Snapshot];
            SelectedCache ??= revision.Snapshot;
            ApplyLive(result);
            StatusDetail = _text.Get("UI.IslandCache.SyncedHint");
        }
        catch (OperationCanceledException) when (_lifetime.Token.IsCancellationRequested) { }
        catch (Exception error) { Fail("UI.Blueprint.ReadError", error); }
        finally
        {
            if (_syncingRevisionId == revision.RevisionId)
                _syncingRevisionId = null;
        }
    }

    private void ApplyLive(LiveCacheLoadResult result)
    {
        _live = result;
        _selectedWater = null;
        RebuildFeatureLookups(result);
        RefreshLabels();
        Render();
    }

    private void RebuildFeatureLookups(LiveCacheLoadResult result)
    {
        _coastalSpotLookup.Clear();
        _inlandSpotLookup.Clear();
        _treeLookup.Clear();
        if (result.Diagnostics?.Features is not { } features)
            return;

        foreach (var s in features.CoastalFishingSpots)
            _coastalSpotLookup.Add((s.Col, s.Row));
        foreach (var s in features.InlandFishingSpots)
            _inlandSpotLookup.Add((s.Col, s.Row));
        foreach (var t in features.Trees)
            _treeLookup.Add((t.Col, t.Row));
    }

    private void RefreshLabels()
    {
        var currentFilter = Layer?.Filter ?? BlueprintLayerFilter.DeltaOverview;
        var choices = new List<BlueprintLayerChoice>
        {
            new(BlueprintLayerFilter.DeltaOverview, _text.Get("UI.Blueprint.Overview"), "#8BBF71")
        };
        if (_live is not null)
        {
            foreach (int tier in BlueprintDiffEngine.DetectElevationLayers(_live.LiveGrid, null))
                choices.Add(new(BlueprintLayerFilter.Layer(tier), _text.Get("UI.Blueprint.Tier", ("n", tier)),
                    BlueprintDiffRenderer.GetLandElevationHex(tier)));
        }
        choices.Add(new(BlueprintLayerFilter.Water, _text.Get("UI.Blueprint.Water"), "#2C86C4"));
        Layers = choices;
        Layer = choices.FirstOrDefault(c => c.Filter == currentFilter) ?? choices[0];

        OnPropertiesChanged(
            nameof(HasConsent), nameof(HasMap), nameof(IsEmpty), nameof(CanRead), nameof(CanRefresh),
            nameof(StateBadge), nameof(AtlasStatusText), nameof(HasScanFallbackHint),
            nameof(EmptyText), nameof(ElevationsText), nameof(FishingSummaryText),
            nameof(ShorelineSpotsText), nameof(TreesSummaryText),
            nameof(HabitatSummaryText), nameof(ObjectsSummaryText), nameof(UpdatedText), nameof(WaterBodyItems));
    }

    partial void OnLayerChanged(BlueprintLayerChoice? value)
    {
        if (value is not null) Render();
    }

    partial void OnShowFishingSpotsChanged(bool value) => Render();
    partial void OnShowTreesChanged(bool value) => Render();
    partial void OnShowWaterBodyBoxesChanged(bool value) => Render();

    partial void OnBusyChanged(bool value)
    {
        OnPropertiesChanged(nameof(CanRead), nameof(CanRefresh));
    }

    private void Render()
    {
        var filter = Layer?.Filter ?? BlueprintLayerFilter.DeltaOverview;
        var overlays = new IslandCacheOverlayOptions(ShowFishingSpots, ShowTrees, ShowWaterBodyBoxes);
        BitmapSource? rendered = _live is { } live
            ? IslandCacheMapRenderer.Render(live.Fused, live.Diagnostics, filter, overlays, _selectedWater)
            : null;

        if (rendered is not null && BaseLayer != MinimapBaseLayer.Cache &&
            _cache.Current?.Atlas is { } atlas && File.Exists(atlas.ImagePath))
        {
            rendered = ComposeAtlasPreview(rendered, atlas.ImagePath, BaseLayer == MinimapBaseLayer.Hybrid);
        }

        Preview = rendered;
        OnPropertiesChanged(nameof(IsEmpty), nameof(HasMap), nameof(AtlasStatusText), nameof(HasScanFallbackHint));
    }

    internal static BitmapSource ComposeAtlasPreview(BitmapSource cacheBitmap, string scanImagePath, bool hybrid)
    {
        try
        {
            var scan = new BitmapImage();
            scan.BeginInit();
            scan.CacheOption = BitmapCacheOption.OnLoad;
            scan.UriSource = new Uri(scanImagePath, UriKind.Absolute);
            scan.EndInit();
            scan.Freeze();

            if (!hybrid)
                return scan;

            int w = cacheBitmap.PixelWidth;
            int h = cacheBitmap.PixelHeight;
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawImage(scan, new System.Windows.Rect(0, 0, w, h));
                dc.PushOpacity(0.55);
                dc.DrawImage(cacheBitmap, new System.Windows.Rect(0, 0, w, h));
                dc.Pop();
            }
            var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(visual);
            rtb.Freeze();
            return rtb;
        }
        catch (Exception error) when (error is IOException or NotSupportedException or InvalidOperationException)
        {
            Trace.TraceWarning("IslandCacheAtlasPreviewFailed ErrorType={0}", error.GetType().Name);
            return cacheBitmap;
        }
    }

    public (int Width, int Height) Dimensions(bool mini = false) =>
        _live is { } live
            ? (live.Fused.InlandWaterMask.GetLength(1), live.Fused.InlandWaterMask.GetLength(0))
            : (0, 0);

    public GridRect? HoverCell(int x, int y, bool mini = false)
    {
        if (_live is not { } live) { Hover = ""; return null; }
        var fused = live.Fused;
        int rows = fused.InlandWaterMask.GetLength(0);
        int cols = fused.InlandWaterMask.GetLength(1);
        if ((uint)x >= (uint)cols || (uint)y >= (uint)rows) { Hover = ""; return null; }

        var coast = live.Diagnostics?.Features?.Coast;
        string label;
        if (coast is not null && coast.DockMask[y, x])
            label = _text.Get("UI.IslandCache.TerrainDock");
        else if (coast is not null ? coast.Ocean[y, x] : fused.CoastGround[y, x] == 0)
            label = _text.Get("UI.IslandCache.TerrainOcean");
        else if (fused.InlandWaterMask[y, x])
            label = $"{_text.Get("UI.Blueprint.Water")} L{fused.WaterElevationGrid[y, x]}";
        else if (fused.PassableFlowerMask is not null && fused.PassableFlowerMask[y, x])
            label = _text.Get("UI.IslandCache.TerrainFlowers");
        else if (fused.RoadGrid is not null && fused.RoadGrid[y, x] != 0)
            label = _text.Get("UI.IslandCache.TerrainRoad");
        else if (fused.PhysicalColliderMask is not null && fused.PhysicalColliderMask[y, x])
            label = _text.Get("UI.IslandCache.TerrainObstacle");
        else
            label = _text.Get("UI.Blueprint.Tier", ("n", fused.LandElevationGrid[y, x]));

        Hover = $"({x}, {y}) · {label}";
        if (ShowTrees && _treeLookup.Contains((x, y)))
            Hover += $" · {_text.Get("UI.IslandCache.FeatureTree")}";
        if (ShowFishingSpots && _coastalSpotLookup.Contains((x, y)))
            Hover += $" · {_text.Get("UI.IslandCache.FeatureCoastSpot")}";
        else if (ShowFishingSpots && _inlandSpotLookup.Contains((x, y)))
            Hover += $" · {_text.Get("UI.IslandCache.FeatureInlandSpot")}";

        if (fused.InlandWaterMask[y, x] && live.Diagnostics is { } diag && diag.WaterBodies.Count > 0)
        {
            foreach (var wb in diag.WaterBodies)
            {
                if (x >= wb.WorldCol && x < wb.WorldCol + wb.Width &&
                    y >= wb.WorldRow && y < wb.WorldRow + wb.Height)
                {
                    string kindLabel = _text.Get($"UI.Map.{wb.Kind}");
                    string spawnNote = !diag.HasFishingLayer ? _text.Get("UI.Map.CacheMissingFishing")
                        : wb.IsFishingValid ? _text.Get("UI.Map.CacheSpawn", ("n", wb.FishingSpawnCells))
                        : _text.Get("UI.IslandCache.WaterBodyNoSpawn");
                    Hover = $"({x}, {y}) · {wb.Id} · {kindLabel} (L{wb.ElevationTier}) · {wb.Width}×{wb.Height} · {spawnNote}";
                    return new GridRect(wb.WorldCol, wb.WorldRow, wb.Width, wb.Height);
                }
            }
        }
        return null;
    }

    private Task RunAsync(Func<CancellationToken, Task> work)
    {
        if (Busy) return Task.CompletedTask;
        return _lifetime.TrackAsync(RunCoreAsync());

        async Task RunCoreAsync()
        {
            Busy = true;
            try { await work(_lifetime.Token); }
            catch (OperationCanceledException) when (_lifetime.Token.IsCancellationRequested) { }
            catch (Exception error) { Fail("UI.Blueprint.ReadError", error); }
            finally
            {
                Busy = false;
                OnPropertyChanged(nameof(StateBadge));
            }
        }
    }

    private void Fail(string key, Exception error)
    {
        Trace.TraceWarning("IslandCachePage {0} {1}", key, error.GetType().Name);
        StatusDetail = _text.Get(key);
    }

    private void OnPropertiesChanged(params string[] names)
    {
        foreach (string name in names)
            OnPropertyChanged(name);
    }
}
