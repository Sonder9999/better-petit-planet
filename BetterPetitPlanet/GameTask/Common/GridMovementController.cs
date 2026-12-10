using System;
using System.Diagnostics;
using System.Threading;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Process;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.GameTask.Common;

/// <summary>
/// Grid movement timing profile calibrated via Unity Transform memory ground truth (0.6m/grid, 2026-12-10)
/// and acoustic music-tile photogate verification:
/// - SlowWalk (Ctrl): 0.875 m/s -> 686 ms/grid (685.7)
/// - Walk: 2.989 m/s -> 201 ms/grid (200.7)
/// - Sprint (Shift): 4.180 m/s -> 144 ms/grid (143.5)
/// NetOffsetMs = StartupInertia - BrakeCoast (negative for Sprint because brake slide exceeds startup lag).
/// </summary>
public sealed record StepCalibrationProfile
{
    public int SlowWalkMsPerGrid { get; init; } = 686;
    public int WalkMsPerGrid { get; init; } = 201;
    public int SprintMsPerGrid { get; init; } = 144;

    public int SlowWalkNetOffsetMs { get; init; } = 40;
    public int WalkNetOffsetMs { get; init; } = 80;
    public int SprintNetOffsetMs { get; init; } = -160;

    public static StepCalibrationProfile Default { get; } = new();

    public int GetMsPerGrid(LabMoveMode mode) => mode switch
    {
        LabMoveMode.SlowWalk => SlowWalkMsPerGrid,
        LabMoveMode.Walk => WalkMsPerGrid,
        LabMoveMode.Sprint => SprintMsPerGrid,
        _ => WalkMsPerGrid
    };

    public int GetDefaultNetOffsetMs(LabMoveMode mode) => mode switch
    {
        LabMoveMode.SlowWalk => SlowWalkNetOffsetMs,
        LabMoveMode.Walk => WalkNetOffsetMs,
        LabMoveMode.Sprint => SprintNetOffsetMs,
        _ => WalkNetOffsetMs
    };

    public int ComputeDurationMs(double grids, LabMoveMode mode, int? netOffsetMsOverride = null)
    {
        if (!double.IsFinite(grids) || grids <= 0)
            return 0;

        int perGrid = GetMsPerGrid(mode);
        int rawOffset = netOffsetMsOverride ?? GetDefaultNetOffsetMs(mode);
        // Scale negative brake-coast deduction smoothly for sub-2-grid micro-steps so tiny moves never collapse to 0.
        double effectiveOffset = rawOffset < 0
            ? rawOffset * Math.Min(1.0, grids / 2.0)
            : rawOffset;

        int total = (int)Math.Round(grids * perGrid + effectiveOffset, MidpointRounding.AwayFromZero);
        return Math.Max(60, total);
    }
}

/// <summary>
/// Calibrated grid movement controller for VisionLab live movement testing and L2 navigation.
/// Activates the game window and holds W/S/A/D (plus LCTRL for SlowWalk or LSHIFT for Sprint throughout the run)
/// with F12/foreground/cancellation guards.
/// </summary>
public sealed class GridMovementController
{
    private const string SprintHoldKey = "LSHIFT";
    private const string SlowWalkHoldKey = "LCTRL";

    private readonly GameProcessDetector _processDetector;
    private readonly InputOwner _inputOwner;
    private readonly ILogger _logger;
    private readonly StepCalibrationProfile _calibration;

    public StepCalibrationProfile Calibration => _calibration;

    public GridMovementController(
        GameProcessDetector processDetector,
        InputOwner inputOwner,
        ILogger logger,
        StepCalibrationProfile? calibration = null)
    {
        _processDetector = processDetector;
        _inputOwner = inputOwner;
        _logger = logger;
        _calibration = calibration ?? StepCalibrationProfile.Default;
    }

