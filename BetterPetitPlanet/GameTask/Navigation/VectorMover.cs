using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.Common;
using BetterPetitPlanet.GameTask.MapScanner.Navigation;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Navigation;

/// <summary>
/// First-order Delta-Sigma WASD modulator (inspired by MaaPetit PR #54 VectorMoveModulator)
/// with exact Unity normalized-diagonal speed compensation:
/// keeps the primary movement axis continuously held while smoothly pulsing the perpendicular axis
/// for arbitrary world headings without breaking stride.
/// </summary>
public sealed class VectorMoveModulator
{
    private const double InvSqrt2 = 0.7071067811865475;
    private const double OneMinusInvSqrt2 = 1.0 - InvSqrt2;

    public string PrimaryKey { get; }
    public string? SecondaryKey { get; }
    public double SecondaryDuty { get; }
    public double SpeedFactor { get; }
    public double RelativeCameraDeg { get; }
    public bool IsConstantHold => SecondaryKey is null || SecondaryDuty <= 0.0 || SecondaryDuty >= 1.0;
    public double ExactHoldOffsetDeg => KeyComboToCameraOffsetDeg(PrimaryKey, SecondaryDuty >= 1.0 ? SecondaryKey : null);

    private double _accumulator;

    public VectorMoveModulator(double relativeCameraDeg)
    {
        RelativeCameraDeg = NavigationMath.WrapDeg180(relativeCameraDeg);
        double rad = RelativeCameraDeg * (Math.PI / 180.0);
        double uFwd = Math.Cos(rad);
        double uRight = Math.Sin(rad);

        string fwdKey = uFwd >= 0 ? "W" : "S";
        string rightKey = uRight >= 0 ? "D" : "A";
        double absFwd = Math.Abs(uFwd);
        double absRight = Math.Abs(uRight);

        double major, minor;
        if (absFwd >= absRight)
        {
            PrimaryKey = fwdKey;
            SecondaryKey = absRight > 1e-4 ? rightKey : null;
            major = absFwd;
            minor = absRight;
        }
        else
        {
            PrimaryKey = rightKey;
            SecondaryKey = absFwd > 1e-4 ? fwdKey : null;
            major = absRight;
            minor = absFwd;
        }

        double tanTheta = minor / Math.Max(major, 1e-9);
        if (tanTheta < 0.03)
        {
            SecondaryKey = null;
            SecondaryDuty = 0.0;
            SpeedFactor = 1.0;
        }
        else if (tanTheta > 0.96)
        {
            SecondaryDuty = 1.0;
            SpeedFactor = 1.0;
        }
        else
        {
            // Exact Unity normalized-diagonal duty cycle:
            // (1 - p) * (1, 0) + p * (InvSqrt2, InvSqrt2) has slope tanTheta.
            double p = tanTheta / (InvSqrt2 + OneMinusInvSqrt2 * tanTheta);
            SecondaryDuty = Math.Clamp(p, 0.0, 1.0);
            double avgMajor = (1.0 - SecondaryDuty) + SecondaryDuty * InvSqrt2;
            double avgMinor = SecondaryDuty * InvSqrt2;
            SpeedFactor = Math.Max(0.85, double.Hypot(avgMajor, avgMinor));
        }
    }

    public (string Primary, string? Secondary) NextTick()
    {
        if (SecondaryKey is null || SecondaryDuty <= 0.0)
            return (PrimaryKey, null);
        if (SecondaryDuty >= 1.0)
            return (PrimaryKey, SecondaryKey);

        _accumulator += SecondaryDuty;
        if (_accumulator >= 0.5)
        {
            _accumulator -= 1.0;
            return (PrimaryKey, SecondaryKey);
        }
        return (PrimaryKey, null);
    }

    /// <summary>
    /// Quantizes camera-relative angle to the nearest 8-way key combination and its exact camera-relative angle.
    /// </summary>
    public static (IReadOnlyList<string> Keys, double ExactOffsetDeg) Quantize8Way(double relativeCameraDeg)
    {
        double a = NavigationMath.NormalizeDeg360(relativeCameraDeg);
        return a switch
        {
            >= 337.5 or < 22.5 => (["W"], 0.0),
            < 67.5 => (["W", "D"], 45.0),
            < 112.5 => (["D"], 90.0),
            < 157.5 => (["S", "D"], 135.0),
            < 202.5 => (["S"], 180.0),
            < 247.5 => (["S", "A"], -135.0),
            < 292.5 => (["A"], -90.0),
            _ => (["W", "A"], -45.0)
        };
    }

    public static IReadOnlyList<string> Quantize8WayKeys(double relativeCameraDeg) => Quantize8Way(relativeCameraDeg).Keys;

