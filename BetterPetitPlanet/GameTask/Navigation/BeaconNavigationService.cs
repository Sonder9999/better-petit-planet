using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.AutoPick.Ocr;
using BetterPetitPlanet.GameTask.Common;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using Vanara.PInvoke;

namespace BetterPetitPlanet.GameTask.Navigation;

/// <summary>
/// Runtime I/O abstraction for 3D beacon navigation and 2D map return-to-coast.
/// Enables deterministic unit testing of key-release guarantees and control loops.
/// </summary>
public interface INavigationRuntimeAdapter
{
    bool IsForeground();
    bool EnsureForeground(int timeoutMs);
    bool IsEmergencyStopPressed();
    Mat? CaptureClientFrame(out ClientWindowRect clientRect);
    bool TryKeyDown(string keyName);
    void KeyUpSafe(string keyName);
    bool TryTapKey(string keyName, int holdMs = 45);
    void MoveMouseRelative(int dx, int dy);
    void ClickNormalized(ClientWindowRect clientRect, double normX, double normY, int holdMs = 40);
    void DragNormalized(ClientWindowRect clientRect, double startNormX, double startNormY, double endNormX, double endNormY, int durationMs = 260);
    void ReleaseAllMovementKeys();
}

/// <summary>
/// Live Windows foreground-guarded runtime adapter backed by GameProcessDetector,
/// AutomationFrameHelper, and HardwareInputSimulator.
/// </summary>
public sealed class LiveNavigationRuntimeAdapter : INavigationRuntimeAdapter
{
    private static readonly string[] MovementKeys = ["W", "A", "S", "D", "LShift", "Space"];

    private readonly GameProcessDetector _processDetector;
    private readonly InputOwner _owner;
    private readonly HashSet<string> _heldKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _keyLock = new();

    public LiveNavigationRuntimeAdapter(GameProcessDetector processDetector, string ownerName = "AutoNav3D")
    {
        _processDetector = processDetector ?? throw new ArgumentNullException(nameof(processDetector));
        _owner = new InputOwner(ownerName);
    }

    public bool IsForeground() => _processDetector.IsGameForeground();

    public bool EnsureForeground(int timeoutMs)
    {
        if (_processDetector.IsGameForeground())
            return true;

        _processDetector.ActivateGameWindow();
        long deadline = Environment.TickCount64 + Math.Max(200, timeoutMs);
        while (Environment.TickCount64 < deadline)
        {
            if (_processDetector.IsGameForeground())
            {
                Thread.Sleep(120);
                return true;
            }
            Thread.Sleep(50);
        }
        return _processDetector.IsGameForeground();
    }

    public bool IsEmergencyStopPressed() => AutomationFrameHelper.IsF12Pressed();

    public Mat? CaptureClientFrame(out ClientWindowRect clientRect)
    {
        IntPtr hwnd = _processDetector.FindMainWindowHandleCached();
        if (hwnd == IntPtr.Zero)
            hwnd = _processDetector.FindMainWindowHandle();
        if (hwnd == IntPtr.Zero)
        {
            clientRect = default;
            return null;
        }
        return AutomationFrameHelper.CaptureClientFrame(hwnd, out clientRect);
    }

    public bool TryKeyDown(string keyName)
    {
        if (!_processDetector.IsGameForeground())
            return false;

        bool ok = AutomationInputHelper.TryKeyDown(_processDetector, _owner, keyName);
        if (ok)
        {
            lock (_keyLock)
                _heldKeys.Add(keyName);
        }
        return ok;
    }

    public void KeyUpSafe(string keyName)
    {
        AutomationInputHelper.KeyUpSafe(_owner, keyName);
        lock (_keyLock)
            _heldKeys.Remove(keyName);
    }

    public bool TryTapKey(string keyName, int holdMs = 45)
    {
        return AutomationInputHelper.TryTapKey(_processDetector, _owner, keyName, holdMs);
    }

    public void MoveMouseRelative(int dx, int dy)
    {
        if ((dx == 0 && dy == 0) || !_processDetector.IsGameForeground())
            return;

        var input = new User32.INPUT
        {
            type = User32.INPUTTYPE.INPUT_MOUSE,
            mi = new User32.MOUSEINPUT
            {
                dx = dx,
                dy = dy,
                dwFlags = User32.MOUSEEVENTF.MOUSEEVENTF_MOVE
            }
        };
        User32.SendInput(1, [input], Marshal.SizeOf<User32.INPUT>());
    }

