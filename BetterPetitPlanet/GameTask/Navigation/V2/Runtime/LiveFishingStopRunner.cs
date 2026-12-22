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
    public void BeginLoop(int loop) => actions?.ReportPatrolStage("巡逻移动中", loop);
    internal double MaxDriftCells { get; set; } = 6.0;
    internal bool IsInland { get; set; }
    internal Action? RequestPositionCheck { get; set; }
    internal Action<StopResult, int>? OnOpportunisticStop { get; set; }
    private INavigationDigitalTwin? _twin;
    private GroundMotion? _ground;
    private long _moveScanCooldownUntilMs;
    private long _lastMoveScanHitMs = long.MinValue;
    private int _moveScanConsecutiveHits;
    private bool _inOpportunisticFish;
    private bool _lastPreflightRejected;
    private int _consecutiveSlowMoveScans;
    private (double NormX, double NormY, double Dist)? _lastMoveScanHint;

    // The coordinator creates the final twin only after the initial position fix.
    internal void Bind(INavigationDigitalTwin twin, GroundMotion ground) => (_twin, _ground) = (twin, ground);

    internal bool TryMoveScan(Mat frame)
    {
        if (_inOpportunisticFish || fishRound is not null || actions is not AutoFishingService quickFishing)
            return false;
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
        if (scanElapsedMs > 420)
        {
            _consecutiveSlowMoveScans++;
            // Dynamically throttle cadence instead of permanently disabling MoveScan on a transient spike.
            long throttleMs = Math.Min(2500, scanElapsedMs * (1 + Math.Min(_consecutiveSlowMoveScans, 3)));
            _moveScanCooldownUntilMs = Environment.TickCount64 + throttleMs;
            if (_consecutiveSlowMoveScans == 3)
                Log.Information("[MoveScan] Throttling mid-walk scan cadence to {ThrottleMs}ms due to inference latency ({LatencyMs}ms)",
                    throttleMs, scanElapsedMs);
        }
        else
        {
            _consecutiveSlowMoveScans = 0;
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
        bool highConfImmediate = scan.BestConf >= 0.58f &&
            scan.BestNormX is >= 0.14 and <= 0.86 &&
            scan.BestNormY is >= 0.10 and <= 0.64;
        if (highConfImmediate)
        {
            _moveScanConsecutiveHits = 0;
            _lastMoveScanHitMs = now;
            _lastMoveScanHint = (scan.BestNormX, scan.BestNormY, scan.BestDist);
            Log.Information("[MoveScan] Spotted high-conf fish (1-frame) mid-walk at ({Col:F2},{Row:F2}) camYaw={Yaw:F1} nx={Nx:F2} ny={Ny:F2} dist={Dist:F2} conf={Conf:F2}",
                pose.State.Col, pose.State.Row, pose.State.CameraYawDeg, scan.BestNormX, scan.BestNormY, scan.BestDist, scan.BestConf);
            return true;
        }
        if (_lastMoveScanHitMs != long.MinValue && (now - _lastMoveScanHitMs) <= 950)
            _moveScanConsecutiveHits++;
        else
            _moveScanConsecutiveHits = 1;
        _lastMoveScanHitMs = now;
        if (_moveScanConsecutiveHits < 2)
            return false;
        _moveScanConsecutiveHits = 0;
        _lastMoveScanHint = (scan.BestNormX, scan.BestNormY, scan.BestDist);
        Log.Information("[MoveScan] Spotted fish (2-frame confirmed) mid-walk at ({Col:F2},{Row:F2}) camYaw={Yaw:F1} nx={Nx:F2} ny={Ny:F2} dist={Dist:F2} conf={Conf:F2}",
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
        StopResult result;
        try { result = await RunRoundsAsync(stand, stop, source, ct).ConfigureAwait(false); }
        finally { actions?.ReportPatrolStage("巡逻移动中"); }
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
                if (IsInland && double.IsFinite(pose.State.EstimatedDriftCells) && pose.State.EstimatedDriftCells > MaxDriftCells)
                {
                    RequestPositionCheck?.Invoke();
                    return StopResult.BankTooFar;
                }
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
            actions?.ReportPatrolStage("体力检查中");
            var abort = await CheckReadyAsync(ct).ConfigureAwait(false);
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
            Func<double, double, bool>? targetFilter = null;
            if (IsInland)
            {
                if (!await FaceAsync(stop.WaterYawDeg, ct, toleranceDeg: 12).ConfigureAwait(false)) return StopResult.Rejected;
                var state = (_twin?.Current ?? stand.Pose).State;
                if (Math.Abs(NavMath.Wrap180(stop.WaterYawDeg - state.CameraYawDeg)) > MotionProfile.TurnToleranceDeg)
                    return StopResult.Rejected;
                bool alignedForward = false;
                if (_ground is not null && grid is not null &&
                    Math.Abs(NavMath.Wrap180(state.BodyYawDeg - state.CameraYawDeg)) <= MotionProfile.TurnToleranceDeg)
                {
                    // On round 0, close any remaining gap within the planned dry bank cell.
                    // On round > 0 (after a catch), send a short forward alignment pulse because the game
                    // silently rotates the character's real body toward angled catches without updating the twin.
                    var (x, y) = NavMath.Unit(state.CameraYawDeg);
                    double behind = (stop.Goal.Cell.Col - state.Col) * x + (stop.Goal.Cell.Row - state.Row) * y;
                    int ms = round == 0
                        ? Math.Clamp((int)((behind + .25) * grid.Metadata.Spec.MetersPerCell / _profile.Walk * 1000), 55, 130)
                        : 55;
                    if (ms >= MotionProfile.PulseMinMs && SafeToAct())
                    {
                        await _ground.NudgeAsync(KeyMask.W, ms, ct).ConfigureAwait(false);
                        alignedForward = true;
                        if (!StillDry(stand)) return StopResult.Rejected;
                        state = _twin!.Current.State;
                    }
                }
                if (alignedForward) await Task.Delay(100, ct).ConfigureAwait(false);
                Log.Information("Inland bank lake={Lake} pose=({Col:F2},{Row:F2}) camera={Camera:F1} body={Body:F1}",
                    stop.WaterBodyId, state.Col, state.Row, state.CameraYawDeg, state.BodyYawDeg);
                targetFilter = (nx, ny) => InCastWindow(stop, state, nx, ny, grid);
            }
            else if (round == 0 && fishRound is null && frames is not null && source != "move_scan")
            {
                // Visually ensure we are flush against the ocean waterline before scanning for shadows:
                // closes any accumulated dead-reckoning inland gap without pushing the digital twin into water.
                await TryAlignCoastWaterlineAsync(stop, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (!SafeToAct()) return StopResult.Interrupted;
            }
            // Allow the arrival camera and wave occlusion to settle before declaring a stop empty.
            AutoFishingService.QuickScanResult lastScan = default;
            if (fishRound is null && frames is not null && actions is AutoFishingService quickFishing)
            {
                actions.ReportPatrolStage("到岸扫鱼中");
                int scans = source == "move_scan" ? 1 : (IsInland || _consecutiveSlowMoveScans == 0 ? 2 : 3);
                int captured = 0, farFrames = 0;
                bool foundFish = false;
                for (int scan = 0; scan < scans && !foundFish; scan++)
                {
                    if (scan > 0) await Task.Delay(130, ct).ConfigureAwait(false);
                    if (!SafeToAct()) return StopResult.Interrupted;
                    using var shot = await frames.CaptureAsync(ct).ConfigureAwait(false);
                    if (shot is not null && !shot.Image.Empty())
                    {
                        var st = (_twin?.Current ?? stand.Pose).State;
                        var scanSampleCtx = new FishingSampleContext(
                            grid?.Metadata.Key.ToString() ?? "unknown",
                            st.Col, st.Row, st.Layer,
                            stop.WaterYawDeg, st.CameraYawDeg,
                            source);
                        captured++;
                        if (IsInland && DistantBank(shot.Image))
                        {
                            if (++farFrames < 2) continue;
                            Log.Warning("Inland bank too far lake={Lake} goal={Goal}, requesting position fix",
                                stop.WaterBodyId, stop.Goal.Cell);
                            RequestPositionCheck?.Invoke();
                            return LastCaughtCount > 0 ? StopResult.Caught : StopResult.BankTooFar;
                        }
                        var res = quickFishing.QuickScanFishShadowDetailed(shot.Image, scanSampleCtx, targetFilter);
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
                    }
                }
                if (!foundFish && captured < Math.Min(2, scans)) return StopResult.Interrupted;
                if (!foundFish) return LastCaughtCount > 0 ? StopResult.Caught : StopResult.NoFish;
            }
            if (!IsInland && round == 0 && !await FaceAsync(stop.WaterYawDeg, ct).ConfigureAwait(false))
                return StopResult.Rejected;
            ct.ThrowIfCancellationRequested();
            if (!SafeToAct()) return StopResult.Interrupted;
            if (!StillDry(stand, allowNearCoast)) return StopResult.Rejected;
            bool steppedCloser = false;
            var scanHint = lastScan.HasCastable
                ? (lastScan.BestNormX, lastScan.BestNormY, lastScan.BestDist)
                : (source == "move_scan" ? _lastMoveScanHint : null);
            _lastMoveScanHint = null;
            if (!IsInland && round == 0 && fishRound is null && scanHint is { } hint)
            {
                if (hint.Item1 is > 0.0 and < 0.34 or > 0.66 and < 1.0)
                {
                    await TrySidestepTowardFishAsync(stop.WaterYawDeg, hint.Item1, 340, "pre-cast-lateral", ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (!SafeToAct()) return StopResult.Interrupted;
                }
                if (hint.Item2 is > 0 and < 0.26 || hint.Item3 > 0.34)
                {
                    int holdMs = hint.Item2 is > 0 and < 0.16 ? 500 : 380;
                    steppedCloser = await TryStepTowardWaterAsync(stop.WaterYawDeg, holdMs, "pre-cast-far", ct, allowWaterEdgeBump: true).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (!SafeToAct()) return StopResult.Interrupted;
                    if (steppedCloser && !StillDry(stand, allowNearCoast)) return StopResult.Rejected;
                }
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
                        result = await fishing.FishAtStopAsync(ct, controls.SendAsync, roundSampleCtx, targetFilter).ConfigureAwait(false);
                        // Shared underlying cast-reject / head-shake recovery for BOTH inland ponds and ocean coast:
                        // - CastEntryRejected (character shook head / too far from shore): step progressively closer toward water (up to 2 tries).
                        // - AimFailed (ring opened but target out of range / off-axis): sidestep laterally or advance toward water and retry.
                        if (result == StopResult.Rejected &&
                            fishing.LastStopRejectReason is "CastEntryRejected" or "AimFailed" &&
                            frames is not null && SafeToAct())
                        {
                            result = await TryRecoverAndRetryCastAsync(
                                fishing, controls, stand, stop, round, allowNearCoast,
                                steppedCloser, roundSampleCtx, targetFilter, ct).ConfigureAwait(false);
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

    // At locked pitch the near lip of a flush pond bank sits around normY = 0.44..0.55 (y = 88..110 in 200px).
    // Only flag DistantBank when the horizontal water/land edge recedes far up the screen (y <= 82, normY <= 0.41)
    // with no closer bank edge in y = 86..122.
    internal static bool DistantBank(Mat frame)
    {
        if (frame.Width < 200 || frame.Height < 200 || frame.Channels() is not (3 or 4)) return false;
        using var small = new Mat();
        Cv2.Resize(frame, small, new Size(200, 200), interpolation: InterpolationFlags.Area);
        using var bgr = new Mat();
        if (small.Channels() == 4) Cv2.CvtColor(small, bgr, ColorConversionCodes.BGRA2BGR);
        var pixels = (bgr.Empty() ? small : bgr).GetGenericIndexer<Vec3b>();
        int near = 0, far = 0;
        for (int y = 46; y <= 122; y++)
        {
            int votes = 0;
            for (int x = 70; x <= 130; x++)
            {
                if (x is > 90 and < 110) continue;
                var above = pixels[y - 2, x];
                var below = pixels[y + 2, x];
                if (above.Item0 - above.Item2 < 12 || above.Item1 - above.Item2 < 12) continue;
                if (Math.Abs(above.Item0 - below.Item0) > 14 || Math.Abs(above.Item1 - below.Item1) > 14 ||
                    Math.Abs(above.Item2 - below.Item2) > 14) votes++;
            }
            if (y >= 86) near = Math.Max(near, votes);
            else if (y <= 82) far = Math.Max(far, votes);
        }
        return near < 16 && far >= 21;
    }

    // Measures how far down the 3D frame (normY in [0..0.56]) the ocean water reaches across the
    // central horizontal band x in [0.22..0.78]. When flush against the shoreline, water extends
    // down to normY >= 0.36..0.50; when 3-5 cells inland, water retreats to normY <= 0.14..0.24.
    // Distinguishes deep blue ocean & bright turquoise shoals from green grass, brown mud, and white snow.
    internal static (double WaterEdgeNormY, double TopOceanRatio) MeasureCoastWaterline(Mat frame)
    {
        if (frame is null || frame.Empty() || frame.Width < 200 || frame.Height < 200 || frame.Channels() is not (3 or 4))
            return (0, 0);
        using var small = new Mat();
        Cv2.Resize(frame, small, new Size(200, 200), interpolation: InterpolationFlags.Area);
        using var bgr = new Mat();
        if (small.Channels() == 4) Cv2.CvtColor(small, bgr, ColorConversionCodes.BGRA2BGR);
        var bgrMat = bgr.Empty() ? small : bgr;
        using var hsv = new Mat();
        Cv2.CvtColor(bgrMat, hsv, ColorConversionCodes.BGR2HSV);
        var bgrIdx = bgrMat.GetGenericIndexer<Vec3b>();
        var hsvIdx = hsv.GetGenericIndexer<Vec3b>();

        const int x0 = 44, x1 = 156; // x in [0.22..0.78]
        const int bandW = x1 - x0;
        double topSum = 0;
        int topBands = 0;
        double edgeY = 0;
        for (int y0 = 12; y0 < 112; y0 += 4) // y in [0.06..0.56] in 2% bands
        {
            int oceanPx = 0;
            for (int y = y0; y < y0 + 4; y++)
            for (int x = x0; x < x1; x++)
            {
                var p = bgrIdx[y, x];
                var q = hsvIdx[y, x];
                int b = p.Item0, g = p.Item1, r = p.Item2;
                int h = q.Item0, s = q.Item1, v = q.Item2;
                bool deep = h is >= 95 and <= 126 && s >= 85 && v is >= 35 and <= 215 &&
                            (b - g) >= 8 && (b - r) >= 28;
                bool turq = h is >= 88 and <= 102 && s >= 135 && v >= 165 &&
                            (b - r) >= 75 && (g - r) >= 65;
                if (deep || turq) oceanPx++;
            }
            double ratio = oceanPx / (double)(4 * bandW);
            if (y0 <= 36)
            {
                topSum += ratio;
                topBands++;
            }
            if (ratio >= 0.35)
                edgeY = (y0 + 4) / 200.0;
        }
        return (edgeY, topBands > 0 ? topSum / topBands : 0);
    }

    // Fixed overhead pitch before aiming. Accept shadows belonging to the current pond without
    // casting across a dry dike or into a neighbouring pond.
    internal static bool InCastWindow(PatrolStop stop, TwinState pose, double nx, double ny) =>
        InCastWindow(stop, pose, nx, ny, grid: null);

    internal static bool InCastWindow(PatrolStop stop, TwinState pose, double nx, double ny, INavGridProvider? grid)
    {
        if (stop.WaterBodyId is not int bodyId) return false;
        if (grid is null)
        {
            if (ny is < .24 or > .56 || Math.Abs(nx - .5) > .18) return false;
            double side0 = (nx - .5) / .067, forward0 = (.63 - ny) / .085;
            var (x0, y0) = NavMath.Unit(pose.CameraYawDeg);
            double col0 = pose.Col + forward0 * x0 - side0 * y0;
            double row0 = pose.Row + forward0 * y0 + side0 * x0;
            foreach (var cell in stop.Covered)
                if (NavMath.Distance(cell.Col - col0, cell.Row - row0) <= .9) return true;
            return false;
        }

        bool adjacentOtherPond = HasAdjacentOtherPond(grid, pose, bodyId);
        double maxHalfWidth = adjacentOtherPond ? 0.22 : 0.28;
        if (ny is < .18 or > .58 || Math.Abs(nx - .5) > maxHalfWidth) return false;
        double side = (nx - .5) / .067, forward = (.63 - ny) / .085;
        if (forward is < 0.7 or > 5.8) return false;
        var (ux, uy) = NavMath.Unit(pose.CameraYawDeg);
        double col = pose.Col + forward * ux - side * uy;
        double row = pose.Row + forward * uy + side * ux;
        double distCells = NavMath.Distance(col - pose.Col, row - pose.Row);
        if (distCells is < 0.8 or > 6.2) return false;

        // Immediately reject if the exact projected cell belongs to a different pond.
        int tc = (int)Math.Round(col), tr = (int)Math.Round(row);
        foreach (var exact in grid.At(tc, tr))
        {
            if ((exact.Tags & Region.Water) != 0 && exact.WaterBodyId != bodyId)
                return false;
        }

        // Trace the cast ray from the standing pose to the projected fish cell.
        // Reject if we cross another pond, a cliff, or a dry dike separating two ponds.
        int steps = Math.Max(4, (int)Math.Ceiling(distCells * 2.5));
        bool enteredTargetPond = false;
        double dryRunBeforeWater = 0;
        double maxDryRun = adjacentOtherPond ? 1.8 : 2.3;
        for (int i = 1; i <= steps; i++)
        {
            double t = i / (double)steps;
            int sc = (int)Math.Round(pose.Col + (col - pose.Col) * t);
            int sr = (int)Math.Round(pose.Row + (row - pose.Row) * t);
            var cells = grid.At(sc, sr);
            if (cells.IsEmpty) return false;
            bool hasTargetWater = false, hasOtherWater = false, hasDryLand = false;
            foreach (var c in cells)
            {
                if ((c.Tags & (Region.Cliff | Region.Waterfall | Region.Ocean)) != 0)
                    return false;
                if ((c.Tags & Region.Water) != 0)
                {
                    if (c.WaterBodyId == bodyId) hasTargetWater = true;
                    else hasOtherWater = true;
                }
                else if (c.Id.Layer == pose.Layer)
                {
                    hasDryLand = true;
                }
            }
            if (hasOtherWater && !hasTargetWater) return false;
            if (hasTargetWater)
            {
                enteredTargetPond = true;
            }
            else if (enteredTargetPond && hasDryLand && i < steps)
            {
                // Left the target pond and crossed onto a dry dike before reaching the shadow.
                return false;
            }
            else if (!enteredTargetPond)
            {
                dryRunBeforeWater = distCells * t;
                if (dryRunBeforeWater > maxDryRun) return false;
            }
        }

        // Confirm the projected landing point hits this pond and is strictly closer to this pond than any neighbour.
        double minTargetDist = double.PositiveInfinity;
        double minOtherDist = double.PositiveInfinity;
        for (int dr = -1; dr <= 1; dr++)
        for (int dc = -1; dc <= 1; dc++)
        {
            double d = NavMath.Distance(tc + dc - col, tr + dr - row);
            if (d > 1.15) continue;
            foreach (var c in grid.At(tc + dc, tr + dr))
            {
                if ((c.Tags & Region.Water) == 0) continue;
                if (c.WaterBodyId == bodyId)
                    minTargetDist = Math.Min(minTargetDist, d);
                else
                    minOtherDist = Math.Min(minOtherDist, d);
            }
        }
        return double.IsFinite(minTargetDist) && minTargetDist + 0.15 < minOtherDist;
    }

    private static bool HasAdjacentOtherPond(INavGridProvider grid, TwinState pose, int targetBodyId)
    {
        int pc = (int)Math.Round(pose.Col), pr = (int)Math.Round(pose.Row);
        for (int dr = -3; dr <= 3; dr++)
        for (int dc = -3; dc <= 3; dc++)
        {
            foreach (var c in grid.At(pc + dc, pr + dr))
            {
                if ((c.Tags & Region.Water) != 0 && c.WaterBodyId is int id && id != targetBodyId)
                    return true;
            }
        }
        return false;
    }

    private bool CanFishFrom(Arrival stand, PatrolStop stop, bool allowNearCoastFallback) =>
        stand.IsSafeStand && stand.Goal.Cell == stop.Goal.Cell && StillDry(stand, allowNearCoastFallback);

    private bool StillDry(Arrival stand, bool allowNearCoastFallback = false)
    {
        var pose = _twin?.Current ?? stand.Pose;
        var s = pose.State;
        double error = NavMath.Distance(s.Col - stand.Goal.Cell.Col, s.Row - stand.Goal.Cell.Row);
        double maxErr = IsInland ? Math.Max(stand.Goal.ToleranceCells + 0.35, 1.15) : Math.Max(stand.Goal.ToleranceCells, 2.0);
        if (pose.Phase != MotionPhase.Idle || !pose.PositionValid || s.ActiveKeys != KeyMask.None ||
            s.SpeedMps != 0 || s.Layer != stand.Goal.Cell.Layer ||
            !(error <= maxErr) ||
            !double.IsFinite(s.EstimatedDriftCells) || s.EstimatedDriftCells > MaxDriftCells)
            return false;
        if (grid is null) return true;
        var currentCell = CoastSweepRunner.StartCell(grid, s);
        if (_recovery.IsSafeDryStandingCell(grid, currentCell, expectedElevationM: null, allowPerimeterStop: true))
            return true;
        if (stand.IsSafeStand && error <= maxErr &&
            _recovery.IsSafeDryStandingCell(grid, stand.Goal.Cell, expectedElevationM: null, allowPerimeterStop: true))
        {
            // When standing flush against a pond lip or shoreline (especially after a water-edge bump),
            // dead-reckoning can round slightly past .5 into the adjacent water cell even though the
            // character is physically blocked on dry land.
            if (!IsInland || (grid.TryGet(currentCell, out var c) && (c.Tags & (Region.Water | Region.Ocean)) != 0))
                return true;
        }
        // During move_scan opportunistic stops, the player is already physically stopped on live 3D shoreline;
        // allow casting even if dead-reckoning drift maps pose onto an adjacent coast water cell.
        return allowNearCoastFallback && stand.IsSafeStand && IsNearCoastWater(grid, s);
    }

    private async Task<StopResult> TryRecoverAndRetryCastAsync(
        AutoFishingService fishing,
        FishingInputs controls,
        Arrival stand,
        PatrolStop stop,
        int round,
        bool allowNearCoast,
        bool alreadySteppedCloser,
        FishingSampleContext roundSampleCtx,
        Func<double, double, bool>? targetFilter,
        CancellationToken ct)
    {
        var result = StopResult.Rejected;
        bool isEntryRejected = string.Equals(fishing.LastStopRejectReason, "CastEntryRejected", StringComparison.Ordinal);
        int maxAttempts = isEntryRejected ? 2 : 1;
        bool stepped = alreadySteppedCloser;

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (!SafeToAct()) return StopResult.Interrupted;

            using var retryShot = await frames!.CaptureAsync(ct).ConfigureAwait(false);
            if (retryShot is null || retryShot.Image.Empty()) break;

            var retryScan = fishing.QuickScanFishShadowDetailed(retryShot.Image, roundSampleCtx, targetFilter);
            if (!retryScan.HasCastable) break;

            bool moved = false;
            if (isEntryRejected)
            {
                // Character shook head (too far from water edge): walk straight toward the water lip.
                // Water edges in-game have solid dry-land collision, so allowWaterEdgeBump safely walks flush to the lip.
                int holdMs = IsInland ? (attempt == 0 ? 140 : 160) : (attempt == 0 ? 400 : 460);
                moved = await TryStepTowardWaterAsync(stop.WaterYawDeg, holdMs, $"cast-entry-reject-{attempt + 1}", ct, allowWaterEdgeBump: true)
                    .ConfigureAwait(false);
                if (moved) stepped = true;
            }
            else if (!IsInland)
            {
                if (retryScan.BestNormX is > 0.0 and < 0.38 or > 0.62 and < 1.0)
                {
                    moved = await TrySidestepTowardFishAsync(stop.WaterYawDeg, retryScan.BestNormX, 400, "retry-aim-lateral", ct)
                        .ConfigureAwait(false);
                }
                else if (!stepped && retryScan.BestNormY is > 0.08 and < 0.48)
                {
                    moved = await TryStepTowardWaterAsync(stop.WaterYawDeg, 420, "retry-aim-failed", ct, allowWaterEdgeBump: true)
                        .ConfigureAwait(false);
                    if (moved) stepped = true;
                }
            }
            else if (!stepped && retryScan.BestNormY is > 0.14 and < 0.36)
            {
                moved = await TryStepTowardWaterAsync(stop.WaterYawDeg, 130, "inland-aim-closer", ct, allowWaterEdgeBump: true)
                    .ConfigureAwait(false);
                if (moved) stepped = true;
            }

            if (!moved || !SafeToAct()) break;
            if (!isEntryRejected && !StillDry(stand, allowNearCoast)) break;

            Log.Information("Fishing round {Round} retrying FishAtStopAsync after {Reason} reposition #{Attempt}",
                round + 1, fishing.LastStopRejectReason, attempt + 1);
            result = await fishing.FishAtStopAsync(ct, controls.SendAsync, roundSampleCtx, targetFilter).ConfigureAwait(false);
            if (result != StopResult.Rejected) break;
            isEntryRejected = string.Equals(fishing.LastStopRejectReason, "CastEntryRejected", StringComparison.Ordinal);
            if (!isEntryRejected) break;
        }

        return result;
    }

    private async Task<bool> TryStepTowardWaterAsync(double waterYawDeg, int holdMs, string reason, CancellationToken ct,
        bool allowWaterEdgeBump = false)
    {
        if (_twin is null || _ground is null || grid is null) return false;
        var pose = _twin.Current;
        if (!pose.PositionValid || !pose.BodyKnown || !pose.NorthTrusted || !pose.PitchLocked) return false;
        var state = pose.State;
        if (Math.Abs(NavMath.Wrap180(waterYawDeg - state.CameraYawDeg)) > 55) return false;
        if (!await FaceAsync(state.CameraYawDeg, ct, toleranceDeg: IsInland ? 12 : 25).ConfigureAwait(false)) return false;

        var (ux, uy) = NavMath.Unit(state.CameraYawDeg);
        double aheadCol = state.Col + ux, aheadRow = state.Row + uy;
        var spec = grid.Metadata.Spec;
        if (aheadCol < 0 || aheadCol >= spec.Width || aheadRow < 0 || aheadRow >= spec.Height)
            return false;
        var ahead = NavMath.Round(new(aheadCol, aheadRow), state.Layer, spec);
        bool hasAheadCell = grid.TryGet(ahead, out var aheadCell);
        if (IsInland && !allowWaterEdgeBump && !_recovery.IsSafeDryStandingCell(grid, ahead, state.ElevationM, allowPerimeterStop: true))
            return false;
        if (hasAheadCell && (aheadCell.Tags & (Region.Dock | Region.Cliff)) != 0)
            return false;

        bool aheadIsWater = hasAheadCell && (aheadCell.Tags & (Region.Water | Region.Ocean)) != 0;
        try
        {
            // When the digital twin already places water directly ahead, physically bumping flush to the
            // bank/waterline via input.HoldAsync closes inland drift without pushing the twin into water.
            if (allowWaterEdgeBump && aheadIsWater && input is not null)
            {
                await input.HoldAsync(KeyMask.W, TimeSpan.FromMilliseconds(holdMs), ct).ConfigureAwait(false);
                Log.Information("Fishing lip-bump toward water reason={Reason} holdMs={HoldMs} twinKept=({C0:F2},{R0:F2})",
                    reason, holdMs, state.Col, state.Row);
                return true;
            }
            await _ground.NudgeAsync(KeyMask.W, holdMs, ct).ConfigureAwait(false);
            var after = _twin.Current.State;
            Log.Information("Fishing step toward water reason={Reason} holdMs={HoldMs} bump={Bump} from=({C0:F2},{R0:F2}) to=({C1:F2},{R1:F2})",
                reason, holdMs, allowWaterEdgeBump, state.Col, state.Row, after.Col, after.Row);
            return true;
        }
        catch (InvalidOperationException ex)
        {
            Log.Debug("Fishing step toward water skipped reason={Reason} error={Error}", reason, ex.Message);
            return false;
        }
    }

    private async Task TryAlignCoastWaterlineAsync(PatrolStop stop, CancellationToken ct)
    {
        if (frames is null || input is null || _twin is null || _ground is null || grid is null) return;
        var pose = _twin.Current;
        if (!pose.PositionValid || !pose.BodyKnown || !pose.NorthTrusted || !pose.PitchLocked) return;
        var state = pose.State;
        if (Math.Abs(NavMath.Wrap180(stop.WaterYawDeg - state.CameraYawDeg)) > 55) return;

        using var firstShot = await frames.CaptureAsync(ct).ConfigureAwait(false);
        if (firstShot is null || firstShot.Image.Empty()) return;
        var (edgeY, topOcean) = MeasureCoastWaterline(firstShot.Image);
        // Already flush on the waterline (or no ocean visible ahead to safely approach).
        if (edgeY >= 0.36 || (topOcean < 0.06 && edgeY < 0.04)) return;

        var (ux, uy) = NavMath.Unit(state.CameraYawDeg);
        var ahead = NavMath.Round(new(state.Col + ux, state.Row + uy), state.Layer, grid.Metadata.Spec);
        if (grid.TryGet(ahead, out var aheadCell) && (aheadCell.Tags & (Region.Dock | Region.Cliff)) != 0)
            return;

        if (!await FaceAsync(state.CameraYawDeg, ct, toleranceDeg: 25).ConfigureAwait(false)) return;

        double startEdge = edgeY;
        double prevEdge = edgeY;
        int stagnant = 0;
        int stepsTaken = 0;
        for (int step = 0; step < 5; step++)
        {
            ct.ThrowIfCancellationRequested();
            if (!SafeToAct()) break;
            try
            {
                await input.HoldAsync(KeyMask.W, TimeSpan.FromMilliseconds(240), ct).ConfigureAwait(false);
                stepsTaken++;
            }
            catch (InvalidOperationException)
            {
                break;
            }
            await Task.Delay(90, ct).ConfigureAwait(false);
            using var check = await frames.CaptureAsync(ct).ConfigureAwait(false);
            if (check is null || check.Image.Empty()) break;
            var (curEdge, curTop) = MeasureCoastWaterline(check.Image);
            if (curEdge >= 0.36)
            {
                edgeY = curEdge;
                break;
            }
            if (curEdge <= prevEdge + 0.02 && curTop <= topOcean + 0.05)
            {
                if (++stagnant >= 2)
                {
                    edgeY = curEdge;
                    break;
                }
            }
            else
            {
                stagnant = 0;
            }
            prevEdge = curEdge;
            topOcean = Math.Max(topOcean, curTop);
            edgeY = curEdge;
        }
        Log.Information("Coast waterline visual align stop={Cell} steps={Steps} waterEdgeY={Start:F2}->{End:F2} topOcean={Top:F2}",
            stop.Goal.Cell, stepsTaken, startEdge, edgeY, topOcean);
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

    private async Task<bool> FaceAsync(double yaw, CancellationToken ct, double toleranceDeg = 25)
    {
        if (_twin is null || _ground is null) return true;
        var pose = _twin.Current;
        if (!pose.BodyKnown || !pose.NorthTrusted || !pose.PitchLocked) return false;
        var state = pose.State;
        double error = Math.Abs(NavMath.Wrap180(yaw - state.BodyYawDeg));
        if (error <= toleranceDeg)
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
        // One owned Z and a short confirmation fit inside the shared 10 s cooldown.
        long started = Environment.TickCount64;
        long? submittedAt = null;
        int zeroSamples = 0;
        StaminaGuardResult? previous = null;
        while (Environment.TickCount64 - started < 8500)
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
                if (!warning.IsNoFoodToast && readText is not null &&
                    (!warning.IsPouchEmptyIcon || warning.HasTopDarkToast || submittedAt.HasValue))
                {
                    using var roi = StaminaWarningDetector.TopToastRoi.CropView(frame.Image, out _);
                    string? text = readText(roi)?.Replace(" ", "").Replace("\n", "").Replace("\r", "");
                    if (text?.Contains("暂无食物") == true || text?.Contains("没有可用食物") == true)
                        warning = warning with { IsNoFoodToast = true };
                    else if (text?.Contains("没有力气") == true || text?.Contains("力气不足") == true)
                        warning = warning with { IsPouchEmptyIcon = true };
                    sample = sample with { Observation = warning };
                }

                if (!SafeToAct()) return StopResult.Interrupted;
                ct.ThrowIfCancellationRequested();
                // Borrow the scene lease renewed by AutomationPriorityGate throughout the patrol.
                var state = ready
                    ? stamina.Evaluate(AutoFishingService.FishingSceneId, sample, !submittedAt.HasValue, ct,
                        tapOverride: input is null ? null : _ => TryTapStaminaKey(input, ct), maxTriggerDelayMs: 3000)
                    : stamina.SuspendConfirmation();
                if (previous != state)
                {
                    Log.Information("Fishing stamina state={State} hud={Hud} zero={Zero} toast={Toast} score={Score} elapsedMs={Ms}",
                        state, ready, warning.IsPouchEmptyIcon, warning.IsNoFoodToast, warning.NoFoodMatchScore,
                        Environment.TickCount64 - started);
                    previous = state;
                    actions?.ReportPatrolStage(StaminaGuardController.StatusText(state) ?? "体力检查中");
                }
                if (state == StaminaGuardResult.OutOfFoodAbort || warning.IsNoFoodToast)
                    return StopResult.OutOfFood;
                if (!ready && !submittedAt.HasValue) return StopResult.Interrupted;
                if (ready && state == StaminaGuardResult.Ready)
                    return sample.Observation.IsPouchEmptyIcon ? StopResult.OutOfFood : null;
                zeroSamples = ready && warning.IsPouchEmptyIcon ? zeroSamples + 1 : 0;
                if (state == StaminaGuardResult.EatSubmitted) submittedAt = sample.TickMs;
                if (submittedAt is long sent && sample.TickMs - sent >= 3200 && zeroSamples >= 2)
                    return StopResult.OutOfFood;
            }
            await Task.Delay(StaminaSampler.IntervalMs, ct).ConfigureAwait(false);
        }
        // A lost HUD or blocked input alone is not evidence of an empty pouch.
        ct.ThrowIfCancellationRequested();
        Log.Warning("Fishing stamina confirmation expired state={State} zeros={Count}", previous, zeroSamples);
        return zeroSamples >= 2 && (submittedAt.HasValue || previous == StaminaGuardResult.CooldownActive)
            ? StopResult.OutOfFood : StopResult.Interrupted;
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
        catch (InvalidOperationException ex)
        {
            Log.Warning(ex, "Fishing stamina Z rejected by navigation input");
            return false;
        }
    }
}
