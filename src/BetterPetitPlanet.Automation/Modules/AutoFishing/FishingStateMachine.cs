using BetterPetitPlanet.Automation.Modules.AutoFishing.Algorithms;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Input;
using BetterPetitPlanet.Perception;
using BetterPetitPlanet.Perception.Fishing;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing;

internal sealed partial class FishingStateMachine(TimeProvider clock, FishingControlOptions? reelOptions = null)
{
    public const int StandardCadenceMs = 40;
    private const int AimCadenceMs = 20;
    private const int ReelCadenceMs = 10;
    private const int PulseMs = 45;
    private const int AimEntryGraceMs = 750;
    private const int AutoCastRecoveryMs = 3_000;
    private (CaptureFrameInfo Frame, long LastActive, long? WaitStarted)? _recentAutoCast;

    private readonly FishingAimController _aim = new(clock);
    private readonly FishingTensionController _tension = new();
    private readonly long _clockOrigin = clock.GetTimestamp();
    private AutoFishingConfig _roundOptions = new();
    private long? _generation;
    private long _lastSequence = -1;
    private int _eligibleFrames;
    private GameTool? _equipCandidate;
    private long? _lastEquipAt;
    private Guid _handledOperation;
    private int _equipDelayMs;
    private bool _rodMissing;
    private bool _rodKnown;
    private FishingRound? _round;
    private long _nextRoundId;
    private long _enteredAt;
    private long? _lastCastEndedAt;
    private long? _firstSolidAt;
    private long? _outOfRangeAt;
    private long? _lastAimMoveAt;
    private long? _lastCancelMoveAt;
    private int _hiddenAimFrames;
    private ClientPoint? _castPoint;
    private int _awayStreak;
    private double? _lastWaitDistance;
    private long _lastShadowFrame;
    private long? _missingWaitHUDAt;
    private long _lastPromptLossFrame;
    private long? _missingLineAt;
    private long? _missingIconAt;
    public bool ReelButtonReleased => Stage == FishingStage.Reeling && !_tension.IsHolding;
    private long? _reelLeaseLostAt;
    private int _reelFrames;
    private int _recoveryFrames;
    private bool _pulsePending;
    private bool _settlingForStamina;
    private bool _awaitingRodRecovery;
    private ShadowType _targetShadow;
    private PendingInput? _pending;
    private FishingStopModeOptions? _stopMode;
    private long? _stopIdleSince;
    private int _interruptedAims;
    private bool _reelingEnteredThisRound;
    private bool _hookSentThisRound;
    private long? _pendingRetractAt;
    private int _retractRetriesLeft;

    public FishingStage Stage { get; private set; }
    public bool StopCompleted { get; private set; }
    public FishingStopOutcome StopOutcome { get; private set; }
    public int StopCaughtCount { get; private set; }
    internal ClientPoint? LockedTargetPoint => _aim.CurrentTarget;

    public void ConfigureStopMode(FishingStopModeOptions? options)
    {
        _stopMode = options;
        _interruptedAims = 0;
        StopCompleted = false;
        StopOutcome = FishingStopOutcome.None;
        StopCaughtCount = 0;
        _stopIdleSince = null;
        _reelingEnteredThisRound = false;
        _hookSentThisRound = false;
        _pendingRetractAt = null;
        _retractRetriesLeft = 0;
    }
    public FishingRound? Round => _round is { RetractAllowed: true } round &&
        Volatile.Read(ref _lastPromptLossFrame) >= round.WaitStartedFrameSeq
        ? round with { RetractAllowed = false } : _round;
    public long? InputBaselineTimestamp => _round?.StartTimestamp ??
        (_pending is { Kind: Intent.AimDown or Intent.StartReeling } pending ? pending.Frame.CapturedTimestamp :
            _recentAutoCast is { } cast && ElapsedMs(cast.LastActive, clock.GetTimestamp()) <= AutoCastRecoveryMs
                ? cast.Frame.CapturedTimestamp : null);
    public GuardStopReason Reason { get; private set; }
    public ShadowType TargetShadow => _targetShadow;
    public long LastSequence => _lastSequence;
    public long? Generation => _generation;
    public bool HasRodContext => _rodKnown;
    public bool LockLineRegion => _roundOptions.EnableLineRegionLock;
    public bool IsCritical => Stage is FishingStage.Hooking or FishingStage.Reeling;
    public bool IsInAimEntryGrace => Stage == FishingStage.Aiming && ElapsedMs(_enteredAt, clock.GetTimestamp()) < AimEntryGraceMs;
    public bool IsRaisingRod => Stage == FishingStage.Aiming && ElapsedMs(_enteredAt, clock.GetTimestamp()) < 450;
    public bool IsInitialAim => IsInAimEntryGrace && _lastAimMoveAt is null;
    internal bool HasPendingRetract => _pending is { Kind: Intent.Retract } || _pendingRetractAt.HasValue;
    public void ObservePromptLoss(long frameSeq) => Volatile.Write(ref _lastPromptLossFrame, frameSeq);

