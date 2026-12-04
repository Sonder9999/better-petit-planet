using System;
using System.Threading;

namespace BetterPetitPlanet.GameTask.Music.Service;

public enum PhysicalKeyObservation
{
    HookUnavailable,
    ObservingNoDownSeen,
    ObservedHeld,
    ObservedReleased,
    Unknown
}

/// <summary>Atomic non-injected observations. Epoch changes never turn old evidence into a fresh release.</summary>
public sealed class PhysicalKeyboardState
{
    // Fixed scan+extended slots keep the hook independent of business locks and notification queues.
    private readonly long[] _scan = new long[ushort.MaxValue * 2 + 2];
    private readonly long[] _virtual = new long[256];
    private long _epoch = 1;
    public long ObservationEpoch => Volatile.Read(ref _epoch);

    public void BeginObservationEpoch(long epoch)
    {
        if (epoch <= 0 || epoch > (long.MaxValue >> 2)) throw new ArgumentOutOfRangeException(nameof(epoch));
        Volatile.Write(ref _epoch, epoch);
    }

    public bool Apply(ushort virtualKey, bool down, bool injected) => Apply(0, virtualKey, down, injected);
    public bool Apply(ushort scancode, ushort virtualKey, bool down, bool injected, bool extended = false) =>
        Apply(ObservationEpoch, scancode, virtualKey, down, injected, extended);

    public bool Apply(long epoch, ushort scancode, ushort virtualKey, bool down, bool injected, bool extended = false)
    {
        if (injected || (scancode == 0 && virtualKey == 0) || epoch != ObservationEpoch) return false;
        ushort resolved = ResolveVirtualKey(scancode, virtualKey, extended);
        long value = (epoch << 2) | (down ? 1L : 2L);
        bool changed = false;
        if (scancode != 0) changed = Publish(_scan, scancode * 2 + (extended ? 1 : 0), value, epoch);
        if (resolved is > 0 and < 256) changed |= Publish(_virtual, resolved, value, epoch);
        return changed;
    }

    private bool Publish(long[] slots, int index, long value, long epoch)
    {
        long previous = Volatile.Read(ref slots[index]);
        while ((previous >> 2) <= epoch && epoch == ObservationEpoch)
        {
            long actual = Interlocked.CompareExchange(ref slots[index], value, previous);
            if (actual == previous) return previous != value;
            previous = actual;
        }
        return false;
    }

    public bool IsHeld(ushort virtualKey) => IsHeld(0, virtualKey);
    public bool IsHeld(ushort scancode, ushort virtualKey) => IsHeld(scancode, virtualKey, false);
    public bool IsHeld(ushort scancode, ushort virtualKey, bool extended) =>
        GetObservation(scancode, virtualKey, extended) == PhysicalKeyObservation.ObservedHeld;

    public PhysicalKeyObservation GetObservation(ushort scancode, ushort virtualKey, bool extended = false) =>
        GetObservation(scancode, virtualKey, extended, ObservationEpoch);

    public PhysicalKeyObservation GetObservation(ushort scancode, ushort virtualKey, bool extended, long expectedEpoch)
    {
        long epoch = ObservationEpoch;
        // Without an original physical position, a side-specific Up cannot discharge an
        // older generic-VK debt after an observation gap.
        if (scancode == 0 && expectedEpoch != 0 && expectedEpoch != epoch) return PhysicalKeyObservation.Unknown;
        long value = scancode != 0
            ? Volatile.Read(ref _scan[scancode * 2 + (extended ? 1 : 0)])
            : ReadVirtual(virtualKey, epoch);
        if (epoch != ObservationEpoch) return PhysicalKeyObservation.Unknown;
        bool current = (value >> 2) == epoch;
        if (current && (value & 3) == 1) return PhysicalKeyObservation.ObservedHeld;
        if (current && (value & 3) == 2) return PhysicalKeyObservation.ObservedReleased;
        return expectedEpoch == 0 || expectedEpoch == epoch
            ? PhysicalKeyObservation.ObservingNoDownSeen
            : PhysicalKeyObservation.Unknown;
    }

    private long ReadVirtual(ushort key, long epoch)
    {
        if (key >= 256 || key == 0) return 0;
        long first = Volatile.Read(ref _virtual[key]);
        (int left, int right) = key switch { 0x10 => (0xA0, 0xA1), 0x11 => (0xA2, 0xA3), 0x12 => (0xA4, 0xA5), _ => (0, 0) };
        if (left == 0) return first;
        long second = Volatile.Read(ref _virtual[left]);
        long third = Volatile.Read(ref _virtual[right]);
        long held = (epoch << 2) | 1;
        long released = (epoch << 2) | 2;
        if (first == held || second == held || third == held) return held;
        return first == released || second == released || third == released ? released : 0;
    }

    private static ushort ResolveVirtualKey(ushort scancode, ushort virtualKey, bool extended) => scancode switch
    {
        0x2A when !extended => 0xA0,
        0x36 when !extended => 0xA1,
        0x1D => (ushort)(extended ? 0xA3 : 0xA2),
        0x38 => (ushort)(extended ? 0xA5 : 0xA4),
        _ => virtualKey
    };
}
