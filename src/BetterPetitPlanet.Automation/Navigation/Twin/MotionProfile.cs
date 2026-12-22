using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.Automation.Navigation.Twin;

public sealed record DriftBounds(double SpeedMps, double TimingSeconds, double YawDeg,
    double PulseCells, double JumpCells, bool Calibrated = false);

/// <summary>Default kinematic profile for ground walking, sprinting, slow walking, camera turns, and ledge jumps.</summary>
public sealed record MotionProfile
{
    internal const double TurnToleranceDeg = 2.0;
    public const double WalkMps = 2.9924;
    public const double Extra90Ms = 211.9, Extra180Ms = 96.4;
    public const double PulseMinMs = 40, PulseMaxMs = 130;

    public string Id { get; init; } = "default";
    public double Walk { get; init; } = WalkMps;
    public double Sprint { get; init; } = 4.339;
    public double Slow { get; init; } = .875;
    public double PulseMs { get; init; } = 70;
    public double DegreesPerDx { get; init; } = 1.0 / CameraCalibrationConfig.DefaultRawCountsPerDeg;
    public double JumpSeconds { get; init; } = .95;
    public double ApproachSeconds { get; init; }
    public double PromptSeconds { get; init; } = .68;
    public double UpInterval { get; init; } = 1.117;
    public double DownInterval { get; init; } = 1.017;
    public double RadiusM { get; init; } = .13;
    public double StopMarginM { get; init; }
    public double AnchorMeters { get; init; } = 25;
    public double DiagonalPenaltySeconds { get; init; } = .01;
    public double CameraBatchDeg { get; init; } = CameraCalibrationConfig.DefaultYawStepCounts / CameraCalibrationConfig.DefaultRawCountsPerDeg;
    public double CameraBatchSeconds { get; init; } = .00854;
    public double CameraSettleSeconds { get; init; } = .5;

    public DriftBounds Walking { get; init; } = new(.01, .001, .3, .071, .05);
    public DriftBounds Running { get; init; } = new(.02, .001, .3, .071, .05);
    public DriftBounds SlowWalking { get; init; } = new(.01, .001, .3, .071, .05);

    public static MotionProfile FromCalibration(CameraCalibrationConfig camera, double anchorMeters = 25.0)
    {
        var c = camera.Sanitize();
        double degPerCount = c.DegreesPerRawCount;
        return new MotionProfile
        {
            AnchorMeters = double.IsFinite(anchorMeters) && anchorMeters > 0 ? anchorMeters : 25.0,
            DegreesPerDx = degPerCount,
            CameraBatchDeg = Math.Max(0.05, c.EffectiveYawStepCounts * degPerCount),
            CameraBatchSeconds = Math.Max(0.001, c.YawIntervalMs / 1000.0)
        };
    }

    public double CameraSeconds(double angle) => Math.Abs(angle) < 1e-8 ? 0 :
        Math.Ceiling(Math.Abs(angle) / CameraBatchDeg) * CameraBatchSeconds + CameraSettleSeconds;

    public double JumpDuration(int count, bool up) => ApproachSeconds + PromptSeconds + JumpSeconds +
        (count == 2 ? Math.Max(JumpSeconds, up ? UpInterval : DownInterval) : 0);

    public (double Speed, DriftBounds Error) Gait(KeyMask keys) =>
        (keys & (KeyMask.Shift | KeyMask.Ctrl)) switch
        {
            KeyMask.Shift => (Sprint, Running),
            KeyMask.Ctrl => (Slow, SlowWalking),
            KeyMask.None => (Walk, Walking),
            _ => throw new ArgumentException("Conflicting gaits.")
        };

    public static double LossSeconds(KeyMask keys, double from, double target)
    {
        double change = Math.Abs(NavMath.Wrap180(target - from));
        if ((keys & (KeyMask.Shift | KeyMask.Ctrl)) != 0)
            return change <= TurnToleranceDeg ? 0 : throw new InvalidOperationException("Uncalibrated gait change.");
        if (Math.Abs(change - 90) <= TurnToleranceDeg) return .2816;
        if (Math.Abs(change - 180) <= TurnToleranceDeg) return .1701;
        if (!(change <= TurnToleranceDeg)) throw new InvalidOperationException("Uncalibrated direct turn.");
        if (Math.Abs(NavMath.Wrap180(target - 180)) <= TurnToleranceDeg) return .0736;
        return Math.Abs(NavMath.Wrap180(target - 90)) <= TurnToleranceDeg ? .0697 : .070;
    }

    internal void Validate()
    {
        foreach (double value in new[] { Walk, Sprint, Slow, AnchorMeters, JumpSeconds, CameraBatchDeg })
            if (!double.IsFinite(value) || value <= 0) throw new ArgumentOutOfRangeException(nameof(value));
        if (!double.IsFinite(DegreesPerDx) || DegreesPerDx == 0 ||
            !(PulseMs >= PulseMinMs && PulseMs <= PulseMaxMs) || string.IsNullOrWhiteSpace(Id))
            throw new ArgumentException("Invalid calibration.");
        foreach (var d in new[] { Walking, Running, SlowWalking })
        {
            foreach (double v in new[] { d.SpeedMps, d.TimingSeconds, d.YawDeg, d.PulseCells, d.JumpCells,
                RadiusM, StopMarginM, ApproachSeconds, PromptSeconds, UpInterval, DownInterval,
                DiagonalPenaltySeconds, CameraBatchSeconds, CameraSettleSeconds })
                if (!double.IsFinite(v) || v < 0) throw new ArgumentOutOfRangeException(nameof(v));
            if (d.YawDeg > 90) throw new ArgumentOutOfRangeException(nameof(d.YawDeg));
        }
    }
}
