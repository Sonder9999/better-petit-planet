using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.Common;
using Microsoft.Extensions.Logging;
using Vanara.PInvoke;

namespace BetterPetitPlanet.GameTask.Navigation;

/// <summary>
/// L1 camera servo for third-person Petit Planet view control:
/// - LockTopDownPitchAsync: pushes vertical pitch smoothly to maximum top-down angle.
/// - CalibrateYawScaleAsync: automatically measures px/deg and horizontal sign via M-map arrow before/after a bounded mouse turn.
/// - AlignCameraYawAsync: rotates camera to any world compass bearing using a segmented damping curve (XXB-inspired).
/// </summary>
public sealed class CameraServo
{
    private const int MaxMouseSubStepPx = 24;
    private const int DefaultCalibrateDxPx = 640;
    private const int BodyAlignTapMs = 60;
    internal const double BankTrimLimitDeg = 18;

    // Segmented damping curve (XXB ErrorCurveStops/Ratios style) to prevent yaw overshoot.
    private static readonly double[] ErrorStopsDeg = [6.0, 18.0, 45.0, 90.0];
    private static readonly double[] ErrorGainRatios = [0.82, 0.88, 0.93, 0.96];

    private readonly GameProcessDetector _processDetector;
    private readonly InputOwner _inputOwner;
    private readonly PoseTracker _poseTracker;
    private readonly ILogger _logger;
    private NavCalibrationProfile _calibration;
    private double? _bankPxPerDeg;

    public NavCalibrationProfile Calibration => _calibration;

    internal bool HasBankScale => _bankPxPerDeg.HasValue;

    public CameraServo(
        GameProcessDetector processDetector,
        InputOwner inputOwner,
        PoseTracker poseTracker,
        ILogger logger,
        NavCalibrationProfile? calibration = null)
    {
        _processDetector = processDetector ?? throw new ArgumentNullException(nameof(processDetector));
        _inputOwner = inputOwner ?? throw new ArgumentNullException(nameof(inputOwner));
        _poseTracker = poseTracker ?? throw new ArgumentNullException(nameof(poseTracker));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _calibration = calibration ?? NavCalibrationStore.Load();
    }

    public void ReloadCalibration()
    {
        _calibration = NavCalibrationStore.Load();
        _bankPxPerDeg = null;
    }

    /// <summary>
    /// Smoothly pitches the camera all the way down to maximum bird's-eye top-down angle (dy > 0 = mouse down).
    /// </summary>
    public async Task<CameraOperationResult> LockTopDownPitchAsync(
        int? totalDyOverride = null,
        Action<NavLabPreviewEvent>? onPreview = null,
        CancellationToken ct = default)
    {
        IntPtr hwnd = _processDetector.FindMainWindowHandle();
        if (hwnd == IntPtr.Zero)
            return Fail("未检测到《星布谷地》游戏窗口。");
        if (!EnsureGameForeground(ct))
            return Fail("无法将《星布谷地》切换至前台或已触发急停。");

        int totalDy = Math.Clamp(totalDyOverride ?? _calibration.PitchLockTotalDy, 400, 4000);
        const int burstSize = 400;
        int sent = 0;

        onPreview?.Invoke(new NavLabPreviewEvent($"正在推至最俯视视角（总 dy=+{totalDy}px）...", null, null));
        try
        {
            using var beforeFrame = AutomationFrameHelper.CaptureClientFrame(hwnd, out var clientRect);

            while (sent < totalDy)
            {
                CheckAbort(ct);
                int chunk = Math.Min(burstSize, totalDy - sent);
                if (!SendRelativeMouseSmooth(0, chunk, ct))
                    return Fail("最俯视锁角中断（失焦或触发 F12 急停）。");
                sent += chunk;
                if (sent < totalDy)
                    await Task.Delay(25, ct).ConfigureAwait(false);
            }

            await Task.Delay(140, ct).ConfigureAwait(false);
            using var afterFrame = AutomationFrameHelper.CaptureClientFrame(hwnd, out _);

            double mad = -1.0;
            if (beforeFrame is not null && !beforeFrame.Empty() &&
                afterFrame is not null && !afterFrame.Empty() &&
                beforeFrame.Size() == afterFrame.Size())
            {
                mad = MapScanner.Navigation.LiveCacheNavExecutor.MeasureMotion(beforeFrame, afterFrame).MeanAbsoluteDifference;
            }

            _poseTracker.MarkPitchLocked(true);
            string madNote = mad >= 0
                ? (mad < 1.2 ? $" · 画面变化极小(MAD={mad:F1}，可能已在最俯视或鼠标未锁定游戏视口)" : $" · 画面变化 MAD={mad:F1}")
                : "";
            string msg = $"最俯视锁角完成（累计相对鼠标下推 +{sent}px{madNote}）。";
            _logger.LogInformation("[CameraServo] {Message}", msg);
            onPreview?.Invoke(new NavLabPreviewEvent(msg, afterFrame?.Clone(), null));

            return new CameraOperationResult(
                Succeeded: true,
                Message: msg,
                MeasuredYawDeg: _poseTracker.Current.IsAnchored ? _poseTracker.Current.CameraYawDeg : null,
                YawErrorDeg: null,
                CalibratedPxPerDeg: _calibration.YawPxPerDeg,
                CalibratedYawSign: _calibration.YawSign,
                DiagnosticDir: null,
                OwnedKeysCount: HardwareInputSimulator.GetOwnedKeys().Count);
        }
        catch (OperationCanceledException)
        {
            return Fail("最俯视锁角已取消或触发 F12 急停。");
        }
        finally
        {
            HardwareInputSimulator.ReleaseOwnedKeys(_inputOwner);
        }
    }

