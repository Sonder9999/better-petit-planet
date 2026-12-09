using System;
using System.Diagnostics;
using System.Threading;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Process;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.GameTask.Common;

/// <summary>
/// Grid movement timing profile calibrated in-game via 2-grid acoustic music-tile photogate + 60fps optical flow (2026-12-10).
/// </summary>
public sealed record StepCalibrationProfile
{
    public int WalkMsPerGrid { get; init; } = 206;
    public int SprintMsPerGrid { get; init; } = 144;
    public int StartupInertiaMs { get; init; } = 130;

    public static StepCalibrationProfile Default { get; } = new();

    public int ComputeDurationMs(double grids, bool sprint)
    {
        if (!double.IsFinite(grids) || grids <= 0)
            return 0;
        int perGrid = sprint ? SprintMsPerGrid : WalkMsPerGrid;
        return StartupInertiaMs + (int)Math.Round(grids * perGrid, MidpointRounding.AwayFromZero);
    }
}

/// <summary>
/// Calibrated grid movement controller for VisionLab live movement testing and L2 navigation.
/// Activates the game window and holds W/S/A/D (plus LShift throughout the run when sprinting,
/// since Petit Planet uses hold-to-sprint rather than tap-to-toggle) for StartupInertiaMs + grids * MsPerGrid
/// with F12/foreground/cancellation guards.
/// </summary>
public sealed class GridMovementController
{
    private const string SprintHoldKey = "LSHIFT";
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
        bool sprint,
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
        string modeLabel = sprint ? "疾跑(长按Shift)" : "步行";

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

        int targetMs = _calibration.ComputeDurationMs(clampedGrids, sprint);
        onProgress?.Invoke($"移动中：{dirLabel}({key}) {modeLabel} {clampedGrids:0.##} 格（目标 {targetMs}ms，按 F12 急停）");
        _logger.LogInformation(
            "[GridMove] 开始移动测试: dir={Dir}({Key}), mode={Mode}, grids={Grids:0.##}, targetMs={TargetMs}",
            dirLabel, key, modeLabel, clampedGrids, targetMs);

        bool shiftHeld = false;
        bool dirHeld = false;
        var sw = Stopwatch.StartNew();
        string? abortReason = null;
        try
        {
            if (sprint)
            {
                if (!AutomationInputHelper.TryKeyDown(_processDetector, _inputOwner, SprintHoldKey))
                    return "游戏不在前台，未能按下疾跑键 (Left Shift)。";
                shiftHeld = true;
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
            if (shiftHeld)
                AutomationInputHelper.KeyUpSafe(_inputOwner, SprintHoldKey);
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
}
