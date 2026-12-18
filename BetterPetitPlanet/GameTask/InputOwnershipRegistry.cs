using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BetterPetitPlanet.GameTask;

public sealed class InputOwner(string name)
{
    private static long _nextId;
    private int _closing;
    public long Id { get; } = Interlocked.Increment(ref _nextId);
    public string Name { get; } = name;
    internal bool IsClosing => Volatile.Read(ref _closing) != 0;
    internal void CloseAdmission() => Interlocked.Exchange(ref _closing, 1);
    public override string ToString() => $"{Name}#{Id}";
}
public readonly record struct OwnedKeyCommand(ushort Scancode, ushort Vk, bool IsDown, bool Extended = false,
    long LeaseId = 0, string Device = "keyboard");
// SubmittedCount remains the completed logical prefix, including exact prior receipts.
public readonly record struct OwnedKeySubmission(uint SubmittedCount, int ErrorCode, bool DeferredByPhysicalHold = false,
    IReadOnlyList<InputLeaseReceipt>? Receipts = null);
public sealed record OwnedKeySnapshot(InputOwner Owner, ushort Scancode, ushort Vk, bool Extended = false,
    bool ReleaseDeferred = false, long LeaseId = 0, InputRoute? Route = null, long ObservationEpoch = 0,
    long AdmissionGeneration = 0, InputLeaseStatus Status = InputLeaseStatus.Held, int NativeAttempts = 0,
    long ReleaseGeneration = 0, long ReleaseDeadlineMs = long.MaxValue, long NextAttemptMs = 0,
    int LastError = 0, long DownSequence = 0, string Device = "keyboard", long DownSubmittedMs = 0);

/// <summary>One transaction ledger. Native boundaries run under its gate; consumers only pull immutable receipts.</summary>
public sealed class InputOwnershipRegistry
{
    private sealed class HeldKey(InputOwner owner, OwnedKeyCommand command,
        Func<IReadOnlyList<OwnedKeyCommand>, OwnedKeySubmission> sender, bool physical, InputRoute route,
        long epoch, long generation)
    {
        public InputOwner Owner = owner;
        public OwnedKeyCommand Command = command;
        public Func<IReadOnlyList<OwnedKeyCommand>, OwnedKeySubmission> Sender = sender;
        public bool Physical = physical;
        public Func<ushort, ushort, bool, long, InputPhysicalObservation>? LeaseObserver;
        public InputRoute Route = route;
        public long Epoch = epoch, AdmissionGeneration = generation, ReleaseGeneration, Deadline = long.MaxValue, NextMs, DownSequence, DownSubmittedMs;
        public int Attempts, Error;
        public int MaxAttempts = 3, IntervalMs = 10;
        public bool ReceiptConsumerRetired;
        public InputLeaseStatus Status = InputLeaseStatus.Held;
        public InputLeaseStatus? InvalidRoute;
        public bool Deferred => Status is InputLeaseStatus.DeferredHeld or InputLeaseStatus.DeferredUnknown;
    }
    private readonly object _gate = new();
    private InputOwner? _exclusive;
    internal void AcquireExclusive(InputOwner owner)
    {
        lock (_gate)
        {
            if (IsClosing || _exclusive != null || _held.Count != 0 || _inFlight.Length != 0)
                throw new InvalidOperationException("InputBusy");
            _exclusive = owner;
        }
    }

