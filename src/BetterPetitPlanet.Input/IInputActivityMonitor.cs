using BetterPetitPlanet.Core.Process;

namespace BetterPetitPlanet.Input;

public readonly record struct PhysicalInputSnapshot(
    bool IsAvailable, bool IsMovementHeld, bool IsMouseButtonHeld,
    long? LastPhysicalCommandTimestamp, long? LastPointerMovementTimestamp);

public interface IInputActivityMonitor
{
    /// <summary>Reads physical activity for the monitored foreground target in the host clock's timestamp domain.</summary>
    PhysicalInputSnapshot Read(in GameWindowSnapshot window);

    /// <summary>Returns a bit for each of up to 64 requested virtual keys held on the target.</summary>
    ulong ReadHeldKeys(in GameWindowSnapshot window, ReadOnlySpan<ushort> virtualKeys) => 0;
}
