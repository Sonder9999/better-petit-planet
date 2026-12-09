using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.AutoCooking;
using BetterPetitPlanet.GameTask.AutoPick.Ocr;
using BetterPetitPlanet.GameTask.Common;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.ViewModel.Pages.Beta;

public sealed record QualityLimitOption(MaxAllowedQuality Value, string Label);

public partial class DailyRoutineTaskRowViewModel : ObservableObject
{
    private readonly IDailyRoutineService _service;
    private readonly Action _onChanged;

    public string Id { get; }
    public string Title { get; }
    public string Description { get; }
    public string StaminaTag { get; }
    public bool IsZeroStamina { get; }

    [ObservableProperty] private bool _isEnabled;

    public DailyRoutineTaskRowViewModel(DailyRoutineTaskItem item, IDailyRoutineService service, Action onChanged)
    {
        _service = service;
        _onChanged = onChanged;
        Id = item.Id;
        Title = item.Title;
        Description = item.Description;
        StaminaTag = item.StaminaTag;
        IsZeroStamina = item.IsZeroStamina;
        _isEnabled = item.IsEnabled;
    }

    partial void OnIsEnabledChanged(bool value)
    {
        _service.SetTaskEnabled(Id, value);
        _onChanged();
    }
}

public partial class DailyRoutinePageViewModel : ObservableObject, IDisposable
{
    private readonly IDailyRoutineService _service;
    private readonly GameProcessDetector? _processDetector;
    private readonly IOcrEngine? _ocrEngine;
    private readonly ILogger<DailyRoutinePageViewModel>? _logger;
    private readonly ResidentAssistCoordinator _residentCoordinator;

    private CancellationTokenSource? _cookingCts;
    private CancellationTokenSource? _residentCts;

    public ObservableCollection<DailyRoutineTaskRowViewModel> Tasks { get; } = [];

    public IReadOnlyList<QualityLimitOption> CookingQualityOptions { get; } =
    [
        new(MaxAllowedQuality.Blue, "蓝及以下"),
        new(MaxAllowedQuality.Purple, "紫及以下"),
        new(MaxAllowedQuality.Gold, "全部允许")
    ];

    [ObservableProperty] private string _statusMessage;
    [ObservableProperty] private bool _isRunning;

    // Safe Auto-Cooking state
    [ObservableProperty] private MaxAllowedQuality _selectedMaxCookingQuality = MaxAllowedQuality.Blue;
    [ObservableProperty] private int _cookingMaxRounds;
    [ObservableProperty] private bool _isCookingRunning;
    [ObservableProperty] private string _cookingStatusText = "待机，默认仅允许蓝及以下食材";

    // Resident Exploration Assist state
    [ObservableProperty] private bool _isResidentAssistRunning;
    [ObservableProperty] private string _residentAssistStatusText = "未启动，支持空闲低频与触发升频";
    [ObservableProperty] private bool _enableAutoDialogue = true;
    [ObservableProperty] private bool _enableNormalPick = true;
    [ObservableProperty] private bool _enableMatureCropHarvest = true;
    [ObservableProperty] private bool _enableSnowballPick;
    [ObservableProperty] private bool _enableAutoJump;
    [ObservableProperty] private bool _enableSafeAutoEat = true;

    public string CookingActionButtonText => IsCookingRunning ? "停止做菜" : "启动做菜";
    public string ResidentActionButtonText => IsResidentAssistRunning ? "停止常驻" : "启动常驻";

    public string EstimatedStaminaText => _service.EstimatedStaminaText;
    public string EnabledTaskCountText => $"{Tasks.Count(t => t.IsEnabled)} 项";
    public string EnabledTaskBreakdownText =>
        $"{Tasks.Count(t => t.IsEnabled && t.IsZeroStamina)} 项零体力 + {Tasks.Count(t => t.IsEnabled && !t.IsZeroStamina)} 项耗体力";

    public DailyRoutinePageViewModel(
        IDailyRoutineService service,
        GameProcessDetector? processDetector = null,
        IOcrEngine? ocrEngine = null,
        ILogger<DailyRoutinePageViewModel>? logger = null)
    {
        _service = service;
        _processDetector = processDetector;
        _ocrEngine = ocrEngine;
        _logger = logger;
        _residentCoordinator = new ResidentAssistCoordinator(logger: logger);
        _statusMessage = service.StatusText;
        _isRunning = service.IsRunning;

        foreach (var task in service.GetTasks())
        {
            Tasks.Add(new DailyRoutineTaskRowViewModel(task, service, () =>
            {
                OnPropertyChanged(nameof(EnabledTaskCountText));
                OnPropertyChanged(nameof(EnabledTaskBreakdownText));
            }));
        }
    }

