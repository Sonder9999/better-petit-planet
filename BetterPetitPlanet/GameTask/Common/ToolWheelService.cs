using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.AutoFishing;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Common;

public sealed record ToolSwitchResult(
    bool Success,
    GameToolKind EquippedTool,
    int SelectedSlotIndex,
    string Message);

/// <summary>
/// Shared Tab radial tool-wheel switcher service for AutoTree, AutoFlower, Beachcombing, and BugCatching.
/// Combines existing template-based detection (when FishingTemplateBank assets exist) with
/// resolution-independent 720p-normalized wheel slot highlight verification.
/// </summary>
public sealed class ToolWheelService : IDisposable
{
    private readonly GameProcessDetector _processDetector;
    private readonly ILogger<ToolWheelService> _logger;
    private readonly InputOwner _inputOwner = new("ToolWheel");
    private readonly ToolWheelVision _vision = new();
    private readonly SemaphoreSlim _switchLock = new(1, 1);

    private readonly Dictionary<GameToolKind, int> _configuredFallbackSlots = new()
    {
        [GameToolKind.Hand] = 0,
        [GameToolKind.Axe] = 1,
        [GameToolKind.Pickaxe] = 2,
        [GameToolKind.Shovel] = 3,
        [GameToolKind.WateringCan] = 4,
        [GameToolKind.FishingRod] = 5,
        [GameToolKind.BugNet] = 6,
        [GameToolKind.BeachClamp] = 7,
        [GameToolKind.Empty] = 8
    };

    private FishingTemplateBank? _templateBank;
    private CurrentToolDetector? _templateHudDetector;
    private ToolWheelDetector? _templateWheelDetector;
    private bool _templatesInitialized;

    public ToolWheelVision Vision => _vision;

    public ToolWheelService(GameProcessDetector processDetector, ILogger<ToolWheelService> logger)
    {
        _processDetector = processDetector;
        _logger = logger;
    }

    public void ConfigureFallbackSlot(GameToolKind tool, int slotIndex)
    {
        if (tool == GameToolKind.Unknown)
            return;
        _configuredFallbackSlots[tool] = ((slotIndex % ToolWheelVision.SlotCount) + ToolWheelVision.SlotCount) % ToolWheelVision.SlotCount;
    }

    public GameToolKind DetectCurrentTool(Mat frameBgr)
    {
        if (frameBgr is null || frameBgr.Empty())
            return GameToolKind.Unknown;

        EnsureTemplatesLoaded();
        if (_templateHudDetector is not null)
        {
            var res = _templateHudDetector.Detect(frameBgr);
            var mapped = MapFromFishingTool(res.Tool);
            if (mapped != GameToolKind.Unknown)
                return mapped;
        }

        return _vision.InspectHudTool(frameBgr).EquippedTool;
    }

