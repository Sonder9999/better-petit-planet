using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.Input;
using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.Automation;

public sealed class ToolWheelService(ISceneGuard scene, IInputArbiter input, TimeProvider clock) : IToolWheelService
{
    private const string OwnerId = "guard.toolWheel";
    private static readonly TimeSpan LeaseTTL = TimeSpan.FromMilliseconds(180);
    private static readonly TimeSpan Deadline = TimeSpan.FromMilliseconds(560);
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
    private Phase _phase;
    private InputLease? _lease;

    public GuardOperationStatus TryStart(in ToolWheelRequest request, in GuardTickContext context)
    {
        if (_status.State == GuardOperationState.Active)
            return new(request.RequestId, GuardOperationState.Rejected, GuardStopReason.InputDenied);
        var reason = scene.CheckWorld(context, SceneGuard.NormalMaxAge);
        if (reason != GuardStopReason.None)
            return new(request.RequestId, GuardOperationState.Rejected, reason);
        if (request.RequestId == Guid.Empty || request.Requester.RunId == Guid.Empty ||
            !Enum.IsDefined(request.Target) || request.Target is GameTool.Unknown or GameTool.Empty ||
            context.Perception is not { ToolWheel.IsValid: true, CurrentTool.IsValid: true } snapshot ||
            snapshot.ToolWheel.Value.State != ToolWheelState.Closed)
            return new(request.RequestId, GuardOperationState.Rejected, GuardStopReason.InvalidEvidence);
        if (snapshot.CurrentTool.Value.Tool == request.Target)
            return _status = new(request.RequestId, GuardOperationState.Succeeded);

        var lease = input.TryAcquire(OwnerId, InputPriority.GuardAction, LeaseTTL, context.Window);
        if (lease is null)
            return new(request.RequestId, GuardOperationState.Rejected, GuardStopReason.InputDenied);
        reason = scene.CheckWorld(context, SceneGuard.NormalMaxAge);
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
        if (reason != GuardStopReason.None)
            return Finish(GuardOperationState.Cancelled, reason);
        var snapshot = context.Perception!;
        if (!snapshot.Scene.IsValid || snapshot.Scene.Value.State is not (SceneState.WorldPlayable or SceneState.ToolWheelOpen))
            return Finish(GuardOperationState.Cancelled, GuardStopReason.SceneBlocked);

        bool world = snapshot.Scene.Value is { State: SceneState.WorldPlayable, HasTopHUD: true };
        bool open = IsOpen(snapshot);
        long now = context.NowTimestamp;
        bool fresh = snapshot.FrameSeq > _lastFrame;
        if (_phase == Phase.Verify)
        {
            if (clock.GetElapsedTime(_phaseStart, now) >= Deadline)
                return Finish(GuardOperationState.Failed, GuardStopReason.Timeout);
            if (fresh && world && snapshot.Frame.CapturedTimestamp >= _phaseStart &&
                snapshot.ToolWheel.IsValid && snapshot.ToolWheel.Value.State == ToolWheelState.Closed &&
                snapshot.CurrentTool.IsValid && snapshot.CurrentTool.Value.Tool == _request.Target)
                return Finish(GuardOperationState.Succeeded);
            return _status;
        }

        if (_phase == Phase.Neutralizing)
        {
            if (!open || clock.GetElapsedTime(_phaseStart, now) >= NeutralSettle)
                return Finish(GuardOperationState.Failed, GuardStopReason.Timeout);
            return _status;
        }

        if (!world && !open && snapshot.ToolWheel.Status != SignalStatus.NotRequested ||
            world && _phase == Phase.AwaitSelection)
            return Finish(GuardOperationState.Cancelled, GuardStopReason.SceneBlocked);

        if (clock.GetElapsedTime(_openStart, now) >= Deadline)
        {
            if (allowDispatch && open && snapshot.FrameSeq > Math.Max(_downFrame, _aimFrame) &&
                snapshot.ToolWheel.Value.Center is { IsValid: true } center &&
                scene.CheckFrame(context, SceneGuard.NormalMaxAge) == GuardStopReason.None &&
                input.MoveCursorNormalized(_lease!, center.X, center.Y))
            {
                _phase = Phase.Neutralizing;
                _phaseStart = clock.GetTimestamp();
                return _status with { Dispatched = true };
            }
            return Finish(GuardOperationState.Failed, GuardStopReason.Timeout);
        }

        if (!fresh || (!world && !open))
            return _status;
        if (snapshot.Frame.CapturedTimestamp < _openStart)
            return _status;
        if (!input.TryRenew(_lease!, LeaseTTL))
            return Finish(GuardOperationState.Cancelled, GuardStopReason.LeaseLost);
        _lastFrame = snapshot.FrameSeq;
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
                return _status;
            if (scene.CheckFrame(context, SceneGuard.NormalMaxAge) != GuardStopReason.None ||
                !input.MoveCursorNormalized(_lease!, target.Center.X, target.Center.Y))
                return Finish(GuardOperationState.Cancelled, GuardStopReason.InputDenied);

            _targetSlot = target.SlotIndex;
            _aimFrame = snapshot.FrameSeq;
            _phaseStart = clock.GetTimestamp();
            _phase = Phase.AwaitSelection;
            return _status with { Dispatched = true };
        }

        if (wheel.SelectedSlotIndex == _targetSlot && snapshot.FrameSeq > _aimFrame &&
            snapshot.Frame.CapturedTimestamp >= _phaseStart && clock.GetElapsedTime(_phaseStart, now) >= Settle)
        {
            if (scene.CheckFrame(context, SceneGuard.NormalMaxAge) != GuardStopReason.None ||
                !input.ActionUp(_lease!, GameAction.ToolWheel))
                return Finish(GuardOperationState.Failed, GuardStopReason.LeaseLost);
            Release();
            _phase = Phase.Verify;
            _phaseStart = clock.GetTimestamp();
            return _status with { Dispatched = true };
        }
        return _status;
    }

    public void Cancel(Guid requestId, GuardStopReason reason)
    {
        if (_status is { State: GuardOperationState.Active } && _status.RequestId == requestId)
            Finish(GuardOperationState.Cancelled, reason);
    }

    private static bool IsOpen(PerceptionSnapshot snapshot) => snapshot.Scene.Value.State == SceneState.ToolWheelOpen &&
        snapshot.ToolWheel.IsValid && snapshot.ToolWheel.Value.State == ToolWheelState.Open;

    private GuardOperationStatus Finish(GuardOperationState state, GuardStopReason reason = GuardStopReason.None)
    {
        Release();
        return _status = new(_request.RequestId, state, reason);
    }

    private void Release()
    {
        _lease?.Dispose();
        _lease = null;
    }

    private enum Phase { AwaitOpen, AwaitSelection, Verify, Neutralizing }
}
