using BetterPetitPlanet.Core.Config;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.AutoFishing;
using BetterPetitPlanet.GameTask.AutoPick.Ocr;
using BetterPetitPlanet.GameTask.Common;
using BetterPetitPlanet.GameTask.MapScanner;
using FeasibilityEvidence = BetterPetitPlanet.GameTask.MapScanner.Navigation.FeasibilityEvidence;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Diagnostics;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using BetterPetitPlanet.GameTask.Navigation.V2.Localization;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Static;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;
using BetterPetitPlanet.GameTask.Common.Yolo;
using BetterPetitPlanet.GameTask.Patrol.Coast;
using BetterPetitPlanet.GameTask.Patrol.Fishing;
using BetterPetitPlanet.GameTask.Patrol.Trees;
using BetterPetitPlanet.ViewModel.Pages.Beta;
using Microsoft.Extensions.DependencyInjection;
using OpenCvSharp;
using Vanara.PInvoke;

namespace BetterPetitPlanet.GameTask.Navigation.V2;

/// <summary>
/// Composite map source resolving static grid packages (registered or JSON files) and island cache snapshots
/// without leaking MapScanner types into V2 core planning or twin layers.
/// </summary>
public sealed class CompositeNavMapSource : INavMapSource
{
    private readonly ConcurrentDictionary<string, INavMapSource> _registered = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _atlasImagePaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _staticMapsDir;
    private readonly IIslandCacheSessionService? _cache;
    private readonly string? _defaultIslandSnapshotDir;
    private readonly string? _atlasOutputDir;

    public CompositeNavMapSource(
        string? staticMapsDir = null,
        string? defaultIslandSnapshotDir = null,
        string? atlasOutputDir = null, IIslandCacheSessionService? cache = null)
    {
        _cache = cache;
        _staticMapsDir = staticMapsDir ?? Path.Combine(AppPathResolver.InstallRoot, "data", "navigation", "maps");
        _defaultIslandSnapshotDir = defaultIslandSnapshotDir;
        _atlasOutputDir = atlasOutputDir;
    }

    public void Register(string mapId, INavMapSource source)
    {
        if (string.IsNullOrWhiteSpace(mapId)) throw new ArgumentException("Map ID required.", nameof(mapId));
        _registered[mapId] = source ?? throw new ArgumentNullException(nameof(source));
    }

    public bool TryGetAtlasImagePath(string? imageId, out string path)
    {
        path = string.Empty;
        if (string.IsNullOrWhiteSpace(imageId)) return false;
        return _atlasImagePaths.TryGetValue(imageId, out path!) && File.Exists(path);
    }

    public async ValueTask<INavGridProvider> LoadAsync(string mapId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(mapId))
            throw new ArgumentException("Map ID required.", nameof(mapId));

        if (_registered.TryGetValue(mapId, out var direct))
            return await direct.LoadAsync(mapId, ct).ConfigureAwait(false);

        // 1. Direct JSON static package path or static maps directory lookup.
        string candidateStatic = File.Exists(mapId)
            ? mapId
            : Path.Combine(_staticMapsDir, mapId.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? mapId : mapId + ".json");
        if (File.Exists(candidateStatic))
        {
            string json = File.ReadAllText(candidateStatic);
            string atlasPath = Path.ChangeExtension(candidateStatic, ".png");
            ReadOnlyMemory<byte> atlasBytes = File.Exists(atlasPath) ? File.ReadAllBytes(atlasPath) : default;
            var staticSource = StaticGridNavMapSource.FromJson(json, atlasBytes, ct);
            string expectedId = Path.GetFileNameWithoutExtension(candidateStatic);
            INavGridProvider loaded;
            try { loaded = await staticSource.LoadAsync(mapId, ct).ConfigureAwait(false); }
            catch (InvalidDataException) { loaded = await staticSource.LoadAsync(expectedId, ct).ConfigureAwait(false); }

            if (loaded.Metadata.Atlas is { } staticAtlas)
            {
                if (File.Exists(atlasPath))
                    _atlasImagePaths[staticAtlas.AssetId] = Path.GetFullPath(atlasPath);
                else if (Path.GetDirectoryName(Path.GetFullPath(candidateStatic)) is { } pkgDir &&
                         File.Exists(Path.Combine(pkgDir, IslandAtlasBinding.StitchedSquareFileName)))
                    _atlasImagePaths[staticAtlas.AssetId] = Path.Combine(pkgDir, IslandAtlasBinding.StitchedSquareFileName);
            }
            return loaded;
        }

