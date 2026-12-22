using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.Backpack;
using BetterPetitPlanet.GameTask.Music.Overlay;
using BetterPetitPlanet.View.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages;

public sealed record BackpackTotalRow(string Name, string TabName, string RatingText, string CountText, int Slots);
public sealed record BackpackPendingRow(string TabName, string PositionText, string QuantityText, string TopCandidateText, string ReasonText);

public partial class BackpackScannerPageViewModel : ObservableObject
{
    public const string ModeHybridLabel = "智能混合扫描（先图后点）";
    public const string ModeClickOcrLabel = "纯点击 OCR 扫描（独立模式）";
    public const string ModeOfflineLabel = "快速纯图扫描（仅截屏）";

    private readonly GameProcessDetector _detector;
    private readonly GameWindowTracker _windowTracker;
    private BackpackLiveOverlayWindow? _overlayWindow;
    private DispatcherTimer? _overlayPositionTimer;
    private CancellationTokenSource? _cts;
    private BackpackResult? _lastResult;

    public IReadOnlyList<string> ScanModeOptions { get; } = [ModeHybridLabel, ModeClickOcrLabel, ModeOfflineLabel];
    public IReadOnlyList<string> OpenKeyOptions { get; } = ["E", "Tab", "B"];

    [ObservableProperty] private string _selectedScanMode = ModeHybridLabel;
    [ObservableProperty] private string _selectedOpenKey = "E";
    [ObservableProperty] private bool _useGameAssetSeeds = true;
    [ObservableProperty] private bool _enableInGameOverlay = true;
    [ObservableProperty] private IReadOnlyList<BackpackSlotVisual>? _currentPageSlots;

    partial void OnEnableInGameOverlayChanged(bool value)
    {
        if (!value) HideLiveOverlay();
        else if (IsRunning) EnsureLiveOverlayStarted();
    }

