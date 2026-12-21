using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask;
using BetterPetitPlanet.GameCapture;
using Serilog;
using Wpf.Ui.Controls;

namespace BetterPetitPlanet.ViewModel.Pages;

public partial class HomePageViewModel : ObservableObject
{
    private readonly IConfigService _configService;
    private readonly GameProcessDetector? _processDetector;
    private readonly GameTaskManager? _taskManager;
    private readonly BetterPetitPlanet.Core.Web.OfficialCoverService? _coverService;

    [ObservableProperty]
    private string _officialBackgroundUrl = "https://planet.mihoyo.com/_nuxt/img/bg-1.6a2cfc2.jpg";

    [ObservableProperty]
    private string _officialForegroundUrl = "https://planet.mihoyo.com/_nuxt/img/character-foreground.0888a19.png";

    [ObservableProperty]
    private string _officialStarrySkyUrl = "https://planet.mihoyo.com/_nuxt/img/starry-sky@2x.c86a4f8.png";

    [ObservableProperty]
    private string? _officialVideoLocalPath;

    [ObservableProperty]
    private bool _isHoYoPlayBackground;

    [ObservableProperty]
    private bool _isDynamicBackgroundEnabled = false;

    [ObservableProperty]
    private bool _isCapturing;

    [ObservableProperty]
    private bool _isCaptureBusy;

    [ObservableProperty]
    private string _captureButtonText = "启动";

    [ObservableProperty]
    private SymbolRegular _captureButtonSymbol = SymbolRegular.Play24;

    [ObservableProperty]
    private string _captureStatusDescription = "截图器启动后才能使用各项功能，点击展开启动相关配置。";

    [ObservableProperty]
    private bool _autoStartGame;

    [ObservableProperty]
    private bool _autoStartCapture;

    [ObservableProperty]
    private bool _isGameRunning;

    [ObservableProperty]
    private string _captureMode = "WGC";

    [ObservableProperty]
    private int _triggerInterval = 50;

    [ObservableProperty]
    private string _inferenceDevice = "DirectML GPU";

    [ObservableProperty]
    private string _gameExecutablePath = string.Empty;

    [ObservableProperty]
    private string _gameStartArgs = string.Empty;

    [ObservableProperty]
    private bool _autoEnterGameEnabled;

    public List<string> AvailableCaptureModes { get; } = ["WGC", "PrintWindow"];
    public List<string> AvailableInferenceDevices { get; } = ["DirectML GPU", "CPU"];

    public HomePageViewModel(
        IConfigService configService,
        GameProcessDetector? processDetector = null,
        GameTaskManager? taskManager = null,
        BetterPetitPlanet.Core.Web.OfficialCoverService? coverService = null)
    {
        _configService = configService;
        _processDetector = processDetector;
        _taskManager = taskManager;
        _coverService = coverService;

        _autoStartGame = _configService.Config.General.AutoStartGame;
        _autoStartCapture = _configService.Config.General.AutoStartCapture;
        _gameExecutablePath = _configService.Config.General.GameExecutablePath;
        _isDynamicBackgroundEnabled = _configService.Config.General.EnableHomeDynamicBackground;

        var savedMode = _configService.Config.General.CaptureMode;
        if (savedMode.StartsWith("PrintWindow", StringComparison.OrdinalIgnoreCase) || savedMode.StartsWith("BitBlt", StringComparison.OrdinalIgnoreCase))
        {
            _captureMode = "PrintWindow";
            _configService.Config.General.CaptureMode = "PrintWindow";
        }
        else
        {
            _captureMode = "WGC";
            _configService.Config.General.CaptureMode = "WindowsGraphicsCapture";
        }

        _triggerInterval = _configService.Config.AutoPick.CooldownMs;

        if (_taskManager != null)
        {
            _taskManager.StateChanged += OnCaptureStateChanged;
            OnCaptureStateChanged(_taskManager.IsRunning);
        }
        if (_processDetector != null)
        {
            CheckGameStatus();
        }

        // 1. 同步读取程序相对目录下的本地缓存（0ms 秒开动态背景）
        if (_coverService != null)
        {
            ApplyCoverVisuals(_coverService.GetCachedVisuals());
        }

        // 2. 后台静默追随官网最新主视觉与动态背景视频，按需增量缓存到 data/cache/official-cover
        _ = LoadLiveOfficialCoverAsync();
    }