        if (_cache is not null)
        {
            if (_cache.State is not { CacheLoaded: true, Map: { } map } || !map.Matches(mapId))
                throw new InvalidOperationException("IslandCacheRequired");
            return map.Grid;
        }

        // 2. Island cache source: prefers live read-only game cache via GameCacheSnapshotService,
        //    with automatic fallback to local/release cache_snapshot directories and atlas binding.
        string? explicitSnap = !string.IsNullOrWhiteSpace(_defaultIslandSnapshotDir) && Directory.Exists(_defaultIslandSnapshotDir)
            ? _defaultIslandSnapshotDir
            : null;
        var island = new IslandCacheNavMapSource(snapshotRoot: explicitSnap, atlasOutputDir: _atlasOutputDir);
        var islandGrid = await island.LoadAsync(mapId, ct).ConfigureAwait(false);
        if (islandGrid.Metadata.Atlas is { } islandAtlas && !string.IsNullOrWhiteSpace(island.ResolvedAtlasDirectory))
        {
            string squarePath = Path.Combine(island.ResolvedAtlasDirectory, IslandAtlasBinding.StitchedSquareFileName);
            if (File.Exists(squarePath))
                _atlasImagePaths[islandAtlas.AssetId] = squarePath;
        }
        return islandGrid;
    }
}