    public void ClickNormalized(ClientWindowRect clientRect, double normX, double normY, int holdMs = 40)
    {
        if (!_processDetector.IsGameForeground() || clientRect.Width <= 0 || clientRect.Height <= 0)
            return;

        AutomationFrameHelper.SetCursorNormalized(clientRect, normX, normY);
        Thread.Sleep(25);
        AutomationInputHelper.TryLeftClick(_processDetector, holdMs);
    }

    public void DragNormalized(
        ClientWindowRect clientRect,
        double startNormX,
        double startNormY,
        double endNormX,
        double endNormY,
        int durationMs = 260)
    {
        if (!_processDetector.IsGameForeground() || clientRect.Width <= 0 || clientRect.Height <= 0)
            return;

        AutomationFrameHelper.SetCursorNormalized(clientRect, startNormX, startNormY);
        Thread.Sleep(25);
        SendMouseButton(User32.MOUSEEVENTF.MOUSEEVENTF_LEFTDOWN);
        try
        {
            int steps = Math.Clamp(durationMs / 16, 6, 30);
            int stepDelay = Math.Max(8, durationMs / steps);
            for (int i = 1; i <= steps; i++)
            {
                if (!_processDetector.IsGameForeground())
                    break;
                double t = i / (double)steps;
                double nx = startNormX + (endNormX - startNormX) * t;
                double ny = startNormY + (endNormY - startNormY) * t;
                AutomationFrameHelper.SetCursorNormalized(clientRect, nx, ny);
                Thread.Sleep(stepDelay);
            }
        }
        finally
        {
            SendMouseButton(User32.MOUSEEVENTF.MOUSEEVENTF_LEFTUP);
        }
    }

    public void ReleaseAllMovementKeys()
    {
        string[] snapshot;
        lock (_keyLock)
        {
            snapshot = new string[_heldKeys.Count];
            _heldKeys.CopyTo(snapshot);
            _heldKeys.Clear();
        }

        foreach (var k in snapshot)
            AutomationInputHelper.KeyUpSafe(_owner, k);

        foreach (var k in MovementKeys)
            AutomationInputHelper.KeyUpSafe(_owner, k);

        try
        {
            HardwareInputSimulator.ReleaseOwnedKeys(_owner);
        }
        catch
        {
            // best effort during emergency cleanup
        }
    }

    private static void SendMouseButton(User32.MOUSEEVENTF flag)
    {
        var input = new User32.INPUT
        {
            type = User32.INPUTTYPE.INPUT_MOUSE,
            mi = new User32.MOUSEINPUT { dwFlags = flag }
        };
        User32.SendInput(1, [input], Marshal.SizeOf<User32.INPUT>());
    }
}

public sealed record BeaconSteeringOptions(
    double HorizontalDeadzoneNorm = 0.035,
    double VerticalTargetNorm = 0.38,
    double VerticalDeadzoneNorm = 0.08,
    double YawGainPxPerNorm = 260.0,
    int MaxYawStepPx = 95,
    double PitchGainPxPerNorm = 110.0,
    int MaxPitchStepPx = 35,
    int UTurnMouseDxPx = 420,
    double ForwardMoveMaxErrX = 0.38);

public sealed record SteeringCommand(
    int MouseDx,
    int MouseDy,
    bool IsUTurn,
    bool ShouldMoveForward);

