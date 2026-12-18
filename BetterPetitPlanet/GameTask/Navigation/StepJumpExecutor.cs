using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.Common;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.GameTask.Navigation;

/// <summary>
/// L1 0.6m terrace step jump primitive (up-jump +0.6m &amp; down-jump -0.6m).
/// Physics calibrated from MOTION_SPEEDS.md §4:
/// - Petit Planet has no free-standing jump; Space only triggers at terrace rims when JumpPromptDetector lights up.
/// - Jump duration is ~0.93-0.95s across 8 animation stages with fixed ~1.5m (2.5 cells) horizontal travel.
/// - Verifies forward cross-seam progress via M-map reprobe, supports bounded half-cell retreat + retry (max 3),
///   and optional post-landing pullback when landing on narrow ledges.
/// </summary>
public sealed class StepJumpExecutor
{
    private const int ApproachPollMs = 30;
    private const int PreSpaceDirLeadMs = 65;
    private const int SpaceHoldMs = 55;
    private const int PostSpaceDirHoldMs = 225; // Total dir hold ~345ms (~300ms effective after Space)
    private const int LandingSettleMs = 980;
    private const int HalfCellRetreatMs = 135;
    private const int OvershootPullbackMs = 115;
    private const double MinCrossedCells = 0.95;

    private readonly GameProcessDetector _processDetector;
    private readonly InputOwner _inputOwner;
    private readonly PoseTracker _poseTracker;
    private readonly CameraServo _cameraServo;
    private readonly VectorMover _vectorMover;
    private readonly IslandNavigationContext? _islandContext;
    private readonly ILogger _logger;

    public StepJumpExecutor(
        GameProcessDetector processDetector,
        InputOwner inputOwner,
        PoseTracker poseTracker,
        CameraServo cameraServo,
        VectorMover vectorMover,
        ILogger logger,
        IslandNavigationContext? islandContext = null)
    {
        _processDetector = processDetector ?? throw new ArgumentNullException(nameof(processDetector));
        _inputOwner = inputOwner ?? throw new ArgumentNullException(nameof(inputOwner));
        _poseTracker = poseTracker ?? throw new ArgumentNullException(nameof(poseTracker));
        _cameraServo = cameraServo ?? throw new ArgumentNullException(nameof(cameraServo));
        _vectorMover = vectorMover ?? throw new ArgumentNullException(nameof(vectorMover));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _islandContext = islandContext;
    }

