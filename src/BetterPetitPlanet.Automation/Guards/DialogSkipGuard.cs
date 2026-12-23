using System.Collections.Immutable;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.Input;
using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.Automation;

public sealed class DialogSkipGuard(ISceneGuard scene, IInputArbiter input, TimeProvider clock) : IDialogSkipGuard
{
    private const string OwnerId = "guard.dialog";
    private static readonly TimeSpan WaitForDialog = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan MaxDismissal = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan Hold = TimeSpan.FromMilliseconds(35);
    private static readonly TimeSpan PageSettle = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan LeaseTTL = TimeSpan.FromMilliseconds(150);
    private const int MaxPresses = 12;

    private ImmutableHashSet<ulong> _pressed = ImmutableHashSet<ulong>.Empty;
    private DialogSkipRequest _request;
    private GuardOperationStatus _status;
    private GameWindowSnapshot _window;
    private long _started;
    private long _lastFrame;
    private long? _unresolvedFrame;
    private long _lastDown;
    private long? _firstDown;
    private long? _releasedAt;
    private TimeSpan _minClickInterval;
    private ulong _candidate;
    private int _worldFrames;
    private InputLease? _lease;

    public GuardOperationStatus TryStart(in DialogSkipRequest request, in GuardTickContext context)
    {
        if (_status.State == GuardOperationState.Active)
            return new(request.RequestId, GuardOperationState.Rejected, GuardStopReason.InputDenied);
        var reason = scene.CheckFrame(context, SceneGuard.NormalMaxAge);
        if (reason != GuardStopReason.None)
            return new(request.RequestId, GuardOperationState.Rejected, reason);
        if (request.RequestId == Guid.Empty || request.Requester.RunId == Guid.Empty ||
            request.CaptureGeneration != context.CaptureGeneration ||
            context.Perception is not { Scene.IsValid: true } snapshot ||
            request.CauseFrameSeq <= 0 || request.CauseFrameSeq > snapshot.FrameSeq ||
            (!SceneGuard.IsPlayable(snapshot) && !IsDialog(snapshot)))
            return new(request.RequestId, GuardOperationState.Rejected, GuardStopReason.InvalidEvidence);

        _request = request;
        _window = context.Window;
        _lastFrame = request.CauseFrameSeq - 1;
        _unresolvedFrame = null;
        _started = context.NowTimestamp;
        _candidate = 0;
        _worldFrames = 0;
        _firstDown = _releasedAt = null;
        _pressed = request.PreviouslyAdvancedPages ?? ImmutableHashSet<ulong>.Empty;
        _minClickInterval = TimeSpan.FromMilliseconds(Math.Clamp(request.ClickIntervalMs, 0, 1_000));
        return _status = new(request.RequestId, GuardOperationState.Active);
    }

