using System.Collections.Generic;
using System.Linq;

namespace BetterPetitPlanet.GameTask.Music.Service;

public enum PhysicalKeyObservation
{
    HookUnavailable,
    ObservingNoDownSeen,
    ObservedHeld,
    ObservedReleased
}

/// <summary>Non-injected observations only; no observation is not proof that a key is released.</summary>
public sealed class PhysicalKeyboardState
{
    private sealed record Observation(ushort Scancode, ushort VirtualKey, bool Extended, bool Down);
    private readonly object _lock = new();
    private readonly List<Observation> _observations = [];

    public bool Apply(ushort virtualKey, bool down, bool injected) =>
        Apply(0, virtualKey, down, injected);

    public bool Apply(ushort scancode, ushort virtualKey, bool down, bool injected, bool extended = false)
    {
        if (injected || (scancode == 0 && virtualKey == 0)) return false;
        lock (_lock)
        {
            int index = _observations.FindIndex(key => Matches(scancode, virtualKey, extended, key));
            bool changed = index < 0 || _observations[index].Down != down;
            var observation = new Observation(scancode, ResolveVirtualKey(scancode, virtualKey, extended), extended, down);
            if (index < 0) _observations.Add(observation);
            else _observations[index] = observation;
            return changed;
        }
    }

    public bool IsHeld(ushort virtualKey) => IsHeld(0, virtualKey);
    public bool IsHeld(ushort scancode, ushort virtualKey) => IsHeld(scancode, virtualKey, false);
    public bool IsHeld(ushort scancode, ushort virtualKey, bool extended) =>
        GetObservation(scancode, virtualKey, extended) == PhysicalKeyObservation.ObservedHeld;

    public PhysicalKeyObservation GetObservation(ushort scancode, ushort virtualKey, bool extended = false)
    {
        lock (_lock)
        {
            // With a scan code, VK metadata cannot substitute for a physical position.
            var matches = _observations.Where(key => scancode != 0
                ? key.Scancode == scancode && key.Extended == extended
                : VirtualKeyMatches(virtualKey, key.VirtualKey)).ToArray();
            if (matches.Any(key => key.Down)) return PhysicalKeyObservation.ObservedHeld;
            return matches.Length == 0
                ? PhysicalKeyObservation.ObservingNoDownSeen
                : PhysicalKeyObservation.ObservedReleased;
        }
    }

    private static bool Matches(ushort scancode, ushort virtualKey, bool extended, Observation key) =>
        scancode != 0
            ? key.Scancode == scancode && key.Extended == extended
            : key.Scancode == 0 && key.VirtualKey == virtualKey;

    private static bool VirtualKeyMatches(ushort requested, ushort observed) => requested != 0 &&
        (requested == observed || (requested switch
        {
            0x10 => observed is 0xA0 or 0xA1,
            0x11 => observed is 0xA2 or 0xA3,
            0x12 => observed is 0xA4 or 0xA5,
            _ => false
        }));

    private static ushort ResolveVirtualKey(ushort scancode, ushort virtualKey, bool extended) => scancode switch
    {
        0x2A when !extended => 0xA0,
        0x36 when !extended => 0xA1,
        0x1D => (ushort)(extended ? 0xA3 : 0xA2),
        0x38 => (ushort)(extended ? 0xA5 : 0xA4),
        _ => virtualKey
    };
}
