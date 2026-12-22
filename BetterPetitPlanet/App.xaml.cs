using System;
using System.IO;
using System.Linq;
using System.ComponentModel;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.DailyTodo;
using BetterPetitPlanet.Core.DataSources;
using BetterPetitPlanet.Core.DataSources.Contracts;
using BetterPetitPlanet.Core.DataSources.Mihoyo;
using BetterPetitPlanet.Core.Market;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.Core.Services;
using BetterPetitPlanet.GameTask;
using BetterPetitPlanet.GameTask.AutoDialogue;
using BetterPetitPlanet.GameTask.AutoFishing;
using BetterPetitPlanet.GameTask.AutoPick;
using BetterPetitPlanet.GameTask.AutoPick.Ocr;
using BetterPetitPlanet.GameTask.Common;
using BetterPetitPlanet.GameTask.Common.Yolo;
using BetterPetitPlanet.GameTask.Music.Instrument;
using BetterPetitPlanet.GameTask.Music.Overlay;
using BetterPetitPlanet.GameTask.Music.Rendering;
using BetterPetitPlanet.GameTask.Music.Service;
using BetterPetitPlanet.GameTask.Music.Skins;
using BetterPetitPlanet.GameTask.BlueprintGuide;
using BetterPetitPlanet.GameTask.MapScanner;
using BetterPetitPlanet.GameTask.Navigation.V2;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.RhythmGame;
using BetterPetitPlanet.View;
using BetterPetitPlanet.View.Pages;
using BetterPetitPlanet.View.Pages.Beta;
using BetterPetitPlanet.ViewModel;
using BetterPetitPlanet.ViewModel.Pages;
using BetterPetitPlanet.ViewModel.Pages.Beta;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Events;
using Wpf.Ui;
using Wpf.Ui.Abstractions;
using Wpf.Ui.DependencyInjection;

namespace BetterPetitPlanet;

public partial class App : Application
{
    private GameProcessDetector? _process;
    private TaskTriggerDispatcher? _triggers;
    private GameTaskManager? _capture;
    private AutoPickTrigger? _pickup;
    private AutoDialogueTrigger? _autoDialogue;
    private MusicPlaybackService? _playback;
    private MusicSessionCoordinator? _musicSession;
    private HotkeyService? _hotkeys;
    private EmergencyStop? _emergencyStop;
    private MusicOverlayPresenter? _overlay;
    private MinimapOverlayCoordinator? _minimapOverlay;
    private IRhythmGameService? _rhythmGame;
    private IMapScannerService? _mapScanner;
    private IBlueprintGuideService? _blueprintGuide;
    private IAutoFishingService? _autoFishing;
    private IBeachcombingService? _beachcombing;
    private IBugCatchingService? _bugCatching;
    private IAutoTreeService? _autoTree;
    private IAutoFlowerService? _autoFlower;
    private ITreeFlowerFarmService? _treeFlowerFarm;
    private IVisionLabService? _visionLab;
    private IConfigService? _configuration;
    private int _shutdownBudgetMs = 2000;
    private int _closing;
    private bool _closePermitted;
    private bool _isHeadlessNavCase;
    private readonly InputShutdownCoordinator _shutdown;
    private readonly TaskCompletionSource _finishHostCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _finishingHost;
    public ShutdownReport? ShutdownEvidence => _shutdown.PublishedReport;

