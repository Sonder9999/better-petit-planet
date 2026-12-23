using BetterPetitPlanet.Automation.Navigation.Planning;

namespace BetterPetitPlanet.Automation.Navigation.Contracts;

[Flags]
public enum KeyMask : ushort
{
    None = 0,
    W = 1,
    A = 2,
    S = 4,
    D = 8,
    Shift = 16,
    Ctrl = 32,
    Space = 64,
    Tab = 128,
    F = 256,
    Z = 512,
    M = 1024,
    Esc = 2048,
    LeftMouse = 4096,
    RightMouse = 8192
}

public readonly record struct TwinState(double Col, double Row, int Layer,
    double ElevationM, double CameraYawDeg, double BodyYawDeg, double SpeedMps,
    KeyMask ActiveKeys, double EstimatedDriftCells, double CameraOffsetFromNorthDeg)
{
    // Before a directional observation the radial error has equal variance on both axes.
    internal double? ShoreNormalDeg { get; init; }
    internal double AlongShoreCells { get; init; }

    internal double DriftAlong(double yaw)
    {
        double along = ShoreNormalDeg.HasValue ? Math.Min(AlongShoreCells, EstimatedDriftCells) : 0;
        double projected = along * Math.Sin((yaw - ShoreNormalDeg.GetValueOrDefault()) * Math.PI / 180);
        double residual = (EstimatedDriftCells * EstimatedDriftCells - along * along) / 2;
        return Math.Sqrt(projected * projected + residual);
    }
}

public enum MotionPhase { Idle, Turning, Moving, Jumping, Landing, Blocked, Sliding, Frozen, WaitingForPrompt }

public readonly record struct TwinFrame(long Seq, long MonoMs, TwinState State,
    MotionPhase Phase, bool PositionValid, bool BodyKnown, bool NorthTrusted,
    bool PitchLocked, long OverlayVersion);

public enum MotionEventKind { Down, Up, CameraDx, Tick, JumpSeen, Landed, Contact, Reset, TurnPulse, Settled, Waterline, NorthReset }

public readonly record struct MotionEvent(long Seq, long MonoMs, MotionEventKind Kind,
    KeyMask Keys, int Dx, double ForwardM, double LateralM, bool InWorld)
{
    public InputMode Mode { get; init; }
    internal double ShoreNormalDeg { get; init; }
    public bool WaitingForStepPrompt { get; init; }
    public long PulseMs { get; init; }
    public CellId? Landing { get; init; }
    public long? OverlayVersion { get; init; }
}

public enum InputMode { World, Map, Phone, Tool, Aim }

public interface INavigationDigitalTwin
{
    TwinFrame Current { get; }
    TwinFrame Apply(MotionEvent input);
    TwinFrame Correct(PositionFix fix);
    IAsyncEnumerable<TwinFrame> WatchAsync(CancellationToken ct);
}

public enum FixReason { Start, LongDistance, KeyTarget, Recovery }

public sealed record PositionFix(MapKey Map, GridPoint Point, int? Layer,
    double? ElevationM, double? BodyYawDeg, double ErrorCells,
    double Score, long CapturedMs, string EvidenceId);

public sealed record Arrival(NavGoal Goal, TwinFrame Pose, PositionFix? LastFix,
    double ErrorCells, bool SafeFooting);