    public static double KeyComboToCameraOffsetDeg(string primaryKey, string? secondaryKey)
    {
        int fwd = 0, right = 0;
        void Apply(string? k)
        {
            if (k == "W") fwd += 1;
            else if (k == "S") fwd -= 1;
            else if (k == "D") right += 1;
            else if (k == "A") right -= 1;
        }
        Apply(primaryKey);
        Apply(secondaryKey);
        return NavigationMath.WrapDeg180(Math.Atan2(right, fwd) * (180.0 / Math.PI));
    }
}

/// <summary>
/// L1 continuous world-vector locomotion &amp; in-place facing primitive.
/// Projects world bearings into the current camera frame, holds WASD continuously with Delta-Sigma modulation,
/// monitors background optical flow for stall detection, and guarantees OWNED_KEYS=0 on exit/abort.
/// </summary>
public sealed class VectorMover
{
    // Low-texture sand has little trackable translation even while moving. A
    // sustained low-flow run must also lose structural motion or cruise speed.
    public static bool IsStallEvidence(double translationPx, int tiles, double mad, double opticalFlow, double peakFlow, LabMoveMode mode)
    {
        if (tiles < 8 || !double.IsFinite(translationPx) || !double.IsFinite(mad) || !double.IsFinite(opticalFlow)) return false;
        double threshold = mode == LabMoveMode.SlowWalk ? 1.25 : 3.20;
        bool cruiseCollapsed = peakFlow >= 6.0 && translationPx < peakFlow * 0.20;
        bool structureStill = mad < 1.5 && opticalFlow < 0.35;
        return translationPx < threshold && (cruiseCollapsed || structureStill);
    }

    private const int ModulatorTickMs = 40;
    private const int MotionSampleIntervalMs = 220;
    private const double ReprobeSegmentMeters = 8.0; // SDD §6.1: low-frequency M-map reprobe every >= 8m

    private readonly GameProcessDetector _processDetector;
    private readonly InputOwner _inputOwner;
    private readonly PoseTracker _poseTracker;
    private readonly CameraServo? _cameraServo;
    private readonly ILogger _logger;
    private readonly StepCalibrationProfile _stepCalibration;
    private int _isWalking;

    public bool IsWalking => Volatile.Read(ref _isWalking) != 0;

    public VectorMover(
        GameProcessDetector processDetector,
        InputOwner inputOwner,
        PoseTracker poseTracker,
        ILogger logger,
        StepCalibrationProfile? stepCalibration = null,
        CameraServo? cameraServo = null)
    {
        _processDetector = processDetector ?? throw new ArgumentNullException(nameof(processDetector));
        _inputOwner = inputOwner ?? throw new ArgumentNullException(nameof(inputOwner));
        _poseTracker = poseTracker ?? throw new ArgumentNullException(nameof(poseTracker));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _stepCalibration = stepCalibration ?? StepCalibrationProfile.Default;
        _cameraServo = cameraServo;
    }