/// <summary>
/// Proportional closed-loop camera steering controller for 3D cyan beacons.
/// </summary>
public static class BeaconSteeringController
{
    public static SteeringCommand ComputeSteering(
        BeaconDetectionResult detection,
        BeaconSteeringOptions? options = null)
    {
        if (detection is null || !detection.Found)
            return new SteeringCommand(0, 0, false, false);

        var opt = options ?? new BeaconSteeringOptions();

        if (detection.IsBehindCamera)
        {
            // Target is behind camera (pinned to bottom edge): execute U-turn while pausing forward run.
            int turnSign = detection.NormalizedX < 0.5 ? -1 : 1;
            int uTurnDx = turnSign * Math.Abs(opt.UTurnMouseDxPx);
            return new SteeringCommand(uTurnDx, -12, IsUTurn: true, ShouldMoveForward: false);
        }

        double errX = detection.NormalizedX - 0.5;
        int dx = Math.Abs(errX) <= opt.HorizontalDeadzoneNorm
            ? 0
            : Math.Clamp((int)Math.Round(errX * opt.YawGainPxPerNorm), -opt.MaxYawStepPx, opt.MaxYawStepPx);

        double errY = detection.NormalizedY - opt.VerticalTargetNorm;
        int dy = Math.Abs(errY) <= opt.VerticalDeadzoneNorm
            ? 0
            : Math.Clamp((int)Math.Round(errY * opt.PitchGainPxPerNorm), -opt.MaxPitchStepPx, opt.MaxPitchStepPx);

        bool shouldMoveForward = Math.Abs(errX) <= opt.ForwardMoveMaxErrX;
        return new SteeringCommand(dx, dy, IsUTurn: false, ShouldMoveForward: shouldMoveForward);
    }
}

public enum ObstacleAvoidanceState
{
    Cruising = 0,
    AvoidanceTriggered = 1,
    Failed = 2
}

public sealed record ObstacleAvoidanceAction(
    ObstacleAvoidanceState State,
    int BackupMs,
    string StrafeKey,
    int StrafeMs,
    int ForwardArcMs,
    bool TryJump,
    int AttemptNumber,
    string Reason);

/// <summary>
/// Frame-MAD stall detector and obstacle avoidance state machine.
/// Triggers backup + sea-avoiding lateral detour + jump when forward movement stalls.
/// </summary>
public sealed class ObstacleAvoidanceStateMachine
{
    private readonly double _stallMadThreshold;
    private readonly double _stallTriggerSec;
    private readonly int _maxAttempts;
    private readonly double _cruiseRecoveryResetSec;

    private double _stallAccumulatedSec;
    private double _healthyCruiseSec;
    private int _consecutiveAttempts;
    private bool _nextDefaultStrafeRight = true;

    public ObstacleAvoidanceState State { get; private set; } = ObstacleAvoidanceState.Cruising;
    public double StallAccumulatedSec => _stallAccumulatedSec;
    public int ConsecutiveAttempts => _consecutiveAttempts;

    public ObstacleAvoidanceStateMachine(
        double stallMadThreshold = 2.8,
        double stallTriggerSec = 1.2,
        int maxAttempts = 4,
        double cruiseRecoveryResetSec = 2.0)
    {
        _stallMadThreshold = Math.Max(0.2, stallMadThreshold);
        _stallTriggerSec = Math.Max(0.2, stallTriggerSec);
        _maxAttempts = Math.Max(1, maxAttempts);
        _cruiseRecoveryResetSec = Math.Max(0.5, cruiseRecoveryResetSec);
    }

    public void Reset()
    {
        State = ObstacleAvoidanceState.Cruising;
        _stallAccumulatedSec = 0.0;
        _healthyCruiseSec = 0.0;
        _consecutiveAttempts = 0;
    }

