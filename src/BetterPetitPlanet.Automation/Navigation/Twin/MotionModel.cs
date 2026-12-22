using BetterPetitPlanet.Automation.Navigation.Contracts;

namespace BetterPetitPlanet.Automation.Navigation.Twin;

/// <summary>Integrates differences of cumulative distance, independent of tick spacing.</summary>
public sealed class MotionModel
{
    public MotionProfile Profile { get; }
    public double Scale { get; }
    public const KeyMask Directions = KeyMask.W | KeyMask.A | KeyMask.S | KeyMask.D;

    public MotionModel(MotionProfile profile, double metersPerCell)
    {
        profile.Validate();
        if (!double.IsFinite(metersPerCell) || metersPerCell <= 0)
            throw new ArgumentOutOfRangeException(nameof(metersPerCell));
        Profile = profile;
        Scale = metersPerCell;
    }

    public static double Heading(KeyMask keys, double cameraYaw)
    {
        if (keys.HasFlag(KeyMask.W | KeyMask.S) || keys.HasFlag(KeyMask.A | KeyMask.D) ||
            (keys & Directions) == 0) throw new ArgumentException("Invalid direction.");
        int x = keys.HasFlag(KeyMask.D) ? 1 : keys.HasFlag(KeyMask.A) ? -1 : 0;
        int y = keys.HasFlag(KeyMask.S) ? 1 : keys.HasFlag(KeyMask.W) ? -1 : 0;
        return NavMath.Wrap360(cameraYaw + NavMath.Bearing(x, y));
    }

    public static TwinState Rotate(TwinState state, double degrees)
    {
        double offset = state.CameraOffsetFromNorthDeg + degrees;
        return state with { CameraOffsetFromNorthDeg = offset, CameraYawDeg = NavMath.Wrap360(offset) };
    }

    public TwinState Hold(TwinState state, KeyMask keys, double seconds, InputMode mode = InputMode.World)
    {
        if (mode != InputMode.World) return state;
        return Integrate(state, keys, state.BodyYawDeg, 0, seconds) with { SpeedMps = 0, ActiveKeys = KeyMask.None };
    }

    internal TwinState Integrate(TwinState state, KeyMask keys, double initialBody, double start, double end)
    {
        if (!(start >= 0 && end >= start && double.IsFinite(end))) throw new ArgumentOutOfRangeException(nameof(end));
        var (speed, error) = Profile.Gait(keys);
        double yaw = Heading(keys, state.CameraYawDeg);
        double loss = MotionProfile.LossSeconds(keys, initialBody, yaw);
        double effective = Math.Max(0, end - loss) - Math.Max(0, start - loss);
        double distance = effective * speed;
        double uncertainty = effective * error.SpeedMps + (start == 0 && end > 0 ? speed * error.TimingSeconds : 0)
            + distance * Math.Sin(error.YawDeg * Math.PI / 180);
        var (dx, dy) = NavMath.Unit(yaw);
        return state with
        {
            Col = state.Col + dx * distance / Scale,
            Row = state.Row + dy * distance / Scale,
            BodyYawDeg = end * 1000 >= MotionProfile.PulseMinMs ? yaw : initialBody,
            ActiveKeys = keys,
            SpeedMps = end > loss ? speed : 0,
            EstimatedDriftCells = state.EstimatedDriftCells + uncertainty / Scale
        };
    }

    internal static bool IsPulseAngle(double change) =>
        Math.Abs(change - 45 * Math.Round(change / 45)) <= MotionProfile.TurnToleranceDeg;

    public TwinState Pulse(TwinState state, double yaw, double milliseconds)
    {
        double change = Math.Abs(NavMath.Wrap180(yaw - state.BodyYawDeg));
        if (change <= MotionProfile.TurnToleranceDeg) return state;
        if (!(milliseconds >= MotionProfile.PulseMinMs && milliseconds <= MotionProfile.PulseMaxMs) ||
            !IsPulseAngle(change))
            throw new InvalidOperationException("Unverified stationary turn.");
        return state with
        {
            BodyYawDeg = NavMath.Wrap360(yaw),
            SpeedMps = 0,
            EstimatedDriftCells = state.EstimatedDriftCells + Profile.Walking.PulseCells
        };
    }

    // Charge, flight, recovery. Only landing evidence commits the target tier.
    public TwinState Jump(TwinState state, double bearing, double lengthM, double start, double end)
    {
        if (!double.IsFinite(lengthM) || lengthM <= 0 || !(start >= 0 && end >= start && double.IsFinite(end)))
            throw new ArgumentOutOfRangeException(nameof(lengthM));
        double Progress(double t) => Math.Clamp((t / Profile.JumpSeconds * .95 - .21) / .33, 0, 1);
        var (dx, dy) = NavMath.Unit(bearing);
        double fraction = Progress(end) - Progress(start);
        return state with
        {
            Col = state.Col + dx * lengthM * fraction / Scale,
            Row = state.Row + dy * lengthM * fraction / Scale,
            SpeedMps = 0,
            BodyYawDeg = bearing,
            EstimatedDriftCells = state.EstimatedDriftCells + Profile.Walking.JumpCells * fraction
        };
    }
}