    public bool NeedsBitePin(AutomationInputReceipt? receipt) =>
        Stage is not (FishingStage.Aiming or FishingStage.Cancelling or FishingStage.Hooking or FishingStage.Reeling) &&
        !(receipt is { Accepted: true } && _pending is { Kind: Intent.AimDown or Intent.HookDown or Intent.StartReeling });

    public AutomationTickResult Observe(FishingObservation observation, AppConfig config, StaminaGuardStatus stamina,
        long? pulseReleasedAt = null)
    {
        if (_generation.HasValue && _generation != observation.Frame.Generation)
            return Interrupt(GuardStopReason.WindowChanged);
        if (_pending.HasValue || observation.Frame.FrameSeq <= _lastSequence)
            return Result(incompatible: _pending.HasValue);
        if (Stage is not (FishingStage.Aiming or FishingStage.Cancelling) &&
            !observation.Tool.TabVisible && !observation.Button.IsValid)
            return Interrupt(GuardStopReason.CaptureUnavailable);

        _generation = observation.Frame.Generation;
        _lastSequence = observation.Frame.FrameSeq;
        _eligibleFrames = Math.Min(2, _eligibleFrames + 1);
        if (observation.Tool is { Tool: GameTool.FishingRod, HasFishingActionUI: true })
            _rodKnown = true;
        if (_pulsePending && pulseReleasedAt >= _enteredAt)
            _pulsePending = false;

        long now = clock.GetTimestamp();
        if (_eligibleFrames == 2)
            Reason = GuardStopReason.None;
        if (_stopMode is not null && (Stage is FishingStage.Idle or FishingStage.CheckingStamina || _settlingForStamina) &&
            (observation.RodIdle || FishingObservation.CanEquip(observation.Tool)) &&
            (stamina.Outcome == StaminaOutcome.OutOfFood ||
             !config.Stamina.AutoEatEnabled && stamina.Outcome == StaminaOutcome.StillDepleted))
            return CompleteStop(FishingStopOutcome.OutOfFood);
        if (Stage is FishingStage.Idle or FishingStage.CheckingStamina && FishingObservation.CanEquip(observation.Tool))
            return EquipRod(observation.Tool.Tool, config, stamina, now);
        _equipCandidate = null;
        if (observation.RodIdle) _rodMissing = false;
        return Stage switch
        {
            FishingStage.Idle => StepIdle(observation, config, stamina, now),
            FishingStage.CheckingStamina => StepStamina(observation, config, stamina, now),
            FishingStage.Aiming => StepAiming(observation, config.AutoFishing, now),
            FishingStage.Casting => StepCasting(observation, config.AutoFishing, now),
            FishingStage.WaitingBite => StepWaitingBite(observation, config.AutoFishing, now),
            FishingStage.Hooking => StepHooking(observation, now, pulseReleasedAt),
            FishingStage.Reeling => StepReeling(observation, now),
            FishingStage.Cancelling => StepCancelling(observation, config.AutoFishing, now),
            FishingStage.Settling => StepSettling(observation, config, stamina, now),
            _ => throw new InvalidOperationException("UnknownFishingStage")
        };
    }

