using System.Windows.Media.Imaging;
using BetterPetitPlanet.Automation;
using BetterPetitPlanet.Automation.Modules.MapScanner;
using BetterPetitPlanet.Automation.Modules.MapScanner.Reconstruct;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;

namespace BetterPetitPlanet.App.Pages;

public sealed partial class MapScannerPageViewModel(UILocalization text, AppLifetime lifetime, ICaptureHub capture,
    IAutomationHost host, MapScannerPipeline pipeline, IConfigService config, IGameWindowMonitor windows)
    : ModulePageViewModel(text, lifetime, capture, host, "map-scanner")
{
    private MapScannerTelemetry? _scan;
    [ObservableProperty] private IReadOnlyList<string> _captures = [];
    [ObservableProperty] private string? _selectedCapture;
    [ObservableProperty] private BitmapSource? _resultImage;
    [ObservableProperty] private MapScanReport? _report;

    [ObservableProperty] private bool _includeObjects = true;
    [ObservableProperty] private CacheExportReport? _cacheReport;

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

    public bool HasCacheReport => CacheReport is not null;
    public string CacheSummary
    {
        get
        {
            if (CacheReport?.Diagnostics is not { } d) return "";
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

    public IReadOnlyList<string> WaterBodies => CacheReport?.Diagnostics is not { } d ? [] :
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
        if (IsRunning || !ShowDevCacheFusion) return;
        SetStatus("UI.Map.CacheWorking");
        CacheReport = null;
        ResultImage = null;
        var report = await pipeline.ExportFromGameCacheAsync(IncludeObjects, stop);
        CacheReport = report;
        ResultImage = await Task.Run(() => RemoteImageLoader.Decode(report.DiagnosticsImagePath, 1280), stop);
        SetStatus(null);
    }, "UI.Map.CacheError", token);

    [RelayCommand]
    private void OpenCacheFolder()
    {
        if (ShowDevCacheFusion && CacheReport is { } report)
            TryChange(() => ShellLinks.OpenFolder(report.DirectoryPath));
    }

    public bool ShowDevCacheFusion => pipeline.IsDevCacheFusionEnabled;
    public string StageText => _scan is { } scan ? Text.Get($"UI.Map.Stage.{scan.Stage}") : ModuleStatusText;
    public string StatusDetailText => !string.IsNullOrWhiteSpace(StatusMessage) ? StatusMessage : ModuleReasonText;
    public string TileText => _scan is { Stage: MapScannerStage.CapturingTiles } scan
        ? Text.Get("UI.Map.TileProgress", ("count", scan.CapturedTiles), ("row", scan.CurrentRow + 1), ("column", scan.CurrentCol + 1)) : "";
    public string ReportText => Report is { } report ? Text.Get("UI.Map.Report",
        ("count", report.FramesStitched), ("width", report.CanvasWidth), ("height", report.CanvasHeight)) : "";
    public bool HasDevExport => ShowDevCacheFusion && Report?.PetitMakerSavePath is not null;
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
        OnPropertiesChanged(nameof(ReportText), nameof(HasDevExport), nameof(HasReport));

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
        RefreshCaptures();
        OnPropertyChanged(nameof(ShowDevCacheFusion));
        await base.OnVisitAsync(token);
    }

    protected override void OnTelemetry(AutomationTelemetry? telemetry)
    {
        _scan = telemetry as MapScannerTelemetry;
        if (_scan?.Report is { } report && Report != report)
        {
            Report = report;
            ResultImage = null;
            RefreshCaptures();
        }
        OnPropertiesChanged(nameof(StageText), nameof(StatusDetailText), nameof(TileText));
    }

    [RelayCommand]
    private void RefreshCaptures() => TryChange(() =>
    {
        string? selection = SelectedCapture;
        Captures = Directory.Exists(pipeline.CapturesDirectory)
            ? Directory.EnumerateDirectories(pipeline.CapturesDirectory)
                .Select(path => Path.GetFileName(path)!).Where(name => !name.StartsWith('.'))
                .OrderDescending(StringComparer.Ordinal).ToArray() : [];
        SelectedCapture = Captures.Contains(selection) ? selection : Captures.FirstOrDefault();
    });

    [RelayCommand]
    private Task StitchAsync(CancellationToken token) => RunAsync(async stop =>
    {
        if (SelectedCapture is not { } captureId || IsRunning)
            return;
        Report = await pipeline.StitchCapturesAsync(captureId, stop);
        ResultImage = await Task.Run(() => RemoteImageLoader.Decode(Report.StitchedImagePath, 1024), stop);
    }, cancellationToken: token);

    [RelayCommand]
    private Task PreviewResultAsync(CancellationToken token) => RunAsync(async stop =>
    {
        if (Report is { } report)
            ResultImage = await Task.Run(() => RemoteImageLoader.Decode(report.StitchedImagePath, 1024), stop);
    }, cancellationToken: token);

    [RelayCommand] private void OpenCaptures() => TryChange(() => ShellLinks.OpenFolder(pipeline.CapturesDirectory));
    [RelayCommand] private void OpenExports() => TryChange(() => ShellLinks.OpenFolder(pipeline.ExportDirectory));
    [RelayCommand] private void OpenPetitMaker() => TryChange(() => ShellLinks.OpenURL("https://petitmaker.com.cn/"));

    [RelayCommand]
    private void OpenDevExport()
    {
        if (HasDevExport && Path.GetDirectoryName(Report?.PetitMakerSavePath) is { } directory)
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
