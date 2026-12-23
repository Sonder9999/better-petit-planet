using System.Collections.Immutable;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing;

public sealed partial class AutoFishingModule
{
    // The catch animation hides the world HUD before the announcement has text.
    // Keep only attribution across this transition. Normal interruption still releases input.
    private sealed class PostCatchWindow(CaptureFrameInfo first, long? baseline, bool counted)
    {
        public long? Baseline { get; } = baseline;
        public bool Counted { get; set; } = counted;
        public ImmutableHashSet<ulong>? AdvancedPages { get; set; }
        public Guid? PreviousOperation { get; set; }

        public bool IsCurrent(CaptureFrameInfo frame, TimeProvider time) =>
            first.Generation == frame.Generation && first.WindowHandle == frame.WindowHandle &&
            first.ProcessId == frame.ProcessId && first.FrameSeq <= frame.FrameSeq &&
            time.GetElapsedTime(first.CapturedTimestamp, time.GetTimestamp()).TotalSeconds is >= 0 and < 8;
    }

    private AutomationTickResult? InspectPostCatch(FishingRun run, AutomationTickContext context)
    {
        var snapshot = context.Perception;
        if (!context.Window.IsForeground || context.StopToken.IsCancellationRequested ||
            context.Interruption is not (GuardStopReason.None or GuardStopReason.SceneBlocked or
                GuardStopReason.HUDHidden or GuardStopReason.StaleFrame))
        {
            run.PostCatch = null;
            return null;
        }
        // A receipt-only poll must release the lease, but cannot classify the scene.
        if (context.Frame is null) return null;
        if (snapshot is not { Status: PerceptionFrameStatus.Valid, Scene.IsValid: true } ||
            context.Frame.Info != snapshot.Frame ||
            snapshot.Scene.Value.State is SceneState.WorldMap or SceneState.MenuOrConfig or SceneState.Inventory or SceneState.ToolWheelOpen ||
            SceneGuard.IsPlayable(snapshot) && snapshot.CurrentTool is { IsValid: true, Value.TabVisible: true })
        {
            run.PostCatch = null;
            return null;
        }

        var state = run.State;
        var frame = snapshot.Frame;
        if (run.PostCatch is null && !SceneGuard.IsPlayable(snapshot) && state.Generation == frame.Generation &&
            state.HasPostCatchContext(context.InputReceipt))
            run.PostCatch = new(frame, state.InputBaselineTimestamp, state.ReelAlreadyCounted);
        if (run.PostCatch is not { } pending) return null;
        if (!pending.IsCurrent(frame, clock))
        {
            run.PostCatch = null;
            return null;
        }
        if (!CanInspectPostCatch(run, context)) return null;

        var operation = context.Operation;
        if (pending.PreviousOperation is { } previous && operation.RequestId != previous)
        {
            if (operation.State is GuardOperationState.Succeeded or GuardOperationState.Failed)
            {
                run.PostCatch = null;
                return null;
            }
            if (operation.State == GuardOperationState.Cancelled)
            {
                if (frame.FrameSeq <= operation.CancelledAfterFrameSeq) return null;
                pending.AdvancedPages = operation.AdvancedDialogPages;
            }
        }
        if (DialogSkipGuard.EligiblePage(snapshot, pending.AdvancedPages) is not { } page ||
            pending.AdvancedPages?.Contains(page.PageId) == true) return null;
        var safety = new GuardTickContext(snapshot, context.Window, frame.Generation, clock.GetTimestamp(), false, context.StopToken)
        {
            InputBaselineTimestamp = pending.Baseline
        };
        var check = scene.CheckFrame(safety, SceneGuard.NormalMaxAge);
        if (check != GuardStopReason.None)
        {
            if (check != GuardStopReason.StaleFrame) run.PostCatch = null;
            return state.Interrupt(check);
        }
        var result = state.DismissPostCatch(pending.Counted);
        pending.Counted = true;
        pending.PreviousOperation = operation.RequestId;
        return result with { PreviouslyAdvancedDialogPages = pending.AdvancedPages };
    }
}