    /// <summary>
    /// Automatically calibrates horizontal px/deg and turn sign by measuring M-map arrow yaw before/after
    /// a bounded relative mouse step (+320 px), using a tiny W body-alignment pulse before each map read.
    /// Persists the calibrated profile to data/navigation/nav_calibration.json.
    /// </summary>
    public async Task<CameraOperationResult> CalibrateYawScaleAsync(
        string? targetPlayerName = null,
        int calibrationDxPx = DefaultCalibrateDxPx,
        Action<NavLabPreviewEvent>? onPreview = null,
        CancellationToken ct = default)
    {
        IntPtr hwnd = _processDetector.FindMainWindowHandle();
        if (hwnd == IntPtr.Zero)
            return Fail("未检测到《星布谷地》游戏窗口。");
        if (!EnsureGameForeground(ct))
            return Fail("无法将《星布谷地》切换至前台或已触发急停。");

        int calDx = Math.Clamp(Math.Abs(calibrationDxPx), 120, 900);
        var diag = NavDiagnosticSession.Create("yaw_cal");

        try
        {
            onPreview?.Invoke(new NavLabPreviewEvent("转镜标定 1/3：轻点 W 对齐角色朝向并读取初始 M 图方位...", null, null));
            await TapBodyAlignAsync(ct).ConfigureAwait(false);

            var obs0 = await _poseTracker.ReprobeViaMapAsync(
                targetPlayerName: targetPlayerName,
                assumeZeroBodyOffset: true,
                closeMapAfter: true,
                diagnostics: diag,
                onPreview: onPreview,
                ct: ct).ConfigureAwait(false);
            if (!obs0.Succeeded)
                return Fail($"转镜标定失败（初始 M 图重锚失败）：{obs0.Message}", diag.DirectoryPath);

            double yaw0 = obs0.TrueCameraYawDeg;

            onPreview?.Invoke(new NavLabPreviewEvent($"转镜标定 2/3：发送水平相对鼠标 dx=+{calDx}px...", null, null));
            if (!SendRelativeMouseSmooth(calDx, 0, ct))
                return Fail("转镜标定中断（失焦或触发 F12 急停）。", diag.DirectoryPath);
            await Task.Delay(140, ct).ConfigureAwait(false);

            onPreview?.Invoke(new NavLabPreviewEvent("转镜标定 3/3：轻点 W 刷新体向并读取转镜后 M 图方位...", null, null));
            await TapBodyAlignAsync(ct).ConfigureAwait(false);

            var obs1 = await _poseTracker.ReprobeViaMapAsync(
                targetPlayerName: targetPlayerName,
                assumeZeroBodyOffset: true,
                closeMapAfter: true,
                diagnostics: diag,
                onPreview: onPreview,
                ct: ct).ConfigureAwait(false);
            if (!obs1.Succeeded)
                return Fail($"转镜标定失败（转镜后 M 图重锚失败）：{obs1.Message}", diag.DirectoryPath);

            double yaw1 = obs1.TrueCameraYawDeg;
            double deltaYaw = NavigationMath.WrapDeg180(yaw1 - yaw0);

            diag.SaveJson("yaw_calibration_result.json", new
            {
                CalibrationDxPx = calDx,
                YawBeforeDeg = Math.Round(yaw0, 2),
                YawAfterDeg = Math.Round(yaw1, 2),
                DeltaYawDeg = Math.Round(deltaYaw, 2),
                OwnedKeys = HardwareInputSimulator.GetOwnedKeys().Count
            });

            if (Math.Abs(deltaYaw) < 6.0 || Math.Abs(deltaYaw) > 165.0)
            {
                return Fail(
                    $"转镜标定异常：dx=+{calDx}px 仅测得偏角 {deltaYaw:+0.0;-0.0}°（合理范围 6°~165°），请确认游戏处于 3D 自由视角且未遮挡。",
                    diag.DirectoryPath);
            }

            int sign = deltaYaw >= 0 ? 1 : -1;
            double pxPerDeg = Math.Round(Math.Abs(calDx / deltaYaw), 3);
            _calibration = _calibration with
            {
                YawPxPerDeg = pxPerDeg,
                YawSign = sign,
                IsYawCalibrated = true,
                LastCalibratedUtc = DateTime.UtcNow
            };
            NavCalibrationStore.Save(_calibration);

            string msg =
                $"转镜标定完成：{yaw0:F1}° -> {yaw1:F1}° (Δ={deltaYaw:+0.0;-0.0}°) => " +
                $"{pxPerDeg:F2} px/deg (sign={(sign > 0 ? "+1" : "-1")})，已写入 nav_calibration.json";
            _logger.LogInformation("[CameraServo] {Message}", msg);
            onPreview?.Invoke(new NavLabPreviewEvent(msg, null, null));

            return new CameraOperationResult(
                Succeeded: true,
                Message: msg,
                MeasuredYawDeg: yaw1,
                YawErrorDeg: 0.0,
                CalibratedPxPerDeg: pxPerDeg,
                CalibratedYawSign: sign,
                DiagnosticDir: diag.DirectoryPath,
                OwnedKeysCount: HardwareInputSimulator.GetOwnedKeys().Count);
        }
        catch (OperationCanceledException)
        {
            return Fail("转镜标定已取消或触发 F12 急停。", diag.DirectoryPath);
        }
        finally
        {
            HardwareInputSimulator.ReleaseOwnedKeys(_inputOwner);
        }
    }