    public App()
    {
        _shutdown = new InputShutdownCoordinator(
        [
            new("Input admission", HardwareInputSimulator.FreezeAdmission, () => Task.CompletedTask),
            new("Activation", deadline => _process?.RequestStop(deadline), () => Task.CompletedTask),
            new("Dispatch", _ => _triggers?.RequestStop(), () => Task.CompletedTask),
            new("Overlay dispatcher admission", deadline => _overlay?.RequestStop(deadline), () => _overlay?.Completion ?? Task.CompletedTask),
            new("Minimap overlay", _ => _minimapOverlay?.Dispose(), () => Task.CompletedTask),
            new("Hotkeys", deadline => _hotkeys?.RequestStop(deadline), () => _hotkeys?.Completion ?? Task.CompletedTask),
            new("Navigation V2", deadline => _emergencyStop?.Shutdown(deadline), () => _emergencyStop?.Completion ?? Task.CompletedTask),
            new("Music session", deadline => _musicSession?.RequestStop(deadline), () => _musicSession?.Completion ?? Task.CompletedTask),
            new("Rhythm game", deadline => _rhythmGame?.RequestStop(deadline), () => _rhythmGame?.Completion ?? Task.CompletedTask),
            new("Map scanner", deadline => _mapScanner?.RequestStop(deadline), () => _mapScanner?.Completion ?? Task.CompletedTask),
            new("Blueprint guide", deadline => _blueprintGuide?.RequestStop(deadline), () => Task.CompletedTask),
            new("Auto fishing", deadline => _autoFishing?.RequestStop(deadline), () => _autoFishing?.Completion ?? Task.CompletedTask),
            new("Beachcombing", deadline => _beachcombing?.RequestStop(deadline), () => _beachcombing?.Completion ?? Task.CompletedTask),
            new("Bug catching", deadline => _bugCatching?.RequestStop(deadline), () => _bugCatching?.Completion ?? Task.CompletedTask),
            new("Auto tree", deadline => _autoTree?.RequestStop(deadline), () => _autoTree?.Completion ?? Task.CompletedTask),
            new("Auto flower", deadline => _autoFlower?.RequestStop(deadline), () => _autoFlower?.Completion ?? Task.CompletedTask),
            new("Tree flower farm", deadline => _treeFlowerFarm?.RequestStop(deadline), () => _treeFlowerFarm?.Completion ?? Task.CompletedTask),
            new("Vision lab", deadline => _visionLab?.RequestStop(deadline), () => _visionLab?.Completion ?? Task.CompletedTask),
            new("Pickup", deadline => _pickup?.RequestStop(deadline), () => _pickup?.Completion ?? Task.CompletedTask),
            new("Auto dialogue", deadline => _autoDialogue?.RequestStop(deadline), () => _autoDialogue?.Completion ?? Task.CompletedTask),
            new("Capture", deadline => _capture?.RequestStop(deadline), () => _capture?.Completion ?? Task.CompletedTask),
            new("Shared capture", _ => SharedGameCaptureService.Default.Stop(), () => Task.CompletedTask),
            new("Playback", deadline => _playback?.RequestShutdown(deadline), () => _playback?.Completion ?? Task.CompletedTask)
        ],
            () => new
            {
                Registry = HardwareInputSimulator.CapturePublishedSnapshot(),
                ActivationInFlight = _process?.ActivationInFlight ?? false,
                HotkeyActionsInFlight = _hotkeys?.ActiveActions ?? 0,
                CaptureCompletion = _capture?.Completion.IsCompleted ?? true,
                PickupCompletion = _pickup?.Completion.IsCompleted ?? true
            },
            () => (object?)_playback?.CapturePublishedSnapshot() ?? new { Unavailable = "Playback not constructed" },
            () => (object?)_musicSession?.InputObserver.HealthSnapshot ?? new { Unavailable = "Observer not constructed" },
            HardwareInputSimulator.RequestReleaseAll,
            deadline => _musicSession?.CompleteObservationShutdownAsync(deadline) ?? Task.CompletedTask,
            new ShutdownReportWriter(Path.Combine(AppPathResolver.InstallRoot, "data", "diagnostics"), writeOnlyOnIssueOrDiagnostics: true));
    }