    /// <summary>
    /// Approaches a 0.6m terrace edge along edgeNormalYawDeg until the yellow Space prompt appears,
    /// executes the context jump, waits 980ms for landing recovery, and verifies cross-edge displacement via M-map.
    /// </summary>
    public async Task<JumpStepResult> ExecuteStepJumpAsync(
        double edgeNormalYawDeg,
        double maxApproachCells = 4.5,
        int maxAttempts = 3,
        double? expectedElevationDeltaM = null,
        double? maxLandingForwardCells = null,
        string? targetPlayerName = null,
        NavDiagnosticSession? sharedDiagnostics = null,
        Action<NavLabPreviewEvent>? onPreview = null,
        CancellationToken ct = default)
    {
        IntPtr hwnd = _processDetector.FindMainWindowHandle();
        if (hwnd == IntPtr.Zero)
            return Fail("未检测到《星布谷地》游戏窗口。");
        if (!EnsureGameForeground(ct))
            return Fail("无法将《星布谷地》切换至前台或已触发急停。");

        double normalYaw = NavigationMath.NormalizeDeg360(edgeNormalYawDeg);
        var (normDCol, normDRow) = NavigationMath.WorldYawToUnitVector(normalYaw);
        int clampedAttempts = Math.Clamp(maxAttempts, 1, 3);
        double clampedApproachCells = Math.Clamp(maxApproachCells, 0.5, 16.0);
        var diag = sharedDiagnostics ?? NavDiagnosticSession.Create("step_jump");
        bool sawAnyPrompt = false;

        try
        {
            if (!await _poseTracker.EnsureWorldScreenAsync(hwnd, ct).ConfigureAwait(false))
                return Fail("当前仍停留在 M 大地图界面且未能关闭回到 3D 世界。", diag.DirectoryPath);

            // 1. Anchor initial M-map reference before approaching the step edge.
            // Always center the marker before measuring height at a narrow elevation seam.
            {
                bool stale = !_poseTracker.IsPoseFresh(TimeSpan.FromSeconds(3));
                onPreview?.Invoke(new NavLabPreviewEvent(
                    $"台阶跳准备：正在同步起点 M 图位姿（法向 {NavigationMath.FormatCompassLabel(normalYaw)}）...",
                    null, null));

                if (stale && !_poseTracker.Current.IsAnchored)
                    await TapKeySafeAsync("W", 55, ct).ConfigureAwait(false);

                var preObs = await _poseTracker.ReprobeViaMapAsync(
                    targetPlayerName: targetPlayerName,
                    assumeZeroBodyOffset: stale && !_poseTracker.Current.IsAnchored,
                    preserveCameraYaw: _poseTracker.Current.IsAnchored,
                    closeMapAfter: true,
                    diagnostics: diag,
                    onPreview: onPreview,
                    ct: ct, centerPlayerForElevation: true).ConfigureAwait(false);
                if (!preObs.Succeeded)
                    return Fail($"起跳前 M 图重锚失败：{preObs.Message}", diag.DirectoryPath);
            }

            double anchorCol = _poseTracker.Current.GridCol;
            double anchorRow = _poseTracker.Current.GridRow;
            double anchorElevation = _poseTracker.Current.ElevationM;
            MapScanner.Navigation.GridCell? expectedLanding = null;

            // Cache terrain pre-check: refuse to walk blindly off/into a >= 1.0m multi-tier cliff or water!
            if (_islandContext?.IsLoaded == true && _poseTracker.Current.IsCacheRegistered)
            {
                var ahead = _islandContext.InspectStepAhead(
                    _poseTracker.Current.NearestCell,
                    normalYaw,
                    (int)Math.Ceiling(clampedApproachCells));
                _logger.LogInformation("[StepJump] 缓存地形预检: {Summary}", ahead.Summary);
                expectedLanding = ahead.JumpTo;
                if (ahead.IsUnjumpableCliff || ahead.IsBlockedByObstacleOrWater)
                {
                    string guardMsg = $"已提前停止跳跃：{ahead.Summary} · OWNED_KEYS={HardwareInputSimulator.GetOwnedKeys().Count}";
                    _logger.LogWarning("[StepJump] {Message}", guardMsg);
                    onPreview?.Invoke(new NavLabPreviewEvent(guardMsg, null, null));
                    return Fail(guardMsg, diag.DirectoryPath, sawAnyPrompt, 0);
                }
            }

            for (int attempt = 1; attempt <= clampedAttempts; attempt++)
            {
                CheckAbort(ct);

                // 2. Align facing dead-on along edgeNormalYawDeg (micro-nudges camera <= 22.5 deg so 8-way key is exact).
                var faceRes = await _vectorMover.FaceWorldYawAsync(
                    targetWorldYawDeg: normalYaw,
                    pulseMs: 60,
                    verifyWithMap: false,
                    targetPlayerName: targetPlayerName,
                    onPreview: null,
                    ct: ct).ConfigureAwait(false);
                if (!faceRes.Succeeded)
                    return Fail($"起跳朝向对齐失败：{faceRes.Message}", diag.DirectoryPath, sawAnyPrompt, attempt);

                double camYaw = _poseTracker.Current.CameraYawDeg;
                double relDeg = NavigationMath.WrapDeg180(normalYaw - camYaw);
                var (fwdKeys, exactKeyOffset) = VectorMoveModulator.Quantize8Way(relDeg);
                var (revKeys, _) = VectorMoveModulator.Quantize8Way(NavigationMath.WrapDeg180(relDeg + 180.0));
                string keyLabel = string.Join("+", fwdKeys);

                // 3. Approach the step rim until yellow Space jump prompt lights up.
                double retryApproachCap = sawAnyPrompt ? 2.5 : 5.0;
                int maxApproachMs = StepCalibrationProfile.Default.ComputeDurationMs(
                    attempt == 1 ? clampedApproachCells : Math.Min(retryApproachCap, clampedApproachCells),
                    LabMoveMode.Walk);

                onPreview?.Invoke(new NavLabPreviewEvent(
                    $"台阶跳第 {attempt}/{clampedAttempts} 次：沿 {NavigationMath.FormatCompassLabel(normalYaw)} ({keyLabel}) 贴近台阶并检测 Space 提示...",
                    null, null));

                var approach = ApproachUntilJumpPrompt(hwnd, fwdKeys, maxApproachMs, diag, attempt, ct);
                if (approach.Aborted)
                    return Fail($"贴近台阶中断：{approach.AbortReason}", diag.DirectoryPath, sawAnyPrompt, attempt, aborted: true);

                sawAnyPrompt |= approach.PromptDetected;
                if (!approach.PromptDetected)
                {
                    // One gentle slow-walk nudge against the rim in case walk momentum stopped 10cm short.
                    var nudge = ApproachUntilJumpPrompt(hwnd, fwdKeys, 320, diag, attempt, ct, holdCtrlSlowWalk: true);
                    if (nudge.Aborted)
                        return Fail($"慢走贴边中断：{nudge.AbortReason}", diag.DirectoryPath, sawAnyPrompt, attempt, aborted: true);
                    sawAnyPrompt |= nudge.PromptDetected;
                }

                // 4. Execute directional hold + Space context jump!
                onPreview?.Invoke(new NavLabPreviewEvent(
                    $"触发跳跃（第 {attempt} 次，提示={(sawAnyPrompt ? "已亮起" : "盲跳试探")}）：按住 {keyLabel} + Space 并等待落地恢复...",
                    null, null));

                if (!PerformJumpKeySequence(fwdKeys, ct))
                    return Fail("跳跃按键序列被中断（失焦或触发 F12 急停）。", diag.DirectoryPath, sawAnyPrompt, attempt, aborted: true);

                // Wait full 980ms landing + recovery animation curve (MOTION_SPEEDS.md §4.3: 0.93-0.95s).
                await DelayGuardedAsync(LandingSettleMs, ct).ConfigureAwait(false);

                using (var landedWorld = AutomationFrameHelper.CaptureClientFrame(hwnd, out _))
                {
                    diag.SaveFrame(landedWorld, $"attempt{attempt}_landed_world");
                }

                // 5. Reprobe M-map to confirm actual cross-seam forward travel.
                // If the landing ledge temporarily hides both arrow and nameplate AFTER a visually-detected Space prompt
                // jump, fall back gracefully to simulated dead-reckoning (~2.4 cells) instead of aborting mid-climb.
                _poseTracker.PredictAfterFaceTurn(exactKeyOffset);
                var postObs = await _poseTracker.ReprobeViaMapAsync(
                    targetPlayerName: targetPlayerName,
                    assumeZeroBodyOffset: false,
                    preserveCameraYaw: true,
                    closeMapAfter: true,
                    diagnostics: diag,
                    onPreview: onPreview,
                    ct: ct, centerPlayerForElevation: true).ConfigureAwait(false);

                double forwardCells;
                double stepDCol;
                double stepDRow;
                if (postObs.Succeeded)
                {
                    double netDCol = _poseTracker.Current.GridCol - anchorCol;
                    double netDRow = _poseTracker.Current.GridRow - anchorRow;
                    stepDCol = postObs.MeasuredDeltaCol ?? netDCol;
                    stepDRow = postObs.MeasuredDeltaRow ?? netDRow;
                    forwardCells = stepDCol * normDCol + stepDRow * normDRow;
                }
                else if (sawAnyPrompt)
                {
                    // Confirmed Space prompt triggered jump; use calibrated jump physics (~2.4 cells = 1.44m) when M-map is occluded.
                    forwardCells = 2.4;
                    stepDCol = normDCol * forwardCells;
                    stepDRow = normDRow * forwardCells;
                    _poseTracker.PredictAfterMove(normalYaw, forwardCells * NavigationMath.MetersPerCell, exactKeyOffset);
                    _logger.LogWarning(
                        "[StepJump] 落地后 M 图暂时遮挡 ({Msg})，但 Space 提示已检出起跳，按航位推算前进 ~{Fwd:F1} 格继续。",
                        postObs.Message, forwardCells);
                }
                else
                {
                    return Fail($"落地后 M 图复核失败：{postObs.Message}", diag.DirectoryPath, sawAnyPrompt, attempt);
                }

                _logger.LogInformation(
                    "[StepJump] Attempt={Attempt} Prompt={Prompt} ForwardCells={Fwd:F2} StepDelta=({Dc:+0.00;-0.00},{Dr:+0.00;-0.00})",
                    attempt, sawAnyPrompt, forwardCells, stepDCol, stepDRow);

                if (forwardCells >= MinCrossedCells)
                {
                    // A measured cache height is ground truth; never add the expected
                    // delta on top of it or call a flat-ground stride a verified jump.
                    if (expectedElevationDeltaM.HasValue &&
                        (!postObs.RegisteredElevationM.HasValue ||
                         !LandingElevationMatches(anchorElevation, postObs.RegisteredElevationM.Value, expectedElevationDeltaM.Value)))
                    {
                        var currentCell = _poseTracker.Current.NearestCell;
                        var landingCell = expectedLanding ?? new MapScanner.Navigation.GridCell(
                            currentCell.Col + (int)Math.Round(normDCol), currentCell.Row + (int)Math.Round(normDRow));
                        var topology = _islandContext?.Map?.Topology;
                        // A raster cell can straddle the ledge. Recover at most one
                        // cell onto a cache-confirmed ground continuation, never blind.
                        double recoveryCells = double.Hypot(landingCell.Col - _poseTracker.Current.GridCol,
                            landingCell.Row - _poseTracker.Current.GridRow);
                        bool canRecover = sawAnyPrompt && expectedLanding.HasValue && recoveryCells <= 1.5 &&
                            (landingCell.Col - currentCell.Col) * normDCol + (landingCell.Row - currentCell.Row) * normDRow >= 0 &&
                            topology?.GetCell(landingCell) is { } landing &&
                            _islandContext!.Map!.Perception?.HardColliders[landingCell.Row, landingCell.Col] != true &&
                            _islandContext.Map.Perception?.InlandWater[landingCell.Row, landingCell.Col] != true &&
                            LandingElevationMatches(anchorElevation, landing.HeightMeters, expectedElevationDeltaM.Value);
                        if (canRecover)
                        {
                            _logger.LogInformation("[StepJump] Recovering landing onto confirmed ground continuation.");
                            var recovery = await _vectorMover.WalkAlongWorldYawAsync(normalYaw, Math.Max(1, recoveryCells) * NavigationMath.MetersPerCell,
                                enableLowFreqReprobe: false, verifyEndpointWithMap: false, ct: ct).ConfigureAwait(false);
                            if (!recovery.Aborted)
                                postObs = await _poseTracker.ReprobeViaMapAsync(preserveCameraYaw: true, diagnostics: diag, ct: ct, centerPlayerForElevation: true).ConfigureAwait(false);
                        }
                        diag.SaveJson("landing_elevation_verification.json", new
                        { StartElevationM = anchorElevation, ExpectedDeltaM = expectedElevationDeltaM,
                            MeasuredElevationM = postObs.RegisteredElevationM, RecoveryAttempted = canRecover });
                        if (!postObs.RegisteredElevationM.HasValue ||
                            !LandingElevationMatches(anchorElevation, postObs.RegisteredElevationM.Value, expectedElevationDeltaM.Value))
                            return Fail("落地高程未确认预期台阶变化，停止后续跨层移动。", diag.DirectoryPath, sawAnyPrompt, attempt);
                    }

                    // Optional post-landing micro-pullback when landing onto a narrow ledge.
                    if (maxLandingForwardCells.HasValue && forwardCells > maxLandingForwardCells.Value + 0.55)
                    {
                        await HoldKeysBriefAsync(revKeys, OvershootPullbackMs, ct).ConfigureAwait(false);
                        _poseTracker.PredictAfterMove(
                            NavigationMath.NormalizeDeg360(normalYaw + 180.0),
                            0.30,
                            NavigationMath.WrapDeg180(exactKeyOffset + 180.0));
                    }

                    int owned = HardwareInputSimulator.GetOwnedKeys().Count;
                    string elevNote = expectedElevationDeltaM.HasValue
                        ? $" · 估计高度 {_poseTracker.Current.ElevationM:+0.0;-0.0;0.0}m"
                        : "";
                    string okMsg =
                        $"0.6m 台阶跳跃成功（第 {attempt} 次）：沿 {NavigationMath.FormatCompassLabel(normalYaw)} 跨台推进 {forwardCells:F2} 格 · " +
                        $"Space提示={(sawAnyPrompt ? "已检出" : "边缘触发")}{elevNote} · OWNED_KEYS={owned}";

                    diag.SaveJson("step_jump_result.json", new
                    {
                        Succeeded = true,
                        AttemptsUsed = attempt,
                        EdgeNormalYawDeg = normalYaw,
                        SawJumpPrompt = sawAnyPrompt,
                        ForwardProgressCells = Math.Round(forwardCells, 3),
                        EstimatedElevationM = _poseTracker.Current.ElevationM,
                        StartElevationM = anchorElevation,
                        MeasuredElevationM = postObs.RegisteredElevationM,
                        MeasuredDeltaM = postObs.RegisteredElevationM - anchorElevation,
                        ExpectedDeltaM = expectedElevationDeltaM,
                        OwnedKeysAfterExit = owned
                    });

                    _logger.LogInformation("[StepJump] {Message}", okMsg);
                    onPreview?.Invoke(new NavLabPreviewEvent(okMsg, null, null));

                    return new JumpStepResult(
                        Succeeded: true,
                        Aborted: false,
                        SawJumpPrompt: sawAnyPrompt,
                        AttemptsUsed: attempt,
                        ForwardProgressCells: forwardCells,
                        Message: okMsg,
                        DiagnosticDir: diag.DirectoryPath,
                        OwnedKeysCount: owned);
                }

                // Did not cross the step: retreat half a cell before retrying so the approach trigger resets cleanly.
                anchorCol = _poseTracker.Current.GridCol;
                anchorRow = _poseTracker.Current.GridRow;
                if (attempt < clampedAttempts)
                {
                    onPreview?.Invoke(new NavLabPreviewEvent(
                        $"第 {attempt} 次未过台（推进 {forwardCells:F2} 格），后退半格重新贴边重试...",
                        null, null));
                    await HoldKeysBriefAsync(revKeys, HalfCellRetreatMs, ct).ConfigureAwait(false);
                    await DelayGuardedAsync(140, ct).ConfigureAwait(false);
                }
            }

            int finalOwned = HardwareInputSimulator.GetOwnedKeys().Count;
            string failMsg =
                $"0.6m 台阶跳跃未过台（已重试 {clampedAttempts} 次，Space提示={(sawAnyPrompt ? "曾亮起" : "未亮起")}）· " +
                $"请确认前方 {clampedApproachCells:0.#} 格内存在单层 0.6m 可跳台阶而非 1.2m 双层悬崖 · OWNED_KEYS={finalOwned}";
            diag.SaveJson("step_jump_result.json", new
            {
                Succeeded = false,
                AttemptsUsed = clampedAttempts,
                EdgeNormalYawDeg = normalYaw,
                SawJumpPrompt = sawAnyPrompt,
                OwnedKeysAfterExit = finalOwned
            });
            _logger.LogWarning("[StepJump] {Message}", failMsg);
            onPreview?.Invoke(new NavLabPreviewEvent(failMsg, null, null));

            return new JumpStepResult(
                Succeeded: false,
                Aborted: false,
                SawJumpPrompt: sawAnyPrompt,
                AttemptsUsed: clampedAttempts,
                ForwardProgressCells: null,
                Message: failMsg,
                DiagnosticDir: diag.DirectoryPath,
                OwnedKeysCount: finalOwned);
        }
        catch (OperationCanceledException)
        {
            return Fail("台阶跳跃已取消或触发 F12 急停。", diag.DirectoryPath, sawAnyPrompt, aborted: true);
        }
        finally
        {
            HardwareInputSimulator.ReleaseOwnedKeys(_inputOwner);
        }
    }

