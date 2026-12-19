using BetterPetitPlanet.Core.Config;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.AutoPick.Ocr;
using BetterPetitPlanet.GameTask.Common;
using BetterPetitPlanet.GameTask.Navigation;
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
    private const double StallMadThreshold = 1.5;
    private const int MaxLocateSteps = 28;
    private const int PostPanSettleMs = 125;
    private const int MapOpenTimeoutMs = 5000;

    private readonly GameProcessDetector _processDetector;
    private readonly IOcrEngine? _ocrEngine;
    private readonly InputOwner _inputOwner;
    private readonly ILogger _logger;
    private readonly MapUiConfig _uiConfig = new();
    public int ZoomClicks { get; private set; }
    public int Step0NotFoundCount { get; private set; }
    private bool _previousOpenNeededSweep;
    private byte[]? _knownPlate;
    internal void ClearKnownPlate() => _knownPlate = null;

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
        CancellationToken ct, NameplateColor nameplateColor = NameplateColor.White)
    {
        var totalSw = Stopwatch.StartNew();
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
                if (!WaitForMapOpen(hwnd, ct, out abort))
                {
                    if (abort is not null)
                        return Fail($"打开地图中断：{abort}", totalSw);
                    return Fail("未检测到 M 大地图界面，请先手动按 M 打开地图后再点击「定位角色」。", totalSw);
                }
            }

            var (summary, finalFrame, _) = LocateOnOpenMap(
                hwnd,
                targetName,
                allowNameplateOnlyFallback: false,
                fastAcceptSafeInterior: false,
                onProgress: onProgress,
                ct: ct, nameplateColor: nameplateColor);
            finalFrame?.Dispose();
            return summary;
        }
        finally
        {
            HardwareInputSimulator.ReleaseOwnedKeys(_inputOwner);
        }
    }

    /// <summary>
    /// Runs closed-loop player locating on an ALREADY-OPEN M-map without toggling M:
    /// handles crisp InView centering, OffScreen white-arrow diagonal tracking, bottom-left HUD unhide (S -> A -> W),
    /// and boundary-stall-aware 2D serpentine sweep across the whole island.
    /// Caller owns disposing FinalFrame and closing M-map.
    /// </summary>
    public (MapPlayerLocateSummary Summary, Mat? FinalFrame, MapPlayerLocateFrameResult? FinalResult) LocateOnOpenMap(
        IntPtr hwnd,
        string? targetName,
        bool allowNameplateOnlyFallback = false,
        bool fastAcceptSafeInterior = false,
        Action<MapPlayerLocateProgress>? onProgress = null,
        CancellationToken ct = default,
        NameplateColor nameplateColor = NameplateColor.White,
        bool allowOccludedFastAccept = false,
        string? preferredSweepKey = null,
        string? secondarySweepKey = null,
        bool maximizeZoom = true,
        Point2d? predictedOffsetCells = null)
    {
        var totalSw = Stopwatch.StartNew();
        string? normalizedTarget = string.IsNullOrWhiteSpace(targetName) ? null : targetName.Trim();
        Mat? lastFrame = null;
        MapPlayerLocateFrameResult? lastResult = null;

        try
        {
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
            string? lastOffScreenPanKey = null;
            (string Key, int HoldMs, double Y)? recoverMarker = null;
            var unhideOrder = BuildUnhideSweepOrder(preferredSweepKey, secondarySweepKey);
            int panSteps = 0;
            int notFoundRetries = 0;
            int offScreenStallResets = 0;
            bool sweeping = false;
            bool sweepGoingRight = true;
            int sweepSteps = 0;
            Mat? pendingFrame = null;
            try
            {
            if (maximizeZoom)
            {
                pendingFrame = SeekMaximumZoom(hwnd, ct);
                if (pendingFrame is null)
                    return (Fail("未能确认地图已放大至最大倍率。", totalSw, panSteps), lastFrame, lastResult);
            }
            for (int step = 0; step < MaxLocateSteps; step++)
            {
                if (CheckAbort(ct, out string? abortReason))
                {
                    return (Fail($"定位已中断（{abortReason}）", totalSw, panSteps), lastFrame, lastResult);
                }

                var frame = pendingFrame ?? CaptureOrNull(hwnd);
                pendingFrame = null;
                if (frame is null)
                    return (Fail("定位过程中无法捕获游戏画面。", totalSw, panSteps), lastFrame, lastResult);

                lastFrame?.Dispose();
                lastFrame = frame;

                if (!IsMapOpen(frame))
                    return (Fail("检测到已退出大地图界面，已停止定位。", totalSw, panSteps), lastFrame, lastResult);

                bool is2K = frame.Cols >= 2200 || frame.Rows >= 1300;
                bool atMax = IsMaximumZoom(IslandNavigationContext.EstimateMapZoomFraction(frame));
                double resMul = (is2K ? 1.0 : 1.45) * (atMax ? .60 : 1);

                // On a fresh map, travel directly from world origin before searching for the marker.
                if (step == 0 && atMax && predictedOffsetCells is { } offset)
                {
                    var (xMs, yMs) = PredictPan(offset, is2K);
                    if (xMs != 0 || yMs != 0)
                    {
                        if (!PanBothAxes(xMs, yMs, ct, out abortReason))
                            return (Fail($"定位中断（{abortReason}）", totalSw, panSteps), lastFrame, lastResult);
                        panSteps++;
                        continue;
                    }
                }

                var locResult = MapPlayerLocator.Locate(
                    frame,
                    normalizedTarget,
                    _ocrEngine,
                    applyHudMask: true,
                    nameplateColor: nameplateColor,
                    allowNameplateOnlyFallback: allowNameplateOnlyFallback,
                    allowGlobalOrangeFallback: !atMax, knownPlate: atMax ? _knownPlate : null);
                // The map chrome can precede the player label during fade-in. Poll only
                // while missing; reuse the ready capture for registration and skip the
                // much slower NotFound recovery/pan path for this bounded startup race.
                var readyTimer = Stopwatch.StartNew();
                // Consecutive opens at a HUD-covered or coastal edge location need an immediate pan, not a full fade wait.
                int readyBudgetMs = atMax && predictedOffsetCells.HasValue ? 0 : _previousOpenNeededSweep ? 120 : 800;
                while (step == 0 && locResult.State == MapPlayerLocateState.NotFound && readyTimer.ElapsedMilliseconds < readyBudgetMs)
                {
                    if (CheckAbort(ct, out abortReason))
                        return (Fail($"定位已中断（{abortReason}）", totalSw, panSteps), lastFrame, lastResult);
                    Thread.Sleep(40);
                    var readyFrame = CaptureOrNull(hwnd);
                    if (readyFrame is null) continue;
                    lastFrame.Dispose();
                    lastFrame = frame = readyFrame;
                    locResult = MapPlayerLocator.Locate(frame, normalizedTarget, _ocrEngine,
                        nameplateColor: nameplateColor,
                        allowNameplateOnlyFallback: allowNameplateOnlyFallback,
                        allowGlobalOrangeFallback: !atMax, knownPlate: atMax ? _knownPlate : null);
                }
                if (step == 0)
                {
                    _previousOpenNeededSweep = locResult.State == MapPlayerLocateState.NotFound;
                    if (_previousOpenNeededSweep) Step0NotFoundCount++;
                }
                lastResult = locResult;
                var primary = locResult.Primary;
                if (atMax && locResult.CandidatePlateCount == 1 && locResult.AllDetections.Count == 1 &&
                    primary?.OrangeArrow is { Confidence: >= .8 } &&
                    primary.NameplateBBox is { } plate && plate.Width >= 2 * plate.Height &&
                    plate.Left > 0 && plate.Right < frame.Width && (_knownPlate is null || !primary.OrangeArrow.IsBlurred))
                {
                    using var crop = new Mat(frame, plate);
                    _knownPlate = crop.ToBytes(".png");
                }

                _logger.LogInformation(
                    "[MapPlayerLocate] Step={Step} State={State} Plates={Plates} Dets={Dets} CV={CvMs:F1}ms OCR={OcrMs:F1}ms Pos={Pos} Name={Name} Blur={Blur} Src={Src}",
                    step,
                    locResult.State,
                    locResult.CandidatePlateCount,
                    locResult.AllDetections.Count,
                    locResult.CvTimeMs,
                    locResult.OcrTimeMs,
                    primary is not null ? $"({primary.PlayerPos.X:F0},{primary.PlayerPos.Y:F0})" : "-",
                    primary?.NameText ?? "-",
                    primary?.OrangeArrow?.IsBlurred ?? false,
                    primary?.Source ?? "-");

                // ---- CASE 1: IN_VIEW (Orange arrow or occluded-arrow nameplate fallback) ----
                if (locResult.State == MapPlayerLocateState.InView && primary is not null)
                {
                    sweeping = false;
                    notFoundRetries = 0;
                    lastOffScreenPanKey = null;

                    double nx = primary.PlayerPos.X / frame.Cols;
                    double ny = primary.PlayerPos.Y / frame.Rows;
                    double ex = nx - TargetCenterX;
                    double ey = ny - TargetCenterY;

                    bool arrowMissing = primary.OrangeArrow is null;
                    bool isBlurred = primary.OrangeArrow?.IsBlurred ?? false;

                    // Fast-path for mid-patrol PoseTracker reprobes: accept sharp unoccluded arrow anywhere
                    // inside the safe central viewport without burning extra pan latency.
                    // An OCR match to the learned player name
                    // provides the same reliable local identity as a blue nameplate.
                    bool ocrConfirmedTarget = !string.IsNullOrWhiteSpace(normalizedTarget) &&
                        !string.IsNullOrWhiteSpace(primary.NameText) &&
                        MapPlayerLocator.NameSimilarity(normalizedTarget, primary.NameText.Trim()) >= 0.60;
                    bool reliableIdentity = (NameplateProfile.For(nameplateColor).Distinctive && primary.BlueNameplatePixels >= 35 * Math.Pow(frame.Height / 1080.0, 2)) ||
                        ocrConfirmedTarget;
                    // At maximum zoom the marker remains legible further from the viewport center.
                    // Limit this shortcut to a unique plate/arrow pair, away from map chrome.
                    bool paired = atMax && primary.NameplateBBox.HasValue && !arrowMissing &&
                        (!isBlurred || (predictedOffsetCells.HasValue && nx is >= .24 and <= .76 && ny is >= .25 and <= .56)) &&
                        locResult.AllDetections.Count == 1 && nx is >= .12 and <= .88 && ny is >= .18 and <= .61;
                    double fastMinX = reliableIdentity ? 0.08 : 0.16;
                    double fastMaxX = reliableIdentity ? 0.925 : 0.84;
                    const double fastMinY = 0.20;
                    const double fastMaxY = 0.56;
                    bool inFastSafeInterior = fastAcceptSafeInterior &&
                        ((!arrowMissing && !isBlurred) || (reliableIdentity && (!arrowMissing || allowOccludedFastAccept))) &&
                        nx >= fastMinX && nx <= fastMaxX &&
                        // A clear label near the bottom HUD can still be several cells off due to projection.
                        ny >= fastMinY && ny <= fastMaxY;

                    double tolX = (isBlurred || arrowMissing) ? BlurTolX : paired ? .28 : ClearTolX;
                    double tolY = (isBlurred || arrowMissing) ? BlurTolY : ClearTolY;

                    string? keyH = ex > tolX && !stalled["D"] ? "D"
                        : ex < -tolX && !stalled["A"] ? "A"
                        : null;
                    string? keyV = ey > tolY && !stalled["S"] ? "S"
                        : ey < -tolY && !stalled["W"] ? "W"
                        : null;
                    if (fastAcceptSafeInterior &&
                        ((!arrowMissing && !isBlurred) || (reliableIdentity && (!arrowMissing || allowOccludedFastAccept))))
                    {
                        (keyH, keyV) = FilterFastSafePanAxes(nx, ny, fastMinX, fastMaxX, fastMinY, fastMaxY, keyH, keyV);
                    }

                    if ((fastAcceptSafeInterior && paired) || inFastSafeInterior || (keyH is null && keyV is null))
                    {
                        bool hitBoundary = stalled["W"] || stalled["S"] || stalled["A"] || stalled["D"];
                        string nameLabel = string.IsNullOrWhiteSpace(primary.NameText) ? "角色" : primary.NameText!;
                        string angle = primary.OrangeArrow is { } arrow ? $"{arrow.FacingAngleDeg:+0.0;-0.0}°" : "--";
                        double sharp = primary.OrangeArrow?.EdgeSharpness ?? 0.0;
                        string edgeNote = hitBoundary ? "（已贴近地图边界）" : "";
                        string blurNote = arrowMissing ? " [名牌保底]" : isBlurred ? " [边缘柔焦]" : "";
                        string doneMsg =
                            $"定位成功：{nameLabel} ({primary.PlayerPos.X:F0}, {primary.PlayerPos.Y:F0}) " +
                            $"归一化({nx:F3}, {ny:F3}) 朝向 {angle} 清晰度 {sharp:F1}{blurNote}{edgeNote} · " +
                            $"移动 {panSteps} 步 / {totalSw.Elapsed.TotalSeconds:F1}s";

                        Report(onProgress, doneMsg, locResult, frame, step);
                        return (new MapPlayerLocateSummary(
                            true,
                            MapPlayerLocateState.InView,
                            doneMsg,
                            primary,
                            panSteps,
                            totalSw.Elapsed.TotalSeconds,
                            hitBoundary), lastFrame, locResult);
                    }

                    // Pick axis to pull player into sharp central region (and uncover arrows clipped near bottom HUD).
                    string chosenKey = ChoosePanAxis(keyH, keyV, Math.Abs(ex), Math.Abs(ey), lastPanAxis);
                    double axisErr = (chosenKey is "A" or "D") ? Math.Abs(ex) : Math.Abs(ey);
                    double axisMs = atMax ? (chosenKey is "A" or "D" ? 640 : 400) : 340;
                    int holdMs = (int)Math.Round(Math.Clamp(axisErr * axisMs * resMul, 65.0 * resMul, 240.0 * resMul));
                    lastPanAxis = (chosenKey is "A" or "D") ? "H" : "V";

                    string stateDesc = arrowMissing ? "名牌贴边，居中拉出箭头" : isBlurred ? "边缘模糊，居中拉清" : "已入镜，微调居中";
                    Report(
                        onProgress,
                        $"{stateDesc}：按 {chosenKey} ({holdMs}ms) · 当前({primary.PlayerPos.X:F0},{primary.PlayerPos.Y:F0}) [F12 急停]",
                        locResult,
                        frame,
                        step);

                    if (!ExecutePanAndUpdateStall(hwnd, frame, chosenKey, holdMs, stalled, stallHits, ct, out string? panAbort, out _, out pendingFrame))
                        return (Fail($"定位中断（{panAbort}）", totalSw, panSteps), lastFrame, lastResult);

                    recoverMarker = atMax ? (chosenKey, holdMs, ny) : null;
                    panSteps++;
                    continue;
                }

                // ---- CASE 2: OFF_SCREEN (Nameplate + White arrow) ----
                if (locResult.State == MapPlayerLocateState.OffScreen && primary is not null && primary.WhiteArrow is not null)
                {
                    recoverMarker = null;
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
                            return (new MapPlayerLocateSummary(false, MapPlayerLocateState.OffScreen, msg, primary, panSteps, totalSw.Elapsed.TotalSeconds, true), lastFrame, locResult);
                        }
                        ResetAllStalls(stalled, stallHits);
                        continue;
                    }

                    string chosenKey = ChoosePanAxis(keyH, keyV, Math.Abs(pullX), Math.Abs(pullY), lastPanAxis);
                    int holdMs = (int)Math.Round(200.0 * resMul);
                    lastPanAxis = (chosenKey is "A" or "D") ? "H" : "V";
                    lastOffScreenPanKey = chosenKey;

                    string nameTag = string.IsNullOrWhiteSpace(primary.NameText) ? "角色" : primary.NameText!;
                    Report(
                        onProgress,
                        $"视野外追踪 {nameTag}（白箭头 {wa.CardinalDirection}，边缘位置 {nx:P0},{ny:P0}）→ 按 {chosenKey} ({holdMs}ms) [F12 急停]",
                        locResult,
                        frame,
                        step);

                    if (!ExecutePanAndUpdateStall(hwnd, frame, chosenKey, holdMs, stalled, stallHits, ct, out string? panAbort, out bool moved, out pendingFrame))
                        return (Fail($"定位中断（{panAbort}）", totalSw, panSteps), lastFrame, lastResult);

                    if (moved) offScreenStallResets = 0;
                    panSteps++;
                    continue;
                }

                // ---- CASE 3: NOT_FOUND (Occluded behind bottom-left 友邻/设施/房屋 bar or off current viewport) ----
                notFoundRetries++;
                string sweepKey;
                int sweepHoldMs = (int)Math.Round(300.0 * resMul);
                if (notFoundRetries == 1)
                    unhideOrder = BuildUnhideSweepOrder(preferredSweepKey, secondarySweepKey, lastOffScreenPanKey);

                if (recoverMarker is { } last)
                {
                    // A full sweep here can return to the exact same clipped marker forever.
                    if (last.Key is "A" or "D")
                    {
                        sweepKey = last.Y < TargetCenterY ? "W" : "S";
                        sweepHoldMs = (int)Math.Round(65 * resMul);
                    }
                    else
                    {
                        sweepKey = last.Key == "W" ? "S" : "W";
                        sweepHoldMs = Math.Max(25, last.HoldMs / 2);
                    }
                    recoverMarker = null;
                }
                else if (lastOffScreenPanKey == "W" && !stalled["S"])
                {
                    // Previous northward OffScreen pan from the top edge overshot behind the bottom HUD; step halfway back with S.
                    sweepKey = "S";
                    sweepHoldMs = (int)Math.Round(110.0 * resMul);
                    lastOffScreenPanKey = null;
                    Report(onProgress, $"视野外平移越过视野，半步回拉 S ({sweepHoldMs}ms)...", locResult, frame, step);
                }
                else if (lastOffScreenPanKey == "S" && !stalled["S"])
                {
                    // Previous southward OffScreen pan moved the player from the bottom edge INTO the bottom-left HUD; keep panning S to clear it.
                    sweepKey = "S";
                    sweepHoldMs = (int)Math.Round(240.0 * resMul);
                    lastOffScreenPanKey = null;
                    Report(onProgress, $"角色进入底栏遮挡区，继续向下平移 S ({sweepHoldMs}ms) 拉出...", locResult, frame, step);
                }
                else
                {
                    lastOffScreenPanKey = null;
                    if (!sweeping && notFoundRetries >= 1 && notFoundRetries <= unhideOrder.Length && !stalled[unhideOrder[notFoundRetries - 1]])
                    {
                        sweepKey = unhideOrder[notFoundRetries - 1];
                        Report(onProgress, $"未检测到角色，按预测方向 {sweepKey} 平移拉出...", locResult, frame, step);
                    }
                    else if (!sweeping && notFoundRetries == 1 && !stalled["S"])
                    {
                        // Step 1: Pan south (S) to pull indicators up from behind bottom 友邻/设施/房屋 bar & villager dock.
                        sweepKey = "S";
                        Report(onProgress, "未检测到角色（可能被左下角友邻栏/底栏遮挡），先向下平移 S 拉出...", locResult, frame, step);
                    }
                    else if (!sweeping && notFoundRetries == 2 && !stalled["A"])
                    {
                        // Step 2: Pan west (A) to shift bottom-left 友邻/设施/房屋 corner RIGHT into unobstructed map area
                        // (critical when S already hit the south scroll boundary while player is on the SW beach!).
                        sweepKey = "A";
                        Report(onProgress, "仍可能被左下角页签遮挡，向左平移 A 将左下区域移入视野中央...", locResult, frame, step);
                    }
                    else if (!sweeping && notFoundRetries == 3 && !stalled["W"])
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
                        else if (!stalled["S"])
                        {
                            sweepKey = "S";
                            sweepGoingRight = !sweepGoingRight;
                        }
                        else if (!stalled["W"])
                        {
                            sweepKey = "W";
                            sweepGoingRight = !sweepGoingRight;
                        }
                        else
                        {
                            string msg = "已完成地图遍历，仍未找到目标角色（请确认角色名或地图缩放状态）。";
                            Report(onProgress, msg, locResult, frame, step);
                            return (new MapPlayerLocateSummary(false, MapPlayerLocateState.NotFound, msg, null, panSteps, totalSw.Elapsed.TotalSeconds, true), lastFrame, locResult);
                        }

                        Report(onProgress, $"全局遍历搜寻角色（第 {sweepSteps} 步）→ 按 {sweepKey} [F12 急停]", locResult, frame, step);
                    }
                }

                if (!ExecutePanAndUpdateStall(hwnd, frame, sweepKey, sweepHoldMs, stalled, stallHits, ct, out string? sweepAbort, out _, out pendingFrame))
                    return (Fail($"定位中断（{sweepAbort}）", totalSw, panSteps), lastFrame, lastResult);

                panSteps++;
            }

            return (Fail($"达到最大移动步数上限（{MaxLocateSteps} 步），未能完成居中锁定。", totalSw, panSteps), lastFrame, lastResult);
            }
            finally
            {
                pendingFrame?.Dispose();
            }
        }
        finally
        {
            HardwareInputSimulator.ReleaseOwnedKeys(_inputOwner);
        }
    }

    internal static bool IsMaximumZoom(double? fraction) => fraction is >= .95 and <= 1;

    private Mat? SeekMaximumZoom(IntPtr hwnd, CancellationToken ct)
    {
        var window = new LiveMapWindowAdapter(_processDetector);
        var input = new LiveMapInputAdapter(_processDetector, _logger);
        int clicks = 0;
        double? initial = null;
        int budget = new MapScannerOptions().TargetZoomClicks + 2;
        for (int attempt = 0; attempt <= budget; attempt++)
        {
            if (CheckAbort(ct, out _)) return null;
            var frame = CaptureOrNull(hwnd);
            if (frame is null) return null;
            bool keep = false;
            try
            {
                if (!IsMapOpen(frame)) return null;
                double? zoom = IslandNavigationContext.EstimateMapZoomFraction(frame);
                initial ??= zoom;
                if (IsMaximumZoom(zoom) || attempt == budget)
                {
                    _logger.LogInformation("[MapPlayerLocate] ZoomBefore={Before:F3} ZoomAfter={After:F3} Clicks={Clicks}",
                        initial, zoom, clicks);
                    if (!IsMaximumZoom(zoom)) return null;
                    keep = true;
                    return frame;
                }
                // A fade-in or an unknown layout must never trigger a blind click.
                if (zoom.HasValue && window.TryFindWindow(out var rect) && rect.Width > 0 && rect.Height > 0)
                {
                    // The first click after opening can be consumed by mouse-mode activation.
                    var target = clicks < 2 ? _uiConfig.ZoomTrackTop : _uiConfig.ZoomPlusClick;
                    input.ClickNormalizedAsync(rect, target, 25, ct).GetAwaiter().GetResult();
                    clicks++;
                    ZoomClicks++;
                }
                SleepGuarded(55, ct);
            }
            finally { if (!keep) frame.Dispose(); }
        }
        return null;
    }

    internal static (int X, int Y) PredictPan(Point2d offset, bool is2K)
    {
        // Maximum zoom pans about 200 cells/s at 1440p. Leave the final correction to vision.
        int Hold(double cells, double deadband) => !double.IsFinite(cells) || Math.Abs(cells) < deadband
            ? 0 : (int)Math.Clamp(Math.Round(cells * (is2K ? 4.9 : 7.1)), -850, 850);
        return (Hold(offset.X, 16), Hold(offset.Y + 3, 6));
    }

    private bool PanBothAxes(int xMs, int yMs, CancellationToken ct, out string? reason)
    {
        string x = xMs < 0 ? "A" : "D", y = yMs < 0 ? "W" : "S";
        bool horizontal = false, vertical = false;
        if (CheckAbort(ct, out reason)) return false;
        try
        {
            horizontal = xMs != 0 && AutomationInputHelper.TryKeyDown(_processDetector, _inputOwner, x);
            vertical = yMs != 0 && AutomationInputHelper.TryKeyDown(_processDetector, _inputOwner, y);
            if ((xMs != 0 && !horizontal) || (yMs != 0 && !vertical))
            {
                reason = "无法发送地图平移按键";
                return false;
            }
            var timer = Stopwatch.StartNew();
            while (horizontal || vertical)
            {
                if (CheckAbort(ct, out reason)) return false;
                if (horizontal && timer.ElapsedMilliseconds >= Math.Abs(xMs))
                {
                    AutomationInputHelper.KeyUpSafe(_inputOwner, x);
                    horizontal = false;
                }
                if (vertical && timer.ElapsedMilliseconds >= Math.Abs(yMs))
                {
                    AutomationInputHelper.KeyUpSafe(_inputOwner, y);
                    vertical = false;
                }
                if (horizontal || vertical) Thread.Sleep(5);
            }
            SleepGuarded(PostPanSettleMs, ct);
            _logger.LogInformation("[MapPlayerLocate] PredictedPan Xms={X} Yms={Y}", xMs, yMs);
            return !CheckAbort(ct, out reason);
        }
        finally
        {
            if (horizontal) AutomationInputHelper.KeyUpSafe(_inputOwner, x);
            if (vertical) AutomationInputHelper.KeyUpSafe(_inputOwner, y);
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
        out bool moved,
        out Mat? capturedAfterPan)
    {
        moved = false;
        capturedAfterPan = null;
        var panTimer = Stopwatch.StartNew();
        if (!HoldKeyGuarded(key, holdMs, ct, out abortReason))
            return false;
        double holdSeconds = panTimer.Elapsed.TotalSeconds;

        SleepGuarded(PostPanSettleMs, ct);
        if (CheckAbort(ct, out abortReason))
            return false;

        var currFrame = CaptureOrNull(hwnd);
        if (currFrame is null)
            return true;

        try
        {
            using var prevCrop = MapUiInspector.CropSafeMap(prevFrame, _uiConfig);
            using var currCrop = MapUiInspector.CropSafeMap(currFrame, _uiConfig);
            bool isStalled = MapUiInspector.IsStalled(prevCrop, currCrop, StallMadThreshold);

            if (isStalled)
            {
                stallHits[key]++;
                if (stallHits[key] >= 2 || holdMs >= 70)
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

            capturedAfterPan = currFrame;
            currFrame = null;
            _logger.LogInformation("[MapPlayerLocate] PanTiming Key={Key} HoldSeconds={Hold:F3} WallSeconds={Wall:F3} Moved={Moved}",
                key, holdSeconds, panTimer.Elapsed.TotalSeconds, moved);
            return true;
        }
        finally
        {
            currFrame?.Dispose();
        }
    }

    internal static (string? KeyH, string? KeyV) FilterFastSafePanAxes(
        double nx, double ny,
        double fastMinX, double fastMaxX,
        double fastMinY, double fastMaxY,
        string? keyH, string? keyV)
    {
        bool xOk = nx >= fastMinX && nx <= fastMaxX;
        bool yOk = ny >= fastMinY && ny <= fastMaxY;
        if (xOk && !yOk && keyV is not null)
            return (null, keyV);
        if (yOk && !xOk && keyH is not null)
            return (keyH, null);
        return (keyH, keyV);
    }

    internal static string[] BuildUnhideSweepOrder(string? preferredKey, string? secondaryKey, string? lastPan = null)
    {
        var order = new List<string>(4);
        void TryAdd(string? k)
        {
            if (k is "W" or "A" or "S" or "D" && !order.Contains(k))
                order.Add(k);
        }
        // Repeating a horizontal edge pan can push the atlas crop out over open sea.
        if (lastPan is "A" or "D" && preferredKey == lastPan)
            TryAdd(secondaryKey is "W" or "S" ? secondaryKey : "S");
        TryAdd(preferredKey);
        TryAdd(secondaryKey);
        TryAdd("S");
        TryAdd("A");
        TryAdd("W");
        TryAdd("D");
        return order.ToArray();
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

    private bool WaitForMapOpen(IntPtr hwnd, CancellationToken ct, out string? abortReason)
    {
        var wait = Stopwatch.StartNew();
        while (wait.ElapsedMilliseconds < MapOpenTimeoutMs)
        {
            if (CheckAbort(ct, out abortReason)) return false;
            using var frame = CaptureOrNull(hwnd);
            if (frame is not null && IsMapOpen(frame))
                return !CheckAbort(ct, out abortReason);
            SleepGuarded(150, ct);
        }
        CheckAbort(ct, out abortReason);
        return false;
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

    private Mat? CaptureOrNull(IntPtr hwnd)
    {
        var captureTimer = Stopwatch.StartNew();
        for (int attempt = 0; attempt < 6; attempt++)
        {
            var frame = AutomationFrameHelper.CaptureClientFrame(hwnd, out _, allowScreenFallback: true);
            if (frame is not null && !frame.Empty())
            {
                _logger.LogInformation("[MapPlayerLocate] CaptureSeconds={Seconds:F3} Attempts={Attempts}", captureTimer.Elapsed.TotalSeconds, attempt + 1);
                return frame;
            }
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
