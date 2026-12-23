using System;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Patrol.Fishing.Telemetry;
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

public sealed partial class LiveFishingStopRunner(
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
    internal FishingRunTelemetry? Telemetry { get; set; }
    internal bool IsInland { get; set; }
    internal bool AlignAfterScan { get; set; }
    internal Action<FishingActivity>? OnActivity { get; set; }
    internal Action<bool>? OnMoveScanSample { get; set; }
    internal bool SideCastAllowed { get; set; }
    internal PatrolStop? MoveScanStop { get; set; }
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

    // The coordinator creates the final twin only after the initial position fix.
    internal void Bind(INavigationDigitalTwin twin, GroundMotion ground) => (_twin, _ground) = (twin, ground);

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
        OnFishingProgress?.Invoke();
        var state = (_twin?.Current ?? stand.Pose).State;
        Log.Debug("Fishing stop {Cell} source={Source} error={Error:F2} drift={Drift:F2} waterYaw={Yaw:F1}",
            stand.Goal.Cell, source, stand.ErrorCells, state.EstimatedDriftCells, stop.WaterYawDeg);
        using var fishingTime = Telemetry?.Measure(FishingActivity.Fish);
        LastCaughtCount = 0;
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        StopResult result;
        try { result = await RunRoundsAsync(stand, stop, source, ct).ConfigureAwait(false); }
        finally { actions?.ReportPatrolStage("巡逻移动中"); }
        OnFishingProgress?.Invoke();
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
        string rejectReason = ResolveRejectReason(result, (actions as AutoFishingService)?.LastStopRejectReason);
        LastRejectReason = rejectReason;
        Log.Information("Fishing stop {Cell} StopResult={StopResult} rejectReason={RejectReason} catches={Catches} elapsedMs={Elapsed:F3}",
            stand.Goal.Cell, result, rejectReason, LastCaughtCount, elapsedMs);
        return result;
    }

    internal string ResolveRejectReason(StopResult result, string? serviceReason) => result != StopResult.Rejected
        ? "None" : _lastPreflightRejected || serviceReason is null or "None" ? "Preflight" : serviceReason;

    private async Task<StopResult> RunRoundsAsync(Arrival stand, PatrolStop stop, string source, CancellationToken ct)
    {
        // Until a round actually reaches the service, its previous reject reason is stale.
        _lastPreflightRejected = true;
        var approachHint = _approachHint;
        _approachHint = null;
        bool allowNearCoast = !IsInland && string.Equals(source, "move_scan", StringComparison.Ordinal);
        if (!CanFishFrom(stand, stop, allowNearCoast))
        {
            var pose = _twin?.Current ?? stand.Pose;
            double error = NavMath.Distance(pose.State.Col - stand.Goal.Cell.Col, pose.State.Row - stand.Goal.Cell.Row);
            Log.Debug("Fishing preflight rejected safe={Safe} sameGoal={Same} phase={Phase} valid={Valid} keys={Keys} speed={Speed} pose=({Col:F2},{Row:F2},{Layer}) error={Error:F2} drift={Drift:F2}",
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
            _lastPreflightRejected = true;
            if (input is { IsPausedForFocus: true })
                await input.WaitForFocusAsync(ct).ConfigureAwait(false);
            actions?.ReportPatrolStage("体力检查中");
            var abort = await CheckReadyAsync(ct).ConfigureAwait(false);
            Log.Debug("Fishing round {Round} stamina/HUD={Readiness}", round + 1,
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
            bool alignCoast = !IsInland && round == 0 && fishRound is null && frames is not null && source != "move_scan";
            if (IsInland)
            {
                if (!AlignAfterScan && !await AlignInlandAsync(stand, stop, round, ct).ConfigureAwait(false))
                    return StopResult.Rejected;
                var state = (_twin?.Current ?? stand.Pose).State;
                if (!CanViewWater(stop.WaterYawDeg, state.CameraYawDeg, SideCastAllowed)) return StopResult.Rejected;
                targetFilter = (nx, ny) => InCastWindow(stop, state, nx, ny, grid, SideCastAllowed);
            }
            else if (!AlignAfterScan && alignCoast)
            {
                await TryAlignCoastWaterlineAsync(stop, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (!SafeToAct()) return StopResult.Interrupted;
            }
            // Allow the arrival camera and wave occlusion to settle before declaring a stop empty.
            AutoFishingService.QuickScanResult lastScan = default;
            bool approached = false, steppedCloser = false;
            if (fishRound is null && frames is not null && QuickScan is not null)
            {
                OnActivity?.Invoke(FishingActivity.Scan);
                using var scanning = Telemetry?.Measure(FishingActivity.Scan);
                actions?.ReportPatrolStage("到岸扫鱼中");
                int scans = source == "move_scan" ? 1 : (IsInland || _consecutiveSlowMoveScans == 0 ? 2 : 3);
                int captured = 0, farFrames = 0, dryFrames = 0;
                bool foundFish = false;
                double previousDistance = 0;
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
                        if (source != "move_scan" && TourSettings is { } settings)
                        {
                            if (MissingBank(shot.Image, stop.WaterYawDeg, st, settings))
                            {
                                if (++dryFrames == settings.Watchdog.MissingWaterFrames) RequestPositionCheck?.Invoke();
                            }
                            else if (!IsInland) dryFrames = 0;
                        }
                        if (IsInland && CanViewWater(stop.WaterYawDeg, st.CameraYawDeg, false) && DistantBank(shot.Image))
                        {
                            if (++farFrames < (TourSettings?.Watchdog.MissingWaterFrames ?? 2)) continue;
                            Log.Warning("Inland bank too far lake={Lake} goal={Goal}, requesting position fix",
                                stop.WaterBodyId, stop.Goal.Cell);
                            RequestPositionCheck?.Invoke();
                            return LastCaughtCount > 0 ? StopResult.Caught : StopResult.BankTooFar;
                        }
                        var res = QuickScan(shot.Image, scanSampleCtx, targetFilter);
                        lastScan = res;
                        if (res.RawCount > 0 && source != "move_scan" && actions is AutoFishingService)
                        {
                            FishingHotspotRecorder.RecordShadow(
                                grid?.Metadata.Key.ToString() ?? "unknown",
                                st.Col, st.Row, st.Layer,
                                stop.WaterYawDeg, st.CameraYawDeg,
                                res.RawCount, res.CastableCount,
                                res.BestNormX, res.BestNormY, res.BestDist, res.BestConf,
                                source);
                        }
                        // A permissive scan fallback (unavailable detector or open wheel) cannot confirm a raw hint.
                        foundFish = res.HasCastable && (!approached || res.CastableCount > 0);
                        if (foundFish || IsInland || round != 0) continue;
                        bool rescan = false;
                        if (scan == 0 && alignCoast && AlignAfterScan)
                        {
                            rescan = await TryAlignCoastWaterlineAsync(stop, ct, shot.Image).ConfigureAwait(false);
                            alignCoast = !rescan;
                        }
                        else if (source == "move_scan" && (scan == 0 && (CanApproach(res) || approachHint.HasValue) ||
                            scan == 1 && approached && CanApproach(res) && StillDry(stand, allowNearCoast) &&
                            (res.BestDist < previousDistance || res.BestDist <= Approach.RetryDistance)))
                        {
                            var target = CanApproach(res) ? res : approachHint!.Value;
                            previousDistance = target.BestDist;
                            var move = await ApproachFishAsync(stop, target, true, ct).ConfigureAwait(false);
                            approached |= move.Moved;
                            steppedCloser |= move.Forward;
                            rescan = move.Moved;
                        }
                        if (rescan)
                        {
                            scans = scan + 2; // Each bounded move requires fresh castable evidence.
                            dryFrames = 0;
                        }
                        if (!SafeToAct()) return StopResult.Interrupted;
                    }
                    else if (!IsInland) dryFrames = 0;
                }
                if (!foundFish && captured < Math.Min(2, scans)) return StopResult.Interrupted;
                if (!foundFish) return LastCaughtCount > 0 ? StopResult.Caught : StopResult.NoFish;
            }
            OnActivity?.Invoke(FishingActivity.Fish);
            if (AlignAfterScan && IsInland)
            {
                if (!await AlignInlandAsync(stand, stop, round, ct).ConfigureAwait(false)) return StopResult.Rejected;
                var aligned = (_twin?.Current ?? stand.Pose).State;
                targetFilter = (nx, ny) => InCastWindow(stop, aligned, nx, ny, grid, SideCastAllowed);
            }
            else if (AlignAfterScan && alignCoast)
            {
                await TryAlignCoastWaterlineAsync(stop, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (!SafeToAct()) return StopResult.Interrupted;
            }
            if (!IsInland && round == 0 && !await FaceAsync(stop.WaterYawDeg, ct).ConfigureAwait(false))
                return StopResult.Rejected;
            ct.ThrowIfCancellationRequested();
            if (!SafeToAct()) return StopResult.Interrupted;
            if (!StillDry(stand, allowNearCoast)) return StopResult.Rejected;
            if (!IsInland && round == 0 && !approached && lastScan.HasCastable)
            {
                (approached, steppedCloser) = await ApproachFishAsync(stop, lastScan, false, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (!SafeToAct()) return StopResult.Interrupted;
                allowNearCoast |= approached;
                if (approached && !StillDry(stand, allowNearCoast)) return StopResult.Rejected;
            }
            if (fishRound is null && service is { AutoCastEnabled: false })
            {
                Log.Warning("Fishing stop {Cell} skipped because AutoCastEnabled=false", stand.Goal.Cell);
                return StopResult.Unknown;
            }
            if (fishRound is null && actions is null) return StopResult.Unknown;

            _lastPreflightRejected = false;
            int caught = 0;
            try
            {
                if (fishRound is not null)
                {
                    Log.Debug("Fishing round {Round} calling fishRound", round + 1);
                    result = await fishRound(ct).ConfigureAwait(false);
                    if (result == StopResult.Caught) caught = 1;
                }
                else
                {
                    int before = service?.CaughtCount ?? 0;
                    Log.Debug("Fishing round {Round} calling FishAtStopAsync", round + 1);
                    if (actions is AutoFishingService fishing && input is not null)
                    {
                        var st = (_twin?.Current ?? stand.Pose).State;
                        var roundSampleCtx = new FishingSampleContext(
                            grid?.Metadata.Key.ToString() ?? "unknown",
                            st.Col, st.Row, st.Layer,
                            stop.WaterYawDeg, st.CameraYawDeg,
                            source);
                        await using var controls = new FishingInputs(input, OnFishingProgress);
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
            OnFishingProgress?.Invoke();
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

    private async Task<bool> AlignInlandAsync(Arrival stand, PatrolStop stop, int round, CancellationToken ct)
    {
        if (!await FaceAsync(stop.WaterYawDeg, ct, toleranceDeg: 12).ConfigureAwait(false)) return false;
        var state = (_twin?.Current ?? stand.Pose).State;
        if (!CanViewWater(stop.WaterYawDeg, state.CameraYawDeg, SideCastAllowed)) return false;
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
                if (!StillDry(stand)) return false;
            }
        }
        if (alignedForward) await Task.Delay(100, ct).ConfigureAwait(false);
        state = (_twin?.Current ?? stand.Pose).State;
        Log.Debug("Inland bank lake={Lake} pose=({Col:F2},{Row:F2}) camera={Camera:F1} body={Body:F1}",
            stop.WaterBodyId, state.Col, state.Row, state.CameraYawDeg, state.BodyYawDeg);
        return true;
    }

    internal bool CanFishFrom(Arrival stand, PatrolStop stop) =>
        CanFishFrom(stand, stop, allowNearCoastFallback: false);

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
                    Log.Debug("Fishing stamina state={State} hud={Hud} zero={Zero} toast={Toast} score={Score} elapsedMs={Ms}",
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
            Log.Debug("NavV2 Fishing stamina Z submitted via owned input session");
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
