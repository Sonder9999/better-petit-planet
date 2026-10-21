using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace BetterPetitPlanet.GameTask;

/// <summary>A lease identity. Equal names do not confer ownership of another lease's keys.</summary>
public sealed class InputOwner(string name)
{
    private static long _nextId;
    public long Id { get; } = Interlocked.Increment(ref _nextId);
    public string Name { get; } = name;
    public override string ToString() => $"{Name}#{Id}";
}

public readonly record struct OwnedKeyCommand(ushort Scancode, ushort Vk, bool IsDown, bool Extended = false);
// SubmittedCount is a completed logical prefix; an already-unowned Up needs no native call.
public readonly record struct OwnedKeySubmission(uint SubmittedCount, int ErrorCode, bool DeferredByPhysicalHold = false);
public sealed record OwnedKeySnapshot(InputOwner Owner, ushort Scancode, ushort Vk, bool Extended = false, bool ReleaseDeferred = false);

/// <summary>
/// Serializes native submission and ownership changes. The caller supplies normalized keys
/// and the native boundary; this class never calls an operating system API.
/// </summary>
public sealed class InputOwnershipRegistry
{
    private sealed record HeldKey(InputOwner Owner, ushort Scancode, ushort Vk, bool Extended,
        Func<IReadOnlyList<OwnedKeyCommand>, OwnedKeySubmission> Sender, bool AffectsPhysicalKeyState)
    {
        public bool ReleaseDeferred { get; set; }
    }

    private readonly object _gate = new();
    private readonly List<HeldKey> _held = [];
    private HeldKey[] _deferredSnapshot = [];
    private const int OwnershipConflict = 170; // ERROR_BUSY

    private void PublishDeferredSnapshot() =>
        Volatile.Write(ref _deferredSnapshot, _held.Where(key => key.ReleaseDeferred).ToArray());

    private static bool Matches(ushort scancode, ushort vk, bool extended, HeldKey key) =>
        scancode != 0 || key.Scancode != 0
            ? scancode == key.Scancode && extended == key.Extended
            : vk != 0 && vk == key.Vk;

    public bool IsHeld(ushort scancode, ushort vk, InputOwner? owner = null, bool extended = false)
    {
        lock (_gate)
            return _held.Any(key => (owner == null || ReferenceEquals(owner, key.Owner)) && Matches(scancode, vk, extended, key));
    }

    public IReadOnlyList<OwnedKeySnapshot> Snapshot()
    {
        lock (_gate)
            return _held.Select(key => new OwnedKeySnapshot(key.Owner, key.Scancode, key.Vk, key.Extended, key.ReleaseDeferred)).ToArray();
    }

    public OwnedKeySubmission Submit(InputOwner owner, IReadOnlyList<OwnedKeyCommand> commands,
        Func<IReadOnlyList<OwnedKeyCommand>, OwnedKeySubmission> sender,
        Func<ushort, ushort, bool> physicalGuard, bool affectsPhysicalKeyState = true)
        => Submit(owner, commands, sender, (scan, vk, _) => physicalGuard(scan, vk), affectsPhysicalKeyState);

    public OwnedKeySubmission Submit(InputOwner owner, IReadOnlyList<OwnedKeyCommand> commands,
        Func<IReadOnlyList<OwnedKeyCommand>, OwnedKeySubmission> sender,
        Func<ushort, ushort, bool, bool> physicalGuard, bool affectsPhysicalKeyState = true)
        => SubmitCore(owner, commands, sender, physicalGuard, affectsPhysicalKeyState, scheduleCatchup: true);

