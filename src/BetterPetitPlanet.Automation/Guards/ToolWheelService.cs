using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.Input;
using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.Automation;

public sealed class ToolWheelService(
    ISceneGuard scene,
    IInputArbiter input,
    TimeProvider clock,
    ISceneTransitionService? transitions = null) : IToolWheelService
{
    private const string OwnerId = "guard.toolWheel";
    private const int MissingTargetConfirmFrames = 2;
    private const int VerifyStableFrames = 2;
    private static readonly TimeSpan LeaseTTL = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan Deadline = TimeSpan.FromMilliseconds(950);
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(55);
    private static readonly TimeSpan NeutralSettle = TimeSpan.FromMilliseconds(35);

    private ToolWheelRequest _request;
    private GuardOperationStatus _status;
    private GameWindowSnapshot _window;
    private long _generation;
    private long _lastFrame;
    private long _downFrame;
    private long _phaseStart;
    private long _openStart;
    private long _aimFrame;
    private int _targetSlot;
    private int _missingTargetFrames;
    private int _verifyStableFrames;
    private bool _sawOpen;
    private bool _retried;
    private GuardStopReason _pendingFailure;
    private Guid? _transitionRequestId;
    private Phase _phase;
    private InputLease? _lease;

    public GuardOperationStatus TryStart(in ToolWheelRequest request, in GuardTickContext context)
    {
        if (_status.State == GuardOperationState.Active)
            return new(request.RequestId, GuardOperationState.Rejected, GuardStopReason.InputDenied);
        if (request.RequestId == Guid.Empty || request.Requester.RunId == Guid.Empty ||
            !Enum.IsDefined(request.Target) || request.Target is GameTool.Unknown or GameTool.Empty)
            return new(request.RequestId, GuardOperationState.Rejected, GuardStopReason.InvalidEvidence);

        var frameReason = scene.CheckFrame(context, SceneGuard.NormalMaxAge);
        if (frameReason != GuardStopReason.None)
            return new(request.RequestId, GuardOperationState.Rejected, frameReason);
        if (context.Perception is not { Scene.IsValid: true } snapshot)
            return new(request.RequestId, GuardOperationState.Rejected, GuardStopReason.InvalidEvidence);

        var worldReason = scene.CheckWorld(context, SceneGuard.NormalMaxAge);
        if (worldReason == GuardStopReason.None)
        {
            if (snapshot is not { ToolWheel.IsValid: true, CurrentTool.IsValid: true })
                return new(request.RequestId, GuardOperationState.Rejected, GuardStopReason.InvalidEvidence);
            if (snapshot.ToolWheel.Value.State == ToolWheelState.Closed)
            {
                if (IsEquipped(snapshot.CurrentTool.Value.Tool, request.Target))
                    return _status = new(request.RequestId, GuardOperationState.Succeeded);

                _retried = false;
                return Open(request, context, snapshot);
            }
        }

        if (transitions is not null && IsRecoverableForToolSwitch(snapshot))
            return StartSceneRecovery(request, context, snapshot);

        return new(request.RequestId, GuardOperationState.Rejected,
            worldReason != GuardStopReason.None ? worldReason : GuardStopReason.InvalidEvidence);
    }

    private GuardOperationStatus StartSceneRecovery(
        in ToolWheelRequest request, in GuardTickContext context, PerceptionSnapshot snapshot)
    {
        var transitionId = Guid.NewGuid();
        var transition = transitions!.TryStart(
            new SceneTransitionRequest(transitionId, request.Requester, SceneTransitionTarget.WorldPlayable), context);
        if (transition.State is GuardOperationState.Rejected or GuardOperationState.Failed or GuardOperationState.Cancelled)
            return new(request.RequestId, GuardOperationState.Rejected, transition.StopReason);

        _request = request;
        _window = context.Window;
        _generation = context.CaptureGeneration;
        _lastFrame = snapshot.FrameSeq - 1;
        _phaseStart = clock.GetTimestamp();
        _retried = false;
        _pendingFailure = GuardStopReason.None;
        _verifyStableFrames = 0;
        _missingTargetFrames = 0;
        _transitionRequestId = transition.State == GuardOperationState.Active ? transitionId : null;
        _phase = transition.State == GuardOperationState.Active ? Phase.RecoverScene : Phase.AwaitWorldReady;
        _status = new(request.RequestId, GuardOperationState.Active);
        return _status with { Dispatched = transition.Dispatched };
    }

    private GuardOperationStatus Open(in ToolWheelRequest request, in GuardTickContext context, PerceptionSnapshot snapshot)
    {
        var lease = input.TryAcquire(OwnerId, InputPriority.GuardAction, LeaseTTL, context.Window);
        if (lease is null)
            return new(request.RequestId, GuardOperationState.Rejected, GuardStopReason.InputDenied);
        var reason = scene.CheckWorld(context, SceneGuard.NormalMaxAge);
        if (reason != GuardStopReason.None || !input.ActionDown(lease, GameAction.ToolWheel))
        {
            lease.Dispose();
            return new(request.RequestId, GuardOperationState.Rejected,
                reason == GuardStopReason.None ? GuardStopReason.InputDenied : reason);
        }

        _lease = lease;
        _request = request;
        _window = context.Window;
        _generation = context.CaptureGeneration;
        _sawOpen = false;
        _aimFrame = -1;
        _targetSlot = -1;
        _missingTargetFrames = 0;
        _verifyStableFrames = 0;
        _pendingFailure = GuardStopReason.None;
        _transitionRequestId = null;
        _lastFrame = _downFrame = snapshot.FrameSeq;
        _phaseStart = _openStart = clock.GetTimestamp();
        _phase = Phase.AwaitOpen;
        _status = new(request.RequestId, GuardOperationState.Active);
        return _status with { Dispatched = true };
    }

    public GuardOperationStatus Tick(in GuardTickContext context, bool allowDispatch = true)
    {
        if (_status.State != GuardOperationState.Active)
            return _status;
        if (context.CaptureGeneration != _generation || !context.Window.HasSameClientGeometry(_window))
            return Finish(GuardOperationState.Cancelled, GuardStopReason.WindowChanged);
        var reason = scene.CheckFrame(context, SceneGuard.NormalMaxAge);
        // During the Tab animation both the HUD and wheel can briefly be absent.
        // Wait without dispatch or renewal. Focus and generation checks still apply.
        if (_phase is Phase.AwaitOpen or Phase.AwaitSelection or Phase.Verify &&
            (reason == GuardStopReason.StaleFrame ||
             reason == GuardStopReason.None && context.Perception is { Scene.IsValid: true, Scene.Value.State: SceneState.Unknown }) &&
            clock.GetElapsedTime(_phaseStart, context.NowTimestamp) < LeaseTTL)
            return _status;
        if (reason != GuardStopReason.None)
            return Finish(GuardOperationState.Cancelled, reason);

        var snapshot = context.Perception!;
        long now = context.NowTimestamp;

        if (_phase == Phase.RecoverScene)
            return TickRecoverScene(context, snapshot, allowDispatch);

        if (_phase == Phase.AwaitWorldReady)
            return TickAwaitWorldReady(context, snapshot, now, allowDispatch);

        if (!snapshot.Scene.IsValid || snapshot.Scene.Value.State is not (SceneState.WorldPlayable or SceneState.ToolWheelOpen))
            return Finish(GuardOperationState.Cancelled, GuardStopReason.SceneBlocked);

        bool world = SceneGuard.IsPlayable(snapshot);
        bool open = IsOpen(snapshot);
        bool fresh = snapshot.FrameSeq > _lastFrame;
        if (_phase == Phase.Recover)
        {
            if (clock.GetElapsedTime(_phaseStart, now) >= Deadline)
                return Finish(GuardOperationState.Failed, GuardStopReason.CursorMismatch);
            if (!fresh || !world || snapshot.Frame.CapturedTimestamp < _phaseStart ||
                snapshot.ToolWheel is not { IsValid: true, Value.State: ToolWheelState.Closed } ||
                !snapshot.CurrentTool.IsValid)
                return _status;
            if (IsEquipped(snapshot.CurrentTool.Value.Tool, _request.Target))
                return Finish(GuardOperationState.Succeeded);
            if (_retried)
                return Finish(GuardOperationState.Failed, GuardStopReason.CursorMismatch);
            if (!allowDispatch || clock.GetElapsedTime(_phaseStart, now) < Settle)
                return _status;
            reason = scene.CheckWorld(context, SceneGuard.NormalMaxAge);
            if (reason != GuardStopReason.None)
                return Finish(GuardOperationState.Cancelled, reason);
            _retried = true;
            var retry = Open(_request, context, snapshot);
            return retry.State == GuardOperationState.Rejected
                ? Finish(GuardOperationState.Failed, retry.StopReason) : retry;
        }
        if (_phase == Phase.Verify)
        {
            if (clock.GetElapsedTime(_phaseStart, now) >= Deadline)
                return Finish(GuardOperationState.Failed, GuardStopReason.Timeout);
            if (!fresh || snapshot.Frame.CapturedTimestamp < _phaseStart)
                return _status;
            _lastFrame = snapshot.FrameSeq;
            if (world &&
                snapshot.ToolWheel is { IsValid: true, Value.State: ToolWheelState.Closed } &&
                snapshot.CurrentTool is { IsValid: true } current && IsEquipped(current.Value.Tool, _request.Target))
            {
                if (++_verifyStableFrames >= VerifyStableFrames)
                    return Finish(GuardOperationState.Succeeded);
                return _status;
            }
            _verifyStableFrames = 0;
            return _status;
        }

        if (_phase == Phase.Neutralizing)
        {
            if (!open || clock.GetElapsedTime(_phaseStart, now) >= NeutralSettle)
                return FinishWithWheelRelease(GuardOperationState.Failed,
                    _pendingFailure != GuardStopReason.None ? _pendingFailure : GuardStopReason.Timeout);
            if (fresh && _lease is not null && !input.TryRenew(_lease, LeaseTTL))
                return Finish(GuardOperationState.Cancelled, GuardStopReason.LeaseLost);
            return _status;
        }

        if (world && _sawOpen && fresh && snapshot.Frame.CapturedTimestamp >= _phaseStart &&
            snapshot.ToolWheel is { IsValid: true, Value.State: ToolWheelState.Closed })
            return Recover(snapshot.FrameSeq);
        if (!world && !open && snapshot.ToolWheel.Status != SignalStatus.NotRequested)
            return Finish(GuardOperationState.Cancelled, GuardStopReason.SceneBlocked);

        if (clock.GetElapsedTime(_openStart, now) >= Deadline)
            return NeutralizeAndFail(context, snapshot, open, allowDispatch, GuardStopReason.Timeout);

        if (!fresh || (!world && !open))
            return _status;
        if (snapshot.Frame.CapturedTimestamp < _openStart)
            return _status;
        if (!input.TryRenew(_lease!, LeaseTTL))
            return Finish(GuardOperationState.Cancelled, GuardStopReason.LeaseLost);
        _lastFrame = snapshot.FrameSeq;
        _sawOpen |= open;
        if (!open || !allowDispatch)
            return _status;

        var wheel = snapshot.ToolWheel.Value;
        if (_phase == Phase.AwaitOpen)
        {
            if (wheel.Slots.IsDefaultOrEmpty)
                return _status;
            var target = wheel.Slots.Where(slot => slot.Tool == _request.Target && slot.Confidence is >= 0.58 and <= 1 &&
                    slot.SlotIndex is >= 0 and < 9 && slot.Center.IsValid)
                .OrderByDescending(slot => slot.Confidence).ThenBy(slot => slot.SlotIndex).FirstOrDefault();
            if (target.Tool == GameTool.Unknown)
            {
                if (++_missingTargetFrames >= MissingTargetConfirmFrames)
                    return NeutralizeAndFail(context, snapshot, open: true, allowDispatch, GuardStopReason.ToolNotInWheel);
                return _status;
            }
            _missingTargetFrames = 0;
            reason = scene.CheckFrame(context, SceneGuard.NormalMaxAge);
            if (reason == GuardStopReason.StaleFrame)
                return _status;
            if (reason != GuardStopReason.None)
                return Finish(GuardOperationState.Cancelled, reason);
            if (!MoveCursor(target.Center))
                return Recover(snapshot.FrameSeq);

            _targetSlot = target.SlotIndex;
            _aimFrame = snapshot.FrameSeq;
            _phaseStart = clock.GetTimestamp();
            _phase = Phase.AwaitSelection;
            return _status with { Dispatched = true };
        }

        if (wheel.SelectedSlotIndex == _targetSlot && snapshot.FrameSeq > _aimFrame &&
            snapshot.Frame.CapturedTimestamp >= _phaseStart && clock.GetElapsedTime(_phaseStart, now) >= Settle)
        {
            reason = scene.CheckFrame(context, SceneGuard.NormalMaxAge);
            if (reason == GuardStopReason.StaleFrame)
                return _status;
            if (reason != GuardStopReason.None)
                return Finish(GuardOperationState.Cancelled, reason);
            if (!input.ActionUp(_lease!, GameAction.ToolWheel))
                return Finish(GuardOperationState.Failed, GuardStopReason.LeaseLost);
            Release();
            _phase = Phase.Verify;
            _verifyStableFrames = 0;
            _phaseStart = clock.GetTimestamp();
            return _status with { Dispatched = true };
        }
        return _status;
    }

    private GuardOperationStatus TickRecoverScene(
        in GuardTickContext context, PerceptionSnapshot snapshot, bool allowDispatch)
    {
        var transitionStatus = transitions!.Tick(context, allowDispatch);
        if (transitionStatus.State == GuardOperationState.Active)
            return _status with { Dispatched = transitionStatus.Dispatched };

        _transitionRequestId = null;
        if (transitionStatus.State == GuardOperationState.Cancelled)
            return Finish(GuardOperationState.Cancelled, transitionStatus.StopReason);
        if (transitionStatus.State != GuardOperationState.Succeeded)
            return Finish(GuardOperationState.Failed, transitionStatus.StopReason);

        _phase = Phase.AwaitWorldReady;
        _phaseStart = clock.GetTimestamp();
        _lastFrame = snapshot.FrameSeq - 1;
        return TickAwaitWorldReady(context, snapshot, context.NowTimestamp, allowDispatch);
    }

    private GuardOperationStatus TickAwaitWorldReady(
        in GuardTickContext context, PerceptionSnapshot snapshot, long now, bool allowDispatch)
    {
        if (clock.GetElapsedTime(_phaseStart, now) >= Deadline)
            return Finish(GuardOperationState.Failed, GuardStopReason.Timeout);
        if (snapshot.FrameSeq <= _lastFrame || !snapshot.Scene.IsValid)
            return _status;
        _lastFrame = snapshot.FrameSeq;

        var worldReason = scene.CheckWorld(context, SceneGuard.NormalMaxAge);
        if (worldReason != GuardStopReason.None ||
            snapshot.ToolWheel is not { IsValid: true, Value.State: ToolWheelState.Closed } ||
            !snapshot.CurrentTool.IsValid)
            return _status;

        if (IsEquipped(snapshot.CurrentTool.Value.Tool, _request.Target))
            return Finish(GuardOperationState.Succeeded);
        if (!allowDispatch)
            return _status;

        var opened = Open(_request, context, snapshot);
        return opened.State == GuardOperationState.Rejected
            ? Finish(GuardOperationState.Failed, opened.StopReason) : opened;
    }

    private GuardOperationStatus NeutralizeAndFail(
        in GuardTickContext context, PerceptionSnapshot snapshot, bool open, bool allowDispatch, GuardStopReason failure)
    {
        _pendingFailure = failure;
        if (allowDispatch && open && snapshot.FrameSeq > Math.Max(_downFrame, _aimFrame) &&
            snapshot.ToolWheel.IsValid && snapshot.ToolWheel.Value.Center is { IsValid: true } center &&
            scene.CheckFrame(context, SceneGuard.NormalMaxAge) == GuardStopReason.None &&
            MoveCursor(center))
        {
            _phase = Phase.Neutralizing;
            _phaseStart = clock.GetTimestamp();
            return _status with { Dispatched = true };
        }
        return FinishWithWheelRelease(GuardOperationState.Failed, failure);
    }

    private GuardOperationStatus FinishWithWheelRelease(GuardOperationState state, GuardStopReason reason)
    {
        if (_lease is { } lease)
            input.ActionUp(lease, GameAction.ToolWheel);
        return Finish(state, reason);
    }

    private bool MoveCursor(ClientPoint point)
    {
        try { return input.MoveCursorNormalized(_lease!, point.X, point.Y); }
        catch (InvalidOperationException error) when (error.Message.StartsWith("CursorMismatch", StringComparison.Ordinal))
        {
            return false;
        }
    }

    private GuardOperationStatus Recover(long frame)
    {
        // The pointer may already be locked to the camera. Release Tab before waiting for a new world frame.
        if (_lease is { } lease)
            input.ActionUp(lease, GameAction.ToolWheel);
        Release();
        _phase = Phase.Recover;
        _lastFrame = frame;
        _phaseStart = clock.GetTimestamp();
        return _status with { Dispatched = true };
    }

    public void Cancel(Guid requestId, GuardStopReason reason)
    {
        if (_status is { State: GuardOperationState.Active } && _status.RequestId == requestId)
            FinishWithWheelRelease(GuardOperationState.Cancelled, reason);
    }

    private static bool IsRecoverableForToolSwitch(PerceptionSnapshot snapshot) =>
        snapshot.Scene.IsValid && snapshot.Scene.Value.State is
            SceneState.WorldMap or SceneState.Inventory or SceneState.MenuOrConfig or
            SceneState.DialogueOrNewSpecies or SceneState.ToolWheelOpen or SceneState.WorldPlayable;

    // The HUD calls bare hands Empty. The wheel distinguishes Hands from unused slots.
    private static bool IsEquipped(GameTool current, GameTool target) =>
        current == target || (target == GameTool.Hands && current == GameTool.Empty);

    private static bool IsOpen(PerceptionSnapshot snapshot) => snapshot.Scene.Value.State == SceneState.ToolWheelOpen &&
        snapshot.ToolWheel.IsValid && snapshot.ToolWheel.Value.State == ToolWheelState.Open;

    private GuardOperationStatus Finish(GuardOperationState state, GuardStopReason reason = GuardStopReason.None)
    {
        if (_transitionRequestId is { } transitionId)
        {
            _transitionRequestId = null;
            transitions?.Cancel(transitionId, reason == GuardStopReason.None ? GuardStopReason.Stopped : reason);
        }
        Release();
        return _status = new(_request.RequestId, state, reason);
    }

    private void Release()
    {
        _lease?.Dispose();
        _lease = null;
    }

    private enum Phase { RecoverScene, AwaitWorldReady, AwaitOpen, AwaitSelection, Verify, Neutralizing, Recover }
}