    /// <summary>
    /// Smoothly aligns camera world yaw to targetWorldYawDeg using segmented damping curve.
    /// When verifyWithMap is true, closes the loop with M-map verification (up to 3 rounds) within toleranceDeg.
    /// </summary>
    public async Task<CameraOperationResult> AlignCameraYawAsync(
        double targetWorldYawDeg,
        double toleranceDeg = 4.0,
        bool verifyWithMap = true,
        string? targetPlayerName = null,
        Action<NavLabPreviewEvent>? onPreview = null,
        CancellationToken ct = default,
        bool stationary = false)
    {
        // A stationary bank scan must never inject a forward probe, even after a long idle wait.
        if (stationary && (verifyWithMap || !_poseTracker.Current.IsAnchored || !_poseTracker.Current.IsCacheRegistered ||
            !_processDetector.IsGameForeground() || !double.IsFinite(targetWorldYawDeg)))
            return Fail("Stationary turn requires a registered foreground pose.");
        IntPtr hwnd = _processDetector.FindMainWindowHandle();
        if (hwnd == IntPtr.Zero)
            return Fail("未检测到《星布谷地》游戏窗口。");
        if (!EnsureGameForeground(ct))
            return Fail("无法将《星布谷地》切换至前台或已触发急停。");

        double targetYaw = NavigationMath.NormalizeDeg360(targetWorldYawDeg);
        double tol = Math.Clamp(toleranceDeg, 1.5, 20.0);
        var diag = verifyWithMap ? NavDiagnosticSession.Create("align_yaw") : null;

        try
        {
            if (verifyWithMap || (!stationary && !_poseTracker.IsPoseFresh(TimeSpan.FromSeconds(3))))
            {
                onPreview?.Invoke(new NavLabPreviewEvent("正在轻点 W 并读取当前 M 图镜头角...", null, null));
                await TapBodyAlignAsync(ct).ConfigureAwait(false);
                var initObs = await _poseTracker.ReprobeViaMapAsync(
                    targetPlayerName: targetPlayerName,
                    assumeZeroBodyOffset: true,
                    closeMapAfter: true,
                    diagnostics: diag,
                    onPreview: onPreview,
                    ct: ct).ConfigureAwait(false);
                if (!initObs.Succeeded)
                    return Fail($"转镜前初始重锚失败：{initObs.Message}", diag?.DirectoryPath);
            }

            int maxRounds = verifyWithMap ? 5 : stationary ? 6 : 1;
            double effectivePxPerDeg = stationary ? _bankPxPerDeg ?? _calibration.YawPxPerDeg : _calibration.YawPxPerDeg;
            int effectiveSign = _calibration.YawSign;
            double currentYaw = _poseTracker.Current.CameraYawDeg;
            double errDeg = NavigationMath.WrapDeg180(targetYaw - currentYaw);

            for (int round = 1; round <= maxRounds; round++)
            {
                CheckAbort(ct);
                if (Math.Abs(errDeg) <= tol)
                    break;

                double prevYaw = currentYaw;
                double gain = verifyWithMap ? EvaluateGainRatio(Math.Abs(errDeg)) : 1.0;
                int dx = (int)Math.Round(effectiveSign * errDeg * effectivePxPerDeg * gain);
                if (dx == 0)
                    dx = Math.Sign(effectiveSign * errDeg);
                dx = Math.Clamp(dx, -2600, 2600);

                onPreview?.Invoke(new NavLabPreviewEvent(
                    $"转镜第 {round}/{maxRounds} 轮：当前 {currentYaw:F1}° -> 目标 {NavigationMath.FormatCompassLabel(targetYaw)} " +
                    $"(误差 {errDeg:+0.0;-0.0}°，发送 dx={dx:+0;-0}px @ {effectivePxPerDeg:F1}px/deg)...",
                    null, null));

                if (!SendRelativeMouseSmooth(dx, 0, ct))
                    return Fail("水平转镜中断（失焦或触发 F12 急停）。", diag?.DirectoryPath);

                double predictedDelta = (effectiveSign * dx) / Math.Max(effectivePxPerDeg, 0.1);
                _poseTracker.PredictAfterCameraTurn(predictedDelta);
                currentYaw = _poseTracker.Current.CameraYawDeg;
                errDeg = NavigationMath.WrapDeg180(targetYaw - currentYaw);

                await Task.Delay(120, ct).ConfigureAwait(false);

                if (verifyWithMap)
                {
                    await TapBodyAlignAsync(ct).ConfigureAwait(false);
                    var obs = await _poseTracker.ReprobeViaMapAsync(
                        targetPlayerName: targetPlayerName,
                        assumeZeroBodyOffset: true,
                        closeMapAfter: true,
                        diagnostics: diag,
                        onPreview: onPreview,
                        ct: ct).ConfigureAwait(false);
                    if (!obs.Succeeded)
                        return Fail($"转镜后 M 图复核失败：{obs.Message}", diag?.DirectoryPath);

                    currentYaw = obs.TrueCameraYawDeg;
                    errDeg = NavigationMath.WrapDeg180(targetYaw - currentYaw);

                    // Online adaptive secant update: immediately learns real px/deg even before running 2A calibration.
                    double actualDelta = NavigationMath.WrapDeg180(currentYaw - prevYaw);
                    if (Math.Abs(actualDelta) >= 4.0 && Math.Abs(dx) >= 40)
                    {
                        double observedScale = Math.Clamp(Math.Abs(dx / actualDelta), 1.0, 60.0);
                        int observedSign = Math.Sign(dx) * Math.Sign(actualDelta);
                        effectivePxPerDeg = _calibration.IsYawCalibrated
                            ? effectivePxPerDeg * 0.4 + observedScale * 0.6
                            : observedScale;
                        effectiveSign = observedSign;

                        if (!_calibration.IsYawCalibrated)
                        {
                            _calibration = _calibration with
                            {
                                YawPxPerDeg = Math.Round(observedScale, 3),
                                YawSign = observedSign,
                                IsYawCalibrated = true,
                                LastCalibratedUtc = DateTime.UtcNow
                            };
                            NavCalibrationStore.Save(_calibration);
                        }
                    }
                }
            }

            bool ok = Math.Abs(errDeg) <= tol || (!verifyWithMap && !stationary);
            string msg =
                $"水平转镜{(ok ? "完成" : "未完全收敛")}：目标 {NavigationMath.FormatCompassLabel(targetYaw)} · " +
                $"当前 {NavigationMath.FormatCompassLabel(currentYaw)} · 残差 {errDeg:+0.0;-0.0}° " +
                $"(标定 {effectivePxPerDeg:F2} px/deg)";
            _logger.LogInformation("[CameraServo] {Message}", msg);
            diag?.SaveJson("align_yaw_result.json", new
            {
                TargetYawDeg = targetYaw,
                FinalYawDeg = Math.Round(currentYaw, 2),
                ResidualDeg = Math.Round(errDeg, 2),
                Calibration = _calibration,
                OwnedKeys = HardwareInputSimulator.GetOwnedKeys().Count
            });
            onPreview?.Invoke(new NavLabPreviewEvent(msg, null, null));

            return new CameraOperationResult(
                Succeeded: ok,
                Message: msg,
                MeasuredYawDeg: currentYaw,
                YawErrorDeg: errDeg,
                CalibratedPxPerDeg: _calibration.YawPxPerDeg,
                CalibratedYawSign: _calibration.YawSign,
                DiagnosticDir: diag?.DirectoryPath,
                OwnedKeysCount: HardwareInputSimulator.GetOwnedKeys().Count);
        }
        catch (OperationCanceledException)
        {
            return Fail("水平转镜已取消或触发 F12 急停。", diag?.DirectoryPath);
        }
        finally
        {
            HardwareInputSimulator.ReleaseOwnedKeys(_inputOwner);
        }
    }