    public static bool LandingElevationMatches(double startM, double landingM, double expectedDeltaM) =>
        double.IsFinite(startM) && double.IsFinite(landingM) && double.IsFinite(expectedDeltaM) &&
        Math.Abs((landingM - startM) - expectedDeltaM) <= 0.20;

    /// <summary>
    /// Climbs or descends multiple consecutive 0.6m terrace tiers along climbWorldYawDeg,
    /// walking across intermediate flat terraces (up to maxApproachCellsPerTier) and verifying each landing.
    /// </summary>
    public async Task<MultiJumpResult> ExecuteMultiStepClimbAsync(
        double climbWorldYawDeg,
        int stepCount = 2,
        double maxApproachCellsPerTier = 10.0,
        string? targetPlayerName = null,
        Action<NavLabPreviewEvent>? onPreview = null,
        CancellationToken ct = default)
    {
        int targetSteps = Math.Clamp(stepCount, 1, 6);
        double normalYaw = NavigationMath.NormalizeDeg360(climbWorldYawDeg);
        var diag = NavDiagnosticSession.Create($"multi_jump_{targetSteps}x");
        int completed = 0;
        double totalFwd = 0.0;

        IntPtr hwnd = _processDetector.FindMainWindowHandle();
        if (hwnd == IntPtr.Zero)
        {
            string noWin = "未检测到《星布谷地》游戏窗口，无法执行多级台阶连续攀爬。";
            _logger.LogWarning("[StepJump] {Message}", noWin);
            return new MultiJumpResult(false, targetSteps, 0, 0, noWin, diag.DirectoryPath, HardwareInputSimulator.GetOwnedKeys().Count);
        }

        // Activate game window BEFORE checking foreground/abort inside the loop!
        if (!EnsureGameForeground(ct))
        {
            string fgFail = "无法将《星布谷地》切换至前台或已触发 F12 急停。";
            _logger.LogWarning("[StepJump] {Message}", fgFail);
            return new MultiJumpResult(false, targetSteps, 0, 0, fgFail, diag.DirectoryPath, HardwareInputSimulator.GetOwnedKeys().Count);
        }

        try
        {
            for (int i = 1; i <= targetSteps; i++)
            {
                CheckAbort(ct);
                onPreview?.Invoke(new NavLabPreviewEvent(
                    $"连续台阶攀爬：正在执行第 {i}/{targetSteps} 级（方位 {NavigationMath.FormatCompassLabel(normalYaw)}）...",
                    null, null));

                var stepRes = await ExecuteStepJumpAsync(
                    edgeNormalYawDeg: normalYaw,
                    maxApproachCells: maxApproachCellsPerTier,
                    maxAttempts: 3,
                    expectedElevationDeltaM: null,
                    targetPlayerName: targetPlayerName,
                    sharedDiagnostics: diag,
                    onPreview: onPreview,
                    ct: ct).ConfigureAwait(false);

                if (!stepRes.Succeeded)
                {
                    int ownedFail = HardwareInputSimulator.GetOwnedKeys().Count;
                    string partialMsg =
                        $"连续攀爬在第 {i}/{targetSteps} 级停止（已完成 {completed} 级，累计推进 {totalFwd:F2} 格）：{stepRes.Message}";
                    diag.SaveJson("multi_jump_summary.json", new
                    {
                        Succeeded = false,
                        RequestedSteps = targetSteps,
                        CompletedSteps = completed,
                        TotalForwardCells = Math.Round(totalFwd, 3),
                        Detail = stepRes.Message,
                        OwnedKeysAfterExit = ownedFail
                    });
                    _logger.LogWarning("[StepJump] {Message}", partialMsg);
                    onPreview?.Invoke(new NavLabPreviewEvent(partialMsg, null, null));
                    return new MultiJumpResult(false, targetSteps, completed, totalFwd, partialMsg, diag.DirectoryPath, ownedFail);
                }

                completed++;
                totalFwd += stepRes.ForwardProgressCells ?? 0.0;
            }

            int ownedOk = HardwareInputSimulator.GetOwnedKeys().Count;
            string doneMsg =
                $"多级台阶连续攀爬完成：共跳越 {completed}/{targetSteps} 级 0.6m 台阶 · " +
                $"方位 {NavigationMath.FormatCompassLabel(normalYaw)} · 累计推进 {totalFwd:F2} 格 · OWNED_KEYS={ownedOk}";
            diag.SaveJson("multi_jump_summary.json", new
            {
                Succeeded = true,
                RequestedSteps = targetSteps,
                CompletedSteps = completed,
                TotalForwardCells = Math.Round(totalFwd, 3),
                OwnedKeysAfterExit = ownedOk
            });
            _logger.LogInformation("[StepJump] {Message}", doneMsg);
            onPreview?.Invoke(new NavLabPreviewEvent(doneMsg, null, null));

            return new MultiJumpResult(true, targetSteps, completed, totalFwd, doneMsg, diag.DirectoryPath, ownedOk);
        }
        catch (OperationCanceledException ex)
        {
            int owned = HardwareInputSimulator.GetOwnedKeys().Count;
            string cancelMsg = $"多级台阶攀爬已取消（{ex.Message}，已完成 {completed}/{targetSteps} 级）· OWNED_KEYS={owned}";
            _logger.LogWarning("[StepJump] {Message}", cancelMsg);
            return new MultiJumpResult(false, targetSteps, completed, totalFwd, cancelMsg, diag.DirectoryPath, owned);
        }
        finally
        {
            HardwareInputSimulator.ReleaseOwnedKeys(_inputOwner);
        }
    }