    private static readonly IHost _host = Host.CreateDefaultBuilder()
        .ConfigureLogging(logging =>
        {
            var logFolder = Path.Combine(AppPathResolver.InstallRoot, "data", "logs");
            Directory.CreateDirectory(logFolder);
            var logFile = Path.Combine(logFolder, "better_petit_planet.log");

            var loggerConfiguration = new LoggerConfiguration()
                .WriteTo.File(
                    logFile,
                    outputTemplate: "[{Timestamp:HH:mm:ss.fff}] [{Level:u3}] {SourceContext}{NewLine}{Message}{NewLine}{Exception}",
                    rollingInterval: RollingInterval.Day,
                    fileSizeLimitBytes: 10 * 1024 * 1024,
                    rollOnFileSizeLimit: true,
                    retainedFileCountLimit: 7)
                .WriteTo.Console()
                .MinimumLevel.ControlledBy(BetterPetitPlanet.Core.Services.DiagnosticPolicy.LogLevelSwitch)
                .MinimumLevel.Override("Microsoft", LogEventLevel.Warning);

            Log.Logger = loggerConfiguration.CreateLogger();

            logging.ClearProviders();
            logging.AddSerilog(Log.Logger);
        })
        .ConfigureServices((context, services) =>
        {
            // Core & Process
            services.AddSingleton<IConfigService, ConfigService>();
            services.AddSingleton(_ => new DailyTodoStore());
            services.AddSingleton<BetterPetitPlanet.Core.Services.IThemeService, BetterPetitPlanet.Core.Services.ThemeService>();
            services.AddSingleton<BetterPetitPlanet.Core.Services.UpdateService>();
            services.AddSingleton<GameProcessDetector>();
            services.AddSingleton<BetterPetitPlanet.Core.Web.OfficialCoverService>();
            // Shared DataSource Contracts (live MihoyoMarketDataService + GametaWikiDataService adapters, wired to AppConfig.Market)
            services.AddSingleton<ConfigAwareMihoyoCookieProvider>();
            services.AddSingleton<IMihoyoCookieProvider>(sp => sp.GetRequiredService<ConfigAwareMihoyoCookieProvider>());
            services.AddSingleton<IMihoyoCookieStore>(sp => sp.GetRequiredService<ConfigAwareMihoyoCookieProvider>());
            services.AddBppDataSources();
            services.AddSingleton<IMihoyoQrLoginService, MihoyoQrLoginService>();
            services.AddSingleton<IMihoyoQrLoginLauncher, BetterPetitPlanet.View.Windows.WpfMihoyoQrLoginLauncher>();
            services.AddSingleton<MarketBestPriceCacheStore>();
            services.AddSingleton<MarketImageCacheService>();
            services.AddSingleton<TaskTriggerDispatcher>();
            services.AddSingleton<GameTaskManager>();
            services.AddSingleton<AutomationSceneCoordinator>();
            services.AddSingleton(sp => StaminaGuardController.Shared(
                sp.GetRequiredService<GameProcessDetector>(), sp.GetRequiredService<IConfigService>(),
                sp.GetRequiredService<ILogger<StaminaGuardController>>(), sp.GetRequiredService<AutomationSceneCoordinator>()));

            // AutoPick services
            services.AddSingleton<IOcrEngine>(sp =>
            {
                var configService = sp.GetRequiredService<IConfigService>();
                return new DirectMlOcrEngine(
                    sp.GetService<ILogger<DirectMlOcrEngine>>(),
                    configService.Config.General.DirectMlDeviceId);
            });
            services.AddSingleton(sp =>
            {
                var configService = sp.GetRequiredService<IConfigService>();
                return new ItemNameRecognitionService(configService, () =>
                {
                    // Lazy background initialization; never share the pickup OCR session lock.
                    var detConfig = configService.Config.AutoPick.ItemNameRecognition.Detection;
                    var detector = new DirectMlDetEngine(detConfig);
                    int ocrDeviceId = detConfig.DeviceId != 0
                        ? detConfig.DeviceId
                        : configService.Config.General.DirectMlDeviceId;
                    try { return new ItemNameRecognizer(detector, new DirectMlOcrEngine(deviceId: ocrDeviceId),
                        Math.Clamp(configService.Config.AutoPick.ItemNameRecognition.MinimumTextLength, 1, 64)); }
                    catch { detector.Dispose(); throw; }
                }, sp.GetRequiredService<ILogger<AutoPickTrigger>>());
            });
            services.AddSingleton<AutoPickTrigger>();
            services.AddSingleton<AutoDialogueTrigger>();

            // Music services
            services.AddSingleton<IInstrumentRegistry, InstrumentRegistry>();
            services.AddSingleton<InstrumentCoordinateService>();
            services.AddSingleton<InstrumentDetector>();
            services.AddSingleton<InstrumentStateMachine>();
            services.AddSingleton<InstrumentDetectorTrigger>();
            services.AddSingleton<KeyInputTransports>();
            services.AddSingleton<PetitScoreParser>();
            services.AddSingleton<MidiScoreParser>();
            services.AddSingleton(sp =>
            {
                var timing = sp.GetRequiredService<IConfigService>().Config.Music.PlaybackTiming;
                return new MusicPlaybackOptions
                {
                    SchedulerIntervalMs = timing.SchedulerIntervalMs,
                    SnapshotIntervalMs = timing.SnapshotIntervalMs,
                    ReleaseRetryIntervalMs = timing.ReleaseRetryIntervalMs,
                    ReleaseRetryAttempts = timing.ReleaseRetryAttempts,
                    NotificationCapacity = timing.NotificationCapacity
                };
            });
            services.AddSingleton(sp =>
            {
                var overlay = sp.GetRequiredService<IConfigService>().Config.MusicOverlay;
                return MusicOverlayConfigMigration.ToReadinessOptions(overlay);
            });
            services.AddSingleton<MusicPlaybackService>();
            services.AddSingleton<MusicLibraryService>();
            services.AddSingleton<MusicCaptureObserver>();
            services.AddSingleton<MusicSessionCoordinator>();
            services.AddSingleton<MusicSkinRepository>();
            services.AddSingleton<MusicOverlayPresenter>();

            // Hotkey & Navigation V2 emergency stop
            services.AddSingleton<EmergencyStop>();
            services.AddSingleton<HotkeyService>();

            // Navigation
            services.AddNavigationViewPageProvider();
            services.AddSingleton<INavigationService, NavigationService>();

            // Views & ViewModels
            services.AddSingleton<MainWindow>();
            services.AddSingleton<MainWindowViewModel>();

            services.AddSingleton<HomePage>();
            services.AddSingleton<HomePageViewModel>();

            services.AddSingleton<TriggerSettingsPage>();
            services.AddSingleton<TriggerSettingsPageViewModel>();

            services.AddSingleton<MusicPage>();
            services.AddSingleton<MusicPageViewModel>();

            services.AddSingleton<InstrumentSkinPage>();
            services.AddSingleton<InstrumentSkinPageViewModel>();

            services.AddSingleton<StarfriendMarketPage>();
            services.AddSingleton<StarfriendMarketPageViewModel>();

            services.AddSingleton<HotkeyPage>();
            services.AddSingleton<HotkeyPageViewModel>();

            services.AddSingleton<SettingsPage>();
            services.AddSingleton<SettingsPageViewModel>();

            // Beta Services (RhythmGame & MapScanner integrated; remaining modules reserved as stubs)
            services.AddSingleton<YoloModelManager>();
            services.AddSingleton<IRhythmGameService, RhythmGameService>();
            services.AddSingleton<IMapScannerService, MapScannerService>();
            services.AddSingleton<IBlueprintGuideService, BlueprintGuideService>();
            services.AddSingleton<IModelingPreviewService, StubModelingPreviewService>();
            services.AddNavigationV2();
            services.AddSingleton<IAutoFishingService, AutoFishingService>();
            services.AddSingleton<IBeachcombingService, BeachcombingService>();
            services.AddSingleton<IBugCatchingService, BugCatchingService>();
            services.AddSingleton<IAutoTreeService, LiveAutoTreeService>();
            services.AddSingleton<IAutoFlowerService, LiveAutoFlowerService>();
            services.AddSingleton<ITreeFlowerFarmService, StubTreeFlowerFarmService>();
            services.AddSingleton<IDailyRoutineService, StubDailyRoutineService>();
            services.AddSingleton<IRecipeCatalogService, StubRecipeCatalogService>();
            services.AddSingleton<IVisionLabService, LiveVisionLabService>();
            services.AddSingleton<VisionOverlayCoordinator>();
            services.AddSingleton<MinimapOverlayCoordinator>();

            // Beta Pages & ViewModels
            services.AddSingleton<RhythmGamePage>();
            services.AddSingleton<RhythmGamePageViewModel>();
            services.AddSingleton<MapScannerPage>();
            services.AddSingleton<MapScannerPageViewModel>();
            services.AddSingleton<BlueprintGuidePage>();
            services.AddSingleton<BlueprintGuidePageViewModel>();
            services.AddSingleton<ModelingPreviewPage>();
            services.AddSingleton<ModelingPreviewPageViewModel>();
            services.AddSingleton<MinimapNavigationPage>();
            services.AddSingleton<MinimapNavigationPageViewModel>();
            services.AddSingleton<AutoFishingPage>();
            services.AddSingleton<AutoFishingPageViewModel>();
            services.AddSingleton<BeachcombingPage>();
            services.AddSingleton<BeachcombingPageViewModel>();
            services.AddSingleton<BugCatchingPage>();
            services.AddSingleton<BugCatchingPageViewModel>();
            services.AddSingleton<AutoTreePage>();
            services.AddSingleton<AutoTreePageViewModel>();
            services.AddSingleton<AutoFlowerPage>();
            services.AddSingleton<AutoFlowerPageViewModel>();
            services.AddSingleton<TreeFlowerFarmPage>();
            services.AddSingleton<TreeFlowerFarmPageViewModel>();
            services.AddSingleton<DailyRoutinePage>();
            services.AddSingleton<DailyRoutinePageViewModel>();
            services.AddSingleton<RecipesPage>();
            services.AddSingleton<RecipesPageViewModel>();
            services.AddSingleton<NeighborsPage>();
            services.AddSingleton<NeighborsPageViewModel>();
            services.AddSingleton<StarseaMapPage>();
            services.AddSingleton<StarseaMapPageViewModel>();
            services.AddSingleton<CompendiumPage>();
            services.AddSingleton<CompendiumPageViewModel>();
            services.AddSingleton<FlowerBreedingPage>();
            services.AddSingleton<FlowerBreedingPageViewModel>();
            services.AddSingleton<VisionLabPage>();
            services.AddSingleton<VisionLabPageViewModel>();
            services.AddSingleton<BackpackScannerPage>();
            services.AddSingleton<BackpackScannerPageViewModel>();

            services.AddTransient<BetterPetitPlanet.ViewModel.Windows.MusicOverlaySettingsViewModel>();
        })
        .Build();

