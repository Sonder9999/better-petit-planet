namespace BetterPetitPlanet.GameTask.Navigation.V2.Input;

public sealed record ScreenMetricProfile(string Id, int BaseWidth, int BaseHeight,
    int BaseDpi, int MouseSpeed, int Threshold1, int Threshold2, int Acceleration,
    bool EnhancedPrecision, string GameSensitivityId, double DxPerWidthPerDeg,
    double StepDxPerWidth, double StepDyPerHeight, int YawSign,
    double YawIntervalMs, double PitchIntervalMs, string ProjectionId)
{
    // Phase 0 recorded the environment, but no numeric in-game sensitivity or hardware ID.
    public static ScreenMetricProfile Cn2K { get; } = new("CN-0.2", 2560, 1440, 144,
        10, 6, 10, 1, true, "local-measured", .00728537, .0078125, .018, 1, 8, 23, "max-pitch");

    public int WindowsBuild { get; init; } = 26200;
    public string DeviceId { get; init; } = "local-measured";
    public double CursorTolerance { get; init; } = .003;
    public double ClickHoldMs { get; init; } = 55;

    public bool RequiresRecalibration(NormalizedViewport viewport, ScreenMetricProfile observed) =>
        !viewport.IsValid || viewport.Width != BaseWidth || viewport.Height != BaseHeight ||
        viewport.Dpi != BaseDpi || this != observed;
}
