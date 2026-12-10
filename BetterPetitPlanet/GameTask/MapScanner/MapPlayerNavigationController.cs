using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.AutoPick.Ocr;
using BetterPetitPlanet.GameTask.Common;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.MapScanner;

public sealed record MapPlayerLocateProgress(
    string StatusText,
    MapPlayerLocateFrameResult? FrameResult,
    Mat? FrameClone,
    int StepIndex);

public sealed record MapPlayerLocateSummary(
    bool Succeeded,
    MapPlayerLocateState FinalState,
    string Message,
    MapPlayerDetection? Detection,
    int PanSteps,
    double ElapsedSeconds,
    bool ReachedBoundary);

/// <summary>
/// Closed-loop M-map player locator & panner for VisionLab.
/// Automatically pans the world map via W/A/S/D guided by off-screen white arrow + screen-edge
/// nameplate offset, pulls blurred edge detections into the sharp central viewport, detects
/// per-axis map scroll boundaries via frame stall, and falls back to bottom-unhide / serpentine sweep
/// when the player indicator is initially occluded.
/// </summary>
public sealed class MapPlayerNavigationController
{
    private const double TargetCenterX = 0.50;
    private const double TargetCenterY = 0.42;
    private const double ClearTolX = 0.22;
    private const double ClearTolY = 0.14;
    private const double BlurTolX = 0.14;
    private const double BlurTolY = 0.10;
    private const double StallMadThreshold = 2.2;
    private const int MaxLocateSteps = 28;
    private const int PostPanSettleMs = 260;

    private readonly GameProcessDetector _processDetector;
    private readonly IOcrEngine? _ocrEngine;
    private readonly InputOwner _inputOwner;
    private readonly ILogger _logger;
    private readonly MapUiConfig _uiConfig = new();

    public MapPlayerNavigationController(
        GameProcessDetector processDetector,
        IOcrEngine? ocrEngine,
        InputOwner inputOwner,
        ILogger logger)
    {
        _processDetector = processDetector;
        _ocrEngine = ocrEngine;
        _inputOwner = inputOwner;
        _logger = logger;
    }

