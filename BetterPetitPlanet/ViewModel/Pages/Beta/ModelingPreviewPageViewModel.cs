using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.PetitMaker;
using BetterPetitPlanet.GameTask.MapScanner;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public partial class ModelingPreviewPageViewModel : ObservableObject, IDisposable
{
    private readonly IModelingPreviewService _service;
    private readonly IMapScannerService? _mapScannerService;
    private readonly ILogger? _logger;
    private string? _activeSaveJson;
    private bool _disposed;

    public BppPetitMakerBridge Bridge { get; }
    public PetitMakerHostService HostService { get; }
    public IPetitMakerAssetResolver AssetResolver => HostService.AssetResolver;

    public IReadOnlyList<string> ViewModes { get; } = ["2d", "3d"];
    public IReadOnlyList<string> IslandTemplates { get; } = ["PetitMaker v3", "Hexia (early game)", "custom-fd95819a"];

    /// <summary>Optional file picker delegate wired by the View for importing a v3 SaveFile JSON.</summary>
    public Func<string?>? PickImportFilePath { get; set; }

    /// <summary>Optional file picker delegate wired by the View for saving an exported v3 SaveFile JSON.</summary>
    public Func<string, string?>? PickExportFilePath { get; set; }

    /// <summary>Raised when the View should re-resolve launch target (offline virtual host vs dev 5173) and navigate.</summary>
    public event EventHandler<PetitMakerLaunchTarget>? ReloadHostRequested;

    [ObservableProperty] private string _activeViewMode;
    [ObservableProperty] private bool _is3DMode;
    [ObservableProperty] private bool _isDarkCanvas;
    [ObservableProperty] private bool _isLayerBarOpen;
    [ObservableProperty] private bool _preferDevServer;

    [ObservableProperty] private bool _showElevationLayers;
    [ObservableProperty] private bool _showCoastlineBoundary;
    [ObservableProperty] private bool _showObstaclesAndPier;
    [ObservableProperty] private bool _showIslandPois;
    [ObservableProperty] private bool _showChunkGrid = true;
    [ObservableProperty] private string _targetIslandTemplate;

    [ObservableProperty] private bool _isHostReady;
    [ObservableProperty] private bool _isFallbackVisible = true;
    [ObservableProperty] private string _statusBadgeText = "初始化中";
    [ObservableProperty] private string _statusMessage;
    [ObservableProperty] private string _fallbackHintText = "正在检测本地 PetitMaker 静态产物...";
    [ObservableProperty] private string _missingAssetsBadgeText = string.Empty;
    [ObservableProperty] private bool _hasMissingAssetsBadge;
    [ObservableProperty] private string _activeSaveLabel = "未加载存档";

    public string ThemeButtonLabel => IsDarkCanvas ? "浅色画布" : "深色画布";
    public string DevModeButtonLabel => PreferDevServer ? "切回离线" : "连接 5173";

    [ActivatorUtilitiesConstructor]
    public ModelingPreviewPageViewModel(
        IModelingPreviewService service,
        IMapScannerService? mapScannerService = null,
        ILogger<ModelingPreviewPageViewModel>? logger = null)
        : this(
            service,
            mapScannerService,
            new PetitMakerHostService(
                assetResolver: null,
                scanOutputDirectory: mapScannerService?.OutputDirectoryPath),
            new BppPetitMakerBridge(logger),
            logger)
    {
    }

    public ModelingPreviewPageViewModel(
        IModelingPreviewService service,
        IMapScannerService? mapScannerService,
        PetitMakerHostService hostService,
        BppPetitMakerBridge bridge,
        ILogger? logger = null)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _mapScannerService = mapScannerService;
        HostService = hostService ?? throw new ArgumentNullException(nameof(hostService));
        Bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _logger = logger;

        _activeViewMode = PetitMakerBridgeCodec.NormalizeViewMode(service.ActiveViewMode);
        _is3DMode = _activeViewMode == "3d";
        _showElevationLayers = service.ShowElevationLayers;
        _showCoastlineBoundary = service.ShowCoastlineBoundary;
        _showObstaclesAndPier = service.ShowObstaclesAndPier;
        _showIslandPois = service.ShowIslandPois;
        _targetIslandTemplate = service.TargetIslandTemplate;
        _statusMessage = "等待 PetitMaker 画布就绪";

        Bridge.Ready += OnBridgeReady;
        Bridge.SaveExported += OnBridgeSaveExported;
        Bridge.MissingAssetsReported += OnBridgeMissingAssetsReported;
        Bridge.RemoteErrorReceived += OnBridgeRemoteError;
        Bridge.ProtocolError += OnBridgeProtocolError;

        RefreshAssetDiagnostics();
    }

    public PetitMakerLaunchTarget ResolveCurrentLaunchTarget()
    {
        var target = PetitMakerHostConfiguration.ResolveLaunchTarget(AssetResolver, PreferDevServer);
        RefreshAssetDiagnostics();

        if (target.Mode == PetitMakerHostLaunchMode.Unavailable)
        {
            IsHostReady = false;
            IsFallbackVisible = true;
            StatusBadgeText = "待构建产物";
            FallbackHintText = target.StatusHint;
            StatusMessage = target.StatusHint;
        }
        else
        {
            IsFallbackVisible = false;
            StatusBadgeText = target.Mode == PetitMakerHostLaunchMode.DevServer ? "开发服务" : "离线托管";
            StatusMessage = target.StatusHint;
        }

        return target;
    }

    public void ReportHostUnavailable(string badge, string message)
    {
        IsHostReady = false;
        IsFallbackVisible = true;
        StatusBadgeText = badge;
        FallbackHintText = message;
        StatusMessage = message;
    }

    public void RefreshAssetDiagnostics()
    {
        var inspection = AssetResolver.Inspect();
        if (inspection.AssetsAvailability != PetitMakerAssetAvailability.Available)
        {
            HasMissingAssetsBadge = true;
            MissingAssetsBadgeText = "纯色降级（未放美术资源）";
        }
        else if (Bridge.MissingAssets.Count > 0)
        {
            HasMissingAssetsBadge = true;
            MissingAssetsBadgeText = $"缺失资源 {Bridge.MissingAssets.Count} 项（已降级）";
        }
        else
        {
            HasMissingAssetsBadge = false;
            MissingAssetsBadgeText = string.Empty;
        }
    }

    partial void OnActiveViewModeChanged(string value)
    {
        string normalized = PetitMakerBridgeCodec.NormalizeViewMode(value);
        if (normalized != value)
        {
            ActiveViewMode = normalized;
            return;
        }

        _service.ActiveViewMode = normalized;
        Is3DMode = normalized == "3d";
        PushViewModeAndLayers();
    }

    partial void OnIsDarkCanvasChanged(bool value)
    {
        OnPropertyChanged(nameof(ThemeButtonLabel));
        Bridge.SendSetTheme(value);
    }

    partial void OnPreferDevServerChanged(bool value) =>
        OnPropertyChanged(nameof(DevModeButtonLabel));

    partial void OnShowElevationLayersChanged(bool value)
    {
        _service.ShowElevationLayers = value;
        PushViewModeAndLayers();
    }

    partial void OnShowCoastlineBoundaryChanged(bool value)
    {
        _service.ShowCoastlineBoundary = value;
        PushViewModeAndLayers();
    }

    partial void OnShowObstaclesAndPierChanged(bool value)
    {
        _service.ShowObstaclesAndPier = value;
        PushViewModeAndLayers();
    }

    partial void OnShowIslandPoisChanged(bool value)
    {
        _service.ShowIslandPois = value;
        PushViewModeAndLayers();
    }

    partial void OnShowChunkGridChanged(bool value) => PushViewModeAndLayers();

    partial void OnTargetIslandTemplateChanged(string value) => _service.TargetIslandTemplate = value;

    [RelayCommand]
    private void SelectViewMode(string mode) =>
        ActiveViewMode = PetitMakerBridgeCodec.NormalizeViewMode(mode);

    [RelayCommand]
    private void ToggleLayerBar() => IsLayerBarOpen = !IsLayerBarOpen;

    [RelayCommand]
    private void ToggleTheme() => IsDarkCanvas = !IsDarkCanvas;

    [RelayCommand]
    private void ResetCamera()
    {
        Bridge.SendResetCamera(animate: true);
        StatusMessage = "已重置画布视角";
    }

    [RelayCommand]
    private void LoadLatestScan()
    {
        var result = HostService.TryLoadLatestScanSave();
        if (result.Found && !string.IsNullOrWhiteSpace(result.SaveJson) && result.Summary is not null)
        {
            PushSaveToPreview(result.SaveJson, result.Summary, "latest_scan", result.Message);
            return;
        }

        // Fall back to deterministic 42-tile farmland sample so zero-asset preview is always verifiable.
        string sampleJson = PetitMakerExporter.CreateSampleFarmlandSaveJson();
        if (PetitMakerExporter.TryValidateSaveFileJson(sampleJson, out var sampleSummary, out _) && sampleSummary is not null)
        {
            PushSaveToPreview(sampleJson, sampleSummary, "sample_farmland", "未检测到扫描存档，已加载 42 格农田示例岛屿");
        }
        else
        {
            StatusMessage = result.Message;
        }
    }

    [RelayCommand]
    private void ImportSaveFile()
    {
        string? filePath = PickImportFilePath?.Invoke();
        if (string.IsNullOrWhiteSpace(filePath))
            return;

        var result = HostService.TryLoadSaveFromFile(filePath);
        if (!result.Found || string.IsNullOrWhiteSpace(result.SaveJson) || result.Summary is null)
        {
            StatusMessage = result.Message;
            return;
        }

        PushSaveToPreview(result.SaveJson, result.Summary, "file_import", result.Message);
    }

    [RelayCommand]
    private async Task ExportSaveAsync()
    {
        string? saveJsonToWrite = null;

        if (Bridge.IsAttached && Bridge.IsReady)
        {
            try
            {
                var exported = await Bridge.RequestSaveExportAsync(TimeSpan.FromSeconds(5));
                saveJsonToWrite = exported.SaveJson;
                _activeSaveJson = exported.SaveJson;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "[ModelingPreview] 请求预览器回传存档超时，尝试导出当前缓存存档");
            }
        }

        saveJsonToWrite ??= _activeSaveJson;
        if (string.IsNullOrWhiteSpace(saveJsonToWrite))
        {
            StatusMessage = "当前没有可导出的存档";
            return;
        }

        try
        {
            string defaultName = $"petitmaker_v3_{DateTime.Now:yyyyMMdd_HHmmss}.json";
            string? targetPath = PickExportFilePath is not null
                ? PickExportFilePath(defaultName)
                : null;

            // If user explicitly cancelled the save dialog, abort cleanly.
            if (PickExportFilePath is not null && string.IsNullOrWhiteSpace(targetPath))
                return;

            string savedPath = HostService.SaveExportedJson(saveJsonToWrite, targetPath);
            StatusMessage = $"已导出：{Path.GetFileName(savedPath)}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"导出失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private void ToggleDevServerMode()
    {
        PreferDevServer = !PreferDevServer;
        var target = ResolveCurrentLaunchTarget();
        ReloadHostRequested?.Invoke(this, target);
    }

    [RelayCommand]
    private void RetryHost()
    {
        var target = ResolveCurrentLaunchTarget();
        ReloadHostRequested?.Invoke(this, target);
    }

    private void PushSaveToPreview(string saveJson, PetitMakerSaveSummary summary, string source, string statusMessage)
    {
        _activeSaveJson = saveJson;
        ActiveSaveLabel = summary.FarmlandCount > 0
            ? $"{summary.PlanetName} · {summary.Width}x{summary.Height} · {summary.FarmlandCount}格农田"
            : $"{summary.PlanetName} · {summary.Width}x{summary.Height}";

        Bridge.SendLoadSaveFile(saveJson, ActiveViewMode, centerCamera: true, source: source);
        StatusMessage = statusMessage;
    }

    private void PushViewModeAndLayers()
    {
        Bridge.SendSetViewMode(ActiveViewMode, new BppLayerVisibilityOptions
        {
            Terrain = true,
            Elevation = ShowElevationLayers,
            Farmland = ShowIslandPois,
            Buildings = ShowObstaclesAndPier,
            Coastline = ShowCoastlineBoundary,
            ChunkGrid = ShowChunkGrid,
        });
    }

    private void OnBridgeReady(object? sender, PmReadyPayload payload)
    {
        IsHostReady = true;
        IsFallbackVisible = false;
        StatusBadgeText = string.IsNullOrWhiteSpace(payload.Version)
            ? "预览就绪"
            : $"就绪 · v{payload.Version}";

        Bridge.SendSetTheme(IsDarkCanvas);
        PushViewModeAndLayers();

        // Automatically push the latest scan save (or cached save) once canvas initializes.
        if (!string.IsNullOrWhiteSpace(_activeSaveJson))
        {
            Bridge.SendLoadSaveFile(_activeSaveJson, ActiveViewMode, centerCamera: true, source: "sync_on_ready");
        }
        else
        {
            var latest = HostService.TryLoadLatestScanSave();
            if (latest.Found && !string.IsNullOrWhiteSpace(latest.SaveJson) && latest.Summary is not null)
            {
                PushSaveToPreview(latest.SaveJson, latest.Summary, "auto_latest_scan", latest.Message);
            }
            else
            {
                StatusMessage = "画布已就绪，可加载最新扫描或导入存档";
            }
        }
    }

    private void OnBridgeSaveExported(object? sender, PmSaveExportedPayload payload)
    {
        if (string.IsNullOrWhiteSpace(payload.SaveJson))
            return;

        _activeSaveJson = payload.SaveJson;
        if (PetitMakerExporter.TryValidateSaveFileJson(payload.SaveJson, out var summary, out _) && summary is not null)
        {
            ActiveSaveLabel = summary.FarmlandCount > 0
                ? $"{summary.PlanetName} · {summary.Width}x{summary.Height} · {summary.FarmlandCount}格农田"
                : $"{summary.PlanetName} · {summary.Width}x{summary.Height}";
        }
    }

    private void OnBridgeMissingAssetsReported(object? sender, PmMissingAssetsPayload payload)
    {
        if (payload.TotalMissing > 0)
        {
            HasMissingAssetsBadge = true;
            MissingAssetsBadgeText = $"缺失资源 {payload.TotalMissing} 项（已纯色降级）";
        }
    }

    private void OnBridgeRemoteError(object? sender, PmErrorPayload payload) =>
        StatusMessage = $"预览器提示：{payload.Message}";

    private void OnBridgeProtocolError(object? sender, string error) =>
        StatusMessage = $"桥接消息异常：{error}";

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Bridge.Ready -= OnBridgeReady;
        Bridge.SaveExported -= OnBridgeSaveExported;
        Bridge.MissingAssetsReported -= OnBridgeMissingAssetsReported;
        Bridge.RemoteErrorReceived -= OnBridgeRemoteError;
        Bridge.ProtocolError -= OnBridgeProtocolError;
        Bridge.Dispose();
    }
}