    public void ObserveToolOperation(GuardOperationStatus operation)
    {
        if (operation.RequestId == _handledOperation || operation.State is GuardOperationState.Active or GuardOperationState.Idle)
            return;
        _handledOperation = operation.RequestId;
        _lastEquipAt = clock.GetTimestamp();
        _equipDelayMs = operation.State == GuardOperationState.Succeeded ? 1500 : 5000;
        _rodMissing = operation.StopReason == GuardStopReason.ToolNotInWheel;
    }

    private AutomationTickResult EquipRod(GameTool current, AppConfig config, StaminaGuardStatus stamina, long now)
    {
        _rodKnown = false;
        _aim.ResetAim();
        if (Stage == FishingStage.CheckingStamina) Enter(FishingStage.Idle, now);
        // Confirm on distinct, consecutive visible HUD observations. A hidden Tab is never switch evidence.
        bool stable = _equipCandidate == current;
        _equipCandidate = current;
        var rest = Result(safeToEat: stable);
        if (_rodMissing) Reason = GuardStopReason.ToolNotInWheel;
        if (!stable || !rest.SafeToEat || _rodMissing || StaminaBlocks(config, stamina) ||
            _lastEquipAt is { } last && ElapsedMs(last, now) < _equipDelayMs)
            return rest;

        _lastEquipAt = now;
        _equipDelayMs = 1000;
        return rest with { RequestedTool = GameTool.FishingRod };
    }

    public AutomationTickResult? ReceiveInput(AutomationInputReceipt? receipt)
    {
        if (_pending is not { } pending)
            return null;
        _pending = null;
        long now = receipt?.Timestamp ?? clock.GetTimestamp();
        if (receipt is not { Accepted: true } accepted || accepted.FrameSeq != pending.Frame.FrameSeq)
        {
            var reason = receipt is { Accepted: false } denied ? denied.Reason : GuardStopReason.InputDenied;
            if (reason == GuardStopReason.StaleFrame &&
                (Stage == FishingStage.Reeling && pending.Kind == Intent.MaintainLease ||
                 pending.Kind is Intent.AimDown or Intent.HookDown or Intent.StartReeling or Intent.ResumeReeling ||
                 Stage is FishingStage.Aiming or FishingStage.Cancelling &&
                 pending.Kind is Intent.MaintainLease or Intent.Steer or Intent.CastRelease))
                return null;
            if (reason is GuardStopReason.ManualInput or GuardStopReason.WindowChanged or GuardStopReason.FocusLost or
                GuardStopReason.CaptureUnavailable or GuardStopReason.SceneBlocked or GuardStopReason.HUDHidden or
                GuardStopReason.StaleFrame or GuardStopReason.Stopped or GuardStopReason.Emergency)
                return Interrupt(reason);

            if (pending.Kind == Intent.Retract)
                return Settle(now, release: false);
            if (pending.Kind is Intent.AimDown or Intent.HookDown or Intent.StartReeling)
                return null;
            return Interrupt(reason);
        }

        switch (pending.Kind)
        {
            case Intent.ResumeReeling:
                _reelLeaseLostAt = null;
                break;
            case Intent.AimDown:
                _recentAutoCast = (pending.Frame, now, null);
                StartRound(pending.Frame, FishingCastOrigin.Unconfirmed);
                _aim.Start(pending.Target);
                _targetShadow = pending.Target.Type;
                Enter(FishingStage.Aiming, now);
                break;
            case Intent.Steer:
                _lastAimMoveAt = now;
                break;
            case Intent.CastRelease:
                _interruptedAims = 0;
                _recentAutoCast = (pending.Frame, now, null);
                _lastCastEndedAt = now;
                Enter(FishingStage.Casting, now);
                break;
            case Intent.HookDown:
                _interruptedAims = 0;
                _recentAutoCast = null;
                _hookSentThisRound = true;
                _round = _round!.Value with { BiteConsumed = true, RetractAllowed = false };
                Enter(FishingStage.Hooking, now);
                _pulsePending = true;
                break;
            case Intent.StartReeling:
                _interruptedAims = 0;
                _reelingEnteredThisRound = true;
                if (_round is null)
                    StartRound(pending.Frame, FishingCastOrigin.Manual);
                var baseOptions = reelOptions ?? new FishingControlOptions();
                var customParameters = _roundOptions.UseCustomReelParameters
                    ? _roundOptions.CustomReelParameters.Sanitize()
                    : null;
                _tension.Options = baseOptions with
                {
                    Algorithm = FishingReelAlgorithmRegistry.ParseConfigKey(_roundOptions.ReelMode),
                    StartupHoldMs = customParameters?.StartupHoldMs ?? baseOptions.StartupHoldMs,
                    PulseReleaseMs = customParameters?.PulseReleaseMs ?? baseOptions.PulseReleaseMs,
                    PulseTapMs = customParameters?.PulseTapMs ?? baseOptions.PulseTapMs,
                    CustomParameters = customParameters
                };
                Enter(FishingStage.Reeling, now);
                break;
            case Intent.Retract:
                _interruptedAims = 0;
                _recentAutoCast = null;
                Settle(now, release: false);
                _pulsePending = true;
                if (_retractRetriesLeft > 0)
                {
                    _retractRetriesLeft--;
                    _pendingRetractAt = now + (long)(1.8 * clock.TimestampFrequency);
                }
                else
                {
                    _pendingRetractAt = null;
                }
                break;
        }
        return null;
    }

