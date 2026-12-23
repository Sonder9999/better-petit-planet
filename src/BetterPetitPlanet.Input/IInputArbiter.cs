using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;

namespace BetterPetitPlanet.Input;

public enum InputPriority
{
    Background = 10,
    NormalAction = 40,
    GuardAction = 60,
    CriticalAction = 80,
    Emergency = 100
}

public readonly record struct GameActionTransition(GameAction Action, bool IsDown);

public interface IInputArbiter : IDisposable
{
    bool IsAdmissionFrozen { get; }
    int PendingReleaseCount { get; }
    event EventHandler? EmergencyStopTriggered;
    event EventHandler<InputReleaseFailure>? ShutdownReleaseFailed;

    InputLease? TryAcquire(string ownerId, InputPriority priority, TimeSpan ttl);
    InputLease? TryAcquire(string ownerId, InputPriority priority, TimeSpan ttl, in GameWindowSnapshot expected);
    /// <summary>Acquires a background-capable lease restricted to PostMessage mouse delivery when unfocused.</summary>
    InputLease? TryAcquireBackground(string ownerId, InputPriority priority, TimeSpan ttl, in GameWindowSnapshot expected) =>
        TryAcquire(ownerId, priority, ttl, expected);
    bool TryRenew(InputLease lease, TimeSpan ttl);
    bool ActionDown(InputLease lease, GameAction action);
    bool ActionUp(InputLease lease, GameAction action);
    bool TapAction(InputLease lease, GameAction action);
    /// <summary>Applies releases followed by presses. Dispose the lease if any transition fails.</summary>
    bool ApplyActions(InputLease lease, ReadOnlySpan<GameActionTransition> transitions)
    {
        foreach (var transition in transitions)
        {
            if (!(transition.IsDown ? ActionDown(lease, transition.Action) : ActionUp(lease, transition.Action)))
                return false;
        }
        return true;
    }
    bool KeyDown(InputLease lease, ushort virtualKey);
    bool KeyUp(InputLease lease, ushort virtualKey);
    bool TapKey(InputLease lease, ushort virtualKey);
    bool LeftDown(InputLease lease);
    bool LeftUp(InputLease lease);
    bool LeftClick(InputLease lease);
    bool PostLeftDownNormalized(InputLease lease, double x, double y) => MoveCursorNormalized(lease, x, y) && LeftDown(lease);
    bool PostLeftUpNormalized(InputLease lease, double x, double y) => LeftUp(lease);
    bool PostLeftClickNormalized(InputLease lease, double x, double y) => MoveCursorNormalized(lease, x, y) && LeftClick(lease);
    bool ScrollWheel(InputLease lease, int detents) => false;
    bool RightClick(InputLease lease);
    bool MoveCursorNormalized(InputLease lease, double x, double y);
    bool MoveCursorRelative(InputLease lease, int dx, int dy);
    bool ConfineCursorNormalized(InputLease lease, double x, double y, int halfExtentPx) => true;
    bool ReleaseCursorConfinement(InputLease lease) => true;
    bool IsCursorNearNormalized(InputLease lease, double x, double y, int tolerancePx) => true;

    /// <summary>Revokes the lease and reports whether Windows accepted every pending release.</summary>
    bool ReleaseAll();

    /// <summary>Permanently closes admission and releases owned input.</summary>
    void FreezeAdmission();
}

public sealed record InputReleaseFailure(int PendingReleaseCount);

public sealed class InputLease : IDisposable
{
    private Action<InputLease>? _release;

    public InputLease(string ownerId, InputPriority priority, Action<InputLease> release)
    {
        ArgumentNullException.ThrowIfNull(release);
        _release = release;
        OwnerId = ownerId;
        Priority = priority;
    }

    public string OwnerId { get; }
    public InputPriority Priority { get; }

    public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke(this);
}