    public ObstacleAvoidanceAction? Update(
        double frameMad,
        bool isExpectingForward,
        double dtSec,
        bool seaOnLeft = false,
        bool seaOnRight = false)
    {
        if (State == ObstacleAvoidanceState.Failed)
            return new ObstacleAvoidanceAction(ObstacleAvoidanceState.Failed, 0, "D", 0, 0, false, _consecutiveAttempts, "连续绕障次数已达上限");

        if (!isExpectingForward || dtSec <= 0)
        {
            _stallAccumulatedSec = 0.0;
            return null;
        }

        if (frameMad >= _stallMadThreshold)
        {
            _stallAccumulatedSec = 0.0;
            _healthyCruiseSec += dtSec;
            if (_healthyCruiseSec >= _cruiseRecoveryResetSec)
                _consecutiveAttempts = 0;
            State = ObstacleAvoidanceState.Cruising;
            return null;
        }

        _healthyCruiseSec = 0.0;
        _stallAccumulatedSec += dtSec;
        if (_stallAccumulatedSec < _stallTriggerSec)
            return null;

        _stallAccumulatedSec = 0.0;
        _consecutiveAttempts++;

        if (_consecutiveAttempts > _maxAttempts)
        {
            State = ObstacleAvoidanceState.Failed;
            return new ObstacleAvoidanceAction(
                ObstacleAvoidanceState.Failed,
                0,
                "D",
                0,
                0,
                false,
                _consecutiveAttempts,
                $"连续 {_maxAttempts} 次绕障未能脱困，已安全停机");
        }

        string strafeKey;
        if (seaOnLeft && !seaOnRight)
            strafeKey = "D";
        else if (seaOnRight && !seaOnLeft)
            strafeKey = "A";
        else
        {
            strafeKey = _nextDefaultStrafeRight ? "D" : "A";
            _nextDefaultStrafeRight = !_nextDefaultStrafeRight;
        }

        State = ObstacleAvoidanceState.AvoidanceTriggered;
        int strafeMs = 620 + (_consecutiveAttempts - 1) * 140;
        return new ObstacleAvoidanceAction(
            ObstacleAvoidanceState.AvoidanceTriggered,
            BackupMs: 360,
            StrafeKey: strafeKey,
            StrafeMs: Math.Min(strafeMs, 1100),
            ForwardArcMs: 480,
            TryJump: true,
            AttemptNumber: _consecutiveAttempts,
            Reason: $"检测到前进停滞，执行第 {_consecutiveAttempts} 次避海绕障（向 {(strafeKey == "D" ? "右" : "左")} 侧移）");
    }
}

public sealed class BeaconNavigationOptions
{
    public string? ExpectedTargetName { get; set; }
    public double MaxDurationSec { get; set; } = 90.0;
    public bool EnableAutoSprint { get; set; } = true;
    public bool EnableAutoJump { get; set; } = true;
    public double StallMadThreshold { get; set; } = 2.8;
    public double StallTriggerSec { get; set; } = 1.2;
    public int MaxAvoidanceAttempts { get; set; } = 4;
    public int LoopIntervalMs { get; set; } = 85;
    public int MaxLostBeaconTicks { get; set; } = 24;
    public BeaconSteeringOptions Steering { get; set; } = new();
}

public sealed record BeaconNavigationResult(
    bool Success,
    string Reason,
    double ElapsedSec,
    int AvoidanceCount,
    int JumpCount);

/// <summary>
/// 3D visual-servoing auto-navigation service tracking the in-game cyan target beacon.
/// Supports proportional camera steering, behind-camera U-turn, auto-sprint (LShift hold),
/// auto-jump (Space), frame-MAD stall avoidance, [F] arrival stop, and strict try/finally key release.
/// </summary>
public sealed class BeaconNavigationService
{
    private readonly INavigationRuntimeAdapter _runtime;
    private readonly IOcrEngine? _ocrEngine;
    private readonly ILogger? _logger;

