using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.Input;
using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.Automation;

/// <summary>
/// Safely transitions the game scene to a target state (WorldPlayable or Inventory)
/// with frame-by-frame verification, DialogSkipGuard delegation, SceneGuard safety checks,
/// and InputArbiter lease arbitration.
/// </summary>
public sealed class SceneTransitionService(
    ISceneGuard scene,
    IInputArbiter input,
    IDialogSkipGuard dialogSkip,
    TimeProvider clock) : ISceneTransitionService
{
    private const string OwnerId = "guard.sceneTransition";
    private static readonly TimeSpan LeaseTTL = TimeSpan.FromMilliseconds(160);
    private static readonly TimeSpan ActionSettle = TimeSpan.FromMilliseconds(220);
    private static readonly TimeSpan OpenInventorySettle = TimeSpan.FromMilliseconds(750);

    private SceneTransitionRequest _request;
    private GuardOperationStatus _status;
    private GameWindowSnapshot _window;
    private long _generation;
    private long _startedAt;
    private long _lastFrame;
    private long? _lastActionAt;
    private TimeSpan _actionSettle = ActionSettle;
    private int _attempts;
    private int _mapDismissAttempts;
    private int _worldStableFrames;
    private int _targetStableFrames;
    private int _maxAttempts;
    private int _stableWorldFrames;
    private int _stableTargetFrames;
    private TimeSpan _timeout;
    private Guid? _dialogRequestId;

    public bool IsActive => _status.State == GuardOperationState.Active;

    public GuardOperationStatus TryStart(in SceneTransitionRequest request, in GuardTickContext context)
    {
        if (_status.State == GuardOperationState.Active)
            return new(request.RequestId, GuardOperationState.Rejected, GuardStopReason.InputDenied);
        if (request.RequestId == Guid.Empty || request.Requester.RunId == Guid.Empty ||
            !Enum.IsDefined(request.Target))
            return new(request.RequestId, GuardOperationState.Rejected, GuardStopReason.InvalidEvidence);

        var reason = scene.CheckFrame(context, SceneGuard.NormalMaxAge);
        if (reason != GuardStopReason.None)
            return new(request.RequestId, GuardOperationState.Rejected, reason);
        if (context.Perception is not { Scene.IsValid: true } snapshot)
            return new(request.RequestId, GuardOperationState.Rejected, GuardStopReason.InvalidEvidence);

        var current = snapshot.Scene.Value;
        if (request.Target == SceneTransitionTarget.WorldPlayable && IsPlayableReady(snapshot))
            return _status = new(request.RequestId, GuardOperationState.Succeeded);
        if (request.Target == SceneTransitionTarget.Inventory && current.State == SceneState.Inventory)
            return _status = new(request.RequestId, GuardOperationState.Succeeded);

        _request = request;
        _window = context.Window;
        _generation = context.CaptureGeneration;
        _startedAt = context.NowTimestamp;
        _lastFrame = snapshot.FrameSeq - 1;
        _lastActionAt = null;
        _actionSettle = ActionSettle;
        _attempts = 0;
        _mapDismissAttempts = 0;
        _worldStableFrames = 0;
        _targetStableFrames = 0;
        _maxAttempts = Math.Clamp(request.MaxAttempts, 1, 12);
        _stableWorldFrames = Math.Clamp(request.StableWorldFrames, 1, 10);
        _stableTargetFrames = Math.Clamp(request.StableTargetFrames, 1, 10);
        _timeout = request.Timeout > TimeSpan.Zero ? request.Timeout : TimeSpan.FromSeconds(5);
        _dialogRequestId = null;
        return _status = new(request.RequestId, GuardOperationState.Active);
    }

    public GuardOperationStatus Tick(in GuardTickContext context, bool allowDispatch = true)
    {
        if (_status.State != GuardOperationState.Active)
            return _status;
        if (context.CaptureGeneration != _generation || !context.Window.HasSameClientGeometry(_window))
            return Finish(GuardOperationState.Cancelled, GuardStopReason.WindowChanged);

        var reason = scene.CheckFrame(context, SceneGuard.NormalMaxAge);
        if (reason != GuardStopReason.None)
            return Finish(GuardOperationState.Cancelled, reason);

        long now = context.NowTimestamp;
        if (clock.GetElapsedTime(_startedAt, now) >= _timeout)
            return Finish(GuardOperationState.Failed, GuardStopReason.Timeout);

        if (_dialogRequestId is { } dialogId)
        {
            var dialogStatus = dialogSkip.Tick(context, allowDispatch);
            if (dialogStatus.State == GuardOperationState.Active)
                return _status with { Dispatched = dialogStatus.Dispatched };
            _dialogRequestId = null;
            if (dialogStatus.State == GuardOperationState.Cancelled)
                return Finish(GuardOperationState.Cancelled, dialogStatus.StopReason);
            if (dialogStatus.State == GuardOperationState.Failed)
                return Finish(GuardOperationState.Failed, dialogStatus.StopReason);
            _lastActionAt = clock.GetTimestamp();
            _worldStableFrames = 0;
            _targetStableFrames = 0;
        }

        var snapshot = context.Perception!;
        if (snapshot.FrameSeq <= _lastFrame || !snapshot.Scene.IsValid)
            return _status;
        _lastFrame = snapshot.FrameSeq;

        var observed = snapshot.Scene.Value;
        if (_request.Target == SceneTransitionTarget.Inventory && observed.State == SceneState.Inventory)
        {
            _worldStableFrames = 0;
            if (++_targetStableFrames >= _stableTargetFrames)
                return Finish(GuardOperationState.Succeeded);
            return _status;
        }

        _targetStableFrames = 0;
        if (IsPlayableReady(snapshot))
        {
            if (_lastActionAt is { } actionAt && snapshot.Frame.CapturedTimestamp < actionAt)
                return _status;
            if (++_worldStableFrames < _stableWorldFrames)
                return _status;
            if (_request.Target == SceneTransitionTarget.WorldPlayable)
                return Finish(GuardOperationState.Succeeded);

            // Target is Inventory: world and top-right HUD / backpack entry are confirmed ready.
            if (!allowDispatch || IsSettling(snapshot, now))
                return _status;
            if (_attempts >= _maxAttempts)
                return Finish(GuardOperationState.Failed, GuardStopReason.SceneBlocked);

            var worldReason = scene.CheckWorld(context, SceneGuard.NormalMaxAge);
            if (worldReason != GuardStopReason.None)
                return Finish(GuardOperationState.Cancelled, worldReason);

            return DispatchAction(GameAction.Inventory, context, requireWorld: true);
        }

        _worldStableFrames = 0;
        if (!allowDispatch || IsSettling(snapshot, now))
            return _status;

        return observed.State switch
        {
            SceneState.WorldMap => RecoverFromMap(context),
            SceneState.Inventory or SceneState.MenuOrConfig or SceneState.ToolWheelOpen =>
                RecoverWithCancel(context),
            SceneState.DialogueOrNewSpecies => RecoverFromDialogue(context, snapshot),
            // Unknown or WorldPlayable with HUD still hidden/transitioning: wait for settle or timeout.
            _ => _status
        };
    }

    public void Cancel(Guid requestId, GuardStopReason reason)
    {
        if (_status.State == GuardOperationState.Active && _status.RequestId == requestId)
            Finish(GuardOperationState.Cancelled, reason);
    }

    private GuardOperationStatus RecoverFromMap(in GuardTickContext context)
    {
        if (_attempts >= _maxAttempts)
            return Finish(GuardOperationState.Failed, GuardStopReason.SceneBlocked);
        var action = _mapDismissAttempts++ == 0 ? GameAction.ToggleMap : GameAction.Cancel;
        return DispatchAction(action, context, requireWorld: false);
    }

    private GuardOperationStatus RecoverWithCancel(in GuardTickContext context)
    {
        if (_attempts >= _maxAttempts)
            return Finish(GuardOperationState.Failed, GuardStopReason.SceneBlocked);
        return DispatchAction(GameAction.Cancel, context, requireWorld: false);
    }

    private GuardOperationStatus RecoverFromDialogue(in GuardTickContext context, PerceptionSnapshot snapshot)
    {
        if (_attempts >= _maxAttempts)
            return Finish(GuardOperationState.Failed, GuardStopReason.SceneBlocked);

        var childId = Guid.NewGuid();
        var request = new DialogSkipRequest(childId, _request.Requester, snapshot.FrameSeq, context.CaptureGeneration)
        {
            ClickIntervalMs = _request.ClickIntervalMs
        };
        var started = dialogSkip.TryStart(request, context);
        if (started.State == GuardOperationState.Active)
        {
            _dialogRequestId = childId;
            _attempts++;
            return _status with { Dispatched = started.Dispatched };
        }
        if (started.State == GuardOperationState.Succeeded)
            return _status;
        return Finish(GuardOperationState.Failed, started.StopReason);
    }

    private GuardOperationStatus DispatchAction(GameAction action, in GuardTickContext context, bool requireWorld)
    {
        using var lease = input.TryAcquire(OwnerId, InputPriority.GuardAction, LeaseTTL, context.Window);
        if (lease is null)
            return Finish(GuardOperationState.Failed, GuardStopReason.InputDenied);

        var reason = requireWorld
            ? scene.CheckWorld(context, SceneGuard.NormalMaxAge)
            : scene.CheckFrame(context, SceneGuard.NormalMaxAge);
        if (reason != GuardStopReason.None)
            return Finish(GuardOperationState.Cancelled, reason);
        if (!input.TapAction(lease, action))
            return Finish(GuardOperationState.Failed, GuardStopReason.InputDenied);

        _attempts++;
        _lastActionAt = clock.GetTimestamp();
        _actionSettle = action == GameAction.Inventory ? OpenInventorySettle : ActionSettle;
        _worldStableFrames = 0;
        _targetStableFrames = 0;
        return _status with { Dispatched = true };
    }

    private bool IsSettling(PerceptionSnapshot snapshot, long now) =>
        _lastActionAt is { } actionAt &&
        (snapshot.Frame.CapturedTimestamp < actionAt || clock.GetElapsedTime(actionAt, now) < _actionSettle);

    private static bool IsPlayableReady(PerceptionSnapshot snapshot) =>
        SceneGuard.IsPlayable(snapshot) &&
        (!snapshot.ToolWheel.IsValid || snapshot.ToolWheel.Value.State == ToolWheelState.Closed);

    private GuardOperationStatus Finish(GuardOperationState state, GuardStopReason reason = GuardStopReason.None)
    {
        if (_dialogRequestId is { } dialogId)
        {
            _dialogRequestId = null;
            dialogSkip.Cancel(dialogId, reason == GuardStopReason.None ? GuardStopReason.Stopped : reason);
        }
        return _status = new(_request.RequestId, state, reason);
    }
}