    /// <summary>
    /// Walks continuously along walkWorldYawDeg for distanceMeters using the current camera orientation.
    /// Performs low-frequency M-map reprobing at start (if unanchored), every ~8m, and optionally at completion.
    /// </summary>
    public async Task<MoveStepResult> WalkAlongWorldYawAsync(
        double walkWorldYawDeg,
        double distanceMeters,
        LabMoveMode mode = LabMoveMode.Walk,
        bool enableLowFreqReprobe = true,
        bool verifyEndpointWithMap = true,
        string? targetPlayerName = null,
        Action<NavLabPreviewEvent>? onPreview = null,
        CancellationToken ct = default,
        Func<bool>? shouldYieldMove = null)
    {
        if (!double.IsFinite(distanceMeters) || distanceMeters <= 0.05)
            return Fail(0, "移动距离必须大于 0.05 米。");

        IntPtr hwnd = _processDetector.FindMainWindowHandle();
        if (hwnd == IntPtr.Zero)
            return Fail(distanceMeters, "未检测到《星布谷地》游戏窗口。");
        if (!EnsureGameForeground(ct))
            return Fail(distanceMeters, "无法将《星布谷地》切换至前台或已触发急停。");

        double targetYaw = NavigationMath.NormalizeDeg360(walkWorldYawDeg);
        var diag = NavDiagnosticSession.Create("walk_world_yaw");
        var allSamples = new List<NavigationMotionSample>();
        int reprobeCount = 0;
        double totalEstimatedMeters = 0.0;
        double startGridCol = _poseTracker.Current.GridCol;
        double startGridRow = _poseTracker.Current.GridRow;
        bool hasMeasuredDisplacement = false;
        double accMeasuredDCol = 0.0;
        double accMeasuredDRow = 0.0;
        bool stalled = false;
        bool aborted = false;
        bool yielded = false;
        string? abortReason = null;

        bool lastSegmentWasModulated = false;

        try
        {
            if (!await _poseTracker.EnsureWorldScreenAsync(hwnd, ct).ConfigureAwait(false))
                return Fail(distanceMeters, "当前仍停留在 M 大地图界面且未能关闭回到 3D 世界。", diag.DirectoryPath);

            bool stalePose = !_poseTracker.IsPoseFresh(TimeSpan.FromSeconds(3));
            bool needStartReprobe = enableLowFreqReprobe || !_poseTracker.Current.IsAnchored ||
                (verifyEndpointWithMap && stalePose);
            if (needStartReprobe)
            {
                onPreview?.Invoke(new NavLabPreviewEvent(
                    $"连续移动起点 M 图重锚中（目标 {NavigationMath.FormatCompassLabel(targetYaw)}，{distanceMeters / NavigationMath.MetersPerCell:0.#} 格）...",
                    null, null));

                if (stalePose)
                    await TapForwardBodyAlignAsync(ct).ConfigureAwait(false);

                var startObs = await _poseTracker.ReprobeViaMapAsync(
                    targetPlayerName: targetPlayerName,
                    assumeZeroBodyOffset: stalePose,
                    closeMapAfter: true,
                    diagnostics: diag,
                    onPreview: onPreview,
                    ct: ct).ConfigureAwait(false);
                if (!startObs.Succeeded)
                    return Fail(distanceMeters, $"起点 M 图重锚失败：{startObs.Message}", diag.DirectoryPath);

                reprobeCount++;
                startGridCol = _poseTracker.Current.GridCol;
                startGridRow = _poseTracker.Current.GridRow;
            }

            double remainingMeters = distanceMeters;
            while (remainingMeters > 0.08)
            {
                CheckAbort(ct);
                double segMeters = enableLowFreqReprobe
                    ? Math.Min(remainingMeters, ReprobeSegmentMeters)
                    : remainingMeters;
                double segGrids = segMeters / NavigationMath.MetersPerCell;

                double camYaw = _poseTracker.Current.CameraYawDeg;
                double relDeg = NavigationMath.WrapDeg180(targetYaw - camYaw);
                var modulator = new VectorMoveModulator(relDeg);
                lastSegmentWasModulated = !modulator.IsConstantHold;

                // Round 10B calibrated linear kinematics (v_walk=2.946 m/s, t_dead=95..167 ms; v_sprint=4.259 m/s, t_dead=41 ms).
                // Only defer to custom StepCalibrationProfile if caller injected a non-default override.
                int durationMs = ReferenceEquals(_stepCalibration, StepCalibrationProfile.Default)
                    ? DeadReckoningKinematics.ComputeHoldMs(segMeters, mode, modulator.SpeedFactor)
                    : Math.Max(60, (int)Math.Round(_stepCalibration.ComputeDurationMs(segGrids, mode) / modulator.SpeedFactor));

                onPreview?.Invoke(new NavLabPreviewEvent(
                    $"连续行走：{NavigationMath.FormatCompassLabel(targetYaw)} · {segGrids:0.##} 格 " +
                    $"(镜头 {camYaw:F0}°，键位 {modulator.PrimaryKey}{(modulator.SecondaryKey is not null ? "+" + modulator.SecondaryKey : "")}，" +
                    $"时长 {durationMs}ms，F12 急停)",
                    null, null));

                var segResult = RunContinuousModulatedSegment(hwnd, modulator, mode, durationMs, segMeters, ct, shouldYieldMove);
                allSamples.AddRange(segResult.Samples);
                totalEstimatedMeters += segResult.Meters;

                if (segResult.Aborted)
                {
                    aborted = true;
                    abortReason = segResult.AbortReason ?? "已中断";
                    break;
                }

                if (segResult.Yielded)
                {
                    yielded = true;
                    abortReason = "协同让权暂停";
                    break;
                }

                if (segResult.Stalled)
                {
                    stalled = true;
                    abortReason = "背景光流判卡死（已提前停步）";
                    break;
                }

                remainingMeters -= segMeters;

                bool needMidReprobe = enableLowFreqReprobe && remainingMeters > 0.25 && _poseTracker.ShouldReprobe(ReprobeSegmentMeters);
                if (needMidReprobe)
                {
                    var midObs = await _poseTracker.ReprobeViaMapAsync(
                        targetPlayerName: targetPlayerName,
                        assumeZeroBodyOffset: false,
                        preserveCameraYaw: lastSegmentWasModulated,
                        closeMapAfter: true,
                        diagnostics: diag,
                        onPreview: onPreview,
                        ct: ct).ConfigureAwait(false);
                    if (midObs.Succeeded)
                    {
                        reprobeCount++;
                        if (midObs.MeasuredDeltaCol.HasValue && midObs.MeasuredDeltaRow.HasValue)
                        {
                            hasMeasuredDisplacement = true;
                            accMeasuredDCol += midObs.MeasuredDeltaCol.Value;
                            accMeasuredDRow += midObs.MeasuredDeltaRow.Value;
                            if (lastSegmentWasModulated && midObs.PhaseCorrelationResponse >= 0.35 &&
                                double.Hypot(midObs.MeasuredDeltaCol.Value, midObs.MeasuredDeltaRow.Value) >= 2.0)
                            {
                                double segBearing = NavigationMath.DeltaCellToWorldYawDeg(midObs.MeasuredDeltaCol.Value, midObs.MeasuredDeltaRow.Value);
                                _poseTracker.ApplyMeasuredBearingCorrection(NavigationMath.WrapDeg180(segBearing - targetYaw));
                            }
                        }
                    }
                }
            }

            if (verifyEndpointWithMap && !aborted && !yielded)
            {
                await Task.Delay(160, ct).ConfigureAwait(false);
                var endObs = await _poseTracker.ReprobeViaMapAsync(
                    targetPlayerName: targetPlayerName,
                    assumeZeroBodyOffset: false,
                    preserveCameraYaw: lastSegmentWasModulated,
                    closeMapAfter: true,
                    diagnostics: diag,
                    onPreview: onPreview,
                    ct: ct).ConfigureAwait(false);
                if (endObs.Succeeded)
                {
                    reprobeCount++;
                    if (endObs.MeasuredDeltaCol.HasValue && endObs.MeasuredDeltaRow.HasValue)
                    {
                        hasMeasuredDisplacement = true;
                        accMeasuredDCol += endObs.MeasuredDeltaCol.Value;
                        accMeasuredDRow += endObs.MeasuredDeltaRow.Value;
                        if (lastSegmentWasModulated && endObs.PhaseCorrelationResponse >= 0.35 &&
                            double.Hypot(endObs.MeasuredDeltaCol.Value, endObs.MeasuredDeltaRow.Value) >= 2.0)
                        {
                            double segBearing = NavigationMath.DeltaCellToWorldYawDeg(endObs.MeasuredDeltaCol.Value, endObs.MeasuredDeltaRow.Value);
                            _poseTracker.ApplyMeasuredBearingCorrection(NavigationMath.WrapDeg180(segBearing - targetYaw));
                        }
                    }
                }
            }

            double meanBgFlow = allSamples
                .Where(s => s.BackgroundTranslationPixels.HasValue)
                .Select(s => s.BackgroundTranslationPixels!.Value)
                .DefaultIfEmpty(0.0)
                .Average();

            double? measuredCells = hasMeasuredDisplacement ? double.Hypot(accMeasuredDCol, accMeasuredDRow) : null;
            double? measuredBearing = hasMeasuredDisplacement && measuredCells > 0.25
                ? NavigationMath.DeltaCellToWorldYawDeg(accMeasuredDCol, accMeasuredDRow)
                : null;

            int ownedAfter = HardwareInputSimulator.GetOwnedKeys().Count;
            string dispSummary = measuredCells.HasValue
                ? $"实测 {measuredCells.Value:F2} 格" + (measuredBearing.HasValue ? $" ({NavigationMath.FormatCompassLabel(measuredBearing.Value)})" : "")
                : $"推算 {totalEstimatedMeters / NavigationMath.MetersPerCell:F2} 格";
            string statusTag = aborted ? $"中断({abortReason})" : stalled ? $"卡死停步({abortReason})" : yielded ? "让权暂停" : "完成";
            string msg =
                $"连续移动{statusTag}：目标 {NavigationMath.FormatCompassLabel(targetYaw)} {distanceMeters / NavigationMath.MetersPerCell:0.#} 格 · " +
                $"{dispSummary} · 开图 {reprobeCount} 次 · 背景光流 {meanBgFlow:F2}px · OWNED_KEYS={ownedAfter}";

            diag.SaveJson("walk_summary.json", new
            {
                TargetWorldYawDeg = targetYaw,
                RequestedMeters = distanceMeters,
                EstimatedMeters = Math.Round(totalEstimatedMeters, 3),
                MeasuredCells = measuredCells.HasValue ? Math.Round(measuredCells.Value, 3) : (double?)null,
                MeasuredBearingDeg = measuredBearing.HasValue ? Math.Round(measuredBearing.Value, 2) : (double?)null,
                ReprobeCount = reprobeCount,
                Stalled = stalled,
                Aborted = aborted,
                Yielded = yielded,
                AbortReason = abortReason,
                MeanBackgroundFlowPx = Math.Round(meanBgFlow, 3),
                OwnedKeysAfterExit = ownedAfter,
                Pose = _poseTracker.Current,
                MotionSamples = allSamples
            });

            _logger.LogInformation("[VectorMover] {Message}", msg);
            onPreview?.Invoke(new NavLabPreviewEvent(msg, null, null));

            return new MoveStepResult(
                Succeeded: !aborted && !stalled,
                Aborted: aborted,
                Stalled: stalled,
                Message: msg,
                RequestedDistanceMeters: distanceMeters,
                EstimatedDistanceMeters: totalEstimatedMeters,
                MeasuredDistanceCells: measuredCells,
                MeasuredBearingDeg: measuredBearing,
                MeanBackgroundFlowPx: meanBgFlow,
                ReprobeCount: reprobeCount,
                MotionSamples: allSamples,
                DiagnosticDir: diag.DirectoryPath,
                OwnedKeysCount: ownedAfter,
                Yielded: yielded);
        }
        catch (OperationCanceledException)
        {
            return Fail(distanceMeters, "连续移动已取消或触发 F12 急停。", diag.DirectoryPath, aborted: true)
                with { EstimatedDistanceMeters = totalEstimatedMeters, MotionSamples = allSamples, ReprobeCount = reprobeCount };
        }
        finally
        {
            HardwareInputSimulator.ReleaseOwnedKeys(_inputOwner);
        }
    }