/// <summary>
/// Live runtime factory assembling OwnedInputSession, LiveCaptureFrameSource, UnstuckService,
/// TwoStageMapLocalizer, and SpacePromptDetector for authorized live runs without stealing focus.
/// </summary>
internal sealed class LiveNavigationRuntimeFactory(
    GameProcessDetector detector,
    LiveCaptureFrameSource captureSource,
    EmergencyStop emergencyStop,
    IOcrEngine? ocrEngine = null,
    IMapScannerService? mapScanner = null,
    CompositeNavMapSource? mapSource = null,
    Func<IFishingPatrolActions?>? fishingActions = null,
    StaminaGuardController? stamina = null,
    MotionProfile? profile = null,
    YoloModelManager? yoloModels = null,
    IConfigService? config = null) : INavLiveRuntimeFactory
{
    public async ValueTask<NavLiveRuntimeContext> CreateAsync(NavRunRequest request, INavGridProvider grid, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (request.Mode != RunMode.Live) throw new InvalidOperationException("LiveRuntimeRequiresLiveMode");
        bool fishing = request.Case is NavCase.FishInland or NavCase.FishCoast;
        var actions = fishing ? fishingActions?.Invoke() : null;
        if (!LiveFishingStopRunner.CanUseFishingService(actions, request.RunId))
            throw new InvalidOperationException("FishingAlreadyRunning");
        if (!captureSource.EnsureCaptureReady(out var viewport, out nint hwnd) || hwnd == IntPtr.Zero)
            throw new InvalidOperationException("GameWindowNotFound");

        if (!detector.IsGameForeground())
        {
            Serilog.Log.Information("[NavFocus] PetitPlanet is not foreground at startup; waiting passively without stealing focus...");
            while (!detector.IsGameForeground())
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(200, ct).ConfigureAwait(false);
            }
            await Task.Delay(450, ct).ConfigureAwait(false);
            Serilog.Log.Information("[NavFocus] PetitPlanet became foreground; starting run.");
        }

        User32.GetWindowThreadProcessId(new HWND(hwnd), out uint pid);
        uint tid = User32.GetWindowThreadProcessId(new HWND(hwnd), out _);
        long startTicks = 0;
        try
        {
            using var proc = System.Diagnostics.Process.GetProcessById(unchecked((int)pid));
            startTicks = proc.StartTime.ToUniversalTime().Ticks;
        }
        catch { }

        var windowId = new InputWindowIdentity(hwnd, pid, tid, startTicks);
        var monitor = new PlayerInputActivityMonitor();
        try
        {
            if (!monitor.WaitForHooks(ct)) throw new InvalidOperationException("InputHookUnavailable");
        }
        catch
        {
            monitor.Dispose();
            throw;
        }
        var transport = new MouseButtonTransport(monitor);

        InputGuardCheck Reject(string reason)
        {
            Serilog.Log.Warning("Navigation input rejected: {Reason}, RunId={RunId}", reason, request.RunId);
            return new(false, reason);
        }

        var sessionOpts = new InputSessionOptions(
            RunId: request.RunId,
            Window: windowId,
            Viewport: viewport,
            Profile: ScreenMetricProfile.ForViewport(viewport),
            Registry: HardwareInputSimulator.Registry,
            Transport: transport,
            EmergencyStop: emergencyStop,
            Guard: (_, _, expectedVp, _) =>
            {
                if (!captureSource.TryGetCurrentViewport(out var liveVp, out _))
                    return Reject("ViewportUnavailable");
                return new InputGuardCheck(true, null, liveVp);
            },
            FocusCheck: () => detector.IsGameForegroundCached() &&
                !monitor.IsManualControlBusy() &&
                !monitor.IsMovementKeyHeldNow(),
            FocusResumeStableMs: 450);

        var inputSession = new OwnedInputSession(sessionOpts);

        var detEngine = ocrEngine is { IsAvailable: true } ? TryCreateDetEngine() : null;
        Func<Mat, string?>? ocrFunc = ocrEngine is { IsAvailable: true }
            ? mat => RecognizeRegionText(detEngine, ocrEngine, mat)
            : null;

        var templates = RescueDialogTemplates.LoadFromAssetDirectory();
        var dialogReader = new RescueDialogReader(templates, ocrFunc);
        var unstuck = new UnstuckService(inputSession, captureSource, dialogReader, grid.Metadata, $"hwnd-{hwnd}");

        var mapZoomReader = new MapZoomReader();
        var nameplateDetector = new CnNameplateDetector(ocrFunc,
            config?.Config.General.NameplateColor ?? NameplateColor.White);
        var registration = new AtlasRegistration();

        Mat? LoadAtlas(Atlas atlas)
        {
            if (request.PreparedSource is not IslandMap island) return ResolveAtlasImage(atlas);
            return island.AtlasPath is { } path && File.Exists(path) ? Cv2.ImRead(path, ImreadModes.Color) : null;
        }

        var localizer = new TwoStageMapLocalizer(
            inputSession,
            captureSource,
            mapZoomReader,
            nameplateDetector,
            registration,
            atlasLoader: LoadAtlas,
            projectionResolver: (mapKey, vp) => grid.Metadata.Atlas is { } atlasMeta
                ? AtlasRegistration.BuildAspectNormalizedDefaultProjection(mapKey, vp, atlasMeta)
                : null,
            hudCheck: frame => dialogReader.IsHudVisible(frame, out _));

        string? spaceTemplatePath = ResolveSpacePromptTemplatePath();
        var spaceDetector = !string.IsNullOrEmpty(spaceTemplatePath)
            ? SpacePromptDetector.FromAssetFile(spaceTemplatePath)
            : new SpacePromptDetector();

        bool treeTask = request.Case is NavCase.DiscoverTrees or NavCase.HarvestTrees;
        FishingTemplateBank? treeToolTemplates = treeTask ? FishingTemplateBank.LoadFromDirectory() : null;
        var treeToolDetector = treeToolTemplates is not null ? new CurrentToolDetector(treeToolTemplates) : null;
        var treeWheelDetector = treeToolTemplates is not null ? new ToolWheelDetector(treeToolTemplates) : null;
        Func<Mat, bool> hudReady = frame => dialogReader.IsHudVisible(frame, out _) &&
            !FeasibilityEvidence.HasLoadingSpinner(frame) && !FeasibilityEvidence.HasBlockingDialog(frame);
        stamina?.SuspendConfirmation(recheckFood: true);
        var treeActions = treeTask
            ? new LiveTreeActions(inputSession, captureSource, stamina, hwnd, hudReady, ocrFunc, profile,
                treeToolDetector, treeWheelDetector)
            : null;
        var treeDiscovery = treeTask
            ? new AtlasCanopyFilter(mapSource, captureSource, yoloModels, atlasLoader: LoadAtlas, retainUnrenderedFlora: true)
            : null;

        var lifetime = new LiveLifetimeDisposer(inputSession, localizer, spaceDetector, templates, detEngine, monitor,
            treeWheelDetector, treeToolTemplates);
        return new NavLiveRuntimeContext(
            Input: inputSession,
            Frames: captureSource,
            Localizer: localizer,
            Unstuck: unstuck,
            SpaceDetector: spaceDetector,
            ReadOwnership: () => (inputSession.OwnedKeysCount, inputSession.OwnedButtonsCount, inputSession.InFlightCount, inputSession.ReleaseFault),
            SessionLifetime: lifetime,
            FishingRunner: fishing ? new LiveFishingStopRunner(actions, stamina: stamina, frames: captureSource,
                hwnd: hwnd, grid: grid, profile: profile, readText: ocrFunc,
                canAct: () => monitor.IsHookActive,
                hudReady: hudReady, input: inputSession, runId: request.RunId)
                : null,
            TreeAxe: treeActions,
            TreePickup: treeActions,
            TreeDiscovery: treeDiscovery);
    }

    private Mat? ResolveAtlasImage(Atlas atlas)
    {
        if (mapSource is not null && mapSource.TryGetAtlasImagePath(atlas.AssetId, out string mapped) && File.Exists(mapped))
            return Cv2.ImRead(mapped, ImreadModes.Color);

        string? resolved = IslandAtlasBinding.ResolveAtlasImagePath(mapScanner?.OutputDirectoryPath);
        if (!string.IsNullOrEmpty(resolved) && File.Exists(resolved))
            return Cv2.ImRead(resolved, ImreadModes.Color);

        return null;
    }

    internal static string? ResolveSpacePromptTemplatePath()
    {
        string? assetDir = RescueDialogTemplates.ResolveAssetDirectory();
        if (!string.IsNullOrEmpty(assetDir))
        {
            string candidate = Path.Combine(assetDir, "space_prompt.png");
            if (File.Exists(candidate)) return candidate;
        }
        string legacy = Path.Combine(AppPathResolver.InstallRoot, "data", "navigation", "templates", "space_prompt.png");
        return File.Exists(legacy) ? legacy : null;
    }

    internal static DirectMlDetEngine? TryCreateDetEngine()
    {
        try
        {
            var det = new DirectMlDetEngine();
            if (det.IsAvailable) return det;
            det.Dispose();
            return null;
        }
        catch { return null; }
    }

    internal static string? RecognizeRegionText(DirectMlDetEngine? det, IOcrEngine ocr, Mat roi)
    {
        try
        {
            if (roi is null || roi.Empty()) return null;
            if (det is { IsAvailable: true })
            {
                var boxes = det.Detect(roi);
                if (boxes.Count > 0)
                {
                    var bounds = new Rect(0, 0, roi.Width, roi.Height);
                    var parts = new System.Collections.Generic.List<string>(boxes.Count);
                    foreach (var box in boxes.OrderBy(b => b.Y / 20).ThenBy(b => b.X))
                    {
                        var clipped = box.Intersect(bounds);
                        if (clipped.Width < 4 || clipped.Height < 4) continue;
                        using var crop = new Mat(roi, clipped);
                        string t = ocr.Recognize(crop);
                        if (!string.IsNullOrWhiteSpace(t)) parts.Add(t.Trim());
                    }
                    if (parts.Count > 0) return string.Join(string.Empty, parts);
                }
            }
            return ocr.Recognize(roi);
        }
        catch
        {
            return null;
        }
    }

    private sealed class LiveLifetimeDisposer(
        OwnedInputSession session,
        TwoStageMapLocalizer localizer,
        SpacePromptDetector detector,
        RescueDialogTemplates? templates,
        DirectMlDetEngine? detEngine,
        PlayerInputActivityMonitor monitor,
        ToolWheelDetector? wheelDetector,
        FishingTemplateBank? toolTemplates) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try { await session.DisposeAsync().ConfigureAwait(false); } catch { }
            try { localizer.Dispose(); } catch { }
            try { detector.Dispose(); } catch { }
            try { templates?.Dispose(); } catch { }
            try { wheelDetector?.Dispose(); } catch { }
            try { toolTemplates?.Dispose(); } catch { }
            try { detEngine?.Dispose(); } catch { }
            try { monitor.Dispose(); } catch { }
        }
    }
}

