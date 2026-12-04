using System;
using System.Collections.Generic;

namespace BetterPetitPlanet.GameTask;

public enum InputLeaseStatus
{
    Held, NativeDownSubmitted, NativeUpSubmitted, DischargedByPriorReceipt,
    DeferredHeld, DeferredUnknown, Failed, RetryWaiting, ExhaustedUnresolved,
    DeadlineExceededUnresolved, TargetGoneUnresolved, RouteUnknown, InFlightUnknown,
    StaleLease, AdmissionClosed, HookUnavailable
}
public sealed record InputWindowIdentity(IntPtr Handle, uint ProcessId, uint ThreadId, long ProcessStartTicks);
public sealed record InputRoute(string Kind, InputWindowIdentity? Window = null);
public sealed record InputLeaseReceipt(long LeaseId, InputOwner Owner, InputLeaseStatus Status,
    long Sequence, long MonotonicMs, int NativeAttempts = 0, int ErrorCode = 0,
    long ReleaseGeneration = 0, OwnedKeySnapshot? LeaseEvidence = null)
{
    public bool Completed => Status is InputLeaseStatus.NativeUpSubmitted or InputLeaseStatus.DischargedByPriorReceipt;
}
public sealed record InputInFlight(long LeaseId, InputOwner Owner, OwnedKeyCommand Command, InputRoute Route,
    long ObservationEpoch, long AdmissionGeneration, long StartedMs, long Sequence);
public sealed record InputRegistrySnapshot(bool Closing, long AdmissionGeneration, long DeadlineMs,
    IReadOnlyList<OwnedKeySnapshot> Leases, IReadOnlyList<InputInFlight> InFlight,
    IReadOnlyList<InputLeaseReceipt> CompletedReceipts, long AcknowledgedCompletionCount = 0,
    InputLeaseReceipt? LastAcknowledgedCompletion = null,
    IReadOnlyList<InputLeaseReceipt>? ShutdownCompletedReceipts = null);
