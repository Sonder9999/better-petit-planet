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
    private long _lastShadowFrame;
    private long? _missingWaitHUDAt;
    private long _lastPromptLossFrame;
    private long? _missingLineAt;
    private int _reelFrames;
    private int _recoveryFrames;
    private bool _pulsePending;
    private bool _settlingForStamina;
    private bool _awaitingRodRecovery;
    private ShadowType _targetShadow;
    private PendingInput? _pending;
    private FishingStopModeOptions? _stopMode;
    private long? _stopIdleSince;
    private bool _reelingEnteredThisRound;

    public FishingStage Stage { get; private set; }
    public bool StopCompleted { get; private set; }
    public FishingStopOutcome StopOutcome { get; private set; }
    public int StopCaughtCount { get; private set; }
    internal ClientPoint? LockedTargetPoint => _aim.CurrentTarget;

    public void ConfigureStopMode(FishingStopModeOptions? options)
    {
        _stopMode = options;
        StopCompleted = false;
        StopOutcome = FishingStopOutcome.None;
        StopCaughtCount = 0;
        _stopIdleSince = null;
        _reelingEnteredThisRound = false;
    }
    public FishingRound? Round => _round is { RetractAllowed: true } round &&
        Volatile.Read(ref _lastPromptLossFrame) >= round.WaitStartedFrameSeq
        ? round with { RetractAllowed = false } : _round;
    public long? InputBaselineTimestamp => _round?.StartTimestamp ??
        (_pending is { Kind: Intent.AimDown or Intent.StartReeling } pending ? pending.Frame.CapturedTimestamp : null);
    public GuardStopReason Reason { get; private set; }
    public ShadowType TargetShadow => _targetShadow;
    public long LastSequence => _lastSequence;
    public long? Generation => _generation;
    public bool HasRodContext => _rodKnown;
    public bool LockLineRegion => _roundOptions.EnableLineRegionLock;
    public bool IsCritical => Stage is FishingStage.Hooking or FishingStage.Reeling;
    public bool IsInAimEntryGrace => Stage == FishingStage.Aiming && ElapsedMs(_enteredAt, clock.GetTimestamp()) < 650;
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
            case Intent.AimDown:
                StartRound(pending.Frame, FishingCastOrigin.Unconfirmed);
                _aim.Start(pending.Target);
                _targetShadow = pending.Target.Type;
                Enter(FishingStage.Aiming, now);
                break;
            case Intent.Steer:
                _lastAimMoveAt = now;
                break;
            case Intent.CastRelease:
                _lastCastEndedAt = now;
                Enter(FishingStage.Casting, now);
                break;
            case Intent.HookDown:
                _round = _round!.Value with { BiteConsumed = true, RetractAllowed = false };
                Enter(FishingStage.Hooking, now);
                _pulsePending = true;
                break;
            case Intent.StartReeling:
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
                Settle(now, release: false);
                _pulsePending = true;
                break;
        }
        return null;
    }

    public AutomationTickResult Interrupt(GuardStopReason reason)
    {
        bool needsCleanup = Stage is FishingStage.Aiming or FishingStage.Hooking or FishingStage.Reeling or FishingStage.Cancelling ||
            _pulsePending || _pending.HasValue || reason is GuardStopReason.InputDenied or GuardStopReason.LeaseLost;
        _pending = null;
        _generation = null;
        _eligibleFrames = 0;
        _equipCandidate = null;
        _rodKnown = _settlingForStamina = _awaitingRodRecovery = false;
        _lastCastEndedAt = null;
        _aim.ResetEpisode();
        EndRound();
        Enter(FishingStage.Idle, clock.GetTimestamp());
        Reason = reason;
        return Result(needsCleanup ? new(AutomationCommandKind.ReleaseLease) : null);
    }

    private AutomationTickResult Submit(Intent intent, FishingObservation observation, AutomationCommandKind command,
        bool critical = false, bool startsNewWork = false, bool existingLease = false, bool pulse = false,
        bool keepLease = false, int dx = 0, int dy = 0, ShadowCandidate target = default)
    {
        _pending = new(intent, observation.Frame, target);
        var input = new AutomationCommand(command, DeltaX: dx, DeltaY: dy, StartsNewWork: startsNewWork)
        {
            Priority = critical ? InputPriority.CriticalAction : InputPriority.NormalAction,
            LeaseDurationMs = critical ? 120 : 150,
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
        _lastShadowFrame = 0;
        _targetShadow = ShadowType.None;
        _firstSolidAt = _outOfRangeAt = _lastAimMoveAt = _lastCancelMoveAt = _missingWaitHUDAt = _missingLineAt = null;
        _reelFrames = 0;
        _pulsePending = false;
        _aim.ResetAim();
        _tension.Reset();
    }

    private double ElapsedMs(long from, long to) => clock.GetElapsedTime(from, to).TotalMilliseconds;
    private long AlgorithmTime(long now) => (long)ElapsedMs(_clockOrigin, now);

    private enum Intent { AimDown, Steer, CastRelease, HookDown, StartReeling, Retract, MaintainLease, ReelEdge }
    private readonly record struct PendingInput(Intent Kind, CaptureFrameInfo Frame, ShadowCandidate Target);
}