    private OwnedKeySubmission SubmitCore(InputOwner owner, IReadOnlyList<OwnedKeyCommand> commands,
        Func<IReadOnlyList<OwnedKeyCommand>, OwnedKeySubmission> sender,
        Func<ushort, ushort, bool, bool> physicalGuard, bool affectsPhysicalKeyState, bool scheduleCatchup)
    {
        lock (_gate)
        {
            // Preview only a contiguous logical prefix. Never skip a conflicting Down and
            // then report later commands as part of SendInput's successful prefix.
            var preview = new List<HeldKey>(_held);
            var accepted = new List<(OwnedKeyCommand Command, Func<IReadOnlyList<OwnedKeyCommand>, OwnedKeySubmission>? Sender)>();
            bool deferred = false;
            HeldKey? physicalBlock = null;
            foreach (var command in commands)
            {
                if (command.Scancode == 0 && command.Vk == 0) break;
                var held = preview.Find(key => Matches(command.Scancode, command.Vk, command.Extended, key));
                if (command.IsDown && held != null && !ReferenceEquals(held.Owner, owner)) break;

                bool owned = held != null && ReferenceEquals(held.Owner, owner);
                // A protected Up is still owed. Stop at this prefix and keep its lease
                // and route until a later retry can actually submit the original Up.
                if (!command.IsDown && owned && held!.AffectsPhysicalKeyState &&
                    physicalGuard(held.Scancode, held.Vk, held.Extended))
                {
                    deferred = true;
                    physicalBlock = held;
                    break;
                }
                var nativeCommand = !command.IsDown && owned
                    ? new OwnedKeyCommand(held!.Scancode, held.Vk, false, held.Extended) : command;
                accepted.Add((nativeCommand, command.IsDown ? sender : owned ? held!.Sender : null));

                if (command.IsDown && held == null)
                    preview.Add(new(owner, command.Scancode, command.Vk, command.Extended, sender, affectsPhysicalKeyState));
                else if (!command.IsDown && owned)
                    preview.Remove(held!);
            }

            // Adjacent commands sharing a route remain batched. Every owned Up uses
            // the sender captured by its Down, including the original background HWND.
            int completed = 0;
            while (completed < accepted.Count)
            {
                var route = accepted[completed].Sender;
                if (route == null) { completed++; continue; }
                int end = completed + 1;
                while (end < accepted.Count && accepted[end].Sender == route) end++;
                var batch = accepted.Skip(completed).Take(end - completed).Select(item => item.Command).ToArray();
                // Entering a native attempt consumes this physical deferral period.
                // Keep its snapshot published throughout the guard checks above: a
                // physical Up during a ticket's Held -> deferred path must still see it.
                foreach (var command in batch.Where(command => !command.IsDown))
                {
                    var held = _held.Find(key => ReferenceEquals(key.Owner, owner) &&
                        Matches(command.Scancode, command.Vk, command.Extended, key));
                    if (held != null) held.ReleaseDeferred = false;
                }
                PublishDeferredSnapshot();
                OwnedKeySubmission submission;
                try { submission = route(batch); }
                catch
                {
                    // Earlier route segments already committed their successful prefix.
                    // Preserve that evidence even when a later native sender throws.
                    return new((uint)completed, 31); // ERROR_GEN_FAILURE
                }
                int sent = (int)Math.Min(submission.SubmittedCount, (uint)batch.Length);
                foreach (var command in batch.Take(sent))
                {
                    var held = _held.Find(key => Matches(command.Scancode, command.Vk, command.Extended, key));
                    if (command.IsDown && held == null)
                        _held.Add(new(owner, command.Scancode, command.Vk, command.Extended, route, affectsPhysicalKeyState));
                    else if (!command.IsDown && held != null && ReferenceEquals(held.Owner, owner))
                        _held.Remove(held);
                }
                PublishDeferredSnapshot();
                completed += sent;
                if (sent < batch.Length) return new((uint)completed, submission.ErrorCode, submission.DeferredByPhysicalHold);
            }
            if (deferred)
            {
                // The whole unsubmitted suffix is postponed, rather than counted as
                // native failures. Its owned Ups also need a physical-Up recovery ticket.
                foreach (var command in commands.Skip(completed).Where(command => !command.IsDown))
                {
                    var held = _held.Find(key => ReferenceEquals(key.Owner, owner) &&
                        Matches(command.Scancode, command.Vk, command.Extended, key));
                    if (held != null) held.ReleaseDeferred = true;
                }
                PublishDeferredSnapshot();
                if (scheduleCatchup)
                {
                    try
                    {
                        // The physical Up may have arrived after the first guard check
                        // but before publication, so its hook could have seen no ticket.
                        // One catch-up ticket closes that race without a polling worker.
                        if (!physicalGuard(physicalBlock!.Scancode, physicalBlock.Vk, physicalBlock.Extended))
                        {
                            var retry = CaptureDeferredReleases(physicalGuard);
                            if (retry != null) ThreadPool.QueueUserWorkItem(_ => retry());
                        }
                    }
                    catch
                    {
                        // A failed guard cannot prove release is safe; retain the lease.
                    }
                }
            }
            return new((uint)completed, !deferred && accepted.Count < commands.Count ? OwnershipConflict : 0, deferred);
        }
    }