    private (bool PromptDetected, bool Aborted, string? AbortReason) ApproachUntilJumpPrompt(
        IntPtr hwnd,
        IReadOnlyList<string> fwdKeys,
        int maxDurationMs,
        NavDiagnosticSession diag,
        int attempt,
        CancellationToken ct,
        bool holdCtrlSlowWalk = false)
    {
        using (var initial = AutomationFrameHelper.CaptureClientFrame(hwnd, out _))
        {
            if (initial is not null && !initial.Empty() && JumpPromptDetector.Detect(initial).CanJump)
            {
                diag.SaveFrame(initial, $"attempt{attempt}_prompt_ready");
                return (true, false, null);
            }
        }

        var held = new List<string>(3);
        var sw = Stopwatch.StartNew();
        try
        {
            if (holdCtrlSlowWalk)
            {
                if (!AutomationInputHelper.TryKeyDown(_processDetector, _inputOwner, "LCTRL"))
                    return (false, true, "无法按下慢走修饰键");
                held.Add("LCTRL");
            }

            foreach (string k in fwdKeys)
            {
                if (!AutomationInputHelper.TryKeyDown(_processDetector, _inputOwner, k))
                    return (false, true, "无法按下前进方向键");
                held.Add(k);
            }

            sw.Restart();
            while (sw.ElapsedMilliseconds < maxDurationMs)
            {
                if (ct.IsCancellationRequested)
                    return (false, true, "已手动停止");
                if (AutomationFrameHelper.IsF12Pressed())
                    return (false, true, "触发 F12 急停");
                if (!_processDetector.IsGameForeground())
                    return (false, true, "游戏失去焦点");

                using var frame = AutomationFrameHelper.CaptureClientFrame(hwnd, out _);
                if (frame is not null && !frame.Empty() && JumpPromptDetector.Detect(frame).CanJump)
                {
                    diag.SaveFrame(frame, $"attempt{attempt}_prompt_lit");
                    return (true, false, null);
                }

                Thread.Sleep(ApproachPollMs);
            }
            return (false, false, null);
        }
        finally
        {
            foreach (string k in held)
                AutomationInputHelper.KeyUpSafe(_inputOwner, k);
            HardwareInputSimulator.ReleaseOwnedKeys(_inputOwner);
        }
    }