    public static T GetService<T>() where T : class
    {
        return _host.Services.GetRequiredService<T>();
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        MusicOverlayDiagnostics.Start(System.Windows.Media.RenderCapability.Tier >> 16);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => BeginShutdown("ProcessExit best effort");

        try
        {
            Log.Information("应用程序正在启动...");

            await _host.StartAsync();
            await _host.Services.GetRequiredService<IConfigService>().InitializeAsync();
            _configuration = _host.Services.GetRequiredService<IConfigService>();
            SharedGameCaptureService.Default.ConfigureFromAppConfig(_configuration);
            _host.Services.GetRequiredService<BetterPetitPlanet.Core.Services.IThemeService>().Initialize();
            _shutdownBudgetMs = Math.Clamp(_host.Services.GetRequiredService<IConfigService>().Config.General.ShutdownBudgetMs, 100, 30000);

            if (NavCaseRunner.TryParseArgs(e.Args, out var navCaseCli) && navCaseCli is not null)
            {
                int navExitCode = await RunHeadlessNavCaseAsync(navCaseCli);
                Environment.Exit(navExitCode);
                return;
            }

            bool isAdmin = IsAdministrator();
            if (isAdmin)
            {
                Log.Information("程序已以管理员权限运行 (UIPI 保护已正常绕过)");
            }
            else
            {
                Log.Warning("程序当前未以管理员权限运行。如果游戏星布谷地以管理员权限启动，Windows UIPI 将拦截所有的键鼠模拟输入！");
            }

            var detector = _host.Services.GetRequiredService<GameProcessDetector>();
            _process = detector;
            HardwareInputSimulator.ForegroundGuard = detector.IsGameForegroundCached;

            // Register Triggers into dispatcher
            var dispatcher = _host.Services.GetRequiredService<TaskTriggerDispatcher>();
            _triggers = dispatcher;
            var autoPickTrigger = _host.Services.GetRequiredService<AutoPickTrigger>();
            _pickup = autoPickTrigger;
            var autoDialogueTrigger = _host.Services.GetRequiredService<AutoDialogueTrigger>();
            _autoDialogue = autoDialogueTrigger;
            _capture = _host.Services.GetRequiredService<GameTaskManager>();
            _playback = _host.Services.GetRequiredService<MusicPlaybackService>();
            dispatcher.RegisterTrigger(autoPickTrigger);
            dispatcher.RegisterTrigger(autoDialogueTrigger);

            var instrumentTrigger = _host.Services.GetRequiredService<InstrumentDetectorTrigger>();
            dispatcher.RegisterTrigger(instrumentTrigger);

            var captureObserver = _host.Services.GetRequiredService<MusicCaptureObserver>();
            dispatcher.RegisterTrigger(captureObserver);

            var coordinator = _host.Services.GetRequiredService<MusicSessionCoordinator>();
            _musicSession = coordinator;
            coordinator.Start();

            _host.Services.GetRequiredService<VisionOverlayCoordinator>().Initialize();
            _minimapOverlay = _host.Services.GetRequiredService<MinimapOverlayCoordinator>();
            _minimapOverlay.Initialize();

            var overlayPresenter = _host.Services.GetRequiredService<MusicOverlayPresenter>();
            _overlay = overlayPresenter;
            overlayPresenter.Start();

            _rhythmGame = _host.Services.GetRequiredService<IRhythmGameService>();
            _mapScanner = _host.Services.GetRequiredService<IMapScannerService>();
            _blueprintGuide = _host.Services.GetRequiredService<IBlueprintGuideService>();
            _autoFishing = _host.Services.GetRequiredService<IAutoFishingService>();
            _beachcombing = _host.Services.GetRequiredService<IBeachcombingService>();
            _bugCatching = _host.Services.GetRequiredService<IBugCatchingService>();
            _autoTree = _host.Services.GetRequiredService<IAutoTreeService>();
            _autoFlower = _host.Services.GetRequiredService<IAutoFlowerService>();
            _treeFlowerFarm = _host.Services.GetRequiredService<ITreeFlowerFarmService>();
            _visionLab = _host.Services.GetRequiredService<IVisionLabService>();

            // Pre-resolve ViewModels that listen to background trigger/hotkey events
            _host.Services.GetRequiredService<TriggerSettingsPageViewModel>();

            // Keep desktop hotkeys active alongside the independent F12 stop hook.
            _emergencyStop = _host.Services.GetRequiredService<EmergencyStop>();
            var hotkeyService = _host.Services.GetRequiredService<HotkeyService>();
            _hotkeys = hotkeyService;
            hotkeyService.Initialize(includeConfiguredHotkeys: true);

            // 仅在用户显式开启「打开程序自动开启」时，启动软件时尝试开启一次截图器（手动停止后不再自动重启）
            if (_configuration?.Config.General.AutoStartCapture == true)
            {
                var taskManager = _host.Services.GetRequiredService<GameTaskManager>();
                taskManager.Start();
            }

            // 确保 Gameta 远端图片缓存服务已就绪
            _host.Services.GetRequiredService<BetterPetitPlanet.Core.DataSources.Gameta.GametaImageCacheService>();

            var mainWindow = _host.Services.GetRequiredService<MainWindow>();
            string? reviewPagesArg = e.Args.FirstOrDefault(a => a.StartsWith("--review-pages=", StringComparison.OrdinalIgnoreCase));
            if (reviewPagesArg is not null)
            {
                string reviewOut = e.Args.FirstOrDefault(a => a.StartsWith("--review-out=", StringComparison.OrdinalIgnoreCase))?
                    .Substring("--review-out=".Length).Trim('"')
                    ?? Path.Combine(AppPathResolver.InstallRoot, "review_shots");
                string pagesCsv = reviewPagesArg.Substring("--review-pages=".Length).Trim('"');
                await RunSilentReviewCaptureAsync(mainWindow, pagesCsv, reviewOut);
                Environment.Exit(0);
                return;
            }

            mainWindow.Closing += OnMainWindowClosing;
            mainWindow.Show();
            mainWindow.Navigate(typeof(HomePage));
            Log.Information("主窗口已呈现，应用程序就绪");
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "应用程序在启动阶段遇到致命异常并中止");
            try
            {
                MessageBox.Show(
                    $"应用程序启动失败: {ex.Message}\n\n详细日志请查看: data/logs/better_petit_planet.log",
                    "BetterPetitPlanet 启动错误",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            catch
            {
                // UI failed to show message box
            }
            Shutdown(-1);
        }
    }

    private async Task<int> RunHeadlessNavCaseAsync(NavCaseCliOptions cli)
    {
        _isHeadlessNavCase = true;
        // Headless CLI mode never creates or activates MainWindow so game foreground focus is never stolen.
        if (cli.AllowLive)
        {
            var detector = _host.Services.GetRequiredService<GameProcessDetector>();
            _process = detector;
            HardwareInputSimulator.ForegroundGuard = detector.IsGameForegroundCached;
            _emergencyStop = _host.Services.GetRequiredService<EmergencyStop>();
            var hotkeyService = _host.Services.GetRequiredService<HotkeyService>();
            _hotkeys = hotkeyService;
            hotkeyService.Initialize();

            if (_host.Services.GetService<BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island.IIslandCacheSessionService>() is { } islandCache)
            {
                try { await islandCache.ReadAsync(confirm: true); }
                catch (Exception ex) { Log.Warning(ex, "NavCase CLI 预加载岛屿缓存失败（将回退静态地图源）"); }
            }
        }

        var runner = _host.Services.GetRequiredService<NavCaseRunner>();
        var report = await runner.RunAsync(cli, CancellationToken.None);

        Log.Information("NavCase CLI 退出: ExitCode={ExitCode}, Outcome={Outcome}, Failure={Failure}, Summary={Summary}",
            report.ExitCode, report.Result?.Outcome, report.ErrorMessage, report.SummaryPath);

        if (cli.AllowLive)
        {
            var shutdownReport = await BeginShutdown("NavCase CLI exit");
            await FinishHostAsync(shutdownReport.DeadlineMs);
        }
        else
        {
            await _host.StopAsync(TimeSpan.FromSeconds(2));
            Log.CloseAndFlush();
        }

        return report.ExitCode;
    }

    private async Task RunSilentReviewCaptureAsync(MainWindow mainWindow, string pagesCsv, string outputDir)
    {
        Directory.CreateDirectory(outputDir);
        mainWindow.SuppressActivation = true;
        mainWindow.ShowActivated = false;
        mainWindow.ShowInTaskbar = false;
        mainWindow.WindowStartupLocation = WindowStartupLocation.Manual;
        mainWindow.Left = -3200;
        mainWindow.Top = -3200;
        mainWindow.Width = 1280;
        mainWindow.Height = 820;
        mainWindow.Show();

        var targets = pagesCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string rawTarget in targets)
        {
            string key = rawTarget;
            bool openDetail = false;
            bool openSettings = false;
            if (rawTarget.EndsWith(":detail", StringComparison.OrdinalIgnoreCase))
            {
                key = rawTarget[..^":detail".Length];
                openDetail = true;
            }
            else if (rawTarget.EndsWith(":settings", StringComparison.OrdinalIgnoreCase))
            {
                key = rawTarget[..^":settings".Length];
                openSettings = true;
            }

            if (!mainWindow.NavigateByKey(key))
            {
                continue;
            }

            // 等待页面数据与远端 WebP 图片加载完成
            await Task.Delay(3200);

            if (openSettings)
            {
                if (key.Equals("Wiki", StringComparison.OrdinalIgnoreCase))
                {
                    await _host.Services.GetRequiredService<RecipesPageViewModel>().OpenDisplaySettingsCommand.ExecuteAsync(null);
                    await Task.Delay(2600);
                }
                else if (key.Equals("Neighbors", StringComparison.OrdinalIgnoreCase))
                {
                    await _host.Services.GetRequiredService<NeighborsPageViewModel>().OpenDisplaySettingsCommand.ExecuteAsync(null);
                    await Task.Delay(2600);
                }
                else if (key.Equals("StarseaMap", StringComparison.OrdinalIgnoreCase))
                {
                    _host.Services.GetRequiredService<StarseaMapPageViewModel>().OpenDisplaySettingsCommand.Execute(null);
                    await Task.Delay(2000);
                }
            }
            else if (openDetail)
            {
                if (key.Equals("Wiki", StringComparison.OrdinalIgnoreCase))
                {
                    var vm = _host.Services.GetRequiredService<RecipesPageViewModel>();
                    var first = vm.FilteredRecipes.FirstOrDefault(r => !r.IsSettingsCard);
                    if (first is not null)
                    {
                        await vm.OpenDetailCommand.ExecuteAsync(first);
                        await Task.Delay(2600);
                    }
                }
                else if (key.Equals("Neighbors", StringComparison.OrdinalIgnoreCase))
                {
                    var vm = _host.Services.GetRequiredService<NeighborsPageViewModel>();
                    var first = vm.FilteredNeighbors.FirstOrDefault(n => !n.IsSettingsCard);
                    if (first is not null)
                    {
                        await vm.OpenDetailCommand.ExecuteAsync(first);
                        await Task.Delay(2600);
                    }
                }
                else if (key.Equals("StarseaMap", StringComparison.OrdinalIgnoreCase))
                {
                    var vm = _host.Services.GetRequiredService<StarseaMapPageViewModel>();
                    var firstIslet = vm.CurrentIslets.FirstOrDefault();
                    if (firstIslet is not null)
                    {
                        vm.SelectIsletItemCommand.Execute(firstIslet);
                        await Task.Delay(2600);
                    }
                }
            }
            else
            {
                if (key.Equals("Wiki", StringComparison.OrdinalIgnoreCase))
                {
                    _host.Services.GetRequiredService<RecipesPageViewModel>().CloseDetailCommand.Execute(null);
                }
                else if (key.Equals("Neighbors", StringComparison.OrdinalIgnoreCase))
                {
                    _host.Services.GetRequiredService<NeighborsPageViewModel>().CloseDetailCommand.Execute(null);
                }
                else if (key.Equals("StarseaMap", StringComparison.OrdinalIgnoreCase))
                {
                    _host.Services.GetRequiredService<StarseaMapPageViewModel>().CloseDetailCommand.Execute(null);
                }
            }

            mainWindow.UpdateLayout();
            await Task.Delay(400);

            int width = Math.Max(1, (int)Math.Round(mainWindow.ActualWidth));
            int height = Math.Max(1, (int)Math.Round(mainWindow.ActualHeight));
            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
                width, height, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            rtb.Render(mainWindow);

            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
            string safeName = rawTarget.Replace(':', '_');
            string outPath = Path.Combine(outputDir, $"review_{safeName}.png");
            await using var fs = File.Create(outPath);
            encoder.Save(fs);
            Log.Information("静默 Review 截图已保存: {Path}", outPath);
        }
    }