public static class NavigationRegistration
{
    public static IServiceCollection AddNavigationV2(this IServiceCollection services)
    {
        services.AddSingleton<MotionProfile>(_ => new MotionProfile());
        services.AddSingleton<IRoutePlanner>(sp => new RoutePreRehearsalPlanner(sp.GetRequiredService<MotionProfile>()));
        services.AddSingleton<ICoastPatrolPlanner, CoastPatrolPlanner>();
        services.AddSingleton<ILakeCoveragePlanner, LakeCoveragePlanner>();
        services.AddSingleton<TreeStandPlanner>();
        services.AddSingleton<IObjectAnchorSource>(sp => sp.GetRequiredService<IslandCacheSessionService>());
        services.AddSingleton<ITreeDiscovery>(sp => new AtlasCanopyFilter(
            sp.GetService<CompositeNavMapSource>(), sp.GetService<ICaptureFrameSource>(), sp.GetService<YoloModelManager>()));
        services.AddSingleton<MinimapRenderer>();
        services.AddSingleton(sp =>
        {
            var scanner = sp.GetService<IMapScannerService>();
            var service = new IslandCacheSessionService(
                (target, ct) => IslandMap.Read(sp.GetService<IConfigService>()?.Config.General.GameExecutablePath,
                    scanner?.OutputDirectoryPath, target, ct),
                sp.GetRequiredService<MinimapRenderer>());
            if (scanner is not null)
            {
                scanner.ScanCompleted += (_, report) =>
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await service.RefreshAtlasAsync(report.OutputDirectory).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            Serilog.Log.Warning(ex, "Post-scan automatic island atlas refresh failed");
                        }
                    });
                };
            }
            return service;
        });
        services.AddSingleton<IIslandCacheSessionService>(sp => sp.GetRequiredService<IslandCacheSessionService>());
        services.AddSingleton<CompositeNavMapSource>(sp => new CompositeNavMapSource(
            cache: sp.GetRequiredService<IIslandCacheSessionService>()));
        services.AddSingleton<INavMapSource>(sp => sp.GetRequiredService<CompositeNavMapSource>());
        services.AddSingleton<LiveCaptureFrameSource>(sp => new LiveCaptureFrameSource(
            sp.GetRequiredService<GameProcessDetector>(), SharedGameCaptureService.Default));
        services.AddSingleton<ICaptureFrameSource>(sp => sp.GetRequiredService<LiveCaptureFrameSource>());
        services.AddSingleton<INavLiveRuntimeFactory>(sp => new LiveNavigationRuntimeFactory(
            sp.GetRequiredService<GameProcessDetector>(),
            sp.GetRequiredService<LiveCaptureFrameSource>(),
            sp.GetRequiredService<EmergencyStop>(),
            sp.GetService<IOcrEngine>(),
            sp.GetService<IMapScannerService>(),
            sp.GetService<CompositeNavMapSource>(),
            () => sp.GetService<IFishingPatrolActions>() ?? sp.GetService<IAutoFishingService>() as IFishingPatrolActions,
            sp.GetService<StaminaGuardController>(),
            sp.GetRequiredService<MotionProfile>(),
            sp.GetService<YoloModelManager>(), sp.GetService<IConfigService>()));

        services.AddSingleton<NavRunCoordinator>(sp => new NavRunCoordinator(
            sp.GetRequiredService<INavMapSource>(),
            sp.GetRequiredService<IRoutePlanner>(),
            sp.GetRequiredService<EmergencyStop>(),
            sp.GetRequiredService<INavLiveRuntimeFactory>(),
            new NavRunCoordinatorOptions
            {
                Cache = sp.GetRequiredService<IIslandCacheSessionService>(),
                ObservePose = sp.GetRequiredService<IslandCacheSessionService>().Observe,
                MotionProfile = sp.GetRequiredService<MotionProfile>(),
                Nav = () => sp.GetService<IConfigService>()?.Config.Nav,
                Fishing = () => sp.GetService<IConfigService>()?.Config.Fishing,
                DiagnosticsRoot = Path.Combine(AppPathResolver.InstallRoot, "data", "navigation", "diagnostics")
            }, coastPlanner: sp.GetRequiredService<ICoastPatrolPlanner>(),
            lakePlanner: sp.GetRequiredService<ILakeCoveragePlanner>(),
            treeAnchors: sp.GetRequiredService<IObjectAnchorSource>(),
            treeDiscovery: sp.GetRequiredService<ITreeDiscovery>(),
            treePlanner: sp.GetRequiredService<TreeStandPlanner>()));
        services.AddSingleton<INavRunCoordinator>(sp => sp.GetRequiredService<NavRunCoordinator>());

        services.AddSingleton<NavCaseRunner>();
        services.AddSingleton<NavRunViewModel>();
        services.AddSingleton<IMinimapNavigationService, LiveMinimapNavigationService>();
        return services;
    }
}