    public GuardOperationStatus Tick(in GuardTickContext context, bool allowDispatch = true)
    {
        if (_status.State != GuardOperationState.Active)
            return _status;
        if (context.CaptureGeneration != _request.CaptureGeneration || !context.Window.HasSameClientGeometry(_window))
            return Finish(GuardOperationState.Cancelled, GuardStopReason.WindowChanged);

        var reason = scene.CheckFrame(context, SceneGuard.NormalMaxAge);
        if (reason != GuardStopReason.None)
            return Finish(GuardOperationState.Cancelled, reason);
        var snapshot = context.Perception!;
        bool world = SceneGuard.IsPlayable(snapshot);
        bool dialog = IsDialog(snapshot);
        if (!world && !dialog || dialog && snapshot.Dialog.IsValid && EligiblePage(snapshot, _pressed) is null)
            return Finish(GuardOperationState.Cancelled, GuardStopReason.SceneBlocked);

        long now = context.NowTimestamp;
        if (_firstDown is { } firstDown ? clock.GetElapsedTime(firstDown, now) >= MaxDismissal :
            clock.GetElapsedTime(_started, now) >= WaitForDialog)
            return Finish(GuardOperationState.Failed, GuardStopReason.Timeout);

        if (_lease is { } lease)
        {
            if (world || clock.GetElapsedTime(_lastDown, now) >= Hold)
            {
                bool released = input.LeftUp(lease);
                Release();
                _releasedAt = clock.GetTimestamp();
                if (!released)
                    return Finish(GuardOperationState.Failed, GuardStopReason.LeaseLost);
            }
            return _status;
        }

        if (snapshot.FrameSeq <= _lastFrame || snapshot.FrameSeq < _unresolvedFrame)
            return _status;
        if (_unresolvedFrame is { } unresolved && snapshot.FrameSeq > unresolved)
            _candidate = 0;
        if (world)
        {
            _lastFrame = snapshot.FrameSeq;
            _unresolvedFrame = null;
            _candidate = 0;
            if (_pressed.Count > 0 && ++_worldFrames >= 2)
                return Finish(GuardOperationState.Succeeded);
            return _status;
        }

        _worldFrames = 0;
        if (snapshot.Dialog.Status == SignalStatus.NotRequested)
        {
            _unresolvedFrame = snapshot.FrameSeq;
            return _status;
        }
        _unresolvedFrame = null;
        _lastFrame = snapshot.FrameSeq;
        if (EligiblePage(snapshot, _pressed) is not { } page)
        {
            _candidate = 0;
            return _status;
        }
        if (_pressed.Count >= MaxPresses)
            return Finish(GuardOperationState.Failed, GuardStopReason.Timeout);
        if (_pressed.Contains(page.PageId) ||
            _releasedAt is { } releasedAt && (clock.GetElapsedTime(releasedAt, now) < PageSettle ||
                clock.GetElapsedTime(_lastDown, now) < _minClickInterval || snapshot.Frame.CapturedTimestamp < releasedAt))
        {
            _candidate = 0;
            return _status;
        }
        if (_candidate != page.PageId || !allowDispatch)
        {
            _candidate = page.PageId;
            return _status;
        }

        var acquired = input.TryAcquire(OwnerId, InputPriority.NormalAction, LeaseTTL, context.Window);
        if (acquired is null)
            return Finish(GuardOperationState.Failed, GuardStopReason.InputDenied);
        _lease = acquired;
        if (scene.CheckFrame(context, SceneGuard.NormalMaxAge) != GuardStopReason.None ||
            !input.MoveCursorNormalized(acquired, page.AdvancePoint.X, page.AdvancePoint.Y))
            return Finish(GuardOperationState.Cancelled, GuardStopReason.InputDenied);
        if (scene.CheckFrame(context, SceneGuard.NormalMaxAge) != GuardStopReason.None || !input.LeftDown(acquired))
            return Finish(GuardOperationState.Cancelled, GuardStopReason.InputDenied) with { Dispatched = true };

        _lastDown = clock.GetTimestamp();
        _firstDown ??= _lastDown;
        _pressed = _pressed.Add(page.PageId);
        _candidate = 0;
        return _status with { Dispatched = true };
    }

    public GuardOperationStatus Cancel(Guid requestId, GuardStopReason reason)
    {
        return _status.State == GuardOperationState.Active && _status.RequestId == requestId
            ? Finish(GuardOperationState.Cancelled, reason) : _status;
    }

    internal static bool IsDialog(PerceptionSnapshot? snapshot) => snapshot is
        { Status: PerceptionFrameStatus.Valid, Scene: { IsValid: true, Value: { State: SceneState.DialogueOrNewSpecies, HasTopHUD: false } } };

    internal static DialogObservation? EligiblePage(PerceptionSnapshot? snapshot, ImmutableHashSet<ulong>? advanced = null)
    {
        if (!IsDialog(snapshot) || snapshot!.Dialog is not
            { IsValid: true, Value: { PageId: > 0, AdvancePoint.IsValid: true } page })
            return null;
        // Only one untitled follow-up is eligible after an owned announcement click.
        return page.Kind == DialogKind.PostCatchAnnouncement ||
            page.Kind == DialogKind.ContinuationCandidate && advanced?.Count == 1 ? page : null;
    }

    private GuardOperationStatus Finish(GuardOperationState state, GuardStopReason reason = GuardStopReason.None)
    {
        Release();
        return _status = new(_request.RequestId, state, reason)
        {
            AdvancedDialogPages = state == GuardOperationState.Cancelled ? _pressed : null
        };
    }

    private void Release()
    {
        _lease?.Dispose();
        _lease = null;
    }
}