    /// <summary>
    /// Sends a short 60-90ms directional pulse so the character turns in place to face targetWorldYawDeg
    /// (e.g., facing a pond or coastline) and updates PoseTracker.LastBodyOffsetDeg.
    /// </summary>
    public async Task<CameraOperationResult> FaceWorldYawAsync(
        double targetWorldYawDeg,
        int pulseMs = 60,
        bool verifyWithMap = false,
        string? targetPlayerName = null,
        Action<NavLabPreviewEvent>? onPreview = null,
        CancellationToken ct = default,
        bool allowCameraMicroNudge = true)
    {
        IntPtr hwnd = _processDetector.FindMainWindowHandle();
        if (hwnd == IntPtr.Zero)
            return FailCamera("未检测到《星布谷地》游戏窗口。");
        if (!EnsureGameForeground(ct))
            return FailCamera("无法将《星布谷地》切换至前台或已触发急停。");

        double targetYaw = NavigationMath.NormalizeDeg360(targetWorldYawDeg);
        int clampedPulse = Math.Clamp(pulseMs, 50, 100);
        var diag = verifyWithMap ? NavDiagnosticSession.Create("face_yaw") : null;

        try
        {
            if (!await _poseTracker.EnsureWorldScreenAsync(hwnd, ct).ConfigureAwait(false))
                return FailCamera("当前仍停留在 M 大地图界面且未能关闭回到 3D 世界。", diag?.DirectoryPath);

            if (verifyWithMap || !_poseTracker.IsPoseFresh(TimeSpan.FromSeconds(3)))
            {
                onPreview?.Invoke(new NavLabPreviewEvent("转身前同步当前镜头朝向（轻点 W + M 图重锚）...", null, null));
                await TapForwardBodyAlignAsync(ct).ConfigureAwait(false);
                var initObs = await _poseTracker.ReprobeViaMapAsync(
                    targetPlayerName: targetPlayerName,
                    assumeZeroBodyOffset: true,
                    closeMapAfter: true,
                    diagnostics: diag,
                    onPreview: onPreview,
                    ct: ct).ConfigureAwait(false);
                if (!initObs.Succeeded)
                    return FailCamera($"转身前 M 图重锚失败：{initObs.Message}", diag?.DirectoryPath);
            }

            double camYaw = _poseTracker.Current.CameraYawDeg;
            double relDeg = NavigationMath.WrapDeg180(targetYaw - camYaw);
            var (keys, exactKeyOffsetDeg) = VectorMoveModulator.Quantize8Way(relDeg);

            // If target falls between 45-degree WASD octants (> 6 deg error) and camera servo is available,
            // apply a tiny <= 22.5 deg camera micro-nudge so the 8-way pulse faces targetYaw dead-on.
            double octantResidual = NavigationMath.WrapDeg180(relDeg - exactKeyOffsetDeg);
            if (allowCameraMicroNudge && _cameraServo is not null && Math.Abs(octantResidual) > 6.0)
            {
                var cal = _cameraServo.Calibration;
                int nudgeDx = (int)Math.Round(cal.YawSign * octantResidual * cal.YawPxPerDeg);
                if (nudgeDx != 0 && _cameraServo.SendRelativeMouseSmooth(nudgeDx, 0, ct))
                {
                    _poseTracker.PredictAfterCameraTurn(octantResidual);
                    await Task.Delay(80, ct).ConfigureAwait(false);
                }
            }

            string keyLabel = string.Join("+", keys);

            onPreview?.Invoke(new NavLabPreviewEvent(
                $"原地转身：目标 {NavigationMath.FormatCompassLabel(targetYaw)} (键位 {keyLabel} [{exactKeyOffsetDeg:+0;-0;0}°] {clampedPulse}ms)...",
                null, null));

            var held = new List<string>(2);
            try
            {
                foreach (string key in keys)
                {
                    if (!AutomationInputHelper.TryKeyDown(_processDetector, _inputOwner, key))
                        return FailCamera("游戏窗口失去焦点，未能发送转身按键。", diag?.DirectoryPath);
                    held.Add(key);
                }

                await Task.Delay(clampedPulse, ct).ConfigureAwait(false);
            }
            finally
            {
                foreach (string key in held)
                    AutomationInputHelper.KeyUpSafe(_inputOwner, key);
                HardwareInputSimulator.ReleaseOwnedKeys(_inputOwner);
            }

            // Record the EXACT 8-way quantized offset so true_cam_yaw = arrow_yaw - last_body_offset_deg never drifts.
            _poseTracker.PredictAfterFaceTurn(exactKeyOffsetDeg);

            double? verifiedArrowYaw = null;
            double? errDeg = null;
            if (verifyWithMap)
            {
                await Task.Delay(120, ct).ConfigureAwait(false);
                var obs = await _poseTracker.ReprobeViaMapAsync(
                    targetPlayerName: targetPlayerName,
                    assumeZeroBodyOffset: false,
                    closeMapAfter: true,
                    diagnostics: diag,
                    onPreview: onPreview,
                    ct: ct).ConfigureAwait(false);
                if (obs.Succeeded && obs.HeadingSource is MapHeadingSource.OrangeArrow or MapHeadingSource.RegisteredMotion)
                {
                    verifiedArrowYaw = obs.ArrowWorldYawDeg;
                    errDeg = NavigationMath.WrapDeg180(targetYaw - obs.ArrowWorldYawDeg);
                }
            }

            int ownedAfter = HardwareInputSimulator.GetOwnedKeys().Count;
            string verifyNote = verifiedArrowYaw.HasValue
                ? $" · M图复核体向 {NavigationMath.FormatCompassLabel(verifiedArrowYaw.Value)} (偏差 {errDeg:+0.0;-0.0}°)"
                : "";
            string msg =
                $"原地转身完成：目标 {NavigationMath.FormatCompassLabel(targetYaw)} · 脉冲 {keyLabel} ({clampedPulse}ms) · " +
                $"体偏 {exactKeyOffsetDeg:+0;-0;0}°{verifyNote} · OWNED_KEYS={ownedAfter}";
            _logger.LogInformation("[VectorMover] {Message}", msg);
            onPreview?.Invoke(new NavLabPreviewEvent(msg, null, null));

            return new CameraOperationResult(
                Succeeded: true,
                Message: msg,
                MeasuredYawDeg: verifyWithMap ? verifiedArrowYaw : targetYaw,
                YawErrorDeg: errDeg,
                CalibratedPxPerDeg: null,
                CalibratedYawSign: null,
                DiagnosticDir: diag?.DirectoryPath,
                OwnedKeysCount: ownedAfter);
        }
        catch (OperationCanceledException)
        {
            return FailCamera("原地转身已取消或触发 F12 急停。", diag?.DirectoryPath);
        }
        finally
        {
            HardwareInputSimulator.ReleaseOwnedKeys(_inputOwner);
        }
    }