    public string ExecuteMove(
        LabMoveDirection direction,
        double grids,
        LabMoveMode mode,
        int? netOffsetMsOverride,
        Action<string>? onProgress,
        CancellationToken ct)
    {
        if (!double.IsFinite(grids) || grids <= 0)
            return "移动格数必须大于 0。";

        double clampedGrids = Math.Clamp(grids, 0.25, 50.0);
        IntPtr hwnd = _processDetector.FindMainWindowHandle();
        if (hwnd == IntPtr.Zero)
            return "未检测到《星布谷地》游戏窗口，无法执行移动测试。";

        string dirLabel = DirectionLabel(direction);
        string key = KeyFor(direction);
        string modeLabel = ModeLabel(mode);
        string? modifierKey = ModifierKeyFor(mode);

        onProgress?.Invoke("正在激活游戏窗口...");
        if (!_processDetector.IsGameForeground())
        {
            _processDetector.ActivateGameWindow();
            var focusSw = Stopwatch.StartNew();
            while (!ct.IsCancellationRequested && !_processDetector.IsGameForeground() && focusSw.ElapsedMilliseconds < 900)
            {
                Thread.Sleep(40);
            }
            if (!ct.IsCancellationRequested && _processDetector.IsGameForeground())
            {
                Thread.Sleep(180);
            }
        }

        if (ct.IsCancellationRequested)
            return "移动测试已取消。";
        if (!_processDetector.IsGameForeground())
            return "无法将《星布谷地》切换至前台，已取消移动测试。";

        int targetMs = _calibration.ComputeDurationMs(clampedGrids, mode, netOffsetMsOverride);
        onProgress?.Invoke($"移动中：{dirLabel}({key}) {modeLabel} {clampedGrids:0.##} 格（目标 {targetMs}ms，按 F12 急停）");
        _logger.LogInformation(
            "[GridMove] 开始移动测试: dir={Dir}({Key}), mode={Mode}, grids={Grids:0.##}, offset={OffsetMs}ms, targetMs={TargetMs}",
            dirLabel, key, modeLabel, clampedGrids, netOffsetMsOverride ?? _calibration.GetDefaultNetOffsetMs(mode), targetMs);

        bool modHeld = false;
        bool dirHeld = false;
        var sw = Stopwatch.StartNew();
        string? abortReason = null;
        try
        {
            if (modifierKey is not null)
            {
                if (!AutomationInputHelper.TryKeyDown(_processDetector, _inputOwner, modifierKey))
                    return $"游戏不在前台，未能按下修饰键 ({modifierKey})。";
                modHeld = true;
            }

            if (!AutomationInputHelper.TryKeyDown(_processDetector, _inputOwner, key))
                return "游戏不在前台，未能发送方向按键。";
            dirHeld = true;
            sw.Restart();

            while (sw.ElapsedMilliseconds < targetMs)
            {
                if (ct.IsCancellationRequested)
                {
                    abortReason = "已手动停止";
                    break;
                }
                if (AutomationFrameHelper.IsF12Pressed())
                {
                    abortReason = "已按 F12 急停";
                    break;
                }
                if (!_processDetector.IsGameForeground())
                {
                    abortReason = "游戏失去焦点";
                    break;
                }

                long remaining = targetMs - sw.ElapsedMilliseconds;
                if (remaining > 15)
                    Thread.Sleep(10);
                else if (remaining > 2)
                    Thread.Sleep(1);
                else
                    Thread.SpinWait(200);
            }
        }
        finally
        {
            if (dirHeld)
                AutomationInputHelper.KeyUpSafe(_inputOwner, key);
            if (modHeld && modifierKey is not null)
                AutomationInputHelper.KeyUpSafe(_inputOwner, modifierKey);
        }

        long elapsedMs = sw.ElapsedMilliseconds;
        if (abortReason is not null)
        {
            string msg = $"移动测试中断（{abortReason}）：{dirLabel}({key}) {modeLabel}，已按住 {elapsedMs}/{targetMs}ms";
            _logger.LogInformation("[GridMove] {Message}", msg);
            return msg;
        }

        string doneMsg = $"移动测试完成：{dirLabel}({key}) {modeLabel} {clampedGrids:0.##} 格 · 耗时 {elapsedMs}ms（目标 {targetMs}ms）";
        _logger.LogInformation("[GridMove] {Message}", doneMsg);
        return doneMsg;
    }

    public static string KeyFor(LabMoveDirection direction) => direction switch
    {
        LabMoveDirection.Forward => "W",
        LabMoveDirection.Backward => "S",
        LabMoveDirection.Left => "A",
        LabMoveDirection.Right => "D",
        _ => "W"
    };

    public static string DirectionLabel(LabMoveDirection direction) => direction switch
    {
        LabMoveDirection.Forward => "向前",
        LabMoveDirection.Backward => "向后",
        LabMoveDirection.Left => "向左",
        LabMoveDirection.Right => "向右",
        _ => "向前"
    };

    public static string ModeLabel(LabMoveMode mode) => mode switch
    {
        LabMoveMode.SlowWalk => "慢走(Ctrl)",
        LabMoveMode.Walk => "步行",
        LabMoveMode.Sprint => "疾跑(Shift)",
        _ => "步行"
    };

    private static string? ModifierKeyFor(LabMoveMode mode) => mode switch
    {
        LabMoveMode.SlowWalk => SlowWalkHoldKey,
        LabMoveMode.Sprint => SprintHoldKey,
        _ => null
    };
}
