using System;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.GameTask.AutoFishing;
using BetterPetitPlanet.GameTask.Common;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Localization;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Recovery;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;
using BetterPetitPlanet.GameTask.Patrol.Coast;
using BetterPetitPlanet.GameTask.Patrol.Fishing;
using OpenCvSharp;
using Serilog;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Runtime;

public sealed class LiveFishingStopRunner(
    IFishingPatrolActions? actions = null,
    Func<CancellationToken, Task<StopResult>>? fishRound = null,
    int maxRoundsPerStop = 3,
    StaminaGuardController? stamina = null,
    ICaptureFrameSource? frames = null,
    nint hwnd = default,
    Func<bool>? canAct = null,
    Func<Mat, bool>? hudReady = null,
    Func<Mat, string?>? readText = null,
    INavGridProvider? grid = null,
    MotionProfile? profile = null,
    INavInput? input = null,
    Guid runId = default) : IFishingStopRunner
{
    private static readonly KeyMask[] Directions = [KeyMask.W, KeyMask.W | KeyMask.D, KeyMask.D,
        KeyMask.S | KeyMask.D, KeyMask.S, KeyMask.S | KeyMask.A, KeyMask.A, KeyMask.W | KeyMask.A];
    private readonly MotionProfile _profile = profile ?? new();
    private readonly RecoveryPolicy _recovery = new();
    public int LastCaughtCount { get; private set; }
    internal double MaxDriftCells { get; set; } = 6.0;
    internal bool IsInland { get; set; }
    internal Action<StopResult, int>? OnOpportunisticStop { get; set; }
    private INavigationDigitalTwin? _twin;
    private GroundMotion? _ground;
    private long _moveScanCooldownUntilMs;
    private long _lastMoveScanHitMs = long.MinValue;
    private int _moveScanConsecutiveHits;
    private bool _inOpportunisticFish;
    private bool _lastPreflightRejected;
    private bool _moveScanDisabledForSlowInference;

    // The coordinator creates the final twin only after the initial position fix.
    internal void Bind(INavigationDigitalTwin twin, GroundMotion ground) => (_twin, _ground) = (twin, ground);

    internal bool TryMoveScan(Mat frame)
    {
        if (_moveScanDisabledForSlowInference || _inOpportunisticFish || fishRound is not null || actions is not AutoFishingService quickFishing)
            return false;
        if (quickFishing.LastQuickScanElapsedMs > 250)
        {
            _moveScanDisabledForSlowInference = true;
            Log.Information("[MoveScan] Disabled mid-walk scan because QuickScan latency {LatencyMs}ms exceeds real-time budget", quickFishing.LastQuickScanElapsedMs);
            return false;
        }
        long now = Environment.TickCount64;
        if (now < _moveScanCooldownUntilMs) return false;
        if (_twin?.Current is not { } pose || !pose.PositionValid || !pose.NorthTrusted || !pose.PitchLocked) return false;
        if (grid is not null && !IsNearCoastWater(grid, pose.State)) return false;

        var sampleCtx = new FishingSampleContext(
            grid?.Metadata.Key.ToString() ?? "unknown",
            pose.State.Col, pose.State.Row, pose.State.Layer,
            pose.State.CameraYawDeg, pose.State.CameraYawDeg,
            "move_scan");
        long scanStartMs = Environment.TickCount64;
        var scan = quickFishing.QuickScanFishShadowDetailed(frame, sampleCtx);
        long scanElapsedMs = Environment.TickCount64 - scanStartMs;
        if (scanElapsedMs > 250)
        {
            _moveScanDisabledForSlowInference = true;
            Log.Information("[MoveScan] Disabled mid-walk scan after slow QuickScan ({LatencyMs}ms)", scanElapsedMs);
        }
        if (scan.RawCount > 0)
        {
            FishingHotspotRecorder.RecordShadow(
                grid?.Metadata.Key.ToString() ?? "unknown",
                pose.State.Col, pose.State.Row, pose.State.Layer,
                pose.State.CameraYawDeg, pose.State.CameraYawDeg,
                scan.RawCount, scan.CastableCount,
                scan.BestNormX, scan.BestNormY, scan.BestDist, scan.BestConf,
                "move_scan");
        }
        if (!scan.HasCenteredMoveTarget)
        {
            _moveScanConsecutiveHits = 0;
            return false;
        }
        bool highConfImmediate = scan.BestConf >= 0.65f &&
            scan.BestNormX is >= 0.18 and <= 0.82 &&
            scan.BestNormY is >= 0.11 and <= 0.60;
        if (highConfImmediate)
        {
            _moveScanConsecutiveHits = 0;
            _lastMoveScanHitMs = now;
            Log.Information("[MoveScan] Spotted high-conf fish (1-frame) mid-walk at ({Col:F2},{Row:F2}) camYaw={Yaw:F1} nx={Nx:F2} ny={Ny:F2} dist={Dist:F2} conf={Conf:F2}",
                pose.State.Col, pose.State.Row, pose.State.CameraYawDeg, scan.BestNormX, scan.BestNormY, scan.BestDist, scan.BestConf);
            return true;
        }
        if (_lastMoveScanHitMs != long.MinValue && (now - _lastMoveScanHitMs) <= 850)
            _moveScanConsecutiveHits++;
        else
            _moveScanConsecutiveHits = 1;
        _lastMoveScanHitMs = now;
        if (_moveScanConsecutiveHits < 2)
            return false;
        _moveScanConsecutiveHits = 0;
        Log.Information("[MoveScan] Spotted centered fish (2-frame confirmed) mid-walk at ({Col:F2},{Row:F2}) camYaw={Yaw:F1} nx={Nx:F2} ny={Ny:F2} dist={Dist:F2} conf={Conf:F2}",
            pose.State.Col, pose.State.Row, pose.State.CameraYawDeg, scan.BestNormX, scan.BestNormY, scan.BestDist, scan.BestConf);
        return true;
    }

    internal async Task FishOpportunisticAsync(TwinFrame pose, CancellationToken ct)
    {
        if (_inOpportunisticFish || grid is null) return;
        _inOpportunisticFish = true;
        long moveScanStartTs = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            var cell = CoastSweepRunner.StartCell(grid, pose.State);
            double waterYaw = pose.State.CameraYawDeg;
            var goal = new NavGoal(cell, 2.0, false, null) { AllowPerimeterStop = true };
            // During move-scan, the player is already physically stopped on live 3D shoreline;
            // allow casting even if 3-4 cells of dead-reckoning drift map pose onto an adjacent coast cell.
            bool safe = _recovery.IsSafeDryStandingCell(grid, cell, pose.State.ElevationM, allowPerimeterStop: true)
                        || IsNearCoastWater(grid, pose.State);
            var arrival = new Arrival(goal, pose, null, 0, safe);
            var stop = new PatrolStop(goal, waterYaw, 0, ImmutableHashSet<CellId>.Empty, 0, waterYaw);
            var res = await FishAsync(arrival, stop, ct, source: "move_scan").ConfigureAwait(false);
            double totalMs = System.Diagnostics.Stopwatch.GetElapsedTime(moveScanStartTs).TotalMilliseconds;
            Log.Information("[MoveScanDone] result={Result} catches={Catches} totalMs={Elapsed:F1}", res, LastCaughtCount, totalMs);
            OnOpportunisticStop?.Invoke(res, LastCaughtCount);
            long cooldownMs = res == StopResult.Caught ? 1200 : 2500;
            _moveScanCooldownUntilMs = Environment.TickCount64 + cooldownMs;
        }
        finally
        {
            _inOpportunisticFish = false;
        }
    }

    private static bool IsNearCoastWater(INavGridProvider navGrid, TwinState state)
    {
        var center = CoastSweepRunner.StartCell(navGrid, state);
        if (navGrid.TryGet(center, out var cur) && (cur.Tags & CoastContour.Band) != 0)
            return true;
        for (int dx = -3; dx <= 3; dx++)
        for (int dy = -3; dy <= 3; dy++)
        {
            var n = new CellId(center.Col + dx, center.Row + dy, center.Layer);
            if (navGrid.TryGet(n, out var cell) && (cell.Tags & CoastContour.Band) != 0)
                return true;
        }
        return false;
    }

    internal static bool CanUseFishingService(IFishingPatrolActions? service, Guid runId) =>
        service is not IAutoFishingService { IsRunning: true } ||
        service is AutoFishingService fishing && fishing.OwnsPatrol(runId);

    private bool SafeToAct() => (canAct?.Invoke() ?? true) && (_ground?.InputsReleased ?? true)
        && CanUseFishingService(actions, runId);

    public Task<StopResult> FishAsync(Arrival stand, PatrolStop stop, CancellationToken ct) =>
        FishAsync(stand, stop, ct, source: "waypoint");

    internal async Task<StopResult> FishAsync(Arrival stand, PatrolStop stop, CancellationToken ct, string source)
    {
        ct.ThrowIfCancellationRequested();
        var state = (_twin?.Current ?? stand.Pose).State;
        Log.Information("Fishing stop {Cell} source={Source} error={Error:F2} drift={Drift:F2} waterYaw={Yaw:F1}",
            stand.Goal.Cell, source, stand.ErrorCells, state.EstimatedDriftCells, stop.WaterYawDeg);
        LastCaughtCount = 0;
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        var result = await RunRoundsAsync(stand, stop, source, ct).ConfigureAwait(false);
        double elapsedMs = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (LastCaughtCount > 0)
        {
            var endState = (_twin?.Current ?? stand.Pose).State;
            FishingHotspotRecorder.RecordCatch(
                grid?.Metadata.Key.ToString() ?? "unknown",
                endState.Col, endState.Row, endState.Layer,
                stop.WaterYawDeg, endState.CameraYawDeg,
                LastCaughtCount, elapsedMs, source);
        }
        if (LastCaughtCount > 0 || result == StopResult.Rejected)
        {
            FishingSampleCollector.Shared.LogSummary();
        }
        string rejectReason = result != StopResult.Rejected
            ? "None"
            : _lastPreflightRejected
                ? "Preflight"
                : actions is AutoFishingService afs && afs.LastStopRejectReason != "None"
                    ? afs.LastStopRejectReason
                    : "Preflight";
        Log.Information("Fishing stop {Cell} StopResult={StopResult} rejectReason={RejectReason} catches={Catches} elapsedMs={Elapsed:F3}",
            stand.Goal.Cell, result, rejectReason, LastCaughtCount, elapsedMs);
        return result;
    }

    private async Task<StopResult> RunRoundsAsync(Arrival stand, PatrolStop stop, string source, CancellationToken ct)
    {
        _lastPreflightRejected = false;
        bool allowNearCoast = string.Equals(source, "move_scan", StringComparison.Ordinal);
        if (!CanFishFrom(stand, stop, allowNearCoast))
        {
            _lastPreflightRejected = true;
            var pose = _twin?.Current ?? stand.Pose;
            double error = NavMath.Distance(pose.State.Col - stand.Goal.Cell.Col, pose.State.Row - stand.Goal.Cell.Row);
            Log.Information("Fishing preflight rejected safe={Safe} sameGoal={Same} phase={Phase} valid={Valid} keys={Keys} speed={Speed} pose=({Col:F2},{Row:F2},{Layer}) error={Error:F2} drift={Drift:F2}",
                stand.IsSafeStand, stand.Goal.Cell == stop.Goal.Cell, pose.Phase, pose.PositionValid, pose.State.ActiveKeys,
                pose.State.SpeedMps, pose.State.Col, pose.State.Row, pose.State.Layer, error, pose.State.EstimatedDriftCells);
            return StopResult.Rejected;
        }
        if (!SafeToAct()) return StopResult.Interrupted;
        if (maxRoundsPerStop < 1) return StopResult.Unknown;

        var service = actions as IAutoFishingService;
        var result = StopResult.Unknown;
        for (int round = 0; round < maxRoundsPerStop; round++)
        {
            if (input is { IsPausedForFocus: true })
                await input.WaitForFocusAsync(ct).ConfigureAwait(false);
            StopResult? abort;
            try { abort = await CheckReadyAsync(ct).ConfigureAwait(false); }
            catch (TimeoutException) { abort = StopResult.OutOfFood; }
            Log.Information("Fishing round {Round} stamina/HUD={Readiness}", round + 1,
                abort?.ToString() ?? (frames is null ? "Unchecked" : "Ready"));
            if (abort.HasValue)
            {
                if (abort.Value == StopResult.Interrupted && input is { IsPausedForFocus: true })
                {
                    await input.WaitForFocusAsync(ct).ConfigureAwait(false);
                    return LastCaughtCount > 0 ? StopResult.Caught : StopResult.NoFish;
                }
                return abort.Value;
            }
            ct.ThrowIfCancellationRequested();
            if (!SafeToAct())
            {
                if (input is { IsPausedForFocus: true })
                {
                    await input.WaitForFocusAsync(ct).ConfigureAwait(false);
                    return LastCaughtCount > 0 ? StopResult.Caught : StopResult.NoFish;
                }
                return StopResult.Interrupted;
            }
            // Fast sea-facing fish check before body-turn pulse or heavy FishAtStopAsync startup:
            // round 0 uses 2 frames (~0.25s) to avoid wave occlusion; follow-up rounds use 1 frame (~40ms)
            // so single-fish stops exit immediately after a catch without re-entering AutoFishingService.
            AutoFishingService.QuickScanResult lastScan = default;
            if (fishRound is null && frames is not null && actions is AutoFishingService quickFishing)
            {
                int scans = round == 0 ? (source == "move_scan" ? 1 : 2) : 1;
                bool foundFish = false;
                for (int scan = 0; scan < scans && !foundFish; scan++)
                {
                    if (scan > 0) await Task.Delay(60, ct).ConfigureAwait(false);
                    using var shot = await frames.CaptureAsync(ct).ConfigureAwait(false);
                    if (shot is not null && !shot.Image.Empty())
                    {
                        var st = (_twin?.Current ?? stand.Pose).State;
                        var scanSampleCtx = new FishingSampleContext(
                            grid?.Metadata.Key.ToString() ?? "unknown",
                            st.Col, st.Row, st.Layer,
                            stop.WaterYawDeg, st.CameraYawDeg,
                            source);
                        var res = quickFishing.QuickScanFishShadowDetailed(shot.Image, scanSampleCtx, IsInland ? 0.85 : null);
                        lastScan = res;
                        if (res.RawCount > 0 && source != "move_scan")
                        {
                            FishingHotspotRecorder.RecordShadow(
                                grid?.Metadata.Key.ToString() ?? "unknown",
                                st.Col, st.Row, st.Layer,
                                stop.WaterYawDeg, st.CameraYawDeg,
                                res.RawCount, res.CastableCount,
                                res.BestNormX, res.BestNormY, res.BestDist, res.BestConf,
                                source);
                        }
                        if (res.HasCastable) foundFish = true;
                        else if (res.RawCount == 0) break;
                    }
                }
                if (!foundFish) return LastCaughtCount > 0 ? StopResult.Caught : StopResult.NoFish;
            }
            if (round == 0 && !await FaceAsync(stop.WaterYawDeg, ct).ConfigureAwait(false))
                return StopResult.Rejected;
            ct.ThrowIfCancellationRequested();
            if (!SafeToAct()) return StopResult.Interrupted;
            if (!StillDry(stand, allowNearCoast)) return StopResult.Rejected;
            bool steppedCloser = false;
            if (round == 0 && fishRound is null && lastScan.HasCastable &&
                (!IsInland
                    ? (lastScan.BestNormY is > 0 and < 0.26 || lastScan.BestDist > 0.34)
                    : (lastScan.BestNormY is > 0 and < 0.18)))
            {
                int holdMs = IsInland ? 220 : (lastScan.BestNormY is > 0 and < 0.16 ? 520 : 380);
                steppedCloser = await TryStepTowardWaterAsync(stop.WaterYawDeg, holdMs, "pre-cast-far", ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (!SafeToAct()) return StopResult.Interrupted;
            }
            if (fishRound is null && service is { AutoCastEnabled: false })
            {
                Log.Warning("Fishing stop {Cell} skipped because AutoCastEnabled=false", stand.Goal.Cell);
                return StopResult.Unknown;
            }
            if (fishRound is null && actions is null) return StopResult.Unknown;

            int caught = 0;
            try
            {
                if (fishRound is not null)
                {
                    Log.Information("Fishing round {Round} calling fishRound", round + 1);
                    result = await fishRound(ct).ConfigureAwait(false);
                    if (result == StopResult.Caught) caught = 1;
                }
                else
                {
                    int before = service?.CaughtCount ?? 0;
                    Log.Information("Fishing round {Round} calling FishAtStopAsync", round + 1);
                    if (actions is AutoFishingService fishing && input is not null)
                    {
                        var st = (_twin?.Current ?? stand.Pose).State;
                        var roundSampleCtx = new FishingSampleContext(
                            grid?.Metadata.Key.ToString() ?? "unknown",
                            st.Col, st.Row, st.Layer,
                            stop.WaterYawDeg, st.CameraYawDeg,
                            source);
                        await using var controls = new FishingInputs(input);
                        result = await fishing.FishAtStopAsync(ct, controls.SendAsync, roundSampleCtx).ConfigureAwait(false);
                        // If casting failed due to out-of-range aim and a fish shadow is still visible,
                        // sidestep left/right toward an off-center fish (or step closer if centered and far) and retry once.
                        if (result == StopResult.Rejected &&
                            fishing.LastStopRejectReason == "AimFailed" &&
                            round == 0 && frames is not null && SafeToAct())
                        {
                            using var retryShot = await frames.CaptureAsync(ct).ConfigureAwait(false);
                            if (retryShot is not null && !retryShot.Image.Empty())
                            {
                                var retryScan = fishing.QuickScanFishShadowDetailed(retryShot.Image, roundSampleCtx);
                                if (retryScan.RawCount > 0)
                                {
                                    bool moved = false;
                                    if (retryScan.BestNormX is > 0.0 and < 0.38 or > 0.62 and < 1.0)
                                    {
                                        moved = await TrySidestepTowardFishAsync(stop.WaterYawDeg, retryScan.BestNormX, 420, "retry-aim-lateral", ct).ConfigureAwait(false);
                                    }
                                    else if (!steppedCloser && retryScan.BestNormY is > 0.08 and < 0.45)
                                    {
                                        moved = await TryStepTowardWaterAsync(stop.WaterYawDeg, 420, "retry-aim-failed", ct).ConfigureAwait(false);
                                        if (moved) steppedCloser = true;
                                    }
                                    if (moved)
                                    {
                                        Log.Information("Fishing round {Round} retrying FishAtStopAsync after reposition", round + 1);
                                        result = await fishing.FishAtStopAsync(ct, controls.SendAsync, roundSampleCtx).ConfigureAwait(false);
                                    }
                                }
                            }
                        }
                    }
                    else
                    {
                        await actions!.FishAtStopAsync(ct).ConfigureAwait(false);
                        result = service is null ? StopResult.Unknown : StopResult.NoFish;
                    }
                    caught = Math.Max(0, (service?.CaughtCount ?? before) - before);
                    if (caught > 0 && result == StopResult.NoFish) result = StopResult.Caught;
                }
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("没有可用食物", StringComparison.Ordinal))
            {
                return StopResult.OutOfFood;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return StopResult.Interrupted;
            }
            catch (TimeoutException)
            {
                return StopResult.Interrupted;
            }
            finally
            {
                // Release only the fishing owner's inputs. INavInput.ReleaseAsync closes the whole session.
                actions?.ReleaseInputs();
            }
            ct.ThrowIfCancellationRequested();
            if (result == StopResult.Interrupted && input is { IsPausedForFocus: true })
            {
                await input.WaitForFocusAsync(ct).ConfigureAwait(false);
                return LastCaughtCount > 0 ? StopResult.Caught : StopResult.NoFish;
            }
            if (!SafeToAct()) return StopResult.Interrupted;
            LastCaughtCount += caught;
            if (result is StopResult.Interrupted or StopResult.OutOfFood) return result;
            if (result != StopResult.Caught) return LastCaughtCount > 0 ? StopResult.Caught : result;
        }
        return result;
    }

    // Navigation owns exclusive input admission for the entire route. Borrow its leases
    // for a single round, including the hold that spans aiming or reeling frames.
    private sealed class FishingInputs(INavInput input) : IAsyncDisposable
    {
        private IAsyncDisposable? _left;
        private Uv? _slot;

        public async Task SendAsync(FishingActionCommand command, CancellationToken ct)
        {
            switch (command)
            {
                case FishingKeyTapCommand { KeyName: "Tab" } key:
                    await input.HoldAsync(KeyMask.Tab, TimeSpan.FromMilliseconds(key.HoldMs), ct).ConfigureAwait(false);
                    Log.Information("NavV2 Fishing Tab submitted");
                    break;
                case FishingKeyTapCommand { KeyName: "Space" } key:
                    await input.HoldAsync(KeyMask.Space, TimeSpan.FromMilliseconds(key.HoldMs), ct).ConfigureAwait(false);
                    Log.Information("NavV2 Fishing Space submitted");
                    break;
                case FishingKeyTapCommand { KeyName: "Escape" } key:
                    await input.HoldAsync(KeyMask.Esc, TimeSpan.FromMilliseconds(key.HoldMs), ct).ConfigureAwait(false);
                    Log.Information("NavV2 Fishing Escape submitted");
                    break;
                case FishingMouseMoveNormalizedCommand move:
                    _slot = new Uv(move.NormX, move.NormY);
                    break;
                case FishingMouseClickCommand when _slot is { } slot:
                    _slot = null;
                    try
                    {
                        await input.ClickAsync(slot, ct).ConfigureAwait(false);
                        Log.Information("NavV2 Fishing rod slot clicked {Slot}", slot);
                    }
                    catch (InvalidOperationException ex) when (ex.Message.StartsWith("CursorMismatch", StringComparison.Ordinal))
                    {
                        Log.Warning("NavV2 Fishing rod slot click skipped (wheel closed / cursor locked): {Msg}", ex.Message);
                    }
                    break;
                case FishingMouseClickCommand click:
                    await input.HoldAsync(KeyMask.LeftMouse, TimeSpan.FromMilliseconds(click.HoldMs), ct).ConfigureAwait(false);
                    break;
                case FishingMouseButtonCommand button:
                    if (button.Pressed)
                        _left ??= await input.PressAsync(KeyMask.LeftMouse, ct).ConfigureAwait(false);
                    else await DisposeAsync().ConfigureAwait(false);
                    break;
                case FishingMouseMoveRelativeCommand drag:
                    var viewport = input.Viewport;
                    int count = Math.Max(1, (int)Math.Ceiling(Math.Max(Math.Abs(drag.Dx) / 60.0, Math.Abs(drag.Dy) / 60.0)));
                    for (int i = 1; i <= count; i++)
                    {
                        double dx = Math.Round((double)drag.Dx * i / count) - Math.Round((double)drag.Dx * (i - 1) / count);
                        double dy = Math.Round((double)drag.Dy * i / count) - Math.Round((double)drag.Dy * (i - 1) / count);
                        await input.MoveRelativeAsync(dx / viewport.Width, dy / viewport.Height, ct).ConfigureAwait(false);
                        if (i != count) await Task.Delay(2, ct).ConfigureAwait(false);
                    }
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported fishing input: {command}");
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_left is null) return;
            await _left.DisposeAsync().ConfigureAwait(false);
            _left = null;
        }
    }

    internal bool CanFishFrom(Arrival stand, PatrolStop stop) =>
        CanFishFrom(stand, stop, allowNearCoastFallback: false);

    private bool CanFishFrom(Arrival stand, PatrolStop stop, bool allowNearCoastFallback) =>
        stand.IsSafeStand && stand.Goal.Cell == stop.Goal.Cell && StillDry(stand, allowNearCoastFallback);

    private bool StillDry(Arrival stand, bool allowNearCoastFallback = false)
    {
        var pose = _twin?.Current ?? stand.Pose;
        var s = pose.State;
        double error = NavMath.Distance(s.Col - stand.Goal.Cell.Col, s.Row - stand.Goal.Cell.Row);
        double maxErr = Math.Max(stand.Goal.ToleranceCells, IsInland ? 2.8 : 2.0);
        if (pose.Phase != MotionPhase.Idle || !pose.PositionValid || s.ActiveKeys != KeyMask.None ||
            s.SpeedMps != 0 || s.Layer != stand.Goal.Cell.Layer ||
            !(error <= maxErr) ||
            !double.IsFinite(s.EstimatedDriftCells) || s.EstimatedDriftCells > MaxDriftCells)
            return false;
        if (grid is null) return true;
        if (_recovery.IsSafeDryStandingCell(grid, CoastSweepRunner.StartCell(grid, s), expectedElevationM: null, allowPerimeterStop: true))
            return true;
        if (stand.IsSafeStand && error <= maxErr &&
            _recovery.IsSafeDryStandingCell(grid, stand.Goal.Cell, expectedElevationM: null, allowPerimeterStop: true))
            return true;
        // During move_scan opportunistic stops, the player is already physically stopped on live 3D shoreline;
        // allow casting even if dead-reckoning drift maps pose onto an adjacent coast water cell.
        return allowNearCoastFallback && stand.IsSafeStand && IsNearCoastWater(grid, s);
    }

    private async Task<bool> TryStepTowardWaterAsync(double waterYawDeg, int holdMs, string reason, CancellationToken ct)
    {
        if (_twin is null || _ground is null || grid is null) return false;
        var pose = _twin.Current;
        if (!pose.PositionValid || !pose.BodyKnown || !pose.NorthTrusted || !pose.PitchLocked) return false;
        var state = pose.State;
        if (Math.Abs(NavMath.Wrap180(waterYawDeg - state.CameraYawDeg)) > 55) return false;
        if (!await FaceAsync(state.CameraYawDeg, ct).ConfigureAwait(false)) return false;

        var (ux, uy) = NavMath.Unit(state.CameraYawDeg);
        double aheadCol = state.Col + ux, aheadRow = state.Row + uy;
        var spec = grid.Metadata.Spec;
        if (aheadCol < 0 || aheadCol >= spec.Width || aheadRow < 0 || aheadRow >= spec.Height)
            return false;
        var ahead = NavMath.Round(new(aheadCol, aheadRow), state.Layer, spec);
        if (grid.TryGet(ahead, out var aheadCell) && (aheadCell.Tags & (Region.Dock | Region.Cliff)) != 0)
            return false;

        try
        {
            await _ground.NudgeAsync(KeyMask.W, holdMs, ct).ConfigureAwait(false);
            var after = _twin.Current.State;
            Log.Information("Fishing step toward water reason={Reason} holdMs={HoldMs} from=({C0:F2},{R0:F2}) to=({C1:F2},{R1:F2})",
                reason, holdMs, state.Col, state.Row, after.Col, after.Row);
            return true;
        }
        catch (InvalidOperationException ex)
        {
            Log.Debug("Fishing step toward water skipped reason={Reason} error={Error}", reason, ex.Message);
            return false;
        }
    }

    private async Task<bool> TrySidestepTowardFishAsync(double waterYawDeg, double fishNormX, int holdMs, string reason, CancellationToken ct)
    {
        if (_twin is null || _ground is null || grid is null) return false;
        var pose = _twin.Current;
        if (!pose.PositionValid || !pose.BodyKnown || !pose.NorthTrusted || !pose.PitchLocked) return false;
        var state = pose.State;
        if (Math.Abs(NavMath.Wrap180(waterYawDeg - state.CameraYawDeg)) > 55) return false;

        bool goLeft = fishNormX < 0.5;
        KeyMask key = goLeft ? KeyMask.A : KeyMask.D;
        double moveYaw = NavMath.Wrap360(state.CameraYawDeg + (goLeft ? -90.0 : 90.0));
        var (ux, uy) = NavMath.Unit(moveYaw);
        double targetCol = state.Col + ux, targetRow = state.Row + uy;
        var spec = grid.Metadata.Spec;
        if (targetCol < 0 || targetCol >= spec.Width || targetRow < 0 || targetRow >= spec.Height)
            return false;
        var targetId = NavMath.Round(new(targetCol, targetRow), state.Layer, spec);
        if (!grid.TryGet(targetId, out var targetCell) ||
            !GridEdgeBuilder.Walkable(targetCell) ||
            (targetCell.Tags & (Region.Dock | Region.Cliff | Region.Water | Region.Ocean)) != 0)
            return false;

        try
        {
            if (!await FaceAsync(moveYaw, ct).ConfigureAwait(false)) return false;
            await _ground.NudgeAsync(key, holdMs, ct).ConfigureAwait(false);
            await FaceAsync(state.CameraYawDeg, ct).ConfigureAwait(false);
            var after = _twin.Current.State;
            Log.Information("Fishing sidestep toward fish reason={Reason} key={Key} nx={Nx:F2} holdMs={HoldMs} from=({C0:F2},{R0:F2}) to=({C1:F2},{R1:F2})",
                reason, key, fishNormX, holdMs, state.Col, state.Row, after.Col, after.Row);
            return true;
        }
        catch (InvalidOperationException ex)
        {
            Log.Debug("Fishing sidestep toward fish skipped reason={Reason} error={Error}", reason, ex.Message);
            return false;
        }
    }

    private async Task<bool> FaceAsync(double yaw, CancellationToken ct)
    {
        if (_twin is null || _ground is null) return true;
        var pose = _twin.Current;
        if (!pose.BodyKnown || !pose.NorthTrusted || !pose.PitchLocked) return false;
        var state = pose.State;
        double error = Math.Abs(NavMath.Wrap180(yaw - state.BodyYawDeg));
        if (error <= 25)
        {
            Log.Information("Fishing facing within tolerance, no pulse needed, error={Error:F1}", error);
            return true;
        }
        double relative = NavMath.Wrap360(yaw - state.CameraYawDeg);
        int sector = ((int)Math.Round(relative / 45.0)) % 8;
        var keys = Directions[sector];
        double target = MotionModel.Heading(keys, state.CameraYawDeg);
        if (!MotionModel.IsPulseAngle(Math.Abs(NavMath.Wrap180(target - state.BodyYawDeg)))) return false;
        await _ground.ExecuteTurnPulseIfNeededAsync(keys, _profile.PulseMs, ct).ConfigureAwait(false);
        error = Math.Abs(NavMath.Wrap180(yaw - _twin.Current.State.BodyYawDeg));
        Log.Information("Fishing facing pulse keys={Keys} target={Target:F1} error={Error:F1}", keys, target, error);
        return error <= 25;
    }

    private async Task<StopResult?> CheckReadyAsync(CancellationToken ct)
    {
        if (frames is null) return stamina is null ? null : StopResult.Interrupted;
        // Covers the guard's maximum configured trigger delay plus a bounded recovery window.
        long deadline = Environment.TickCount64 + 45_000;
        int attempts = 0;
        while (Environment.TickCount64 < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (!SafeToAct()) return StopResult.Interrupted;
            using (var frame = await frames.CaptureAsync(ct).ConfigureAwait(false))
            {
                if (frame is null || frame.Image.Empty()) return StopResult.Interrupted;
                bool ready = hudReady?.Invoke(frame.Image) ?? true;
                if (stamina is null) return ready ? null : StopResult.Interrupted;
                var sample = stamina.Observe(hwnd, frame.Image);
                var warning = sample.Observation;
                if (!warning.IsNoFoodToast && !warning.IsPouchEmptyIcon && readText is not null)
                {
                    using var roi = StaminaWarningDetector.TopToastRoi.CropView(frame.Image, out _);
                    string? text = readText(roi)?.Replace(" ", "");
                    if (text?.Contains("没有力气") == true || text?.Contains("力气不足") == true)
                        sample = sample with { Observation = warning with { IsPouchEmptyIcon = true } };
                }

                if (!SafeToAct()) return StopResult.Interrupted;
                Func<IntPtr, bool>? tapOverride = input is null
                    ? null
                    : _ => TryTapStaminaKey(input, ct);
                var state = ready
                    ? stamina.Evaluate("navigation-fishing", sample, attempts < 2, ct, tapOverride: tapOverride)
                    : stamina.SuspendConfirmation();
                if (state == StaminaGuardResult.OutOfFoodAbort || warning.IsNoFoodToast)
                    return StopResult.OutOfFood;
                if (!ready && attempts == 0) return StopResult.Interrupted;
                if (ready && state == StaminaGuardResult.Ready)
                    return sample.Observation.IsPouchEmptyIcon ? StopResult.OutOfFood : null;
                if (state == StaminaGuardResult.EatSubmitted)
                {
                    attempts++;
                    if (attempts == 2) deadline = Math.Min(deadline, Environment.TickCount64 + 3000);
                }
            }
            await Task.Delay(StaminaSampler.IntervalMs, ct).ConfigureAwait(false);
        }
        return StopResult.OutOfFood;
    }

    private static bool TryTapStaminaKey(INavInput navInput, CancellationToken ct)
    {
        try
        {
            navInput.HoldAsync(KeyMask.Z, TimeSpan.FromMilliseconds(100), ct).GetAwaiter().GetResult();
            Log.Information("NavV2 Fishing stamina Z submitted via owned input session");
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}