    public async Task<ToolSwitchResult> EnsureToolEquippedAsync(
        GameToolKind targetTool,
        Func<Mat?> captureFrame,
        CancellationToken ct,
        int maxAttempts = 2)
    {
        if (targetTool == GameToolKind.Unknown)
            return new ToolSwitchResult(false, GameToolKind.Unknown, -1, "目标工具无效");

        await _switchLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureTemplatesLoaded();

            using (var initial = captureFrame())
            {
                if (initial is not null && !initial.Empty())
                {
                    var current = DetectCurrentTool(initial);
                    if (current == targetTool)
                        return new ToolSwitchResult(true, targetTool, -1, $"当前已手持 {targetTool}");
                }
            }

            IntPtr hwnd = _processDetector.FindMainWindowHandle();
            if (hwnd == IntPtr.Zero || !_processDetector.IsGameForeground())
                return new ToolSwitchResult(false, GameToolKind.Unknown, -1, "游戏窗口未处于前台，跳过切换工具");

            int attempts = Math.Clamp(maxAttempts, 1, 4);
            for (int attempt = 1; attempt <= attempts; attempt++)
            {
                ct.ThrowIfCancellationRequested();

                var result = await TryOpenWheelAndSelectAsync(hwnd, targetTool, captureFrame, ct).ConfigureAwait(false);
                if (result.Success)
                {
                    _logger.LogInformation("[ToolWheel] 切换至 {Tool} 成功 (slot={Slot}, attempt={Attempt})",
                        targetTool, result.SelectedSlotIndex, attempt);
                    return result;
                }

                await Task.Delay(180, ct).ConfigureAwait(false);
            }

            return new ToolSwitchResult(false, GameToolKind.Unknown, -1, $"切换工具 {targetTool} 未能确认成功");
        }
        finally
        {
            AutomationInputHelper.KeyUpSafe(_inputOwner, "Tab");
            _switchLock.Release();
        }
    }

    private async Task<ToolSwitchResult> TryOpenWheelAndSelectAsync(
        IntPtr hwnd,
        GameToolKind targetTool,
        Func<Mat?> captureFrame,
        CancellationToken ct)
    {
        if (!AutomationInputHelper.TryKeyDown(_processDetector, _inputOwner, "Tab"))
            return new ToolSwitchResult(false, GameToolKind.Unknown, -1, "无法按下 Tab 打开工具轮盘");

        try
        {
            await Task.Delay(210, ct).ConfigureAwait(false);
            using var wheelFrame = captureFrame();
            if (wheelFrame is null || wheelFrame.Empty())
                return new ToolSwitchResult(false, GameToolKind.Unknown, -1, "未能捕获工具轮盘画面");

            var wheelState = _vision.DetectWheelState(wheelFrame);
            int targetSlot = ResolveTargetSlot(wheelFrame, wheelState, targetTool);
            if (targetSlot < 0)
                return new ToolSwitchResult(false, GameToolKind.Unknown, -1, $"轮盘中未定位到 {targetTool}");

            var (cx, cy) = ToolWheelVision.ComputeSlotCenter(wheelFrame.Width, wheelFrame.Height, targetSlot);
            AutomationInputHelper.TryMoveMouseClient(_processDetector, hwnd, cx, cy);
            await Task.Delay(120, ct).ConfigureAwait(false);

            // Verify highlight before releasing Tab.
            using var confirmFrame = captureFrame();
            if (confirmFrame is not null && !confirmFrame.Empty())
            {
                var confirmState = _vision.DetectWheelState(confirmFrame);
                if (confirmState.IsWheelOpen && confirmState.HighlightedSlotIndex >= 0 && confirmState.HighlightedSlotIndex != targetSlot)
                {
                    // Nudge mouse slightly outward from center along slot ray and re-settle.
                    double angleRad = (-90.0 + targetSlot * (360.0 / ToolWheelVision.SlotCount)) * Math.PI / 180.0;
                    int nx = cx + (int)Math.Round(12 * Math.Cos(angleRad));
                    int ny = cy + (int)Math.Round(12 * Math.Sin(angleRad));
                    AutomationInputHelper.TryMoveMouseClient(_processDetector, hwnd, nx, ny);
                    await Task.Delay(90, ct).ConfigureAwait(false);
                }
            }

            AutomationInputHelper.KeyUpSafe(_inputOwner, "Tab");
            await Task.Delay(240, ct).ConfigureAwait(false);

            using var afterFrame = captureFrame();
            if (afterFrame is not null && !afterFrame.Empty())
            {
                var equipped = DetectCurrentTool(afterFrame);
                if (equipped == targetTool || equipped == GameToolKind.Unknown)
                {
                    return new ToolSwitchResult(true, targetTool, targetSlot, $"已通过轮盘槽位 {targetSlot} 切换至 {targetTool}");
                }
                return new ToolSwitchResult(false, equipped, targetSlot, $"轮盘切换后 HUD 显示为 {equipped}");
            }

            return new ToolSwitchResult(true, targetTool, targetSlot, $"已选择轮盘槽位 {targetSlot}");
        }
        finally
        {
            AutomationInputHelper.KeyUpSafe(_inputOwner, "Tab");
        }
    }

    private int ResolveTargetSlot(Mat wheelFrame, ToolWheelStateSnapshot state, GameToolKind targetTool)
    {
        // 1. Prefer existing template-based ToolWheelDetector when assets are loaded.
        if (_templateWheelDetector is not null)
        {
            var tplRes = _templateWheelDetector.Detect(wheelFrame, matchSlots: true);
            if (tplRes.IsOpen && tplRes.Slots is { Count: > 0 })
            {
                var wanted = MapToFishingTool(targetTool);
                foreach (var s in tplRes.Slots)
                {
                    if (s.Tool == wanted)
                        return s.SlotIndex;
                }
            }
        }

        // 2. Check custom registered glyphs in ToolWheelVision.
        foreach (var obs in state.Slots)
        {
            if (obs.MatchedTool == targetTool)
                return obs.SlotIndex;
        }

        // 3. Fallback to configured slot index when wheel is visibly open.
        if (state.IsWheelOpen && _configuredFallbackSlots.TryGetValue(targetTool, out int fallbackSlot))
            return fallbackSlot;

        return -1;
    }

    private void EnsureTemplatesLoaded()
    {
        if (_templatesInitialized)
            return;
        _templatesInitialized = true;

        try
        {
            _templateBank = FishingTemplateBank.LoadFromDirectory();
            _templateHudDetector = new CurrentToolDetector(_templateBank);
            _templateWheelDetector = new ToolWheelDetector(_templateBank);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[ToolWheel] 未加载 AutoFishing 模板库，将使用通用轮廓与槽位策略");
        }
    }

    private static GameToolKind MapFromFishingTool(FishingToolType tool) => tool switch
    {
        FishingToolType.Hands => GameToolKind.Hand,
        FishingToolType.Axe => GameToolKind.Axe,
        FishingToolType.FishingRod => GameToolKind.FishingRod,
        FishingToolType.WateringCan => GameToolKind.WateringCan,
        FishingToolType.BugNet => GameToolKind.BugNet,
        FishingToolType.BeachClamp => GameToolKind.BeachClamp,
        FishingToolType.Pickaxe => GameToolKind.Pickaxe,
        FishingToolType.Shovel => GameToolKind.Shovel,
        FishingToolType.Empty => GameToolKind.Empty,
        _ => GameToolKind.Unknown
    };

    private static FishingToolType MapToFishingTool(GameToolKind tool) => tool switch
    {
        GameToolKind.Hand => FishingToolType.Hands,
        GameToolKind.Axe => FishingToolType.Axe,
        GameToolKind.FishingRod => FishingToolType.FishingRod,
        GameToolKind.WateringCan => FishingToolType.WateringCan,
        GameToolKind.BugNet => FishingToolType.BugNet,
        GameToolKind.BeachClamp => FishingToolType.BeachClamp,
        GameToolKind.Pickaxe => FishingToolType.Pickaxe,
        GameToolKind.Shovel => FishingToolType.Shovel,
        GameToolKind.Empty => FishingToolType.Empty,
        _ => FishingToolType.Unknown
    };

    public void Dispose()
    {
        AutomationInputHelper.KeyUpSafe(_inputOwner, "Tab");
        _templateWheelDetector?.Dispose();
        _templateBank?.Dispose();
        _vision.Dispose();
        _switchLock.Dispose();
    }
}