    [ObservableProperty] private bool _tabMaterials = true;
    [ObservableProperty] private bool _tabConsumables = true;
    [ObservableProperty] private bool _tabFurniture = true;
    [ObservableProperty] private bool _tabCreatures = true;
    [ObservableProperty] private bool _tabClothing = true;
    [ObservableProperty] private bool _tabTools = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStart))]
    [NotifyPropertyChangedFor(nameof(CanStop))]
    [NotifyPropertyChangedFor(nameof(CanResolveUncertain))]
    private bool _isRunning;

    [ObservableProperty] private string _stageText = "已就绪";
    [ObservableProperty] private string _detailText = "选择扫描模式与分类后即可开始";
    [ObservableProperty] private string _assetStatusText = "正在检测本地图标资源...";
    [ObservableProperty] private string _slotStatsText = "0 / 0";
    [ObservableProperty] private string _coinsText = "--";
    [ObservableProperty] private string _fastPathRateText = "--";
    [ObservableProperty] private string _elapsedText = "0.0 s";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDiagnosticsDirectory))]
    private string? _diagnosticsDirectory;

    public ObservableCollection<BackpackTotalRow> Totals { get; } = [];
    public ObservableCollection<BackpackPendingRow> PendingItems { get; } = [];

    public bool CanStart => !IsRunning;
    public bool CanStop => IsRunning;
    public bool CanResolveUncertain => !IsRunning && _lastResult is { UnknownCount: > 0 };
    public bool HasDiagnosticsDirectory => !string.IsNullOrEmpty(DiagnosticsDirectory) && Directory.Exists(DiagnosticsDirectory);
    public string ModeHintText => SelectedScanMode switch
    {
        ModeOfflineLabel => "仅使用图片识别模块：先连续截屏并立即释放键鼠，在后台离线匹配图标；未知格可后续点「补充识别未知项」。",
        ModeClickOcrLabel => "仅使用点击 + OCR 模块：不依赖离线图标集，逐格点击查看详情并识别名称（同时自动学习图标原型）。",
        _ => "组合图片识别 + 点击 OCR：先在内存匹配图标，所有未知格（含未装图标集时）自动点击识别并学习。"
    };

    public BackpackScannerPageViewModel(GameProcessDetector detector)
    {
        _detector = detector;
        _windowTracker = new GameWindowTracker(detector);
        RefreshAssets();
    }

    partial void OnSelectedScanModeChanged(string value) => OnPropertyChanged(nameof(ModeHintText));

    [RelayCommand]
    public void RefreshAssets()
    {
        try
        {
            var info = BackpackScanner.InspectAssets();
            AssetStatusText = info.HasDataset
                ? $"已就绪：{info.DatasetTemplates:N0} 模板 · {info.CatalogItems:N0} 道具表 · {info.RuntimePrototypes} 已学习原型"
                : $"未检测到离线图标集（道具表 {info.CatalogItems:N0} 条，已学习 {info.RuntimePrototypes} 原型）";
        }
        catch (Exception ex)
        {
            AssetStatusText = $"资源检测失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private async Task StartScanAsync()
    {
        if (IsRunning) return;
        var tabs = GetSelectedTabs();
        if (tabs.Length == 0)
        {
            StageText = "未选择分类";
            DetailText = "请至少勾选一个背包分类再开始扫描。";
            return;
        }
        await RunOperationAsync(async (scanner, options, progress, token) =>
            await scanner.ScanAsync(options, progress, token).ConfigureAwait(false), tabs);
    }

    [RelayCommand]
    private async Task ResolveUncertainAsync()
    {
        if (IsRunning || _lastResult is not { UnknownCount: > 0 } prev) return;
        var tabs = GetSelectedTabs();
        if (tabs.Length == 0) tabs = Enum.GetValues<BackpackTab>();
        await RunOperationAsync(async (scanner, options, progress, token) =>
            await scanner.ResolveUncertainAsync(prev, options, progress, token).ConfigureAwait(false), tabs);
    }

    [RelayCommand]
    private void Stop()
    {
        if (!IsRunning) return;
        StageText = "正在停止";
        DetailText = "已发送取消信号，等待当前动作安全退出...";
        _cts?.Cancel();
    }

    [RelayCommand]
    private void OpenDiagnostics()
    {
        if (!HasDiagnosticsDirectory || string.IsNullOrEmpty(DiagnosticsDirectory)) return;
        Process.Start(new ProcessStartInfo
        {
            FileName = DiagnosticsDirectory,
            UseShellExecute = true
        });
    }

    private async Task RunOperationAsync(
        Func<BackpackScanner, BackpackScanOptions, IProgress<BackpackScanProgress>, CancellationToken, Task<BackpackResult>> action,
        BackpackTab[] tabs)
    {
        IsRunning = true;
        CurrentPageSlots = null;
        if (EnableInGameOverlay) EnsureLiveOverlayStarted();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var sw = Stopwatch.StartNew();
        var progress = new Progress<BackpackScanProgress>(p =>
        {
            StageText = p.Stage;
            DetailText = p.Detail;
            ElapsedText = $"{sw.Elapsed.TotalSeconds:F1} s";
            if (p.IdentifiedSlots + p.UnknownSlots > 0)
                SlotStatsText = $"{p.IdentifiedSlots} 已识 / {p.UnknownSlots} 待补";
            if (p.PageSlots is not null)
                CurrentPageSlots = p.PageSlots;
            if (EnableInGameOverlay)
                _overlayWindow?.UpdateProgress(p);
        });

        try
        {
            var options = new BackpackScanOptions
            {
                OpenKey = SelectedOpenKey,
                Tabs = tabs,
                ScanMode = SelectedScanMode switch
                {
                    ModeOfflineLabel => BackpackScanMode.CaptureFirstOffline,
                    ModeClickOcrLabel => BackpackScanMode.ClickAllOcr,
                    _ => BackpackScanMode.CaptureAndClickUncertain
                },
                UseGameAssetSeeds = UseGameAssetSeeds
            };
            var scanner = new BackpackScanner(_detector);
            var result = await Task.Run(() => action(scanner, options, progress, _cts.Token)).ConfigureAwait(false);
            sw.Stop();
            await Application.Current.Dispatcher.InvokeAsync(() =>
            {
                ApplyResult(result, sw.Elapsed.TotalSeconds);
                RefreshAssets();
            });
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            await Application.Current.Dispatcher.InvokeAsync(() =>
            {
                StageText = "已取消";
                DetailText = "操作已安全中止。";
                ElapsedText = $"{sw.Elapsed.TotalSeconds:F1} s";
            });
        }
        catch (Exception ex)
        {
            sw.Stop();
            await Application.Current.Dispatcher.InvokeAsync(() =>
            {
                StageText = "扫描中断";
                DetailText = ex.Message;
                ElapsedText = $"{sw.Elapsed.TotalSeconds:F1} s";
            });
        }
        finally
        {
            await Application.Current.Dispatcher.InvokeAsync(() =>
            {
                HideLiveOverlay();
                IsRunning = false;
                OnPropertyChanged(nameof(CanResolveUncertain));
            });
        }
    }

    private void EnsureLiveOverlayStarted()
    {
        if (Application.Current is null) return;
        if (_overlayWindow is null)
            _overlayWindow = new BackpackLiveOverlayWindow();
        _overlayWindow.ResetSession();

        if (_overlayPositionTimer is null)
        {
            _overlayPositionTimer = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(120)
            };
            _overlayPositionTimer.Tick += (_, _) => SyncOverlayWindowPosition();
        }
        if (!_overlayPositionTimer.IsEnabled)
            _overlayPositionTimer.Start();
        SyncOverlayWindowPosition();
    }

    private void SyncOverlayWindowPosition()
    {
        if (_overlayWindow is null || !IsRunning || !EnableInGameOverlay)
        {
            HideLiveOverlay();
            return;
        }
        var state = _windowTracker.Sample();
        var dip = state.DipBounds;
        if (!state.Exists || !state.Foreground || dip.Width < 320 || dip.Height < 200)
        {
            if (_overlayWindow.IsVisible) _overlayWindow.Hide();
            return;
        }
        GameWindowTracker.Position(_overlayWindow, state);
        if (!_overlayWindow.IsVisible) _overlayWindow.Show();
    }

    private void HideLiveOverlay()
    {
        _overlayPositionTimer?.Stop();
        if (_overlayWindow is not null && _overlayWindow.IsVisible)
        {
            try { _overlayWindow.Hide(); } catch { }
        }
    }

    private void ApplyResult(BackpackResult result, double elapsedSeconds)
    {
        _lastResult = result;
        DiagnosticsDirectory = result.DiagnosticsDirectory;
        ElapsedText = $"{elapsedSeconds:F1} s";
        CoinsText = result.Coins.HasValue ? $"{result.Coins.Value:N0}" : "--";
        SlotStatsText = $"{result.IdentifiedCount} 已识 / {result.UnknownCount} 待补";
        FastPathRateText = result.Slots.Count > 0 ? $"{result.FastPathRate * 100:F1}%" : "--";
        StageText = result.UnknownCount == 0 ? "全部识别完成" : "扫描完成（有待补充项）";
        DetailText = result.UnknownCount == 0
            ? $"共统计 {result.Totals.Length} 种物品，占 {result.Slots.Count} 格。"
            : $"已识别 {result.IdentifiedCount} 格，剩余 {result.UnknownCount} 格可点击「补充识别未知项」单步补齐。";

        Totals.Clear();
        foreach (var total in result.Totals.OrderBy(t => t.Item.Tab).ThenByDescending(t => t.Count))
        {
            string rating = total.Item.Rating == StarRating.None ? "-" : $"{(int)total.Item.Rating}★";
            string count = total.LowerBound ? $"≥{total.Count}" : total.Count.ToString();
            Totals.Add(new(total.Item.Name, BackpackScanner.TabLabel(total.Item.Tab), rating, count, total.Slots));
        }

        PendingItems.Clear();
        foreach (var slot in result.PendingSlots)
        {
            string pos = $"第 {slot.Key.LogicalRow + 1} 行 · 第 {slot.Key.Col + 1} 列";
            string qty = slot.Quantity.Count.HasValue ? $"×{slot.Quantity.Count.Value}" : "数量未知";
            string cand = slot.Match.Top1 != null
                ? $"{slot.Match.Top1.Item.Name} ({slot.Match.Top1.Score:F2})"
                : "无高分候选";
            string reason = slot.DetailTimedOut ? "详情超时"
                : slot.Match.Hardened ? "同页相似冲突"
                : slot.Clicked ? "OCR 未命中目录"
                : "离线低置信度";
            PendingItems.Add(new(BackpackScanner.TabLabel(slot.Key.TabId), pos, qty, cand, reason));
        }

        OnPropertyChanged(nameof(CanResolveUncertain));
    }

    private BackpackTab[] GetSelectedTabs()
    {
        var list = new List<BackpackTab>(6);
        if (TabConsumables) list.Add(BackpackTab.Consumables);
        if (TabMaterials) list.Add(BackpackTab.Planting);
        if (TabCreatures) list.Add(BackpackTab.Creatures);
        if (TabClothing) list.Add(BackpackTab.Clothes);
        if (TabFurniture) list.Add(BackpackTab.Furniture);
        if (TabTools) list.Add(BackpackTab.Other);
        return list.ToArray();
    }
}
