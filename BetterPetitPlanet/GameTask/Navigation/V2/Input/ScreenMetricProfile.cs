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

    /// <summary>
    /// Adapts the CN baseline profile to any valid game client viewport while preserving raw mouse-count
    /// yaw/pitch calibration (in-game 3D camera sensitivity is raw-count based, independent of resolution:
    /// ~18.6505 counts/deg, ~6714 counts/360 deg, 20 counts/yaw-step, ~26 counts/pitch-step).
    /// </summary>
    public static ScreenMetricProfile ForViewport(NormalizedViewport viewport)
    {
        if (!viewport.IsValid) return Cn2K;
        if (viewport.Width == Cn2K.BaseWidth && viewport.Height == Cn2K.BaseHeight && viewport.Dpi == Cn2K.BaseDpi)
            return Cn2K;

        double rawDxPerDeg = Cn2K.DxPerWidthPerDeg * Cn2K.BaseWidth;
        double rawStepDx = Cn2K.StepDxPerWidth * Cn2K.BaseWidth;
        double rawStepDy = Cn2K.StepDyPerHeight * Cn2K.BaseHeight;
        return Cn2K with
        {
            Id = $"CN-0.2-{viewport.Width}x{viewport.Height}",
            BaseWidth = viewport.Width,
            BaseHeight = viewport.Height,
            BaseDpi = viewport.Dpi,
            DxPerWidthPerDeg = rawDxPerDeg / viewport.Width,
            StepDxPerWidth = rawStepDx / viewport.Width,
            StepDyPerHeight = rawStepDy / viewport.Height
        };
    }

    public int WindowsBuild { get; init; } = 26200;
    public string DeviceId { get; init; } = "local-measured";
    public double CursorTolerance { get; init; } = .003;
    public double ClickHoldMs { get; init; } = 55;

    public bool RequiresRecalibration(NormalizedViewport viewport, ScreenMetricProfile observed) =>
        !viewport.IsValid || viewport.Width != BaseWidth || viewport.Height != BaseHeight ||
        viewport.Dpi != BaseDpi || this != observed;
}