    partial void OnIsCookingRunningChanged(bool value) => OnPropertyChanged(nameof(CookingActionButtonText));
    partial void OnIsResidentAssistRunningChanged(bool value) => OnPropertyChanged(nameof(ResidentActionButtonText));

    [RelayCommand]
    private async Task RunAllDailyAsync()
    {
        StatusMessage = await _service.StartAsync();
        IsRunning = _service.IsRunning;
    }

    [RelayCommand]
    private async Task SavePresetAsync() => StatusMessage = await _service.SavePresetAsync();

    [RelayCommand]
    private async Task ToggleAutoCookingAsync()
    {
        if (IsCookingRunning)
        {
            _cookingCts?.Cancel();
            CookingStatusText = "正在安全停机...";
            return;
        }

        if (_processDetector is null)
        {
            CookingStatusText = "未连接游戏进程检测器";
            return;
        }

        _cookingCts?.Dispose();
        _cookingCts = new CancellationTokenSource();
        IsCookingRunning = true;
        CookingStatusText = "已启动，正在进行双帧食材校验...";

        var options = new AutoCookingOptions
        {
            MaxAllowedQuality = SelectedMaxCookingQuality,
            MaxRounds = Math.Max(0, CookingMaxRounds)
        };

        try
        {
            var actuator = new LiveAutoCookingActuator(_processDetector, _ocrEngine);
            var cookingService = new AutoCookingService(actuator, _residentCoordinator.Rules.Cooking, _logger);
            var stats = await cookingService.RunAsync(options, _cookingCts.Token, msg =>
            {
                RunOnUiThread(() => CookingStatusText = msg);
            });
            CookingStatusText = stats.StatusMessage;
        }
        catch (OperationCanceledException)
        {
            CookingStatusText = "已停止安全自动做菜";
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[AutoCooking] 运行异常");
            CookingStatusText = "安全自动做菜异常中止";
        }
        finally
        {
            IsCookingRunning = false;
        }
    }

    [RelayCommand]
    private async Task ToggleResidentAssistAsync()
    {
        if (IsResidentAssistRunning)
        {
            _residentCts?.Cancel();
            ResidentAssistStatusText = "正在停止常驻辅助...";
            return;
        }

        if (_processDetector is null)
        {
            ResidentAssistStatusText = "未连接游戏进程检测器";
            return;
        }

        _residentCts?.Dispose();
        _residentCts = new CancellationTokenSource();
        IsResidentAssistRunning = true;
        ResidentAssistStatusText = "常驻辅助运行中";

        try
        {
            var runtime = new LiveResidentAssistRuntime(_processDetector, _ocrEngine);
            await _residentCoordinator.RunLoopAsync(
                runtime,
                BuildCurrentResidentOptions,
                _residentCts.Token,
                outcome =>
                {
                    if (!string.IsNullOrWhiteSpace(outcome.LastActionSummary))
                    {
                        RunOnUiThread(() => ResidentAssistStatusText = outcome.LastActionSummary);
                    }
                });
        }
        catch (OperationCanceledException)
        {
            ResidentAssistStatusText = "常驻辅助已停止";
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[ResidentAssist] 运行异常");
            ResidentAssistStatusText = "常驻辅助异常中止";
        }
        finally
        {
            IsResidentAssistRunning = false;
        }
    }

    public ResidentAssistOptions BuildCurrentResidentOptions() => new()
    {
        EnableAutoDialogue = EnableAutoDialogue,
        EnableNormalPick = EnableNormalPick,
        EnableMatureCropHarvest = EnableMatureCropHarvest,
        EnableSnowballPick = EnableSnowballPick,
        EnableAutoJump = EnableAutoJump,
        EnableSafeAutoEat = EnableSafeAutoEat
    };

    private static void RunOnUiThread(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
            return;
        }

        dispatcher.BeginInvoke(action);
    }

    public void Dispose()
    {
        _cookingCts?.Cancel();
        _cookingCts?.Dispose();
        _residentCts?.Cancel();
        _residentCts?.Dispose();
    }
}