    private async Task LoadLiveOfficialCoverAsync()
    {
        if (_coverService == null) return;
        try
        {
            var visuals = await _coverService.FetchLatestCoverVisualsAsync(downloadVideo: IsDynamicBackgroundEnabled);
            ApplyCoverVisuals(visuals);
        }
        catch
        {
            // 网络异常时保持本地缓存或官方预设链接
        }
    }

    private void ApplyCoverVisuals(BetterPetitPlanet.Core.Web.OfficialCoverVisuals visuals)
    {
        void Update()
        {
            if (!string.IsNullOrEmpty(visuals.BackgroundUrl))
            {
                OfficialBackgroundUrl = visuals.BackgroundUrl;
            }
            if (!string.IsNullOrEmpty(visuals.ForegroundUrl))
            {
                OfficialForegroundUrl = visuals.ForegroundUrl;
            }
            if (!string.IsNullOrEmpty(visuals.StarrySkyUrl))
            {
                OfficialStarrySkyUrl = visuals.StarrySkyUrl;
            }
            IsHoYoPlayBackground = visuals.IsHoYoPlayBackground;
            OfficialVideoLocalPath = visuals.LocalVideoPath;
        }

        if (System.Windows.Application.Current?.Dispatcher != null && !System.Windows.Application.Current.Dispatcher.CheckAccess())
        {
            System.Windows.Application.Current.Dispatcher.Invoke(Update);
        }
        else
        {
            Update();
        }
    }

    partial void OnIsDynamicBackgroundEnabledChanged(bool value)
    {
        if (value)
        {
            _ = LoadLiveOfficialCoverAsync();
        }
    }

    private void OnCaptureStateChanged(bool running)
    {
        void Update()
        {
            IsCapturing = running;
            CaptureButtonText = running ? "停止" : "启动";
            CaptureButtonSymbol = running ? SymbolRegular.Stop24 : SymbolRegular.Play24;
            CaptureStatusDescription = running
                ? "截图器正在运行中，实时监控游戏画面..."
                : "截图器启动后才能使用各项功能，点击展开启动相关配置。";
        }

        if (System.Windows.Application.Current?.Dispatcher != null && !System.Windows.Application.Current.Dispatcher.CheckAccess())
        {
            System.Windows.Application.Current.Dispatcher.Invoke(Update);
        }
        else
        {
            Update();
        }
    }

    [RelayCommand]
    private async Task ToggleCaptureAsync()
    {
        if (_taskManager == null || IsCaptureBusy) return;

        IsCaptureBusy = true;
        try
        {
            if (_taskManager.IsRunning)
            {
                _taskManager.Stop();
                OnCaptureStateChanged(_taskManager.IsRunning);
                return;
            }

            // 仅在启动耗时超过 250ms（如自动拉起游戏或进程扫描较慢）时才显示“启动中...”，避免常规秒开时按钮文案/宽度闪动
            using var busyIndicatorCts = new System.Threading.CancellationTokenSource();
            _ = ShowStartingIndicatorAfterDelayAsync(busyIndicatorCts.Token);

            try
            {
                if (_processDetector != null)
                {
                    bool running = await Task.Run(() => _processDetector.IsGameRunning());
                    if (!running)
                    {
                        if (AutoStartGame)
                        {
                            LaunchGame();
                            await Task.Delay(1000);
                            running = await Task.Run(() => _processDetector.IsGameRunning());
                        }

                        if (!running)
                        {
                            busyIndicatorCts.Cancel();
                            Log.Warning("未检测到星布谷地游戏运行");
                            OnCaptureStateChanged(false);
                            System.Windows.MessageBox.Show(
                                "未检测到星布谷地游戏（PetitPlanet.exe）正在运行，无法启动截图器。\n\n请先启动游戏，或在下方配置游戏路径后开启“自动拉起游戏”。",
                                "星布谷地 - 截图器启动提示",
                                System.Windows.MessageBoxButton.OK,
                                System.Windows.MessageBoxImage.Warning);
                            return;
                        }
                    }
                }

                bool started = _taskManager.StartWithCachedTarget();
                if (!started)
                {
                    started = _taskManager.Start();
                }

                busyIndicatorCts.Cancel();
                OnCaptureStateChanged(_taskManager.IsRunning);

                if (!started)
                {
                    Log.Warning("截图器启动失败");
                    System.Windows.MessageBox.Show(
                        "截图器启动失败。\n\n请确认星布谷地游戏窗口处于非最小化状态，且本软件具备相应系统权限。",
                        "星布谷地 - 截图器启动提示",
                        System.Windows.MessageBoxButton.OK,
                        System.Windows.MessageBoxImage.Error);
                }
            }
            finally
            {
                busyIndicatorCts.Cancel();
            }
        }
        finally
        {
            IsCaptureBusy = false;
        }
    }