    private Task<ShutdownReport> BeginShutdown(string reason)
    {
        long deadlineMs = Environment.TickCount64 + Volatile.Read(ref _shutdownBudgetMs);
        // This does not wait for any business/native lock. The common coordinator
        // immediately tightens native admission to its work deadline.
        HardwareInputSimulator.FreezeAdmission(deadlineMs);
        Interlocked.Exchange(ref _closing, 1);
        return _shutdown.Begin(deadlineMs, reason);
    }

    private async void OnMainWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_closePermitted) return;
        e.Cancel = true;
        if (Volatile.Read(ref _closing) != 0) return;
        var report = await BeginShutdown("Main window closing");
        // We are still on the live dispatcher here; Hook stop was requested only after
        // the original-route cleanup report had been attempted.
        await FinishHostAsync(report.DeadlineMs);
        _closePermitted = true;
        if (sender is Window window) window.Close();
        else Shutdown();
    }

    private Task FinishHostAsync(long deadlineMs)
    {
        if (Interlocked.Exchange(ref _finishingHost, 1) == 0) _ = FinishHostCoreAsync(deadlineMs);
        return _finishHostCompletion.Task;
    }

    private async Task FinishHostCoreAsync(long deadlineMs)
    {
        async Task Step(string name, Func<Task> action)
        {
            if (Environment.TickCount64 >= deadlineMs) return;
            try { await InputShutdownCoordinator.WaitUntilAsync(Task.Run(action), deadlineMs); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(name + ": " + ex.Message); }
        }
        // Provider Dispose is deliberately omitted: a capture/OCR/native operation may
        // still be in flight, and disposing the service graph could free its resources.
        if (_shutdown.PublishedReport is { } evidence && evidence.PersistenceStatus.Contains("PersistenceFailed", StringComparison.Ordinal))
            await Step("Report persistence fallback", () =>
            {
                Log.Warning("Input shutdown report PersistenceFailed: {Errors}", string.Join("; ", evidence.Errors));
                return Task.CompletedTask;
            });
        if (!_isHeadlessNavCase)
            await Step("Configuration save", () => _configuration?.SaveAsync() ?? Task.CompletedTask);
        await Step("Host stop", async () =>
        {
            long remaining = deadlineMs - Environment.TickCount64;
            if (remaining <= 0) return;
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(remaining));
            await _host.StopAsync(cancellation.Token).ConfigureAwait(false);
        });
        await Step("Diagnostics", () => { MusicOverlayDiagnostics.Shutdown(); return Task.CompletedTask; });
        await Step("Log flush", () => { Log.CloseAndFlush(); return Task.CompletedTask; });
        _finishHostCompletion.TrySetResult();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // WPF may already be shutting its dispatcher down. Never block it waiting for
        // hooks, native input, OCR, persistence, or the dependency provider here.
        _ = BeginShutdown("OnExit best effort");
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _ = BeginShutdown("Unhandled UI exception: " + e.Exception);
        e.Handled = true;
        // Keep pumping while the same bounded shutdown runs, then request WPF exit.
        _ = FinishFatalUiAsync();
    }

    private async Task FinishFatalUiAsync()
    {
        var report = await BeginShutdown("Unhandled UI exception");
        await FinishHostAsync(report.DeadlineMs);
        _closePermitted = true;
        Shutdown(-1);
    }

    private void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        // The runtime can terminate without scheduling this task. Only the synchronous
        // admission freeze and published no-lock snapshot are guaranteed to be attempted.
        _ = BeginShutdown("Fatal domain exception best effort: " + e.ExceptionObject);
    }
    private void OnUnobservedTaskException(object? sender, System.Threading.Tasks.UnobservedTaskExceptionEventArgs e)
    {
        Log.Error(e.Exception, "Unobserved task exception occurred");
        e.SetObserved();
    }

    public static bool IsAdministrator()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
}