    public int ReleaseOwned(InputOwner owner, Func<ushort, ushort, bool> physicalGuard) => Release(owner, physicalGuard);
    public int ReleaseAll(Func<ushort, ushort, bool> physicalGuard) => Release(null, physicalGuard);
    public int ReleaseOwned(InputOwner owner, Func<ushort, ushort, bool, bool> physicalGuard) => Release(owner, physicalGuard);
    public int ReleaseAll(Func<ushort, ushort, bool, bool> physicalGuard) => Release(null, physicalGuard);
    internal int ReleaseModifiers(Func<ushort, ushort, bool> physicalGuard) => Release(null, physicalGuard,
        key => key.Vk is 0x10 or 0x11 or 0x12 or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5);
    internal int ReleaseModifiers(Func<ushort, ushort, bool, bool> physicalGuard) => Release(null, physicalGuard,
        key => key.Vk is 0x10 or 0x11 or 0x12 or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5);

    private int Release(InputOwner? owner, Func<ushort, ushort, bool> physicalGuard, Func<HeldKey, bool>? predicate = null)
        => Release(owner, (scan, vk, _) => physicalGuard(scan, vk), predicate);

    private int Release(InputOwner? owner, Func<ushort, ushort, bool, bool> physicalGuard, Func<HeldKey, bool>? predicate = null)
    {
        lock (_gate)
        {
            int released = 0;
            // The snapshot and its releases remain inside the ownership lock, so no new
            // owner can acquire a key between enumeration and its old owner's KeyUp.
            foreach (var held in _held.Where(key => (owner == null || ReferenceEquals(key.Owner, owner)) &&
                         (predicate == null || predicate(key))).ToArray())
            {
                try
                {
                    var up = new OwnedKeyCommand(held.Scancode, held.Vk, false, held.Extended);
                    if (Submit(held.Owner, new[] { up }, held.Sender, physicalGuard).SubmittedCount == 1) released++;
                }
                catch
                {
                    // Keep failed/exceptional releases visible to later ordinary or
                    // emergency cleanup. Dropping the ledger would conceal a stuck key.
                }
            }
            return released;
        }
    }

    /// <summary>Lock-free capture for the hook; an old ticket cannot release a newer lease.</summary>
    public Action? CaptureDeferredReleases(Func<ushort, ushort, bool, bool> physicalGuard)
    {
        // Never take _gate in the hook: a worker can hold it inside SendInput while
        // Windows waits for that hook to return. Only the queued ticket may take it.
        var pending = Volatile.Read(ref _deferredSnapshot);
        if (pending.Length == 0) return null;
        return () =>
        {
            lock (_gate)
            foreach (var held in pending)
            {
                if (!held.ReleaseDeferred || !_held.Any(key => ReferenceEquals(key, held))) continue;
                try
                {
                    // Keep this ticket visible if the guard still sees Held. SubmitCore
                    // consumes it immediately before native Up, so a native failure
                    // stays owned without retrying on unrelated physical Up events.
                    SubmitCore(held.Owner, new[] { new OwnedKeyCommand(held.Scancode, held.Vk, false, held.Extended) },
                        held.Sender, physicalGuard, held.AffectsPhysicalKeyState, scheduleCatchup: false);
                }
                catch
                {
                    // Ordinary cleanup still sees the original failed release.
                }
            }
        };
    }

    // Compatibility-only bookkeeping for old callers. Production injection uses Submit.
    internal void Record(InputOwner owner, ushort scancode, ushort vk, bool isDown,
        Func<IReadOnlyList<OwnedKeyCommand>, OwnedKeySubmission> sender, bool extended = false)
    {
        lock (_gate)
        {
            var held = _held.Find(key => Matches(scancode, vk, extended, key));
            if (isDown && held == null) _held.Add(new(owner, scancode, vk, extended, sender, true));
            else if (!isDown && held != null && ReferenceEquals(owner, held.Owner)) _held.Remove(held);
            PublishDeferredSnapshot();
        }
    }

    internal void Clear()
    {
        lock (_gate)
        {
            _held.Clear();
            PublishDeferredSnapshot();
        }
    }
}