    public BeaconNavigationService(
        INavigationRuntimeAdapter runtime,
        IOcrEngine? ocrEngine = null,
        ILogger? logger = null)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _ocrEngine = ocrEngine;
        _logger = logger;
    }

    public async Task<BeaconNavigationResult> NavigateToBeaconAsync(
        BeaconNavigationOptions? options = null,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var opt = options ?? new BeaconNavigationOptions();
        var sw = Stopwatch.StartNew();
        var avoidanceSm = new ObstacleAvoidanceStateMachine(
            opt.StallMadThreshold,
            opt.StallTriggerSec,
            opt.MaxAvoidanceAttempts);

        bool wHeld = false;
        bool shiftHeld = false;
        int avoidanceCount = 0;
        int jumpCount = 0;
        int lostBeaconTicks = 0;
        long lastJumpTickMs = 0;
        Mat? prevFrame = null;

        try
        {
            if (!_runtime.EnsureForeground(2500))
                return new BeaconNavigationResult(false, "游戏窗口未处于前台，已取消信标寻路", sw.Elapsed.TotalSeconds, 0, 0);

            progress?.Report("3D 信标寻路运行中...");
            long lastLoopTickMs = Environment.TickCount64;

            while (!cancellationToken.IsCancellationRequested)
            {
                if (sw.Elapsed.TotalSeconds >= Math.Max(5.0, opt.MaxDurationSec))
                    return new BeaconNavigationResult(false, "已达最大寻路时长上限，安全停止", sw.Elapsed.TotalSeconds, avoidanceCount, jumpCount);

                if (_runtime.IsEmergencyStopPressed())
                    return new BeaconNavigationResult(false, "检测到 F12 紧急停止，已释放全部按键", sw.Elapsed.TotalSeconds, avoidanceCount, jumpCount);

                if (!_runtime.IsForeground())
                    return new BeaconNavigationResult(false, "游戏窗口失去前台焦点，已安全停机并释放按键", sw.Elapsed.TotalSeconds, avoidanceCount, jumpCount);

                using var frame = _runtime.CaptureClientFrame(out _);
                if (frame is null || frame.Empty())
                {
                    await Task.Delay(opt.LoopIntervalMs, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                long nowMs = Environment.TickCount64;
                double dtSec = Math.Clamp((nowMs - lastLoopTickMs) / 1000.0, 0.02, 0.5);
                lastLoopTickMs = nowMs;

                // 1. Check arrival ([F] interact prompt) first
                var interact = NavigationVisionHelper.DetectInteractPromptF(frame, _ocrEngine, opt.ExpectedTargetName);
                if (interact.Detected)
                {
                    string targetDesc = string.IsNullOrWhiteSpace(interact.OcrText) ? "信标目标" : interact.OcrText;
                    _logger?.LogInformation("[AutoNav3D] 检测到 [F] 交互提示 ({Target})，停止寻路", targetDesc);
                    return new BeaconNavigationResult(true, $"已到达目标附近（{targetDesc}）", sw.Elapsed.TotalSeconds, avoidanceCount, jumpCount);
                }

                // 2. Detect cyan beacon
                var beacon = NavigationVisionHelper.DetectCyanBeacon(frame);
                if (!beacon.Found)
                {
                    lostBeaconTicks++;
                    if (shiftHeld)
                    {
                        _runtime.KeyUpSafe("LShift");
                        shiftHeld = false;
                    }
                    if (wHeld)
                    {
                        _runtime.KeyUpSafe("W");
                        wHeld = false;
                    }

                    if (lostBeaconTicks >= opt.MaxLostBeaconTicks)
                    {
                        return new BeaconNavigationResult(false, "持续未检测到青色信标，已安全停止", sw.Elapsed.TotalSeconds, avoidanceCount, jumpCount);
                    }

                    // Gentle search pan to re-acquire beacon
                    _runtime.MoveMouseRelative(65, 0);
                    prevFrame?.Dispose();
                    prevFrame = frame.Clone();
                    await Task.Delay(opt.LoopIntervalMs, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                lostBeaconTicks = 0;

                // 3. Proportional steering & behind-camera U-turn
                var steer = BeaconSteeringController.ComputeSteering(beacon, opt.Steering);
                if (steer.IsUTurn)
                {
                    if (shiftHeld)
                    {
                        _runtime.KeyUpSafe("LShift");
                        shiftHeld = false;
                    }
                    if (wHeld)
                    {
                        _runtime.KeyUpSafe("W");
                        wHeld = false;
                    }

                    progress?.Report("信标位于身后，执行视角掉头...");
                    await SmoothMouseTurnAsync(steer.MouseDx, steer.MouseDy, steps: 6, cancellationToken).ConfigureAwait(false);
                    prevFrame?.Dispose();
                    prevFrame = null;
                    continue;
                }

                if (steer.MouseDx != 0 || steer.MouseDy != 0)
                    _runtime.MoveMouseRelative(steer.MouseDx, steer.MouseDy);

                // 4. Forward run + sprint glow LShift hold
                if (steer.ShouldMoveForward)
                {
                    if (!wHeld)
                        wHeld = _runtime.TryKeyDown("W");

                    if (opt.EnableAutoSprint && wHeld)
                    {
                        var sprint = NavigationVisionHelper.DetectSprintGlow(frame);
                        if (sprint.IsGlowing && !shiftHeld)
                            shiftHeld = _runtime.TryKeyDown("LShift");
                        else if (!sprint.IsGlowing && shiftHeld)
                        {
                            _runtime.KeyUpSafe("LShift");
                            shiftHeld = false;
                        }
                    }
                }
                else
                {
                    if (shiftHeld)
                    {
                        _runtime.KeyUpSafe("LShift");
                        shiftHeld = false;
                    }
                    if (wHeld)
                    {
                        _runtime.KeyUpSafe("W");
                        wHeld = false;
                    }
                }

                // 5. Auto-jump on right-side yellow jump prompt
                if (opt.EnableAutoJump && wHeld && nowMs - lastJumpTickMs >= 900)
                {
                    var jump = NavigationVisionHelper.DetectJumpPrompt(frame);
                    if (jump.Detected)
                    {
                        _runtime.TryTapKey("Space", 55);
                        jumpCount++;
                        lastJumpTickMs = nowMs;
                    }
                }

                // 6. Stall detection & obstacle avoidance state machine
                if (prevFrame is not null && wHeld && Math.Abs(steer.MouseDx) < 35)
                {
                    double mad = NavigationVisionHelper.ComputeCenterMad(prevFrame, frame);
                    var (seaLeft, seaRight) = NavigationVisionHelper.DetectSideSeaPresence(frame);
                    var action = avoidanceSm.Update(mad, isExpectingForward: true, dtSec, seaLeft, seaRight);
                    if (action is not null)
                    {
                        if (action.State == ObstacleAvoidanceState.Failed)
                        {
                            return new BeaconNavigationResult(false, action.Reason, sw.Elapsed.TotalSeconds, avoidanceCount, jumpCount);
                        }

                        avoidanceCount++;
                        progress?.Report(action.Reason);
                        await ExecuteAvoidanceAsync(action, cancellationToken).ConfigureAwait(false);
                        wHeld = false;
                        shiftHeld = false;
                        prevFrame.Dispose();
                        prevFrame = null;
                        continue;
                    }
                }

                prevFrame?.Dispose();
                prevFrame = frame.Clone();

                await Task.Delay(opt.LoopIntervalMs, cancellationToken).ConfigureAwait(false);
            }

            return new BeaconNavigationResult(false, "用户已取消信标寻路", sw.Elapsed.TotalSeconds, avoidanceCount, jumpCount);
        }
        catch (OperationCanceledException)
        {
            return new BeaconNavigationResult(false, "信标寻路已取消", sw.Elapsed.TotalSeconds, avoidanceCount, jumpCount);
        }
        finally
        {
            prevFrame?.Dispose();
            _runtime.ReleaseAllMovementKeys();
        }
    }

    private async Task ExecuteAvoidanceAsync(ObstacleAvoidanceAction action, CancellationToken cancellationToken)
    {
        _runtime.ReleaseAllMovementKeys();
        try
        {
            // Short step back
            if (_runtime.TryKeyDown("S"))
            {
                await Task.Delay(action.BackupMs, cancellationToken).ConfigureAwait(false);
                _runtime.KeyUpSafe("S");
            }

            // Sea-avoiding lateral strafe
            if (_runtime.TryKeyDown(action.StrafeKey))
            {
                await Task.Delay(action.StrafeMs, cancellationToken).ConfigureAwait(false);
                _runtime.KeyUpSafe(action.StrafeKey);
            }

            // Forward arc + optional jump to clear low obstacle
            if (_runtime.TryKeyDown("W"))
            {
                if (action.TryJump)
                    _runtime.TryTapKey("Space", 55);
                await Task.Delay(action.ForwardArcMs, cancellationToken).ConfigureAwait(false);
                _runtime.KeyUpSafe("W");
            }
        }
        finally
        {
            _runtime.ReleaseAllMovementKeys();
        }
    }

    private async Task SmoothMouseTurnAsync(int totalDx, int totalDy, int steps, CancellationToken cancellationToken)
    {
        int count = Math.Max(1, steps);
        int stepDx = totalDx / count;
        int stepDy = totalDy / count;
        for (int i = 0; i < count; i++)
        {
            if (cancellationToken.IsCancellationRequested || !_runtime.IsForeground())
                break;
            _runtime.MoveMouseRelative(stepDx, stepDy);
            await Task.Delay(24, cancellationToken).ConfigureAwait(false);
        }
    }
}