    // Use the bank facing pulse to measure both landing position and camera bearing.
    // Keep the first sample short enough to disambiguate a turn across north.
    internal async Task<MapReprobeObservation> FaceBankAsync(double target, Func<bool> dry, Func<double>? margin, NavDiagnosticSession diag,
        CancellationToken ct, string? targetPlayerName = null)
    {
        bool usedForward = false;
        double? pendingScale = null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            CheckAbort(ct);
            var stand = _poseTracker.Current;
            double before = stand.CameraYawDeg;
            double requested = NavigationMath.WrapDeg180(target - before);
            // A short correction can turn faster than the preceding large sample.
            double step = attempt == 0 && !_bankPxPerDeg.HasValue ? Math.Clamp(requested * .7, -65, 65)
                : attempt == 0 ? requested : requested * .75;
            double scale = _bankPxPerDeg ?? _calibration.YawPxPerDeg;
            _logger.LogInformation("[CameraServo] View approach yaw={Before:F1} target={Target:F1} step={Step:F1}", before, target, step);
            var turn = await AlignCameraYawAsync(before + step, toleranceDeg: 1.5, verifyWithMap: false,
                ct: ct, stationary: true).ConfigureAwait(false);
            if (!turn.Succeeded) throw new InvalidOperationException(turn.Message);
            if (!await _poseTracker.EnsureWorldScreenAsync(_processDetector.FindMainWindowHandle(), ct).ConfigureAwait(false))
                throw new InvalidOperationException("岸边无法确认游戏处于可操作状态。");
            // Never stack forward alignment steps on a narrow bank. S exposes the opposite bearing.
            // Save the single waterward pulse for the final alignment on a large turn.
            bool reverse = usedForward || margin?.Invoke() is not >= .65 || Math.Abs(requested - step) > BankTrimLimitDeg;
            usedForward |= !reverse;
            await TapBodyAlignAsync(ct, reverse ? "S" : "W", reverse ? 55 : 36).ConfigureAwait(false);
            await Task.Delay(200, ct).ConfigureAwait(false);
            async Task<MapReprobeObservation> MeasureAsync(bool centered)
            {
                _poseTracker.PredictAfterFaceTurn(reverse ? 180 : 0);
                return await _poseTracker.ReprobeViaMapAsync(targetPlayerName, assumeZeroBodyOffset: !reverse,
                    diagnostics: diag, ct: ct, centerPlayerForElevation: centered).ConfigureAwait(false);
            }
            var fix = await MeasureAsync(false).ConfigureAwait(false);
            bool Shifted() => double.Hypot(_poseTracker.Current.GridCol - stand.GridCol,
                _poseTracker.Current.GridRow - stand.GridRow) > 3;
            bool Reversed() => IsReversedBankHeading(before, step, fix.TrueCameraYawDeg);
            bool Valid() => fix.Succeeded && fix.RegisteredCacheCell is not null && !Shifted() && !Reversed() &&
                fix.HeadingSource == MapHeadingSource.OrangeArrow &&
                Math.Abs(NavigationMath.WrapDeg180(fix.ArrowWorldYawDeg - fix.TrueCameraYawDeg - (reverse ? 180 : 0))) < 1;
            if (!Valid() && (fix.Succeeded || fix.ArrowOccluded))
            {
                await Task.Delay(350, ct).ConfigureAwait(false);
                if (!reverse && fix.Succeeded && fix.RegisteredCacheCell is not null && !Shifted() &&
                    Reversed() && dry() && Math.Abs(requested) < 45 &&
                    await _poseTracker.EnsureWorldScreenAsync(_processDetector.FindMainWindowHandle(), ct).ConfigureAwait(false))
                {
                    _logger.LogWarning("[CameraServo] Implausible bank heading, checking opposite bearing once.");
                    reverse = true;
                    await TapBodyAlignAsync(ct, "S", 55).ConfigureAwait(false);
                    await Task.Delay(200, ct).ConfigureAwait(false);
                }
                var first = fix;
                fix = await MeasureAsync(true).ConfigureAwait(false);
                // The single-frame blur guard can preserve the old camera yaw despite
                // two consistent reverse-facing arrows in independently registered views.
                if (reverse && !Valid() && !Shifted() && ConfirmReverseBearing(first, fix) &&
                    !IsReversedBankHeading(before, step, fix.ArrowWorldYawDeg - 180))
                {
                    double yaw = NavigationMath.NormalizeDeg360(fix.ArrowWorldYawDeg - 180);
                    _poseTracker.RecalibrateCameraYawFromMeasuredBearing(fix.TrueCameraYawDeg, yaw);
                    fix = fix with { TrueCameraYawDeg = yaw };
                }
            }
            if (!Valid())
                throw new InvalidOperationException("转向后无法确认岸边位置或朝向。" + fix.Message);
            double measured = NavigationMath.WrapDeg180(fix.TrueCameraYawDeg - before);
            double residual = NavigationMath.WrapDeg180(target - fix.TrueCameraYawDeg);
            // A delayed turn can make a subsequent sample look twice as fast. Drop that
            // scale when a large command barely turns the camera in the intended direction.
            if (scale < .8 * _calibration.YawPxPerDeg && Math.Abs(step) >= 45 && measured / step is > 0 and < .5)
                _bankPxPerDeg = null;
            else if (EstimateBankScale(scale, step, measured, _calibration.YawPxPerDeg) is double candidate)
            {
                // Changing from a forward to a reverse pulse can contaminate a single yaw delta.
                if (AcceptBankScale(scale, candidate, pendingScale)) _bankPxPerDeg = candidate;
                pendingScale = candidate;
            }
            _logger.LogInformation("[CameraServo] View measuredYaw={Yaw:F1} residual={Error:F1} scale={Scale:F2} reverse={Reverse}",
                fix.TrueCameraYawDeg, residual, _bankPxPerDeg ?? scale, reverse);
            // The stationary handoff trims the final small residual without another movement or map open.
            if (Math.Abs(residual) <= BankTrimLimitDeg || !dry()) return fix;
        }
        throw new InvalidOperationException("无法将镜头对准水面。");
    }

    internal static bool ConfirmReverseBearing(MapReprobeObservation first, MapReprobeObservation second) =>
        first.Succeeded && second.Succeeded && first.RegisteredCacheCell is { } cell && second.RegisteredCacheCell == cell &&
        first.HeadingSource == MapHeadingSource.OrangeArrow && second.HeadingSource == MapHeadingSource.OrangeArrow &&
        !first.ArrowOccluded && !second.ArrowOccluded && first.PhaseCorrelationResponse >= .45 && second.PhaseCorrelationResponse >= .45 &&
        Math.Abs(NavigationMath.WrapDeg180(first.ArrowWorldYawDeg - second.ArrowWorldYawDeg)) <= 4;

    internal static bool IsReversedBankHeading(double before, double step, double measured) =>
        Math.Abs(step) <= 45 && Math.Abs(NavigationMath.WrapDeg180(measured - before - step)) > 120;

    internal static bool AcceptBankScale(double scale, double candidate, double? previous) =>
        candidate / scale is >= .72 and <= 1.4 ||
        previous is double other && candidate / other is >= .85 and <= 1.15;

    internal static double? EstimateBankScale(double scale, double step, double measured, double baseline)
    {
        if (Math.Abs(step) is not (>= 20 and <= 95) || Math.Abs(measured) >= 170 ||
            measured / step is not (>= .60 and <= 2.6)) return null;
        // Multiple noisy arrow readings must not compound beyond one calibration window.
        double candidate = scale * step / measured;
        return candidate / baseline is >= .38 and <= 1.67 ? Math.Clamp(candidate, .2, 80) : null;
    }

    public static double EvaluateGainRatio(double absErrDeg)
    {
        for (int i = 0; i < ErrorStopsDeg.Length; i++)
        {
            if (absErrDeg <= ErrorStopsDeg[i])
                return ErrorGainRatios[i];
        }
        return ErrorGainRatios[^1];
    }

    internal bool SendRelativeMouseSmooth(int dx, int dy, CancellationToken ct)
    {
        if (dx == 0 && dy == 0) return true;
        int steps = Math.Max(1, (int)Math.Ceiling(Math.Max(Math.Abs(dx), Math.Abs(dy)) / (double)MaxMouseSubStepPx));
        int accX = 0, accY = 0;

        for (int i = 1; i <= steps; i++)
        {
            if (ct.IsCancellationRequested || AutomationFrameHelper.IsF12Pressed() || !_processDetector.IsGameForeground())
                return false;

            int targetX = (int)Math.Round(dx * (i / (double)steps));
            int targetY = (int)Math.Round(dy * (i / (double)steps));
            int stepX = targetX - accX;
            int stepY = targetY - accY;
            accX = targetX;
            accY = targetY;

            if (stepX == 0 && stepY == 0) continue;

            var input = new User32.INPUT
            {
                type = User32.INPUTTYPE.INPUT_MOUSE,
                mi = new User32.MOUSEINPUT
                {
                    dx = stepX,
                    dy = stepY,
                    dwFlags = User32.MOUSEEVENTF.MOUSEEVENTF_MOVE,
                    dwExtraInfo = (IntPtr)HardwareInputSimulator.AutomationInputMarker
                }
            };
            if (User32.SendInput(1, [input], Marshal.SizeOf<User32.INPUT>()) != 1) return false;
            if (i < steps)
                Thread.Sleep(4);
        }
        return true;
    }

    private async Task TapBodyAlignAsync(CancellationToken ct, string key = "W", int holdMs = BodyAlignTapMs)
    {
        CheckAbort(ct);
        if (!AutomationInputHelper.TryKeyDown(_processDetector, _inputOwner, key))
            throw new OperationCanceledException("游戏窗口失去焦点，无法对齐角色朝向。");
        try
        {
            await Task.Delay(holdMs, ct).ConfigureAwait(false);
        }
        finally
        {
            AutomationInputHelper.KeyUpSafe(_inputOwner, key);
        }
        await Task.Delay(90, ct).ConfigureAwait(false);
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

    private CameraOperationResult Fail(string message, string? diagDir = null) => new(
        Succeeded: false,
        Message: message,
        MeasuredYawDeg: null,
        YawErrorDeg: null,
        CalibratedPxPerDeg: _calibration.YawPxPerDeg,
        CalibratedYawSign: _calibration.YawSign,
        DiagnosticDir: diagDir,
        OwnedKeysCount: HardwareInputSimulator.GetOwnedKeys().Count);
}
