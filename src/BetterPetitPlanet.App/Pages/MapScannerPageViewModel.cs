using System.Windows.Media.Imaging;
using BetterPetitPlanet.Automation;
using BetterPetitPlanet.Automation.Modules.MapScanner;
using BetterPetitPlanet.Automation.IslandCache;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;

namespace BetterPetitPlanet.App.Pages;

public sealed partial class MapScannerPageViewModel(UILocalization text, AppLifetime lifetime, ICaptureHub capture,
    IAutomationHost host, MapScannerPipeline pipeline, IConfigService config, IGameWindowMonitor windows,
    IIslandCacheSession cache, MainWindowViewModel? shell = null)
    : ModulePageViewModel(text, lifetime, capture, host, "map-scanner")
{
    private MapScannerTelemetry? _scan;
    private readonly System.Windows.Threading.Dispatcher _dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
    private bool _cacheSubscribed;
    [ObservableProperty] private IReadOnlyList<string> _captures = [];
    [ObservableProperty] private string? _selectedCapture;
    [ObservableProperty] private BitmapSource? _resultImage;
    [ObservableProperty] private MapScanReport? _report;

    [ObservableProperty] private bool _includeObjects = true;
    [ObservableProperty] private CacheExportReport? _cacheReport;

    [ObservableProperty] private bool _cacheConsentConfirmed;
    public bool CacheAccepted => cache.HasConsent;

    [RelayCommand]
    private void AcceptCache() => TryChange(() =>
    {
        if (!CacheConsentConfirmed) return;
        cache.AcceptDisclaimer();
        OnPropertyChanged(nameof(CacheAccepted));
    });

    public bool UseCacheDuringScan
    {
        get => pipeline.UseCacheDuringScan;
        set
        {
            if (pipeline.UseCacheDuringScan == value) return;
            pipeline.UseCacheDuringScan = value;
            OnPropertyChanged();
        }
    }

    public bool HasCacheReport => CacheReport is not null || cache.Current is not null;
    public string CacheStatusBadge => Text.Get($"UI.IslandCache.State.{cache.State}");
    public string CacheBriefText => cache.Current is { } rev
        ? Text.Get("UI.Map.CacheReadyHint", ("water", rev.Diagnostics.ValidFishingBodies), ("total", rev.Diagnostics.TotalWaterBodies))
        : Text.Get("UI.Map.CacheNotLoadedHint");

    [RelayCommand]
    private void OpenIslandCache() => shell?.RequestNavigate("IslandCache");
    public IslandDiagnosticsReport? ActiveCacheDiagnostics => CacheReport?.Diagnostics ?? cache.Current?.Diagnostics;
    public string CacheSummary
    {
        get
        {
            if (ActiveCacheDiagnostics is not { } d) return "";
            var habitat = d.BugHabitat;
            return string.Join(Environment.NewLine,
                d.HasFishingLayer ? Text.Get("UI.Map.CacheWater", ("valid", d.ValidFishingBodies),
                    ("total", d.TotalWaterBodies), ("fish", d.TotalFishingSpawnCells)) : Text.Get("UI.Map.CacheMissingFishing"),
                Text.Get("UI.Map.CacheHabitat", ("flowers", habitat.PlantArrayCells), ("open", habitat.OpenGrassPercent),
                    ("banks", habitat.RiverBankCells), ("beach", habitat.BeachCells)),
                Text.Get("UI.Map.CacheObjects", ("buildings", d.Buildings.Count), ("roads", d.RoadCells),
                    ("blocked", d.PhysicalColliderCells)));
        }
    }

    public IReadOnlyList<string> WaterBodies => ActiveCacheDiagnostics is not { } d ? [] :
        d.WaterBodies.OrderBy(w => w.IsFishingValid).Take(24).Select(w =>
        {
            string note = !d.HasFishingLayer ? Text.Get("UI.Map.CacheMissingFishing") :
                w.IsFishingValid ? Text.Get("UI.Map.CacheSpawn", ("n", w.FishingSpawnCells)) :
                Text.Get(w.Kind == WaterBodyKind.WaterfallPool ? "UI.Map.CheckFall" : "UI.Map.CheckWater");
            return $"{w.Id} · {w.ChunkLabel} · {Text.Get($"UI.Map.{w.Kind}")} · {w.Width}×{w.Height} · {note}";
        }).ToArray();

    partial void OnCacheReportChanged(CacheExportReport? value) =>
        OnPropertiesChanged(nameof(HasCacheReport), nameof(CacheSummary), nameof(WaterBodies));

    [RelayCommand]
    private Task ExportCacheAsync(CancellationToken token) => RunAsync(async stop =>
    {
        if (IsRunning || !CacheAccepted) return;
        SetStatus("UI.Map.CacheWorking");
        CacheReport = null;
        ResultImage = null;
        var report = await pipeline.ExportFromGameCacheAsync(IncludeObjects, stop);
        var image = await Task.Run(() => RemoteImageLoader.Decode(report.DiagnosticsImagePath, 1280), stop);
        if (!cache.IsCurrent(report.RevisionId))
            throw new InvalidOperationException("MapRevisionStale");
        CacheReport = report;
        ResultImage = image;
        SetStatus(null);
    }, "UI.Map.CacheError", token);

    [RelayCommand]
    private void OpenCacheFolder()
    {
        if (CacheReport is { } report && cache.IsCurrent(report.RevisionId))
            TryChange(() => ShellLinks.OpenFolder(report.DirectoryPath));
    }

    public string StageText => _scan is { } scan ? Text.Get($"UI.Map.Stage.{scan.Stage}") : ModuleStatusText;
    public string StatusDetailText => !string.IsNullOrWhiteSpace(StatusMessage) ? StatusMessage : ModuleReasonText;
    public string TileText => _scan is { Stage: MapScannerStage.CapturingTiles } scan
        ? Text.Get("UI.Map.TileProgress", ("count", scan.CapturedTiles), ("row", scan.CurrentRow + 1), ("column", scan.CurrentCol + 1)) : "";
    public string ReportText => Report is { } report ? Text.Get("UI.Map.Report",
        ("count", report.FramesStitched), ("width", report.CanvasWidth), ("height", report.CanvasHeight)) : "";
    public bool HasTerrainExport => Report is { PetitMakerSavePath: not null } report && IsCurrent(report);
    public bool HasReport => Report is not null;

    protected override void Start()
    {
        base.Start();
        if (IsRunning)
        {
            var snapshot = windows.GetSnapshot();
            if (snapshot.HasWindow && !snapshot.IsForeground)
                WindowActivator.TryActivate(snapshot.Handle);
        }
        OnPropertiesChanged(nameof(StageText), nameof(StatusDetailText));
    }

    partial void OnReportChanged(MapScanReport? value) =>
        OnPropertiesChanged(nameof(ReportText), nameof(HasTerrainExport), nameof(HasReport));

    public int HorizontalHoldMs
    {
        get => config.Config.MapScanner.HorizontalHoldMs;
        set
        {
            if (value == HorizontalHoldMs)
                return;
            TryChange(() => config.Update(current => current with
            {
                MapScanner = current.MapScanner with { HorizontalHoldMs = Math.Clamp(value, 1, 2000) }
            }));
            OnPropertyChanged();
        }
    }

    public int VerticalHoldMs
    {
        get => config.Config.MapScanner.VerticalHoldMs;
        set
        {
            if (value == VerticalHoldMs)
                return;
            TryChange(() => config.Update(current => current with
            {
                MapScanner = current.MapScanner with { VerticalHoldMs = Math.Clamp(value, 1, 2000) }
            }));
            OnPropertyChanged();
        }
    }

    public int PostMoveSettleMs
    {
        get => config.Config.MapScanner.PostMoveSettleMs;
        set
        {
            if (value == PostMoveSettleMs)
                return;
            TryChange(() => config.Update(current => current with
            {
                MapScanner = current.MapScanner with { PostMoveSettleMs = Math.Clamp(value, 0, 5000) }
            }));
            OnPropertyChanged();
        }
    }

    public int TargetZoomClicks
    {
        get => config.Config.MapScanner.TargetZoomClicks;
        set
        {
            if (value == TargetZoomClicks)
                return;
            TryChange(() => config.Update(current => current with
            {
                MapScanner = current.MapScanner with { TargetZoomClicks = Math.Clamp(value, 0, 20) }
            }));
            OnPropertyChanged();
        }
    }

    public bool KeepScanCaptureImages
    {
        get => config.Config.MapScanner.KeepScanCaptureImages;
        set
        {
            if (value == KeepScanCaptureImages) return;
            TryChange(() => config.Update(c => c with { MapScanner = c.MapScanner with { KeepScanCaptureImages = value } }));
            OnPropertyChanged();
        }
    }

    public bool EnableChunkGridRectification
    {
        get => config.Config.MapScanner.EnableChunkGridRectification;
        set
        {
            if (value == EnableChunkGridRectification)
                return;
            TryChange(() => config.Update(current => current with
            {
                MapScanner = current.MapScanner with { EnableChunkGridRectification = value }
            }));
            OnPropertyChanged();
        }
    }

    protected override async Task OnVisitAsync(CancellationToken token)
    {
        if (!_cacheSubscribed)
        {
            _cacheSubscribed = true;
            cache.Changed += _ => _dispatcher.InvokeAsync(OnSharedCacheChanged);
        }
        RefreshCaptures();
        OnSharedCacheChanged();
        await base.OnVisitAsync(token);
        if (!IsRunning && ResultImage is null)
            _ = LoadPreviewForSelectionAsync(SelectedCapture);
    }

    partial void OnSelectedCaptureChanged(string? value)
    {
        if (!IsRunning)
            _ = LoadPreviewForSelectionAsync(value);
    }

    private async Task LoadPreviewForSelectionAsync(string? captureId)
    {
        try
        {
            string? path = pipeline.FindStitchedImageForCapture(captureId) ?? FindLatestStitchedExport();
            if (path is null) return;
            var image = await Task.Run(() => RemoteImageLoader.Decode(path, 2560));
            if (image is not null && !IsRunning)
            {
                CacheReport = null;
                ResultImage = image;
            }
        }
        catch { /* ignore transient decode error */ }
    }

    private void OnSharedCacheChanged()
    {
        if (CacheReport is { } report && !cache.IsCurrent(report.RevisionId))
        {
            CacheReport = null;
            ResultImage = null;
        }
        OnPropertiesChanged(nameof(CacheAccepted), nameof(HasCacheReport), nameof(CacheSummary), nameof(WaterBodies),
            nameof(CacheStatusBadge), nameof(CacheBriefText));
    }

    protected override void OnPreviewTick()
    {
        base.OnPreviewTick();
        if (CacheReport is { } report && !cache.IsCurrent(report.RevisionId))
        {
            CacheReport = null;
            ResultImage = null;
        }
        if (Report is { } scan && !IsCurrent(scan))
        {
            Report = null;
            if (CacheReport is null) ResultImage = null;
        }
    }

    private bool IsCurrent(MapScanReport report) =>
        report.RevisionId is not { } revision || cache.IsCurrent(revision);

    protected override void OnTelemetry(AutomationTelemetry? telemetry)
    {
        _scan = telemetry as MapScannerTelemetry;
        if (_scan?.Report is { } report && Report != report && IsCurrent(report))
        {
            Report = report;
            RefreshCaptures();
            _ = ShowStitchSafeAsync(report);
        }
        OnPropertiesChanged(nameof(StageText), nameof(StatusDetailText), nameof(TileText));
    }

    [RelayCommand]
    private void RefreshCaptures() => TryChange(() =>
    {
        string? selection = SelectedCapture;
        Captures = pipeline.ListCaptures();
        SelectedCapture = Captures.Contains(selection) ? selection : Captures.FirstOrDefault();
    });

    [RelayCommand]
    private Task StitchAsync(CancellationToken token) => RunAsync(async stop =>
    {
        if (SelectedCapture is not { } captureId || IsRunning)
            return;
        var report = await pipeline.StitchCapturesAsync(captureId, stop);
        await ShowStitchAsync(report, stop);
    }, cancellationToken: token);

    [RelayCommand]
    private Task PreviewResultAsync(CancellationToken token) => RunAsync(async stop =>
    {
        if (Report is { } report)
        {
            await ShowStitchAsync(report, stop);
            return;
        }
        string? latest = FindLatestStitchedExport();
        if (latest is not null)
        {
            var image = await Task.Run(() => RemoteImageLoader.Decode(latest, 2560), stop);
            CacheReport = null;
            ResultImage = image;
            return;
        }
        if (SelectedCapture is { } captureId && !IsRunning)
        {
            var stitched = await pipeline.StitchCapturesAsync(captureId, stop);
            await ShowStitchAsync(stitched, stop);
        }
    }, cancellationToken: token);

    private async Task ShowStitchSafeAsync(MapScanReport report)
    {
        try { await ShowStitchAsync(report, CancellationToken.None); }
        catch { /* ignore stale or cancelled preview decode */ }
    }

    private string? FindLatestStitchedExport()
    {
        string dir = pipeline.ExportDirectory;
        if (!Directory.Exists(dir))
            return null;
        return Directory.EnumerateFiles(dir, "live_stitched*.png", SearchOption.AllDirectories)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault()
            ?? Directory.EnumerateFiles(dir, "*.png", SearchOption.AllDirectories)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
    }

    private async Task ShowStitchAsync(MapScanReport report, CancellationToken stop)
    {
        var image = await Task.Run(() => RemoteImageLoader.Decode(report.StitchedImagePath, 2560), stop);
        if (!IsCurrent(report))
            throw new InvalidOperationException("MapRevisionStale");
        CacheReport = null;
        Report = report;
        ResultImage = image;
    }

    [RelayCommand] private void OpenCaptures() => TryChange(() => ShellLinks.OpenFolder(pipeline.ResolveCapturesOpenDirectory(SelectedCapture)));
    [RelayCommand] private void OpenExports() => TryChange(() => ShellLinks.OpenFolder(pipeline.ExportDirectory));
    [RelayCommand] private void OpenPetitMaker() => TryChange(() => ShellLinks.OpenURL("https://petitmaker.com.cn/"));

    [RelayCommand]
    private void OpenTerrainExport()
    {
        if (HasTerrainExport && Path.GetDirectoryName(Report?.PetitMakerSavePath) is { } directory)
            TryChange(() => ShellLinks.OpenFolder(directory));
    }

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is nameof(StatusMessage) or nameof(ModuleReasonText))
            OnPropertyChanged(nameof(StatusDetailText));
    }

    protected override void RefreshText()
    {
        base.RefreshText();
        OnPropertiesChanged(nameof(StageText), nameof(StatusDetailText), nameof(TileText), nameof(ReportText), nameof(CacheSummary), nameof(WaterBodies));
    }
}
