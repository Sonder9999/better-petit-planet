using System.Collections.Immutable;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Input;
using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.Automation.Modules.AutoDialogue;

public sealed class AutoDialogueModule(IConfigService config) : IAutomationModule
{
    private (CaptureFrameInfo Frame, Guid PreviousOperationId)? _request;
    private ImmutableHashSet<ulong>? _advancedPages;

    public string ModuleId => "auto-dialogue";
    public string LocalizationKey => "Module.AutoDialogue";
    public AutomationCapabilities RequiredCapabilities => AutomationCapabilities.Perception | AutomationCapabilities.Input;
    public bool SupportsStaminaGuard => false;
    public bool SupportsPostCatchDismissal => true;
    public bool RequiresVisibleDialogToStart => true;
    public int DefaultCadenceMs => 35;
    public InputPriority InputPriority => InputPriority.NormalAction;
    public PerceptionMask RequiredPerception => PerceptionMask.Scene;

    public PerceptionMask GetOptionalPerception(AutomationTickContext context) =>
        config.Config.AutoDialogue.Enabled && context.Window.IsForeground && DialogSkipGuard.IsDialog(context.Perception) &&
        context.Operation.State != GuardOperationState.Active ? PerceptionMask.Dialog : PerceptionMask.None;

    public bool ConfirmsSafePhase(PerceptionSnapshot snapshot) => SceneGuard.IsPlayable(snapshot);

    public ValueTask<AutomationTickResult> TickAsync(AutomationTickContext context)
    {
        if (!config.Config.AutoDialogue.Enabled || context.Perception is
            { Status: PerceptionFrameStatus.Valid, Scene: { IsValid: true,
                Value.State: SceneState.WorldPlayable or SceneState.WorldMap or SceneState.MenuOrConfig or SceneState.ToolWheelOpen } })
        {
            Reset();
            return ValueTask.FromResult(new AutomationTickResult(SafeToEat: SceneGuard.IsPlayable(context.Perception)));
        }

        if (!context.Window.IsForeground || context.Operation.State == GuardOperationState.Active ||
            DialogSkipGuard.EligiblePage(context.Perception) is not { } page)
            return ValueTask.FromResult(new AutomationTickResult());

        var frame = context.Perception!.Frame;
        if (_request is { } request && request.Frame.Generation == frame.Generation)
        {
            var operation = context.Operation;
            bool denied = context.InputReceipt is { Accepted: false } receipt && receipt.FrameSeq == request.Frame.FrameSeq;
            bool rejected = operation.RequestId != request.PreviousOperationId && operation.State == GuardOperationState.Rejected;
            bool cancelled = operation.RequestId != request.PreviousOperationId &&
                operation is { State: GuardOperationState.Cancelled, CancelledAfterFrameSeq: { } cutoff } && frame.FrameSeq > cutoff;
            if (frame.FrameSeq <= request.Frame.FrameSeq || !(denied || rejected || cancelled))
                return ValueTask.FromResult(new AutomationTickResult());

            if (cancelled)
                _advancedPages = operation.AdvancedDialogPages;
            if (_advancedPages?.Contains(page.PageId) == true)
                return ValueTask.FromResult(new AutomationTickResult());
        }
        else
        {
            _advancedPages = null;
        }

        _request = (frame, context.Operation.RequestId);
        return ValueTask.FromResult(new AutomationTickResult(DismissPostCatch: true)
        {
            PreviouslyAdvancedDialogPages = _advancedPages
        });
    }

    public void OnRunEnded(AutomationRunId run) => Reset();

    private void Reset()
    {
        _request = null;
        _advancedPages = null;
    }
}