    private bool PerformJumpKeySequence(IReadOnlyList<string> fwdKeys, CancellationToken ct)
    {
        var held = new List<string>(3);
        bool spaceHeld = false;
        try
        {
            foreach (string k in fwdKeys)
            {
                if (!AutomationInputHelper.TryKeyDown(_processDetector, _inputOwner, k))
                    return false;
                held.Add(k);
            }

            if (!SleepCheckingAbort(PreSpaceDirLeadMs, ct))
                return false;

            if (!AutomationInputHelper.TryKeyDown(_processDetector, _inputOwner, "SPACE"))
                return false;
            spaceHeld = true;

            if (!SleepCheckingAbort(SpaceHoldMs, ct))
                return false;

            AutomationInputHelper.KeyUpSafe(_inputOwner, "SPACE");
            spaceHeld = false;

            if (!SleepCheckingAbort(PostSpaceDirHoldMs, ct))
                return false;

            return true;
        }
        finally
        {
            if (spaceHeld)
                AutomationInputHelper.KeyUpSafe(_inputOwner, "SPACE");
            foreach (string k in held)
                AutomationInputHelper.KeyUpSafe(_inputOwner, k);
            HardwareInputSimulator.ReleaseOwnedKeys(_inputOwner);
        }
    }

    private async Task HoldKeysBriefAsync(IReadOnlyList<string> keys, int holdMs, CancellationToken ct)
    {
        var held = new List<string>(2);
        try
        {
            foreach (string k in keys)
            {
                if (!AutomationInputHelper.TryKeyDown(_processDetector, _inputOwner, k))
                    return;
                held.Add(k);
            }
            await DelayGuardedAsync(holdMs, ct).ConfigureAwait(false);
        }
        finally
        {
            foreach (string k in held)
                AutomationInputHelper.KeyUpSafe(_inputOwner, k);
            HardwareInputSimulator.ReleaseOwnedKeys(_inputOwner);
        }
    }