    public MapPlayerLocateSummary ExecuteLocate(
        string? targetName,
        Action<MapPlayerLocateProgress>? onProgress,
        CancellationToken ct)
    {
        var totalSw = Stopwatch.StartNew();
        string? normalizedTarget = string.IsNullOrWhiteSpace(targetName) ? null : targetName.Trim();

        IntPtr hwnd = _processDetector.FindMainWindowHandle();
        if (hwnd == IntPtr.Zero)
            return Fail("未检测到《星布谷地》游戏窗口，请先启动游戏。", totalSw);

        Report(onProgress, "正在激活游戏窗口并检查 M 大地图界面...", null, null, 0);
        if (!EnsureGameForeground(ct, 1500))
            return Fail("无法将《星布谷地》切换至前台（请确认与游戏权限一致）。", totalSw);

        try
        {
            using var initFrame = CaptureOrNull(hwnd);
            if (initFrame is null)
                return Fail("无法捕获游戏画面，请确认游戏窗口未最小化。", totalSw);

            if (!IsMapOpen(initFrame))
            {
                Report(onProgress, "当前未处于大地图，尝试按 M 打开大地图...", null, initFrame, 0);
                if (!HoldKeyGuarded("M", 50, ct, out string? abort))
                    return Fail($"打开地图中断：{abort}", totalSw);
                SleepGuarded(750, ct);

                using var afterM = CaptureOrNull(hwnd);
                if (afterM is null || !IsMapOpen(afterM))
                    return Fail("未检测到 M 大地图界面，请先手动按 M 打开地图后再点击「定位角色」。", totalSw);
            }

            var stalled = new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                ["W"] = false,
                ["S"] = false,
                ["A"] = false,
                ["D"] = false
            };
            var stallHits = new Dictionary<string, int>(StringComparer.Ordinal)
            {
                ["W"] = 0,
                ["S"] = 0,
                ["A"] = 0,
                ["D"] = 0
            };

            string? lastPanAxis = null; // "H" or "V" to alternate when moving diagonally
            int panSteps = 0;
            int notFoundRetries = 0;
            int offScreenStallResets = 0;
            bool sweeping = false;
            bool sweepGoingRight = true;
            int sweepSteps = 0;

            for (int step = 0; step < MaxLocateSteps; step++)
            {
                if (CheckAbort(ct, out string? abortReason))
                    return Fail($"定位已中断（{abortReason}）", totalSw, panSteps);

                using var frame = CaptureOrNull(hwnd);
                if (frame is null)
                    return Fail("定位过程中无法捕获游戏画面。", totalSw, panSteps);

                if (!IsMapOpen(frame))
                    return Fail("检测到已退出大地图界面，已停止定位。", totalSw, panSteps);

                bool is2K = frame.Cols >= 2200 || frame.Rows >= 1300;
                double resMul = is2K ? 1.0 : 1.45;

                var locResult = MapPlayerLocator.Locate(frame, normalizedTarget, _ocrEngine, applyHudMask: true);
                var primary = locResult.Primary;

                _logger.LogInformation(
                    "[MapPlayerLocate] Step={Step} State={State} Plates={Plates} Dets={Dets} CV={CvMs:F1}ms OCR={OcrMs:F1}ms Pos={Pos} Name={Name} Blur={Blur}",
                    step,
                    locResult.State,
                    locResult.CandidatePlateCount,
                    locResult.AllDetections.Count,
                    locResult.CvTimeMs,
                    locResult.OcrTimeMs,
                    primary is not null ? $"({primary.PlayerPos.X:F0},{primary.PlayerPos.Y:F0})" : "-",
                    primary?.NameText ?? "-",
                    primary?.OrangeArrow?.IsBlurred ?? false);

                // ---- CASE 1: IN_VIEW (Orange arrow + player located) ----
                if (locResult.State == MapPlayerLocateState.InView && primary is not null)
                {
                    sweeping = false;
                    notFoundRetries = 0;

                    double nx = primary.PlayerPos.X / frame.Cols;
                    double ny = primary.PlayerPos.Y / frame.Rows;
                    double ex = nx - TargetCenterX;
                    double ey = ny - TargetCenterY;

                    bool isBlurred = primary.OrangeArrow?.IsBlurred ?? false;
                    double tolX = isBlurred ? BlurTolX : ClearTolX;
                    double tolY = isBlurred ? BlurTolY : ClearTolY;

                    string? keyH = ex > tolX && !stalled["D"] ? "D"
                        : ex < -tolX && !stalled["A"] ? "A"
                        : null;
                    string? keyV = ey > tolY && !stalled["S"] ? "S"
                        : ey < -tolY && !stalled["W"] ? "W"
                        : null;

                    if (keyH is null && keyV is null)
                    {
                        bool hitBoundary = stalled["W"] || stalled["S"] || stalled["A"] || stalled["D"];
                        string nameLabel = string.IsNullOrWhiteSpace(primary.NameText) ? "角色" : primary.NameText!;
                        double ang = primary.OrangeArrow?.FacingAngleDeg ?? 0.0;
                        double sharp = primary.OrangeArrow?.EdgeSharpness ?? 0.0;
                        string edgeNote = hitBoundary ? "（已贴近地图边界）" : "";
                        string blurNote = isBlurred ? " [边缘柔焦]" : "";
                        string doneMsg =
                            $"定位成功：{nameLabel} ({primary.PlayerPos.X:F0}, {primary.PlayerPos.Y:F0}) " +
                            $"归一化({nx:F3}, {ny:F3}) 朝向 {ang:+0.0;-0.0}° 清晰度 {sharp:F1}{blurNote}{edgeNote} · " +
                            $"移动 {panSteps} 步 / {totalSw.Elapsed.TotalSeconds:F1}s";

                        Report(onProgress, doneMsg, locResult, frame, step);
                        return new MapPlayerLocateSummary(
                            true,
                            MapPlayerLocateState.InView,
                            doneMsg,
                            primary,
                            panSteps,
                            totalSw.Elapsed.TotalSeconds,
                            hitBoundary);
                    }

                    // Pick axis to pull player into sharp central region
                    string chosenKey = ChoosePanAxis(keyH, keyV, Math.Abs(ex), Math.Abs(ey), lastPanAxis);
                    double axisErr = (chosenKey is "A" or "D") ? Math.Abs(ex) : Math.Abs(ey);
                    int holdMs = (int)Math.Round(Math.Clamp(axisErr * 340.0 * resMul, 65.0 * resMul, 240.0 * resMul));
                    lastPanAxis = (chosenKey is "A" or "D") ? "H" : "V";

                    string stateDesc = isBlurred ? "边缘模糊，居中拉清" : "已入镜，微调居中";
                    Report(
                        onProgress,
                        $"{stateDesc}：按 {chosenKey} ({holdMs}ms) · 当前({primary.PlayerPos.X:F0},{primary.PlayerPos.Y:F0}) [F12 急停]",
                        locResult,
                        frame,
                        step);

                    if (!ExecutePanAndUpdateStall(hwnd, frame, chosenKey, holdMs, stalled, stallHits, ct, out string? panAbort, out _))
                        return Fail($"定位中断（{panAbort}）", totalSw, panSteps);

                    panSteps++;
                    continue;
                }

                // ---- CASE 2: OFF_SCREEN (Nameplate + White arrow) ----
                if (locResult.State == MapPlayerLocateState.OffScreen && primary is not null && primary.WhiteArrow is not null)
                {
                    sweeping = false;
                    notFoundRetries = 0;

                    var wa = primary.WhiteArrow;
                    double nx = primary.PlayerPos.X / frame.Cols;
                    double ny = primary.PlayerPos.Y / frame.Rows;
                    double ex = nx - TargetCenterX;
                    double ey = ny - TargetCenterY;

                    // Combine white arrow direction with nameplate screen-edge offset so corner indicators pan diagonally!
                    double pullX = wa.DirectionVec.X * 0.70 + Math.Clamp(ex * 1.8, -1.0, 1.0) * 0.65;
                    double pullY = wa.DirectionVec.Y * 0.70 + Math.Clamp(ey * 1.8, -1.0, 1.0) * 0.65;

                    string? keyH = pullX > 0.28 && !stalled["D"] ? "D"
                        : pullX < -0.28 && !stalled["A"] ? "A"
                        : null;
                    string? keyV = pullY > 0.28 && !stalled["S"] ? "S"
                        : pullY < -0.28 && !stalled["W"] ? "W"
                        : null;

                    if (keyH is null && keyV is null)
                    {
                        offScreenStallResets++;
                        if (offScreenStallResets >= 2)
                        {
                            string msg = $"角色位于视野外({wa.CardinalDirection})，但地图画面未随按键移动（可能已抵边界或缺少管理员权限）。";
                            Report(onProgress, msg, locResult, frame, step);
                            return new MapPlayerLocateSummary(false, MapPlayerLocateState.OffScreen, msg, primary, panSteps, totalSw.Elapsed.TotalSeconds, true);
                        }
                        ResetAllStalls(stalled, stallHits);
                        continue;
                    }

                    string chosenKey = ChoosePanAxis(keyH, keyV, Math.Abs(pullX), Math.Abs(pullY), lastPanAxis);
                    int holdMs = (int)Math.Round(240.0 * resMul);
                    lastPanAxis = (chosenKey is "A" or "D") ? "H" : "V";

                    string nameTag = string.IsNullOrWhiteSpace(primary.NameText) ? "角色" : primary.NameText!;
                    Report(
                        onProgress,
                        $"视野外追踪 {nameTag}（白箭头 {wa.CardinalDirection}，边缘位置 {nx:P0},{ny:P0}）→ 按 {chosenKey} ({holdMs}ms) [F12 急停]",
                        locResult,
                        frame,
                        step);

                    if (!ExecutePanAndUpdateStall(hwnd, frame, chosenKey, holdMs, stalled, stallHits, ct, out string? panAbort, out bool moved))
                        return Fail($"定位中断（{panAbort}）", totalSw, panSteps);

                    if (moved) offScreenStallResets = 0;
                    panSteps++;
                    continue;
                }

                // ---- CASE 3: NOT_FOUND (Occluded behind bottom bar or target not on current tile) ----
                notFoundRetries++;
                string sweepKey;
                int sweepHoldMs = (int)Math.Round(260.0 * resMul);

                if (!sweeping && notFoundRetries == 1 && !stalled["S"])
                {
                    // First nudge down (S) to reveal indicators hidden behind bottom 友邻/设施/房屋 bar
                    sweepKey = "S";
                    Report(onProgress, "未检测到角色（可能被底部栏遮挡），先向下平移 S 试探...", locResult, frame, step);
                }
                else if (!sweeping && notFoundRetries == 2 && !stalled["W"])
                {
                    sweepKey = "W";
                    Report(onProgress, "仍未检测到角色，向上平移 W 试探...", locResult, frame, step);
                }
                else
                {
                    sweeping = true;
                    sweepSteps++;
                    string sideKey = sweepGoingRight ? "D" : "A";
                    if (!stalled[sideKey])
                    {
                        sweepKey = sideKey;
                    }
                    else if (!stalled["W"])
                    {
                        sweepKey = "W";
                        sweepGoingRight = !sweepGoingRight;
                    }
                    else if (!stalled["S"])
                    {
                        sweepKey = "S";
                        sweepGoingRight = !sweepGoingRight;
                    }
                    else
                    {
                        string msg = "已完成地图遍历，仍未找到目标角色（请确认角色名或地图缩放状态）。";
                        Report(onProgress, msg, locResult, frame, step);
                        return new MapPlayerLocateSummary(false, MapPlayerLocateState.NotFound, msg, null, panSteps, totalSw.Elapsed.TotalSeconds, true);
                    }

                    Report(onProgress, $"全局遍历搜寻角色（第 {sweepSteps} 步）→ 按 {sweepKey} [F12 急停]", locResult, frame, step);
                }

                if (!ExecutePanAndUpdateStall(hwnd, frame, sweepKey, sweepHoldMs, stalled, stallHits, ct, out string? sweepAbort, out _))
                    return Fail($"定位中断（{sweepAbort}）", totalSw, panSteps);

                panSteps++;
            }

            return Fail($"达到最大移动步数上限（{MaxLocateSteps} 步），未能完成居中锁定。", totalSw, panSteps);
        }
        finally
        {
            HardwareInputSimulator.ReleaseOwnedKeys(_inputOwner);
        }
    }

    private bool ExecutePanAndUpdateStall(
        IntPtr hwnd,
        Mat prevFrame,
        string key,
        int holdMs,
        Dictionary<string, bool> stalled,
        Dictionary<string, int> stallHits,
        CancellationToken ct,
        out string? abortReason,
        out bool moved)
    {
        moved = false;
        if (!HoldKeyGuarded(key, holdMs, ct, out abortReason))
            return false;

        SleepGuarded(PostPanSettleMs, ct);
        if (CheckAbort(ct, out abortReason))
            return false;

        using var currFrame = CaptureOrNull(hwnd);
        if (currFrame is null)
            return true;

        using var prevCrop = MapUiInspector.CropSafeMap(prevFrame, _uiConfig);
        using var currCrop = MapUiInspector.CropSafeMap(currFrame, _uiConfig);
        bool isStalled = MapUiInspector.IsStalled(prevCrop, currCrop, StallMadThreshold);

        if (isStalled)
        {
            stallHits[key]++;
            if (stallHits[key] >= 2 || holdMs >= 180)
            {
                stalled[key] = true;
                _logger.LogInformation("[MapPlayerLocate] 方向 {Key} 已抵达地图边界 (hold={HoldMs}ms, hits={Hits})", key, holdMs, stallHits[key]);
            }
        }
        else
        {
            moved = true;
            stallHits[key] = 0;
            stalled[key] = false;
            string opp = OppositeKey(key);
            stallHits[opp] = 0;
            stalled[opp] = false;
        }

        return true;
    }

    private static string ChoosePanAxis(string? keyH, string? keyV, double weightH, double weightV, string? lastPanAxis)
    {
        if (keyH is not null && keyV is null) return keyH;
        if (keyV is not null && keyH is null) return keyV;

        // Alternate H and V when both axes have meaningful error so diagonal tracking stays smooth
        if (lastPanAxis == "H" && weightV >= 0.14) return keyV!;
        if (lastPanAxis == "V" && weightH >= 0.14) return keyH!;
        return weightH >= weightV ? keyH! : keyV!;
    }

    private static string OppositeKey(string key) => key switch
    {
        "W" => "S",
        "S" => "W",
        "A" => "D",
        "D" => "A",
        _ => "W"
    };

    private static void ResetAllStalls(Dictionary<string, bool> stalled, Dictionary<string, int> stallHits)
    {
        foreach (string k in new[] { "W", "S", "A", "D" })
        {
            stalled[k] = false;
            stallHits[k] = 0;
        }
    }

    private bool IsMapOpen(Mat frame)
    {
        var ui = MapUiInspector.InspectMapUi(frame, _uiConfig);
        if (ui.IsMapScreen) return true;
        if (_ocrEngine is { IsAvailable: true })
            return MapUiInspector.VerifyMapScreenWithOcr(frame, _uiConfig, _ocrEngine).IsConfirmedMap;
        return false;
    }

    private bool EnsureGameForeground(CancellationToken ct, int timeoutMs)
    {
        if (_processDetector.IsGameForeground())
        {
            Thread.Sleep(80);
            return true;
        }
        _processDetector.ActivateGameWindow();
        var sw = Stopwatch.StartNew();
        while (!ct.IsCancellationRequested && sw.ElapsedMilliseconds < timeoutMs)
        {
            if (_processDetector.IsGameForeground())
            {
                Thread.Sleep(150);
                return true;
            }
            Thread.Sleep(40);
        }
        return _processDetector.IsGameForeground();
    }

    private bool HoldKeyGuarded(string key, int holdMs, CancellationToken ct, out string? abortReason)
    {
        abortReason = null;
        if (CheckAbort(ct, out abortReason))
            return false;

        if (!AutomationInputHelper.TryKeyDown(_processDetector, _inputOwner, key))
        {
            abortReason = $"未能发送按键 {key}（游戏可能不在前台）";
            return false;
        }

        var sw = Stopwatch.StartNew();
        try
        {
            while (sw.ElapsedMilliseconds < holdMs)
            {
                if (CheckAbort(ct, out abortReason))
                    return false;
                Thread.Sleep(10);
            }
            return true;
        }
        finally
        {
            AutomationInputHelper.KeyUpSafe(_inputOwner, key);
        }
    }

    private void SleepGuarded(int ms, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms && !ct.IsCancellationRequested && !AutomationFrameHelper.IsF12Pressed())
        {
            Thread.Sleep(15);
        }
    }

    private bool CheckAbort(CancellationToken ct, out string? reason)
    {
        if (ct.IsCancellationRequested)
        {
            reason = "已手动停止";
            return true;
        }
        if (AutomationFrameHelper.IsF12Pressed())
        {
            reason = "已按 F12 急停";
            return true;
        }
        if (!_processDetector.IsGameForeground())
        {
            reason = "游戏失去焦点";
            return true;
        }
        reason = null;
        return false;
    }

    private static Mat? CaptureOrNull(IntPtr hwnd)
    {
        for (int attempt = 0; attempt < 6; attempt++)
        {
            var frame = AutomationFrameHelper.CaptureClientFrame(hwnd, out _, allowScreenFallback: true);
            if (frame is not null && !frame.Empty())
                return frame;
            frame?.Dispose();
            Thread.Sleep(60);
        }
        return null;
    }

    private static void Report(
        Action<MapPlayerLocateProgress>? onProgress,
        string text,
        MapPlayerLocateFrameResult? result,
        Mat? frame,
        int step)
    {
        if (onProgress is null) return;
        onProgress(new MapPlayerLocateProgress(text, result, frame?.Clone(), step));
    }

    private MapPlayerLocateSummary Fail(string message, Stopwatch sw, int panSteps = 0)
    {
        _logger.LogInformation("[MapPlayerLocate] {Message}", message);
        return new MapPlayerLocateSummary(false, MapPlayerLocateState.NotFound, message, null, panSteps, sw.Elapsed.TotalSeconds, false);
    }
}