    public AutomationTickResult SkipLateFrame() => Result(incompatible: true);

    public AutomationTickResult Interrupt(GuardStopReason reason)
    {
        // A lost lease invalidates mouse state, not the hook we already dispatched.
        // Keep the original generation, physical-input baseline and round deadline.
        if (reason == GuardStopReason.StaleFrame && Stage == FishingStage.Reeling &&
            _round is { Origin: FishingCastOrigin.Auto, BiteConsumed: true } &&
            (_reelLeaseLostAt is not { } lost || ElapsedMs(lost, clock.GetTimestamp()) < 1_500))
        {
            _pending = null;
            _tension.Reset();
            _reelLeaseLostAt ??= clock.GetTimestamp();
            _reelFrames = 0;
            return Result(new(AutomationCommandKind.ReleaseLease));
        }
        // A dropped hold can still launch the bobber. Count it once and let a
        // verified hook or retract clear the failure before leaving this stop.
        if (_stopMode is not null && Stage == FishingStage.Aiming &&
            reason is GuardStopReason.StaleFrame or GuardStopReason.HUDHidden or GuardStopReason.InvalidEvidence)
            _interruptedAims++;
        // Releasing a charged button during cleanup can itself launch the bobber.
        if (reason is GuardStopReason.ManualInput or GuardStopReason.WindowChanged or GuardStopReason.Stopped or GuardStopReason.Emergency)
            _recentAutoCast = null;
        else if (_recentAutoCast is { } cast && (Stage is FishingStage.Aiming or FishingStage.Cancelling or FishingStage.Casting ||
                 Stage == FishingStage.WaitingBite && _round is { Origin: FishingCastOrigin.Auto, RetractAllowed: true }))
            _recentAutoCast = (cast.Frame, clock.GetTimestamp(), _round?.WaitStartedTimestamp);
        bool needsCleanup = Stage is FishingStage.Aiming or FishingStage.Hooking or FishingStage.Reeling or FishingStage.Cancelling ||
            _pulsePending || _pending.HasValue || reason is GuardStopReason.InputDenied or GuardStopReason.LeaseLost;
        _pending = null;
        _generation = null;
        _eligibleFrames = 0;
        _equipCandidate = null;
        _rodKnown = _settlingForStamina = _awaitingRodRecovery = false;
        _lastCastEndedAt = null;
        _reelingEnteredThisRound = false;
        _hookSentThisRound = false;
        _pendingRetractAt = null;
        _retractRetriesLeft = 0;
        _aim.ResetEpisode();
        EndRound();
        Enter(FishingStage.Idle, clock.GetTimestamp());
        Reason = reason;
        return Result(needsCleanup ? new(AutomationCommandKind.ReleaseLease) : null);
    }

    private bool CanRecoverAutoCast(CaptureFrameInfo frame, long now) => _recentAutoCast is { } cast &&
        cast.Frame.Generation == frame.Generation && cast.Frame.FrameSeq < frame.FrameSeq &&
        cast.Frame.WindowHandle == frame.WindowHandle && cast.Frame.ProcessId == frame.ProcessId &&
        ElapsedMs(cast.LastActive, now) is >= 0 and <= AutoCastRecoveryMs;

