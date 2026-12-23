using System.Collections.Immutable;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.Input;
using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.Automation;

[Flags]
public enum AutomationCapabilities { None = 0, Capture = 1, Perception = 2, Input = 4 }

// Runs only on the module worker, before its decision becomes visible to dispatch.
internal interface ICommandEvidenceReader
{
    void PrepareCommand(AutomationCommand command, CaptureFrameInfo source, CaptureFrameRef newer);
}

public interface IAutomationModule
{
    string ModuleId { get; }
    string LocalizationKey { get; }
    AutomationCapabilities RequiredCapabilities { get; }
    bool SupportsStaminaGuard { get; }
    int DefaultCadenceMs { get; }
    InputPriority InputPriority { get; }
    PerceptionMask RequiredPerception => PerceptionMask.None;
    // Fast signals included in the host's latest safety observation, even while a module tick is pending.
    PerceptionMask DispatchPerception => PerceptionMask.None;
    // Tick-selected optional signals that can also revalidate an in-flight command.
    PerceptionMask OptionalDispatchPerception => PerceptionMask.None;
    bool SupportsPostCatchDismissal => false;
    bool RequiresVisibleDialogToStart => false;
    // Commands backed by a module's own frame analysis need a decision on the current safety frame.
    bool RequiresCurrentCommandFrame => false;
    bool TicksWithoutCapture => false;
    // While a separate guarded operation owns perception, the module only polls its progress.
    bool IsObservingProgressOnly => false;
    // A module can admit its own scene while the host still enforces frame and input safety.
    GuardStopReason? CheckInputScene(PerceptionSnapshot snapshot) => null;
    bool ReceivesInterruptions => false;
    // Select secondary reads before the host advances to the next capture publication.
    PerceptionMask GetOptionalPerception(AutomationTickContext context) => PerceptionMask.None;
    // Called for each evaluated safety frame, possibly while TickAsync is still running.
    void ObserveSafety(AutomationRunId run, PerceptionSnapshot snapshot) { }
    // Positive fast evidence that an already published safe phase still holds.
    bool ConfirmsSafePhase(PerceptionSnapshot snapshot) => false;
    GuardStopReason CheckCommand(AutomationCommand command, PerceptionSnapshot latest) => GuardStopReason.None;
    GuardStopReason CheckCommand(AutomationCommand command, CaptureFrameInfo source, PerceptionSnapshot latest) => CheckCommand(command, latest);
    ValueTask<AutomationTickResult> TickAsync(AutomationTickContext context);
    void OnRunEnded(AutomationRunId run) { }
    ValueTask OnRunEndedAsync(AutomationRunId run)
    {
        OnRunEnded(run);
        return ValueTask.CompletedTask;
    }
}

/// <summary>Frame is borrowed until the module's tick completes. Input decisions go through the host.</summary>
public sealed record AutomationTickContext(AutomationRunId Run, CaptureFrameRef? Frame, PerceptionSnapshot? Perception,
    GameWindowSnapshot Window, long NowTimestamp, StaminaGuardStatus Stamina, GuardOperationStatus Operation,
    ModuleStatusCode PreviousInput, CancellationToken StopToken)
{
    public AutomationInputReceipt? InputReceipt { get; init; }
    public GuardStopReason Interruption { get; init; }
    public long? PulseReleasedAt { get; init; }
}

public readonly record struct AutomationInputReceipt(long? FrameSeq, long Timestamp, GuardStopReason Reason)
{
    public bool Accepted => Reason == GuardStopReason.None;
    public bool ReleasedAfterLeaseLoss { get; init; }
}

public readonly record struct AutomationTickResult(AutomationCommand? Command = null, bool SafeToEat = false,
    bool IncompatibleWithGuards = false, GameTool? RequestedTool = null, bool DismissPostCatch = false)
{
    public int? NextCadenceMs { get; init; }
    public AutomationTelemetry? Telemetry { get; init; }
    public bool Completed { get; init; }
    public long? InputBaselineTimestamp { get; init; }
    internal ImmutableHashSet<ulong>? PreviouslyAdvancedDialogPages { get; init; }
}

public abstract record AutomationTelemetry;

public enum AutomationCommandKind
{
    None, TapAction, HoldAction, ReleaseAction, HoldLeft, ReleaseLeft,
    LeftClick, RightClick, ScrollWheel, MoveCursor, MoveCursorRelative,
    ConfineCursor, ReleaseCursorConfinement, RenewLease, ReleaseLease, AcquireLease, CommitLeftRelease
}

public readonly record struct AutomationCommand(AutomationCommandKind Kind, GameAction? Action = null,
    ClientPoint Point = default, int DeltaX = 0, int DeltaY = 0, bool StartsNewWork = true)
{
    public InputPriority? Priority { get; init; }
    public int? LeaseDurationMs { get; init; }
    public int? LeftHoldMs { get; init; }
    public int? ActionHoldMs { get; init; }
    public GameAction? ActionModifier { get; init; }
    public int? ConfineHalfExtentPx { get; init; }
    public int? VerifyCursorTolerancePx { get; init; }
    public bool LeaseRequiresFreshEvidence { get; init; }
    public bool RequiresExistingLease { get; init; }
    public bool KeepLeaseOnRelease { get; init; }
}

public enum ModuleStatusCode
{
    Stopped, Running, WaitingForCapture, WaitingForSafeScene, WaitingForStamina, GuardOperation,
    InputAccepted, InputDenied, Faulted, EmergencyStopped, Shutdown, Completed
}

public readonly record struct ModuleStatusParameters(GuardStopReason Reason = GuardStopReason.None,
    long? FrameSeq = null, StaminaGuardStatus? Stamina = null, GuardOperationStatus? Operation = null,
    string? ErrorType = null);

public sealed record ModuleStatus(string ModuleId, string LocalizationKey, Guid? RunId, ModuleStatusCode Code,
    ModuleStatusParameters Parameters)
{
    /// <summary>Terminal statuses retain their run ID for correlation.</summary>
    public bool IsActive => RunId.HasValue && Code is not (ModuleStatusCode.Stopped or ModuleStatusCode.Faulted or
        ModuleStatusCode.EmergencyStopped or ModuleStatusCode.Shutdown or ModuleStatusCode.Completed);

    public AutomationTelemetry? Telemetry { get; init; }
}

public interface IAutomationHost : IAsyncDisposable
{
    event EventHandler<ModuleStatus>? StatusChanged;
    ImmutableArray<ModuleStatus> GetStatuses();
    int PendingInputReleases { get; }
    PerceptionSnapshot? LatestPerception { get; }
    bool StartModule(string moduleId);
    bool StopModule(string moduleId);
    void StopAll();
    bool AcknowledgeStaminaRestocked();
    ValueTask ShutdownAsync();
}