    private async Task TapForwardBodyAlignAsync(CancellationToken ct)
    {
        CheckAbort(ct);
        if (!AutomationInputHelper.TryKeyDown(_processDetector, _inputOwner, "W"))
            throw new OperationCanceledException("游戏窗口失去焦点，无法对齐角色朝向。");
        try
        {
            await Task.Delay(55, ct).ConfigureAwait(false);
        }
        finally
        {
            AutomationInputHelper.KeyUpSafe(_inputOwner, "W");
        }
        await Task.Delay(90, ct).ConfigureAwait(false);
    }

    internal sealed class HeldMove(PoseTracker tracker, VectorMoveModulator modulator, LabMoveMode mode,
        int durationMs, double segmentMeters)
    {
        private readonly NavigationPose _origin = tracker.Current;
        private NavigationPose? _published;
        private (double ColM, double RowM, double Meters) _travel, _beforeLowFlow;
        private bool _finished;
        private bool _superseded;

        public double Meters => _travel.Meters;

        // Charge the elapsed interval to the previous keys, before swapping the secondary.
        // The scheduled duration already includes the mean loss from diagonal modulation.
        internal void Advance(double elapsedMs, string primary, string? secondary)
        {
            if (_finished) return;
            double meters = DeadReckoningKinematics.EstimateHeldMeters(elapsedMs, durationMs, segmentMeters, mode);
            if (meters <= Meters) return;
            double offset = VectorMoveModulator.KeyComboToCameraOffsetDeg(primary, secondary);
            var (dc, dr) = NavigationMath.WorldYawToUnitVector(_origin.CameraYawDeg + offset);
            double step = (meters - Meters) / modulator.SpeedFactor;
            _travel = (_travel.ColM + dc * step, _travel.RowM + dr * step, meters);
            if (!_superseded) Publish(offset, straight: false);
        }

        internal void MarkMovingSample() => _beforeLowFlow = _travel;

        internal void Finish(double elapsedMs, bool aborted, bool stalled, bool yielded)
        {
            if (_finished) return;
            if (stalled) _travel = _beforeLowFlow;
            if (yielded && elapsedMs <= DeadReckoningKinematics.WalkShortDeadTimeMs) _travel = default;
            bool complete = !aborted && !stalled && !yielded && elapsedMs >= durationMs;
            double offset = modulator.IsConstantHold ? modulator.ExactHoldOffsetDeg : complete
                ? modulator.RelativeCameraDeg
                : NavigationMath.WrapDeg180(NavigationMath.DeltaCellToWorldYawDeg(_travel.ColM, _travel.RowM) - _origin.CameraYawDeg);
            if (!_superseded && _published is not null) Publish(offset, complete && modulator.IsConstantHold);
            _finished = true;
        }

        private void Publish(double offset, bool straight)
        {
            _published = tracker.PublishHeldMove(_origin, _published ?? _origin,
                _travel.ColM, _travel.RowM, Meters, offset, straight);
            _superseded = _published is null;
        }
    }

