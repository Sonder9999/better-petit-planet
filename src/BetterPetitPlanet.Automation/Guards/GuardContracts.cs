using System.Collections.Immutable;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.Automation;

public readonly record struct AutomationRunId(string ModuleId, Guid RunId);

public readonly record struct GuardTickContext(
    PerceptionSnapshot? Perception, GameWindowSnapshot Window, long CaptureGeneration,
    long NowTimestamp, bool ManualInputOverride, CancellationToken StopToken)
{
    public long? InputBaselineTimestamp { get; init; }
}

public enum GuardStopReason
{
    None, Stopped, Emergency, ManualInput, FocusLost, CaptureUnavailable, StaleFrame, WindowChanged,
    SceneBlocked, HUDHidden, LeaseLost, InputDenied, Timeout, InvalidEvidence, CursorMismatch, ToolNotInWheel
}

public interface ISceneGuard
{
    GuardStopReason CheckEnvironment(in GuardTickContext context);
    GuardStopReason CheckFrame(in GuardTickContext context, TimeSpan maxAge);
    GuardStopReason CheckMap(in GuardTickContext context, TimeSpan maxAge);
    GuardStopReason CheckInventory(in GuardTickContext context, TimeSpan maxAge);
    GuardStopReason CheckWorld(in GuardTickContext context, TimeSpan maxAge);
}

public enum SceneTransitionTarget { WorldPlayable, Inventory }

public readonly record struct SceneTransitionRequest(
    Guid RequestId, AutomationRunId Requester, SceneTransitionTarget Target)
{
    public int MaxAttempts { get; init; } = 4;
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(5);
    public int StableWorldFrames { get; init; } = 2;
    public int StableTargetFrames { get; init; } = 2;
    public int ClickIntervalMs { get; init; } = 220;
}

public interface ISceneTransitionService
{
    bool IsActive { get; }
    GuardOperationStatus TryStart(in SceneTransitionRequest request, in GuardTickContext context);
    GuardOperationStatus Tick(in GuardTickContext context, bool allowDispatch = true);
    void Cancel(Guid requestId, GuardStopReason reason);
}

public enum StaminaGuardState { Idle, ConfirmingDepletion, PressingEat, Verifying, Cooldown, OutOfFood }
public enum StaminaOutcome { None, Disabled, Ready, Delaying, InputDenied, Replenished, StillDepleted, Unavailable, OutOfFood }
public readonly record struct StaminaDemand(bool Requested, bool SafeToEat, bool AllowDispatch = true)
{
    public PerceptionSnapshot? PhaseObservation { get; init; }
}
public readonly record struct StaminaGuardStatus(
    StaminaGuardState State, StaminaOutcome Outcome, bool BlocksNewWork, TimeSpan Remaining, bool Dispatched = false);

public interface IStaminaGuardService
{
    StaminaGuardStatus Tick(in GuardTickContext context, in StaminaDemand demand);
    bool AcknowledgeRestocked(in GuardTickContext context);
    void OnModuleStarted();
    void Interrupt(GuardStopReason reason);
}

public enum GuardOperationState { Idle, Active, Succeeded, Rejected, Failed, Cancelled }
public readonly record struct GuardOperationStatus(
    Guid RequestId, GuardOperationState State, GuardStopReason StopReason = GuardStopReason.None, bool Dispatched = false)
{
    internal ImmutableHashSet<ulong>? AdvancedDialogPages { get; init; }
    internal long? CancelledAfterFrameSeq { get; init; }
}
public readonly record struct ToolWheelRequest(Guid RequestId, AutomationRunId Requester, GameTool Target);
public readonly record struct DialogSkipRequest(
    Guid RequestId, AutomationRunId Requester, long CauseFrameSeq, long CaptureGeneration)
{
    public int ClickIntervalMs { get; init; }
    internal ImmutableHashSet<ulong>? PreviouslyAdvancedPages { get; init; }
}

public interface IToolWheelService
{
    GuardOperationStatus TryStart(in ToolWheelRequest request, in GuardTickContext context);
    GuardOperationStatus Tick(in GuardTickContext context, bool allowDispatch = true);
    void Cancel(Guid requestId, GuardStopReason reason);
}

public interface IDialogSkipGuard
{
    GuardOperationStatus TryStart(in DialogSkipRequest request, in GuardTickContext context);
    GuardOperationStatus Tick(in GuardTickContext context, bool allowDispatch = true);
    GuardOperationStatus Cancel(Guid requestId, GuardStopReason reason);
}