    private AutomationTickResult Submit(Intent intent, FishingObservation observation, AutomationCommandKind command,
        bool critical = false, bool startsNewWork = false, bool existingLease = false, bool pulse = false,
        bool keepLease = false, int dx = 0, int dy = 0, ShadowCandidate target = default)
    {
        _pending = new(intent, observation.Frame, target);
        var input = new AutomationCommand(command, DeltaX: dx, DeltaY: dy, StartsNewWork: startsNewWork)
        {
            Priority = critical ? InputPriority.CriticalAction : InputPriority.NormalAction,
            LeaseDurationMs = critical && !pulse ? 120 : 150,
            LeaseRequiresFreshEvidence = true,
            RequiresExistingLease = existingLease,
            LeftHoldMs = pulse ? PulseMs : null,
            KeepLeaseOnRelease = keepLease
        };
        return Result(input, safeToEat: startsNewWork, incompatible: !startsNewWork, fast: critical);
    }

    private AutomationTickResult Result(AutomationCommand? command = null, bool safeToEat = false,
        bool incompatible = false, bool fast = false) =>
        new(command, _eligibleFrames >= 2 && (Stage is FishingStage.Idle or FishingStage.Settling) && safeToEat && !_pulsePending,
            incompatible || _pulsePending || (_awaitingRodRecovery && Stage == FishingStage.Settling) ||
            Stage is FishingStage.Aiming or FishingStage.Casting or FishingStage.WaitingBite or
            FishingStage.Hooking or FishingStage.Reeling or FishingStage.Cancelling)
        {
            NextCadenceMs = IsCritical || fast || _pending is { Kind: Intent.AimDown } ? ReelCadenceMs :
                Stage is FishingStage.Aiming or FishingStage.Cancelling ? AimCadenceMs : StandardCadenceMs
        };

    private void Enter(FishingStage stage, long now)
    {
        Stage = stage;
        _enteredAt = now;
        _recoveryFrames = 0;
    }

    private void StartRound(CaptureFrameInfo frame, FishingCastOrigin origin) =>
        _round = new(++_nextRoundId, frame.Generation, origin, frame.FrameSeq, frame.CapturedTimestamp);

    private void StartWaiting(FishingObservation observation, long now, FishingCastOrigin origin, bool allowRetract = false)
    {
        if (_round is null)
            StartRound(observation.Frame, origin);
        _round = _round!.Value with
        {
            Origin = origin,
            WaitStartedTimestamp = now,
            WaitStartedFrameSeq = observation.Frame.FrameSeq,
            RetractAllowed = allowRetract
        };
        _missingWaitHUDAt = null;
        Enter(FishingStage.WaitingBite, now);
    }

    private AutomationTickResult Settle(long now, bool release = true)
    {
        EndRound();
        _lastCastEndedAt = now;
        _settlingForStamina = false;
        _awaitingRodRecovery = true;
        Enter(FishingStage.Settling, now);
        return Result(release ? new(AutomationCommandKind.ReleaseLease) : null);
    }

    private void EndRound()
    {
        _round = null;
        _castPoint = null;
        _hiddenAimFrames = _awayStreak = 0;
        _lastWaitDistance = null;
        _lastShadowFrame = 0;
        _targetShadow = ShadowType.None;
        _firstSolidAt = _outOfRangeAt = _lastAimMoveAt = _lastCancelMoveAt = _missingWaitHUDAt = _missingLineAt = _missingIconAt = null;
        _reelFrames = 0;
        _reelLeaseLostAt = null;
        _pulsePending = false;
        _aim.ResetAim();
        _tension.Reset();
    }

    private double ElapsedMs(long from, long to) => clock.GetElapsedTime(from, to).TotalMilliseconds;
    private long AlgorithmTime(long now) => (long)ElapsedMs(_clockOrigin, now);

    private enum Intent { AimDown, Steer, CastRelease, HookDown, StartReeling, ResumeReeling, Retract, MaintainLease, ReelEdge }
    private readonly record struct PendingInput(Intent Kind, CaptureFrameInfo Frame, ShadowCandidate Target);
}