    private (double Meters, bool Aborted, bool Stalled, bool Yielded, string? AbortReason, List<NavigationMotionSample> Samples)
        RunContinuousModulatedSegment(
            IntPtr hwnd,
            VectorMoveModulator modulator,
            LabMoveMode mode,
            int targetMs,
            double segmentMeters,
            CancellationToken ct,
            Func<bool>? shouldYieldMove = null)
    {
        var samples = new List<NavigationMotionSample>();
        string? modKey = mode switch
        {
            LabMoveMode.SlowWalk => "LCTRL",
            LabMoveMode.Sprint => "LSHIFT",
            _ => null
        };

        bool modHeld = false;
        var heldDirs = new HashSet<string>(StringComparer.Ordinal);
        Mat? prevFrame = null;
        var sw = new Stopwatch();
        long nextTickMs = 0;
        long nextSampleMs = MotionSampleIntervalMs;
        bool aborted = false;
        bool stalled = false;
        bool yielded = false;
        string? abortReason = null;

        int consecutiveLowFlowSamples = 0;
        double peakBackgroundFlowPx = 0.0;
        var movement = new HeldMove(_poseTracker, modulator, mode, targetMs, segmentMeters);
        string? secondary = null;
        bool completedLoop = false;

        Interlocked.Exchange(ref _isWalking, 1);
        try
        {
            if (shouldYieldMove?.Invoke() == true)
                return (0, false, false, true, null, samples);

            prevFrame = AutomationFrameHelper.CaptureClientFrame(hwnd, out _);

            if (modKey is not null)
            {
                if (!AutomationInputHelper.TryKeyDown(_processDetector, _inputOwner, modKey))
                    return (0, true, false, false, $"无法按下修饰键 {modKey}", samples);
                modHeld = true;
            }

            while (sw.ElapsedMilliseconds < targetMs)
            {
                if (ct.IsCancellationRequested)
                {
                    aborted = true;
                    abortReason = "已手动停止";
                    break;
                }
                if (AutomationFrameHelper.IsF12Pressed())
                {
                    aborted = true;
                    abortReason = "触发 F12 急停";
                    break;
                }
                if (!_processDetector.IsGameForeground())
                {
                    aborted = true;
                    abortReason = "游戏失去焦点";
                    break;
                }
                if (shouldYieldMove?.Invoke() == true)
                {
                    yielded = true;
                    break;
                }

                long nowMs = sw.ElapsedMilliseconds;
                if (nowMs >= nextTickMs)
                {
                    if (sw.IsRunning)
                        movement.Advance(sw.Elapsed.TotalMilliseconds, modulator.PrimaryKey, secondary);
                    var (pKey, sKey) = modulator.NextTick();
                    SyncHeldKeys(heldDirs, pKey, sKey);
                    if (!heldDirs.Contains(pKey) || (sKey is not null && !heldDirs.Contains(sKey)))
                    {
                        aborted = true;
                        abortReason = "Movement key down failed";
                        break;
                    }
                    secondary = sKey;
                    if (!sw.IsRunning) sw.Start();
                    nextTickMs = nowMs + ModulatorTickMs;
                }

                if (targetMs >= 900 && nowMs >= nextSampleMs && (targetMs - nowMs) >= 220)
                {
                    movement.Advance(sw.Elapsed.TotalMilliseconds, modulator.PrimaryKey, secondary);
                    nextSampleMs = nowMs + MotionSampleIntervalMs;
                    using var curFrame = AutomationFrameHelper.CaptureClientFrame(hwnd, out _);
                    if (curFrame is not null && !curFrame.Empty() &&
                        prevFrame is not null && !prevFrame.Empty() &&
                        curFrame.Size() == prevFrame.Size())
                    {
                        try
                        {
                            if (FeasibilityEvidence.HasLoadingSpinner(curFrame) || FeasibilityEvidence.HasBlockingDialog(curFrame))
                            {
                                aborted = true;
                                abortReason = "检测到网络加载/重连弹窗";
                                break;
                            }

                            var (translationPx, tiles) = FeasibilityEvidence.MeasureBackgroundTranslation(prevFrame, curFrame);
                            var m = LiveCacheNavExecutor.MeasureMotion(prevFrame, curFrame);
                            samples.Add(new NavigationMotionSample(
                                TimeSpan.FromMilliseconds(nowMs),
                                m.MeanAbsoluteDifference,
                                m.MeanOpticalFlowPixels)
                            {
                                BackgroundTranslationPixels = double.IsFinite(translationPx) ? translationPx : null,
                                BackgroundTiles = tiles
                            });

                            if (tiles >= 8 && double.IsFinite(translationPx))
                            {
                                // Track cruise flow after initial startup acceleration (~400ms) so sudden drops
                                // from wall-slide or building collision (e.g. 15px -> 2.5px) trigger promptly.
                                if (nowMs >= 400 && translationPx > peakBackgroundFlowPx)
                                    peakBackgroundFlowPx = translationPx;

                                if (IsStallEvidence(translationPx, tiles, m.MeanAbsoluteDifference,
                                    m.MeanOpticalFlowPixels, peakBackgroundFlowPx, mode))
                                {
                                    consecutiveLowFlowSamples++;
                                    if (nowMs >= 1000 && consecutiveLowFlowSamples >= 4)
                                    {
                                        stalled = true;
                                        break;
                                    }
                                }
                                else
                                {
                                    consecutiveLowFlowSamples = 0;
                                }
                            }
                            else consecutiveLowFlowSamples = 0;
                            if (consecutiveLowFlowSamples == 0) movement.MarkMovingSample();
                        }
                        catch
                        {
                            // Keep moving smoothly even if an intermediate frame fails optical flow.
                        }
                    }

                    if (curFrame is not null && !curFrame.Empty())
                    {
                        prevFrame?.Dispose();
                        prevFrame = curFrame.Clone();
                    }
                }

                long rem = targetMs - sw.ElapsedMilliseconds;
                if (rem > 12) Thread.Sleep(8);
                else if (rem > 2) Thread.Sleep(1);
                else Thread.SpinWait(150);
            }
            completedLoop = true;
        }
        finally
        {
            sw.Stop();
            prevFrame?.Dispose();
            foreach (string key in heldDirs)
                AutomationInputHelper.KeyUpSafe(_inputOwner, key);
            heldDirs.Clear();
            if (modHeld && modKey is not null)
                AutomationInputHelper.KeyUpSafe(_inputOwner, modKey);
            HardwareInputSimulator.ReleaseOwnedKeys(_inputOwner);
            try
            {
                double elapsedMs = sw.Elapsed.TotalMilliseconds;
                if (!stalled && elapsedMs > 0)
                    movement.Advance(elapsedMs, modulator.PrimaryKey, secondary);
                movement.Finish(elapsedMs, aborted || !completedLoop, stalled, yielded);
            }
            finally
            {
                Interlocked.Exchange(ref _isWalking, 0);
            }
        }

        return (movement.Meters, aborted, stalled, yielded, abortReason, samples);
    }