    internal void EndExclusive(InputOwner owner)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(owner, _exclusive) || _held.Count != 0 || _inFlight.Length != 0 ||
                _completed.Values.Any(r => ReferenceEquals(r.Owner, owner)))
                throw new InvalidOperationException("ReleaseFault");
            RetireOwner(owner);
            _exclusive = null;
        }
    }

    internal T SubmitTransient<T>(InputOwner owner, InputRoute route, Func<T> send)
    {
        lock (_gate)
        {
            if (IsClosing || owner.IsClosing || !ReferenceEquals(owner, _exclusive))
                throw new OperationCanceledException();
            _inFlight = [new(0, owner, new(0, 0, false, Device: "mouse"), route, 0, 0, _now(), ++_sequence)];
            Publish();
            try { return send(); }
            finally { _inFlight = []; Publish(); }
        }
    }
    private readonly List<HeldKey> _held = [];
    private readonly Dictionary<long, InputLeaseReceipt> _completed = [];
    // Only this closing episode, bounded by admission's outstanding-lease reservation.
    private readonly Dictionary<long, InputLeaseReceipt> _shutdownCompleted = [];
    private readonly Dictionary<long, (int Attempts, int Interval)> _policies = [];
    private InputInFlight[] _inFlight = [];
    private InputRegistrySnapshot _published = new(false, 0, long.MaxValue,
        Array.AsReadOnly(Array.Empty<OwnedKeySnapshot>()), Array.AsReadOnly(Array.Empty<InputInFlight>()),
        Array.AsReadOnly(Array.Empty<InputLeaseReceipt>()));
    private readonly Func<long> _now;
    private static long _nextLease;
    private long _sequence, _admissionGeneration, _deadline = long.MaxValue;
    private long _acknowledgedCount;
    private InputLeaseReceipt? _lastAcknowledged;
    private const int MaxReceipts = 4096;
    public InputOwnershipRegistry(Func<long>? monotonicMilliseconds = null) => _now = monotonicMilliseconds ?? (() => Environment.TickCount64);
    public bool IsClosing => Volatile.Read(ref _admissionGeneration) != 0;
    public void ConfigureReleasePolicy(InputOwner owner, int attempts, int intervalMs)
    {
        if (attempts < 1 || intervalMs < 1) throw new ArgumentOutOfRangeException(nameof(attempts));
        lock (_gate) _policies[owner.Id] = (attempts, intervalMs);
    }
    public InputRegistrySnapshot CapturePublishedSnapshot() => Volatile.Read(ref _published) with
    { Closing = IsClosing, AdmissionGeneration = Volatile.Read(ref _admissionGeneration), DeadlineMs = Volatile.Read(ref _deadline) };
    public void FreezeAdmission(long deadlineMs)
    {
        // Never wait for a possibly blocked native transaction to close admission.
        long current;
        do { current = Volatile.Read(ref _deadline); if (current <= deadlineMs) break; }
        while (Interlocked.CompareExchange(ref _deadline, deadlineMs, current) != current);
        // Publish the cleanup deadline before the closing linearization point.
        Interlocked.CompareExchange(ref _admissionGeneration, 1, 0);
    }
    private static OwnedKeySnapshot CreateSnapshot(HeldKey k, InputLeaseStatus? status = null) => new(k.Owner,
            k.Command.Scancode, k.Command.Vk, k.Command.Extended, k.Deferred, k.Command.LeaseId, k.Route, k.Epoch,
            k.AdmissionGeneration, status ?? k.InvalidRoute ?? k.Status, k.Attempts, k.ReleaseGeneration, k.Deadline, k.NextMs, k.Error,
            k.DownSequence, k.Command.Device, k.DownSubmittedMs);
    private void Publish() => Volatile.Write(ref _published, new(IsClosing, Volatile.Read(ref _admissionGeneration),
        Volatile.Read(ref _deadline), Array.AsReadOnly(_held.Select(k => CreateSnapshot(k)).ToArray()), Array.AsReadOnly(_inFlight.ToArray()),
        Array.AsReadOnly(_completed.Values.ToArray()), _acknowledgedCount, _lastAcknowledged, Array.AsReadOnly(_shutdownCompleted.Values.ToArray())));
    private static bool Matches(OwnedKeyCommand command, HeldKey key) => command.Device == key.Command.Device &&
        (command.Scancode != 0 || key.Command.Scancode != 0
            ? command.Scancode == key.Command.Scancode && command.Extended == key.Command.Extended
            : command.Vk != 0 && command.Vk == key.Command.Vk);
    public bool IsHeld(ushort scan, ushort vk, InputOwner? owner = null, bool extended = false) =>
        Snapshot().Any(k => k.Device == "keyboard" && (owner == null || ReferenceEquals(owner, k.Owner)) &&
            (scan != 0 || k.Scancode != 0 ? scan == k.Scancode && extended == k.Extended : vk != 0 && vk == k.Vk));
    public IReadOnlyList<OwnedKeySnapshot> Snapshot() => CapturePublishedSnapshot().Leases;
    public InputLeaseReceipt? GetReceipt(InputOwner owner, long leaseId) => CapturePublishedSnapshot().CompletedReceipts
        .FirstOrDefault(r => r.LeaseId == leaseId && ReferenceEquals(r.Owner, owner));
    public void AcknowledgeReceipt(InputOwner owner, long leaseId)
    {
        lock (_gate) { if (_completed.TryGetValue(leaseId, out var r) && ReferenceEquals(r.Owner, owner)) { _completed.Remove(leaseId); Acknowledge(r); } Publish(); }
    }
    private void Acknowledge(InputLeaseReceipt receipt) { _acknowledgedCount++; _lastAcknowledged = receipt; }
    // Explicit producer handoff, never inferred from names. Future completion of these exact leases is pre-acknowledged.
    public void RetireOwner(InputOwner owner)
    {
        owner.CloseAdmission();
        lock (_gate)
        {
            foreach (var key in _held.Where(k => ReferenceEquals(k.Owner, owner))) key.ReceiptConsumerRetired = true;
            foreach (var receipt in _completed.Values.Where(r => ReferenceEquals(r.Owner, owner)).ToArray())
            { _completed.Remove(receipt.LeaseId); Acknowledge(receipt); }
            _policies.Remove(owner.Id); Publish();
        }
    }
    public void RestartRelease(InputOwner owner, long leaseId)
    {
        lock (_gate)
        {
            var k = _held.Find(k => k.Command.LeaseId == leaseId && ReferenceEquals(k.Owner, owner));
            if (k == null || IsClosing || k.InvalidRoute != null) return;
            k.ReleaseGeneration++; k.Attempts = 0; k.NextMs = 0; k.Deadline = _now() + 2000; k.Status = InputLeaseStatus.Held; Publish();
        }
    }
    public OwnedKeySubmission Submit(InputOwner owner, IReadOnlyList<OwnedKeyCommand> commands,
        Func<IReadOnlyList<OwnedKeyCommand>, OwnedKeySubmission> sender, Func<ushort, ushort, bool> guard,
        bool affectsPhysicalKeyState = true) => Submit(owner, commands, sender, (s, v, _) => guard(s, v), affectsPhysicalKeyState);
    public OwnedKeySubmission Submit(InputOwner owner, IReadOnlyList<OwnedKeyCommand> commands,
        Func<IReadOnlyList<OwnedKeyCommand>, OwnedKeySubmission> sender, Func<ushort, ushort, bool, bool> guard,
        bool affectsPhysicalKeyState = true, InputRoute? route = null,
        Func<ushort, ushort, bool, long, InputPhysicalObservation>? observationProvider = null,
        long deadlineMs = long.MaxValue)
    {
        lock (_gate)
        {
            var operations = new List<(OwnedKeyCommand Command, HeldKey? Key, Func<IReadOnlyList<OwnedKeyCommand>, OwnedKeySubmission>? Sender)>();
            var preview = new List<HeldKey>(_held);
            var receipts = new List<InputLeaseReceipt>();
            InputLeaseStatus blocked = InputLeaseStatus.Failed;
            HeldKey? blockedKey = null;
            int reservedDowns = 0;
            foreach (var command in commands)
            {
                if (command.Scancode == 0 && command.Vk == 0) break;
                var key = preview.Find(k => Matches(command, k));
                if (command.IsDown)
                {
                    // Repeated Down while held is rejected, even for the same owner. Every accepted Down is a new lease.
                    if (key != null) { blocked = InputLeaseStatus.StaleLease; break; }
                    long admissionGeneration = Volatile.Read(ref _admissionGeneration);
                    if (admissionGeneration != 0 || owner.IsClosing || _exclusive != null && _exclusive != owner ||
                        _completed.Count + _held.Count + reservedDowns >= MaxReceipts)
                    { blocked = InputLeaseStatus.AdmissionClosed; break; }
                    var observation = affectsPhysicalKeyState ? observationProvider?.Invoke(command.Scancode, command.Vk, command.Extended, 0) : null;
                    if (observation is { Available: false }) { blocked = InputLeaseStatus.HookUnavailable; break; }
                    if (owner == _exclusive && observation?.State is not (InputPhysicalState.Released or InputPhysicalState.NoDownSeen))
                    { blocked = InputLeaseStatus.DeferredHeld; break; }
                    var leased = command with { LeaseId = Interlocked.Increment(ref _nextLease) };
                    key = new(owner, leased, sender, affectsPhysicalKeyState, route ?? new("unspecified"), observation?.Epoch ?? 0,
                        admissionGeneration) { LeaseObserver = owner == _exclusive ? observationProvider : null };
                    if (_policies.TryGetValue(owner.Id, out var policy)) { key.MaxAttempts = policy.Attempts; key.IntervalMs = policy.Interval; }
                    preview.Add(key);
                    operations.Add((leased, key, sender));
                    reservedDowns++;
                }
                else
                {
                    if (command.LeaseId != 0 && _completed.TryGetValue(command.LeaseId, out var prior) && ReferenceEquals(prior.Owner, owner))
                    { operations.Add((command, null, null)); continue; }
                    if (key == null || !ReferenceEquals(key.Owner, owner) || command.LeaseId != 0 && key.Command.LeaseId != command.LeaseId)
                    {
                        if (command.LeaseId != 0) { blocked = InputLeaseStatus.StaleLease; break; }
                        operations.Add((command, null, null)); continue; // legacy unowned Up has no native effect
                    }
                    blockedKey = key;
                    if (key.InvalidRoute is { } invalidRoute) { blocked = invalidRoute; break; }
                    long now = _now();
                    if (key.Deadline == long.MaxValue) { key.Deadline = now + 2000; key.ReleaseGeneration++; }
                    key.Deadline = Math.Min(key.Deadline, deadlineMs);
                    if (now >= Math.Min(key.Deadline, Volatile.Read(ref _deadline))) { blocked = InputLeaseStatus.DeadlineExceededUnresolved; break; }
                    if (key.Status is InputLeaseStatus.TargetGoneUnresolved or InputLeaseStatus.RouteUnknown) { blocked = key.Status; break; }
                    if (key.Attempts >= key.MaxAttempts) { blocked = InputLeaseStatus.ExhaustedUnresolved; break; }
                    if (now < key.NextMs) { blocked = InputLeaseStatus.RetryWaiting; break; }
                    if (key.Physical)
                    {
                        var observation = (key.LeaseObserver ?? observationProvider)?.Invoke(key.Command.Scancode, key.Command.Vk, key.Command.Extended, key.Epoch);
                        bool unknown = observation is { Available: false } || observation?.State == InputPhysicalState.Unknown;
                        bool held = observation?.State == InputPhysicalState.Held;
                        if (observation == null) held = guard(key.Command.Scancode, key.Command.Vk, key.Command.Extended);
                        if (unknown || held) { blocked = unknown ? InputLeaseStatus.DeferredUnknown : InputLeaseStatus.DeferredHeld; break; }
                    }
                    operations.Add((key.Command with { IsDown = false }, key, key.Sender));
                    preview.Remove(key); blockedKey = null;
                }
            }
            int completed = 0, error = 0;
            while (completed < operations.Count)
            {
                var op = operations[completed];
                if (op.Sender == null)
                {
                    if (op.Command.LeaseId != 0 && _completed.TryGetValue(op.Command.LeaseId, out var prior))
                        receipts.Add(prior with { Status = InputLeaseStatus.DischargedByPriorReceipt });
                    else receipts.Add(new(0, owner, InputLeaseStatus.DischargedByPriorReceipt, ++_sequence, _now()));
                    completed++; continue;
                }
                int end = completed + 1;
                while (end < operations.Count && operations[end].Sender == op.Sender) end++;
                var segment = operations.Skip(completed).Take(end - completed).ToArray();
                // Recheck the irreversible boundary. Freeze can race after this point; in-flight captures that admitted attempt.
                int allowed = segment.Length;
                for (int i = 0; i < segment.Length; i++)
                    if (segment[i].Command.IsDown && (IsClosing || owner.IsClosing) || !segment[i].Command.IsDown && _now() >= Math.Min(segment[i].Key!.Deadline, Volatile.Read(ref _deadline)))
                    { allowed = i; blocked = segment[i].Command.IsDown ? InputLeaseStatus.AdmissionClosed : InputLeaseStatus.DeadlineExceededUnresolved; blockedKey = segment[i].Key; break; }
                segment = segment.Take(allowed).ToArray();
                if (segment.Length == 0) break;
                _inFlight = segment.Select(o => new InputInFlight(o.Command.LeaseId, owner, o.Command, o.Key!.Route,
                    o.Key.Epoch, o.Key.AdmissionGeneration, _now(), ++_sequence)).ToArray();
                foreach (var item in segment.Where(o => !o.Command.IsDown))
                { item.Key!.Attempts++; item.Key.NextMs = _now() + item.Key.IntervalMs; item.Key.Status = InputLeaseStatus.InFlightUnknown; }
                Publish();
                OwnedKeySubmission result;
                try { result = op.Sender(segment.Select(o => o.Command).ToArray()); }
                catch { result = new(0, 31); }
                int sent = (int)Math.Min(result.SubmittedCount, (uint)segment.Length);
                for (int i = 0; i < segment.Length; i++)
                {
                    var item = segment[i]; var key = item.Key!;
                    var status = i < sent ? item.Command.IsDown ? InputLeaseStatus.NativeDownSubmitted : InputLeaseStatus.NativeUpSubmitted
                        : item.Command.IsDown && IsClosing ? InputLeaseStatus.AdmissionClosed
                        : result.ErrorCode == 1400 ? InputLeaseStatus.TargetGoneUnresolved : key.Attempts >= key.MaxAttempts ? InputLeaseStatus.ExhaustedUnresolved : InputLeaseStatus.Failed;
                    long sequence = ++_sequence, submittedMs = _now();
                    if (i < sent && item.Command.IsDown) { key.DownSequence = sequence; key.DownSubmittedMs = submittedMs; }
                    var receipt = new InputLeaseReceipt(item.Command.LeaseId, owner, status, sequence, submittedMs, key.Attempts,
                        result.ErrorCode, key.ReleaseGeneration, CreateSnapshot(key, status));
                    receipts.Add(receipt);
                    if (i < sent)
                    {
                        if (item.Command.IsDown)
                        {
                            // A pre-freeze native Down may return after the cooperative deadline.
                            // Keep its accepted-prefix evidence and obligation; do not start a compensating late Up.
                            key.Status = IsClosing && submittedMs >= Volatile.Read(ref _deadline)
                                ? InputLeaseStatus.DeadlineExceededUnresolved : InputLeaseStatus.Held;
                            _held.Add(key);
                        }
                        else
                        {
                            _held.Remove(key);
                            if (IsClosing) _shutdownCompleted[key.Command.LeaseId] = receipt;
                            if (key.ReceiptConsumerRetired) Acknowledge(receipt); else _completed[key.Command.LeaseId] = receipt;
                        }
                    }
                    else if (!item.Command.IsDown)
                    {
                        key.Status = status; key.Error = result.ErrorCode;
                        if (status is InputLeaseStatus.TargetGoneUnresolved or InputLeaseStatus.RouteUnknown) key.InvalidRoute = status;
                    }
                }
                _inFlight = []; Publish(); completed += sent; error = result.ErrorCode;
                if (sent < segment.Length || allowed < end - (completed - sent)) break;
            }
            bool deferred = blocked is InputLeaseStatus.DeferredHeld or InputLeaseStatus.DeferredUnknown;
            if (completed < commands.Count && receipts.Count <= completed)
            {
                if (blockedKey != null) { blockedKey.Status = blocked; Publish(); }
                receipts.Add(new(blockedKey?.Command.LeaseId ?? commands[completed].LeaseId, owner, blocked,
                    ++_sequence, _now(), blockedKey?.Attempts ?? 0, error, blockedKey?.ReleaseGeneration ?? 0));
            }
            // Publish a deferred suffix as well: each original obligation survives a partial batch.
            if (deferred)
                foreach (var command in commands.Skip(completed).Where(c => !c.IsDown))
                {
                    var k = _held.Find(k => ReferenceEquals(k.Owner, owner) && Matches(command, k) && (command.LeaseId == 0 || command.LeaseId == k.Command.LeaseId));
                    if (k != null && k.InvalidRoute == null) k.Status = blocked;
                }
            Publish();
            if (deferred && blockedKey != null && owner != _exclusive)
            {
                try
                {
                    var physical = observationProvider?.Invoke(blockedKey.Command.Scancode, blockedKey.Command.Vk, blockedKey.Command.Extended, blockedKey.Epoch);
                    bool safe = physical != null ? physical.Available && physical.State is InputPhysicalState.Released or InputPhysicalState.NoDownSeen
                        : !guard(blockedKey.Command.Scancode, blockedKey.Command.Vk, blockedKey.Command.Extended);
                    if (safe)
                    {
                        var pending = Snapshot().Where(k => k.ReleaseDeferred).ToArray();
                        _ = RecoverLeasesAsync(pending, guard, observationProvider, deadlineMs);
                    }
                }
                catch { /* An unavailable observation retains the exact obligation. */ }
            }
            return new((uint)completed, error != 0 ? error : completed < commands.Count && !deferred ? 170 : 0, deferred,
                Array.AsReadOnly(receipts.ToArray()));
        }
    }
    public int ReleaseOwned(InputOwner owner, Func<ushort, ushort, bool> guard) => Release(owner, (s,v,_) => guard(s,v));
    public int ReleaseAll(Func<ushort, ushort, bool> guard) => Release(null, (s,v,_) => guard(s,v));
    public int ReleaseOwned(InputOwner owner, Func<ushort, ushort, bool, bool> guard,
        Func<ushort, ushort, bool, long, InputPhysicalObservation>? observation = null) => Release(owner, guard, observation);
    public int ReleaseAll(Func<ushort, ushort, bool, bool> guard,
        Func<ushort, ushort, bool, long, InputPhysicalObservation>? observation = null,
        long deadlineMs = long.MaxValue) => Release(null, guard, observation, deadlineMs: deadlineMs);
    public int ReleaseLeases(IReadOnlyList<OwnedKeySnapshot> leases, Func<ushort, ushort, bool, bool> guard,
        Func<ushort, ushort, bool, long, InputPhysicalObservation>? observation = null, long deadlineMs = long.MaxValue)
    {
        var identities = leases.Select(k => (k.Owner.Id, k.LeaseId)).ToHashSet();
        return Release(null, guard, observation, k => identities.Contains((k.Owner.Id, k.Command.LeaseId)), deadlineMs);
    }
    public Task RecoverLeasesAsync(IReadOnlyList<OwnedKeySnapshot> captured, Func<ushort, ushort, bool, bool> guard,
        Func<ushort, ushort, bool, long, InputPhysicalObservation>? observation = null,
        long deadlineMs = long.MaxValue, bool initialAttempt = true)
    {
        // Copy the immutable identities before dispatch. A replacement lease is never admitted to this recovery episode.
        var identities = captured.Select(k => (k.Owner.Id, k.LeaseId)).ToHashSet();
        return Task.Run(async () =>
        {
            bool first = initialAttempt;
            while (_now() < deadlineMs)
            {
                var eligible = Snapshot().Where(k => identities.Contains((k.Owner.Id, k.LeaseId)) &&
                    (first && k.ReleaseDeferred || k.Status is InputLeaseStatus.Failed or InputLeaseStatus.RetryWaiting)).ToArray();
                first = false;
                if (eligible.Length == 0) break;
                ReleaseLeases(eligible, guard, observation, deadlineMs);
                var retrying = Snapshot().Where(k => identities.Contains((k.Owner.Id, k.LeaseId)) &&
                    k.Status is InputLeaseStatus.Failed or InputLeaseStatus.RetryWaiting).ToArray();
                if (retrying.Length == 0) break;
                long nextMs = retrying.Min(k => Math.Min(k.NextAttemptMs, k.ReleaseDeadlineMs));
                long delay = Math.Min(Math.Max(1, nextMs - _now()), Math.Max(1, deadlineMs - _now()));
                await Task.Delay((int)Math.Min(1000, delay)).ConfigureAwait(false);
            }
        });
    }
    private int Release(InputOwner? owner, Func<ushort, ushort, bool, bool> guard,
        Func<ushort, ushort, bool, long, InputPhysicalObservation>? observation = null, Func<HeldKey, bool>? predicate = null,
        long deadlineMs = long.MaxValue)
    {
        lock (_gate)
        {
            int released = 0;
            foreach (var key in _held.Where(k => (owner == null || ReferenceEquals(owner, k.Owner)) && (predicate == null || predicate(k))).Reverse().ToArray())
                if (Submit(key.Owner, [key.Command with { IsDown = false }], key.Sender, guard, key.Physical, key.Route, observation, deadlineMs).SubmittedCount == 1) released++;
            return released;
        }
    }
    internal int ReleaseModifiers(Func<ushort, ushort, bool> guard) => ReleaseModifiers((s,v,_) => guard(s,v));
    internal int ReleaseModifiers(Func<ushort, ushort, bool, bool> guard,
        Func<ushort, ushort, bool, long, InputPhysicalObservation>? observation = null) => Release(null, guard, observation, predicate:
        k => k.Command.Vk is 0x10 or 0x11 or 0x12 or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5);
    public Action? CaptureDeferredReleases(Func<ushort, ushort, bool, bool> guard,
        Func<ushort, ushort, bool, long, InputPhysicalObservation>? observation = null, long deadlineMs = long.MaxValue)
    {
        var pending = Snapshot().Where(k => k.ReleaseDeferred).ToArray();
        if (pending.Length == 0) return null;
        return () =>
        {
            lock (_gate)
            foreach (var snapshot in pending)
            {
                var k = _held.Find(k => k.Command.LeaseId == snapshot.LeaseId && ReferenceEquals(k.Owner, snapshot.Owner));
                if (k != null && k.Deferred) Submit(k.Owner, [k.Command with { IsDown = false }], k.Sender, guard, k.Physical, k.Route, observation, deadlineMs);
            }
        };
    }
    internal void Record(InputOwner owner, ushort scan, ushort vk, bool down,
        Func<IReadOnlyList<OwnedKeyCommand>, OwnedKeySubmission> sender, bool extended = false)
    {
        lock (_gate)
        {
            var command = new OwnedKeyCommand(scan, vk, down, extended);
            var key = _held.Find(k => Matches(command, k));
            if (down && key == null) _held.Add(new(owner, command with { LeaseId = Interlocked.Increment(ref _nextLease) }, sender, true, new("legacy-record"), 0, 0));
            else if (!down && key != null && ReferenceEquals(owner, key.Owner)) _held.Remove(key);
            Publish();
        }
    }
    // Compatibility bookkeeping only; never called by shutdown.
    internal void Clear() { lock (_gate) { _held.Clear(); _completed.Clear(); _shutdownCompleted.Clear(); Publish(); } }
}