    private async Task TapKeySafeAsync(string key, int holdMs, CancellationToken ct)
    {
        CheckAbort(ct);
        if (!AutomationInputHelper.TryKeyDown(_processDetector, _inputOwner, key))
            return;
        try
        {
            await DelayGuardedAsync(holdMs, ct).ConfigureAwait(false);
        }
        finally
        {
            AutomationInputHelper.KeyUpSafe(_inputOwner, key);
            HardwareInputSimulator.ReleaseOwnedKeys(_inputOwner);
        }
        await DelayGuardedAsync(80, ct).ConfigureAwait(false);
    }

    private async Task DelayGuardedAsync(int totalMs, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < totalMs)
        {
            CheckAbort(ct);
            int step = (int)Math.Min(40, Math.Max(1, totalMs - sw.ElapsedMilliseconds));
            await Task.Delay(step, ct).ConfigureAwait(false);
        }
    }

    private bool SleepCheckingAbort(int totalMs, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < totalMs)
        {
            if (ct.IsCancellationRequested || AutomationFrameHelper.IsF12Pressed() || !_processDetector.IsGameForeground())
                return false;
            Thread.Sleep((int)Math.Min(12, Math.Max(1, totalMs - sw.ElapsedMilliseconds)));
        }
        return true;
    }

    private bool EnsureGameForeground(CancellationToken ct)
    {
        if (ct.IsCancellationRequested || AutomationFrameHelper.IsF12Pressed())
            return false;

        if (!_processDetector.IsGameForeground())
        {
            _processDetector.ActivateGameWindow();
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 1200)
            {
                if (ct.IsCancellationRequested || AutomationFrameHelper.IsF12Pressed())
                    return false;
                if (_processDetector.IsGameForeground())
                {
                    Thread.Sleep(160);
                    return true;
                }
                Thread.Sleep(40);
            }
            return _processDetector.IsGameForeground();
        }
        return true;
    }

    private void CheckAbort(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (AutomationFrameHelper.IsF12Pressed())
            throw new OperationCanceledException("F12 急停触发。");
        if (!_processDetector.IsGameForeground())
            throw new OperationCanceledException("游戏窗口失去焦点。");
    }

    private static JumpStepResult Fail(
        string message,
        string? diagDir = null,
        bool sawPrompt = false,
        int attempts = 0,
        bool aborted = false) => new(
        Succeeded: false,
        Aborted: aborted,
        SawJumpPrompt: sawPrompt,
        AttemptsUsed: attempts,
        ForwardProgressCells: null,
        Message: message,
        DiagnosticDir: diagDir,
        OwnedKeysCount: HardwareInputSimulator.GetOwnedKeys().Count);
}