    private void SyncHeldKeys(HashSet<string> heldDirs, string primaryKey, string? secondaryKey)
    {
        foreach (string key in heldDirs.ToArray())
        {
            if (key != primaryKey && key != secondaryKey)
            {
                AutomationInputHelper.KeyUpSafe(_inputOwner, key);
                heldDirs.Remove(key);
            }
        }

        if (!heldDirs.Contains(primaryKey) && AutomationInputHelper.TryKeyDown(_processDetector, _inputOwner, primaryKey))
            heldDirs.Add(primaryKey);

        if (secondaryKey is not null && !heldDirs.Contains(secondaryKey) &&
            AutomationInputHelper.TryKeyDown(_processDetector, _inputOwner, secondaryKey))
            heldDirs.Add(secondaryKey);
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

    private static MoveStepResult Fail(double reqMeters, string message, string? diagDir = null, bool aborted = false) => new(
        Succeeded: false,
        Aborted: aborted,
        Stalled: false,
        Message: message,
        RequestedDistanceMeters: reqMeters,
        EstimatedDistanceMeters: 0,
        MeasuredDistanceCells: null,
        MeasuredBearingDeg: null,
        MeanBackgroundFlowPx: 0,
        ReprobeCount: 0,
        MotionSamples: Array.Empty<NavigationMotionSample>(),
        DiagnosticDir: diagDir,
        OwnedKeysCount: HardwareInputSimulator.GetOwnedKeys().Count);

    private static CameraOperationResult FailCamera(string message, string? diagDir = null) => new(
        Succeeded: false,
        Message: message,
        MeasuredYawDeg: null,
        YawErrorDeg: null,
        CalibratedPxPerDeg: null,
        CalibratedYawSign: null,
        DiagnosticDir: diagDir,
        OwnedKeysCount: HardwareInputSimulator.GetOwnedKeys().Count);
}
