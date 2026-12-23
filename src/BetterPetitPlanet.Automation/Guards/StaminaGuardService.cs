using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Input;
using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.Automation;

public sealed class StaminaGuardService(IConfigService config, ISceneGuard scene, IInputArbiter input, TimeProvider clock)
    : IStaminaGuardService
{
    private const string OwnerId = "guard.stamina";
    private static readonly TimeSpan Dropout = TimeSpan.FromMilliseconds(800);
    private static readonly TimeSpan Hold = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan LeaseTTL = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan Verification = TimeSpan.FromMilliseconds(450);

    private StaminaGuardState _state;
    private bool _restockPending;
    private uint _processId;
    private long? _generation;
    private long _lastFrame = -1;
    private long _lastConfirmationFrame = -1;
    private long? _firstZero;
    private long _lastZero;
    private long _phaseStart;
    private long? _pressTime;
    private TimeSpan _cooldown;
    private int _healthyFrames;
    private InputLease? _lease;

    public StaminaGuardStatus Tick(in GuardTickContext context, in StaminaDemand demand)
    {
        ObserveTarget(context);
        var settings = config.Config.Stamina;
        if (!demand.Requested)
        {
            Interrupt(GuardStopReason.Stopped);
            RequestRestockCheck();
            return Status(StaminaOutcome.Disabled, false);
        }

        long now = context.NowTimestamp;
        var reason = scene.CheckWorld(context, SceneGuard.NormalMaxAge);
        var snapshot = context.Perception;
        bool world = reason == GuardStopReason.None;
        if (!settings.AutoEatEnabled)
        {
            Interrupt(GuardStopReason.Stopped);
            RequestRestockCheck();
            if (!world || snapshot is not { StaminaWarning.IsValid: true })
                return Status(StaminaOutcome.Disabled, false);

            var warning = snapshot.StaminaWarning.Value;
            if (warning.IsNoFoodToast)
                return Status(StaminaOutcome.OutOfFood, true);
            return warning.IsDepleted ? Status(StaminaOutcome.StillDepleted, true) : Status(StaminaOutcome.Ready, false);
        }

        bool hasReading = world && snapshot!.StaminaWarning.IsValid && snapshot.StaminaWarning.Value.IsNoFoodEvidenceAvailable;
        bool fresh = hasReading && snapshot!.FrameSeq > _lastFrame;
        if (fresh)
        {
            _lastFrame = snapshot!.FrameSeq;
            if (snapshot.StaminaWarning.Value.IsNoFoodToast)
            {
                Interrupt(GuardStopReason.None);
                _state = StaminaGuardState.OutOfFood;
            }
        }
        if (_state == StaminaGuardState.OutOfFood)
        {
            // A missing frame or temporary focus loss is not a scene transition.
            if (reason == GuardStopReason.SceneBlocked && snapshot!.Scene is { IsValid: true,
                Value.State: SceneState.WorldMap or SceneState.MenuOrConfig or SceneState.DialogueOrNewSpecies or SceneState.ToolWheelOpen })
                RequestRestockCheck();
            if (!_restockPending || !fresh || !TryClearLatch(context))
                return Status(StaminaOutcome.OutOfFood, true, RemainingCooldown(now));
        }

        if (_state == StaminaGuardState.PressingEat)
        {
            if (!world || !demand.SafeToEat)
            {
                Interrupt(reason);
                return Status(StaminaOutcome.Unavailable, true, RemainingCooldown(now));
            }
            if (Elapsed(_phaseStart, now) < Hold)
                return Status(StaminaOutcome.Delaying, true, Hold - Elapsed(_phaseStart, now));

            bool released = input.ActionUp(_lease!, GameAction.EatFood);
            Release();
            _phaseStart = now;
            _state = released ? StaminaGuardState.Verifying : StaminaGuardState.Cooldown;
            return Status(released ? StaminaOutcome.Delaying : StaminaOutcome.Unavailable, true, RemainingCooldown(now));
        }

        bool healthy = hasReading && !snapshot!.StaminaWarning.Value.IsDepleted;
        if (_state is StaminaGuardState.Verifying or StaminaGuardState.Cooldown)
        {
            if (!world)
                _healthyFrames = 0;
            else if (fresh && snapshot!.Frame.CapturedTimestamp >= _phaseStart)
                _healthyFrames = healthy ? Math.Min(2, _healthyFrames + 1) : 0;

            var left = RemainingCooldown(now);
            if (_state == StaminaGuardState.Verifying)
            {
                if (_healthyFrames >= 2)
                {
                    _state = StaminaGuardState.Cooldown;
                    return Status(StaminaOutcome.Replenished, false, left);
                }
                if (world && Elapsed(_phaseStart, now) < Verification)
                    return Status(StaminaOutcome.Delaying, true, left);
                _state = StaminaGuardState.Cooldown;
            }
            if (left > TimeSpan.Zero)
                return Status(healthy && _healthyFrames >= 2 ? StaminaOutcome.Ready :
                    hasReading ? StaminaOutcome.StillDepleted : StaminaOutcome.Unavailable, !healthy || _healthyFrames < 2, left);
            _state = StaminaGuardState.Idle;
            _pressTime = null;
        }

        if (!world || !demand.SafeToEat)
        {
            ClearConfirmation();
            if (hasReading && demand.AllowDispatch)
                _lastConfirmationFrame = _lastFrame;
            return Status(hasReading && healthy ? StaminaOutcome.Ready :
                hasReading ? StaminaOutcome.StillDepleted : StaminaOutcome.Unavailable, !healthy);
        }

        if (_firstZero.HasValue && Elapsed(_lastZero, now) > Dropout)
            ClearConfirmation();
        if (!hasReading)
            return Status(StaminaOutcome.Unavailable, true);
        // Health and no-food observations advance independently of the phase gate for a new press.
        bool canConfirm = demand.AllowDispatch && snapshot!.FrameSeq == _lastFrame && snapshot.FrameSeq > _lastConfirmationFrame;
        if (healthy)
            ClearConfirmation();
        if (!canConfirm || healthy)
            return Status(_firstZero.HasValue ? StaminaOutcome.Delaying :
                healthy ? StaminaOutcome.Ready : StaminaOutcome.StillDepleted, _firstZero.HasValue || !healthy);
        _lastConfirmationFrame = snapshot!.FrameSeq;

        var delay = TimeSpan.FromMilliseconds(Math.Clamp(settings.AutoEatDelayMs, 0, 30_000));
        long observed = snapshot.Frame.CapturedTimestamp;
        _lastZero = observed;
        if (_firstZero is not { } start)
        {
            _firstZero = observed;
            _state = StaminaGuardState.ConfirmingDepletion;
            return Status(StaminaOutcome.Delaying, true, delay);
        }
        var remaining = delay - Elapsed(start, observed);
        if (remaining > TimeSpan.Zero)
            return Status(StaminaOutcome.Delaying, true, remaining);
        var lease = input.TryAcquire(OwnerId, InputPriority.GuardAction, LeaseTTL, context.Window);
        if (lease is null)
            return Status(StaminaOutcome.InputDenied, true);
        // A compatible stamina sample may precede the frame on which the modules verified rest.
        if (scene.CheckWorld(context, SceneGuard.NormalMaxAge) != GuardStopReason.None ||
            (demand.PhaseObservation is { } phase && phase.Frame != snapshot.Frame &&
             scene.CheckWorld(context with { Perception = phase }, SceneGuard.NormalMaxAge) != GuardStopReason.None) ||
            !input.ActionDown(lease, GameAction.EatFood))
        {
            lease.Dispose();
            return Status(StaminaOutcome.InputDenied, true);
        }

        _lease = lease;
        _pressTime = _phaseStart = clock.GetTimestamp();
        _cooldown = TimeSpan.FromMilliseconds(Math.Max(1_000, settings.EatCooldownMs));
        _healthyFrames = 0;
        _firstZero = null;
        _state = StaminaGuardState.PressingEat;
        return new(_state, StaminaOutcome.Delaying, true, Hold, Dispatched: true);
    }

    public bool AcknowledgeRestocked(in GuardTickContext context)
    {
        ObserveTarget(context);
        if (_state != StaminaGuardState.OutOfFood)
            return false;
        // The settings button usually owns focus. Accept the request, but wait for clean world evidence.
        _restockPending = true;
        TryClearLatch(context);
        return true;
    }

    private bool TryClearLatch(in GuardTickContext context)
    {
        if (scene.CheckWorld(context, SceneGuard.NormalMaxAge) != GuardStopReason.None ||
            context.Perception is not { StaminaWarning.IsValid: true } perception ||
            !perception.StaminaWarning.Value.IsNoFoodEvidenceAvailable || perception.StaminaWarning.Value.IsNoFoodToast)
            return false;
        _restockPending = false;
        ClearConfirmation();
        _lastConfirmationFrame = _lastFrame = perception.FrameSeq;
        _healthyFrames = 0;
        _phaseStart = context.NowTimestamp;
        _state = RemainingCooldown(context.NowTimestamp) > TimeSpan.Zero ? StaminaGuardState.Cooldown : StaminaGuardState.Idle;
        return true;
    }

    public void OnModuleStarted()
    {
        ClearConfirmation();
        RequestRestockCheck();
    }

    private void RequestRestockCheck()
    {
        if (_state == StaminaGuardState.OutOfFood)
            _restockPending = true;
    }

    public void Interrupt(GuardStopReason reason)
    {
        Release();
        ClearConfirmation();
        _healthyFrames = 0;
        if (_state is StaminaGuardState.PressingEat or StaminaGuardState.Verifying)
        {
            _phaseStart = clock.GetTimestamp();
            _state = StaminaGuardState.Cooldown;
        }
    }

    private void ObserveTarget(in GuardTickContext context)
    {
        if (context.Window.ProcessId != 0 && _processId != context.Window.ProcessId)
        {
            Interrupt(GuardStopReason.WindowChanged);
            _state = StaminaGuardState.Idle;
            _pressTime = null;
            _restockPending = false;
            _lastFrame = _lastConfirmationFrame = -1;
            _processId = context.Window.ProcessId;
        }
        if (_generation != context.CaptureGeneration)
        {
            Interrupt(GuardStopReason.WindowChanged);
            RequestRestockCheck();
            _generation = context.CaptureGeneration;
            _lastFrame = -1;
            _lastConfirmationFrame = -1;
        }
    }

    private void ClearConfirmation()
    {
        _firstZero = null;
        if (_state == StaminaGuardState.ConfirmingDepletion)
            _state = StaminaGuardState.Idle;
    }

    private void Release()
    {
        _lease?.Dispose();
        _lease = null;
    }

    private StaminaGuardStatus Status(StaminaOutcome outcome, bool blocks, TimeSpan remaining = default) =>
        new(_state, outcome, blocks, remaining);

    private TimeSpan Elapsed(long start, long now) => clock.GetElapsedTime(start, now);
    private TimeSpan RemainingCooldown(long now) => _pressTime is { } start && _cooldown > Elapsed(start, now)
        ? _cooldown - Elapsed(start, now) : TimeSpan.Zero;
}