    private async Task ShowStartingIndicatorAfterDelayAsync(System.Threading.CancellationToken token)
    {
        try
        {
            await Task.Delay(250, token);
            if (!token.IsCancellationRequested && IsCaptureBusy && !IsCapturing)
            {
                CaptureButtonText = "启动中...";
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    [RelayCommand]
    private void CheckGameStatus()
    {
        IsGameRunning = _processDetector?.IsGameRunning() ?? false;
    }

    [RelayCommand]
    private void LaunchGame()
    {
        var exePath = GameExecutablePath;
        if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = GameStartArgs,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                Log.Error(ex, "拉起游戏客户端失败");
            }
        }
    }

    [RelayCommand]
    private void BrowseGamePath()
    {
        using var dialog = new System.Windows.Forms.OpenFileDialog
        {
            Title = "选择星布谷地游戏主程序",
            Filter = "可执行文件 (*.exe)|*.exe|所有文件 (*.*)|*.*",
            FileName = "PetitPlanet.exe"
        };

        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            GameExecutablePath = dialog.FileName;
            _configService.Config.General.GameExecutablePath = dialog.FileName;
            _configService.Save();
        }
    }

    [RelayCommand]
    private void StartCaptureTest()
    {
        Log.Information("准备执行图像捕获测试");
        var hwnd = _processDetector?.FindMainWindowHandle() ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero)
        {
            Log.Warning("执行图像捕获测试失败：未检测到游戏窗口");
            System.Windows.MessageBox.Show(
                "未检测到星布谷地游戏窗口（PetitPlanet.exe）。\n\n请先启动游戏并确保游戏窗口可见，然后再执行图像捕获测试。",
                "星布谷地 - 图像捕获测试",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Warning);
            return;
        }

        var resolvedMode = CaptureMode == "WGC" ? "WindowsGraphicsCapture" : CaptureMode;
        var captureMode = resolvedMode.ToCaptureMode();

        var testWin = new BetterPetitPlanet.View.CaptureTestWindow();
        testWin.Owner = System.Windows.Application.Current?.MainWindow;
        testWin.StartCapture(hwnd, captureMode);
        testWin.Show();
        Log.Information("图像捕获测试窗口已成功启动");
    }

    [RelayCommand]
    private void OpenChildSessionWindow()
    {
        Log.Information("打开桌面分身 / 后台独立会话窗口");
    }

    [RelayCommand]
    private void GoToOfficialWebsite()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "https://bpp.hodaru.com",
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignored
        }
    }

    [RelayCommand]
    private void GoToWikiUrl()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "https://github.com/" + UpdateCore.ManifestClient.DefaultRepository,
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignored
        }
    }

    partial void OnAutoStartGameChanged(bool value)
    {
        _configService.Config.General.AutoStartGame = value;
        _configService.Save();
    }

    partial void OnAutoStartCaptureChanged(bool value)
    {
        _configService.Config.General.AutoStartCapture = value;
        _configService.Save();
    }

    partial void OnCaptureModeChanged(string value)
    {
        var resolved = value == "WGC" ? "WindowsGraphicsCapture" : value;
        _configService.Config.General.CaptureMode = resolved;
        _configService.Save();
        try
        {
            BetterPetitPlanet.GameTask.Common.SharedGameCaptureService.Default.ReplaceCapture(resolved.ToCaptureMode());
            Log.Information("全局共享捕获模式已热切换为: {CaptureMode}", resolved);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "热切换全局共享捕获模式失败: {CaptureMode}", resolved);
        }
    }

    partial void OnTriggerIntervalChanged(int value)
    {
        _configService.Config.AutoPick.CooldownMs = value;
        _configService.Save();
    }
}
