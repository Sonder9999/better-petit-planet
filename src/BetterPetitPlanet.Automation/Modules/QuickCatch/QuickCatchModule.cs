using System.Collections.Immutable;
using System.Diagnostics;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Input;
using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.Automation.Modules.QuickCatch;

public sealed record QuickCatchTelemetry(
    int AcceptedCatches,
    CollectibleEntry? LatestCollectible,
    CaptureFrameInfo Frame = default,
    ImmutableArray<HighlightPinMatch> Matches = default,
    GuardStopReason LastGuardReason = GuardStopReason.None) : AutomationTelemetry;

public abstract class QuickCatchModule(string moduleId, string localizationKey, GameTool tool, HighlightPinKind pin,
    CollectibleOCRTracker tracker, TimeProvider clock) : IAutomationModule
{
    private readonly HighlightQuickTriggerEngine _trigger = new(tool, pin, clock);
    private int _catches;
    private Task? _observation;
    private long? _firstObservedFrame;
    private Guid _handledMissingRequestId;
    private GuardStopReason _lastGuardReason;

    public string ModuleId => moduleId;
    public string LocalizationKey => localizationKey;
    public AutomationCapabilities RequiredCapabilities =>
        AutomationCapabilities.Capture | AutomationCapabilities.Perception | AutomationCapabilities.Input;
    public bool SupportsStaminaGuard => true;
    public int DefaultCadenceMs => 25;
    public InputPriority InputPriority => InputPriority.NormalAction;
    public PerceptionMask RequiredPerception => PerceptionMask.Scene | PerceptionMask.Tool | PerceptionMask.ToolWheel;
    public PerceptionMask DispatchPerception => PerceptionMask.Tool;
    public PerceptionMask OptionalDispatchPerception => PerceptionMask.HighlightPin;
    protected abstract bool AutoSwitchTool { get; }

    public PerceptionMask GetOptionalPerception(AutomationTickContext context) =>
        SceneGuard.IsPlayable(context.Perception) && context.Operation.State != GuardOperationState.Active
            ? PerceptionMask.HighlightPin | PerceptionMask.CollectiblePopup : PerceptionMask.None;

    public bool ConfirmsSafePhase(PerceptionSnapshot snapshot) => SceneGuard.IsPlayable(snapshot);

    public GuardStopReason CheckCommand(AutomationCommand command, PerceptionSnapshot latest) =>
        _trigger.HasExpectedTool(latest) ? GuardStopReason.None : GuardStopReason.InvalidEvidence;

    public GuardStopReason CheckCommand(AutomationCommand command, CaptureFrameInfo source, PerceptionSnapshot latest,
        CaptureFrameRef? latestFrame) =>
        _trigger.HasExpectedTool(latest) && (source == latest.Frame || _trigger.HasExpectedPin(latest))
            ? GuardStopReason.None : GuardStopReason.InvalidEvidence;

    public ValueTask<AutomationTickResult> TickAsync(AutomationTickContext context)
    {
        if (context.InputReceipt is { Accepted: true } accepted)
        {
            _trigger.RecordCatch(accepted.Timestamp);
            _catches++;
        }

        if (context.Frame is { } frame && context.Perception is { } observed && observed.CollectiblePopup.IsValid &&
            _observation is not { IsCompleted: false })
        {
            _firstObservedFrame ??= observed.FrameSeq;
            _observation = ObserveCollectibleAsync(frame, observed, context.StopToken);
        }

        if (context.Operation is { State: GuardOperationState.Failed, StopReason: GuardStopReason.ToolNotInWheel } failed &&
            failed.RequestId != _handledMissingRequestId)
        {
            _handledMissingRequestId = failed.RequestId;
            _lastGuardReason = GuardStopReason.ToolNotInWheel;
            _trigger.RecordToolMissing(context.NowTimestamp);
        }
        else if (context.Perception is { } current && _trigger.HasExpectedTool(current))
        {
            _lastGuardReason = GuardStopReason.None;
        }

        var collectible = _firstObservedFrame is { } first ? tracker.LatestEntry : null;
        if (collectible?.Frame.FrameSeq < _firstObservedFrame)
            collectible = null;
        var matches = context.Perception is { HighlightPin: { IsValid: true, Value.Matches.IsDefaultOrEmpty: false } } pinSnap
            ? pinSnap.HighlightPin.Value.Matches.Where(match => match.Kind == pin).ToImmutableArray()
            : ImmutableArray<HighlightPinMatch>.Empty;
        var telemetry = new QuickCatchTelemetry(_catches, collectible, context.Frame?.Info ?? default, matches, _lastGuardReason);
        if (context.Perception is not { } snapshot || !SceneGuard.IsPlayable(snapshot) ||
            context.Operation.State == GuardOperationState.Active)
            return ValueTask.FromResult(new AutomationTickResult { Telemetry = telemetry });

        var action = context.Stamina.BlocksNewWork ? QuickCatchAction.None :
            _trigger.Evaluate(snapshot, AutoSwitchTool, context.NowTimestamp);
        var result = action switch
        {
            QuickCatchAction.Catch => new AutomationTickResult(new AutomationCommand(AutomationCommandKind.HoldLeft)
            {
                LeftHoldMs = 35
            }, SafeToEat: true),
            QuickCatchAction.SwitchTool => new AutomationTickResult(SafeToEat: true, RequestedTool: tool),
            _ => new AutomationTickResult(SafeToEat: true)
        };
        return ValueTask.FromResult(result with { Telemetry = telemetry });
    }

    public void OnRunEnded(AutomationRunId run)
    {
        _trigger.Reset();
        _observation = null;
        _firstObservedFrame = null;
        _handledMissingRequestId = Guid.Empty;
        _lastGuardReason = GuardStopReason.None;
        _catches = 0;
    }

    private async Task ObserveCollectibleAsync(CaptureFrameRef frame, PerceptionSnapshot snapshot, CancellationToken stop)
    {
        try { await tracker.ObserveAsync(frame, snapshot, stop).ConfigureAwait(false); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error)
        {
            Trace.TraceWarning("QuickCatchCollectibleReadFailed FrameSeq={0} ErrorType={1}", snapshot.FrameSeq, error.GetType().Name);
        }
    }
}
