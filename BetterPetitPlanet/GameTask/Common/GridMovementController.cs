using System;
using System.Diagnostics;
using System.Threading;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Process;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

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
/// Activates the game window, verifies/toggles walk vs sprint via SprintDetector + right-click,
/// and holds W/S/A/D for StartupInertiaMs + grids * MsPerGrid with F12/foreground/cancellation guards.
/// </summary>
public sealed class GridMovementController
{
    private const int MaxSprintToggles = 3;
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
        string modeLabel = sprint ? "疾跑" : "步行";

        onProgress?.Invoke($"正在激活游戏窗口并切换至{modeLabel}状态...");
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

        if (!EnsureSprintState(hwnd, sprint, ct, out string sprintNote))
            return sprintNote;

        int targetMs = _calibration.ComputeDurationMs(clampedGrids, sprint);
        onProgress?.Invoke($"移动中：{dirLabel}({key}) {modeLabel} {clampedGrids:0.##} 格（目标 {targetMs}ms，按 F12 急停）");
        _logger.LogInformation(
            "[GridMove] 开始移动测试: dir={Dir}({Key}), mode={Mode}, grids={Grids:0.##}, targetMs={TargetMs}",
            dirLabel, key, modeLabel, clampedGrids, targetMs);

        if (!AutomationInputHelper.TryKeyDown(_processDetector, _inputOwner, key))
            return "游戏不在前台，未能发送方向按键。";

        var sw = Stopwatch.StartNew();
        string? abortReason = null;
        try
        {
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
            AutomationInputHelper.KeyUpSafe(_inputOwner, key);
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

    private bool EnsureSprintState(IntPtr hwnd, bool targetSprint, CancellationToken ct, out string errorMessage)
    {
        errorMessage = "";
        bool? current = DetectSprint(hwnd);
        if (!current.HasValue)
        {
            errorMessage = "无法捕获游戏画面以确认疾跑/步行状态，已中止移动测试。";
            return false;
        }

        for (int attempt = 0; current.HasValue && current.Value != targetSprint && attempt < MaxSprintToggles; attempt++)
        {
            if (ct.IsCancellationRequested || AutomationFrameHelper.IsF12Pressed())
            {
                errorMessage = "切换步/跑状态前已取消。";
                return false;
            }

            if (!AutomationInputHelper.TryRightClick(_processDetector, holdMs: 35))
            {
                errorMessage = "游戏不在前台，无法右键切换疾跑/步行状态。";
                return false;
            }

            var waitSw = Stopwatch.StartNew();
            while (!ct.IsCancellationRequested && waitSw.ElapsedMilliseconds < 280)
            {
                Thread.Sleep(60);
                current = DetectSprint(hwnd);
                if (current == targetSprint)
                    return true;
            }
        }

        if (current == targetSprint)
            return true;

        string targetLabel = targetSprint ? "疾跑" : "步行";
        errorMessage = $"尝试右键切换至{targetLabel}状态未确认成功（请确保处于世界可操作状态），已中止移动测试。";
        return false;
    }

    private static bool? DetectSprint(IntPtr hwnd)
    {
        using Mat? frame = AutomationFrameHelper.CaptureClientFrame(hwnd, out _);
        if (frame is null || frame.Empty())
            return null;
        return SprintDetector.Detect(frame).IsSprintHighlighted;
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
