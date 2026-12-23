using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using System.Runtime.Serialization;

namespace BetterPetitPlanet.Core.Config;

[JsonConverter(typeof(StringEnumConverter))]
public enum PatrolPlanner { Legacy, SpotTour }

public sealed class FishingConfig
{
    internal FishingConfig Snapshot() => (FishingConfig)MemberwiseClone();

    public PatrolPlanner PatrolPlanner { get; set; } = PatrolPlanner.Legacy;
    public double DefaultViewYawInland { get; set; } = 0;
    public bool SideCastAllowed { get; set; } = false;
    public double MaxCastDropM { get; set; } = 0.45;
    public double CastReachM { get; set; } = 3.6;
    public int SidestepReachCells { get; set; } = 1;
    public double BodyCoverageTarget { get; set; } = 0.85;
    public int SmallPondCells { get; set; } = 30;
    public double SmallPondSingleSpotTarget { get; set; } = 0.7;
    public int BankRadiusCells { get; set; } = 2;
    public double RearCliffPenaltySec { get; set; } = 12;
    public double StopOverheadSec { get; set; } = 1.5;
    public double PointArriveToleranceCells { get; set; } = 1.15;
    public double SprintMinDistanceCells { get; set; } = 10;
    public int TransferWaypointCells { get; set; } = 10;
    public int ExactClusterLimit { get; set; } = 10;
    public int TourImprovementPasses { get; set; } = 8;
    public double SweepElongation { get; set; } = 4;
    public int SweepMinLengthCells { get; set; } = 10;
    public double CoastSimplifyCells { get; set; } = DefaultSimplify;
    public double CoastScanStrideCells { get; set; } = DefaultScanStride;
    public double CoastResumeRadiusCells { get; set; } = DefaultResumeRadius;
    public double CoastFootprintCells { get; set; } = 14;
    public double CoastMinStopSpacingCells { get; set; } = 6;
    public double LayerChangeSec { get; set; } = 3.0;
    public double EmptyCooldownSec { get; set; } = 60;
    public double NoProgressSec { get; set; } = 25;
    public double ReplanDriftCells { get; set; } = 3;
    public int SelectorTimeLimitMs { get; set; } = 1500;

    private CoastRoutingConfig? _coastRouting;
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore, ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public CoastRoutingConfig CoastRouting { get => _coastRouting ??= new(); set => _coastRouting = value; }

    [OnDeserialized]
    private void UpgradeCoastDefaults(StreamingContext context)
    {
        // Older SpotTour saves always wrote both defaults. New saves include CoastRouting even for explicit 1.2/4.
        if (PatrolPlanner != PatrolPlanner.SpotTour || _coastRouting is not null ||
            CoastSimplifyCells != 1.2 || CoastScanStrideCells != 4) return;
        CoastSimplifyCells = DefaultSimplify;
        CoastScanStrideCells = DefaultScanStride;
    }

    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public CoastApproachConfig CoastApproach { get; set; } = new();

    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public FishingReelConfig Reel { get; set; } = new();

    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public FishingWatchdogConfig Watchdog { get; set; } = new();

    private const double DefaultSimplify = 2, DefaultScanStride = 10, DefaultResumeRadius = 6;
    public bool ShouldSerializeCoastSimplifyCells() => PatrolPlanner == PatrolPlanner.SpotTour || CoastSimplifyCells != DefaultSimplify;
    public bool ShouldSerializeCoastRouting() => PatrolPlanner == PatrolPlanner.SpotTour || CoastRouting != new CoastRoutingConfig();
    public bool ShouldSerializeCoastScanStrideCells() => PatrolPlanner == PatrolPlanner.SpotTour || CoastScanStrideCells != DefaultScanStride;
    public bool ShouldSerializeCoastResumeRadiusCells() => PatrolPlanner == PatrolPlanner.SpotTour || CoastResumeRadiusCells != DefaultResumeRadius;
    public bool ShouldSerializeCoastApproach() => PatrolPlanner == PatrolPlanner.SpotTour || CoastApproach != new CoastApproachConfig();
    public bool ShouldSerializeReel() => PatrolPlanner == PatrolPlanner.SpotTour || Reel != new FishingReelConfig();
    public bool ShouldSerializeWatchdog() => PatrolPlanner == PatrolPlanner.SpotTour || Watchdog != new FishingWatchdogConfig();
}

public sealed record CoastRoutingConfig
{
    public double TurnPenaltySec { get; init; } = .45;
    public double TightClearanceM { get; init; } = .25;
    public double ReefPenaltySec { get; init; } = .30;
    public double SecondRowPenaltySec { get; init; } = .25;
    public double ThirdRowPenaltySec { get; init; } = .90;
    public double InlandPenaltySec { get; init; } = 2.60;
    public double StraightSprintCells { get; init; } = 8;
}

public sealed record CoastApproachConfig
{
    public double MaxOffsetCells { get; init; } = 4.5;
    public float MinConfidence { get; init; } = .68f;
    public double MinX { get; init; } = .10;
    public double MaxX { get; init; } = .90;
    public double MinY { get; init; } = .01;
    public double MaxY { get; init; } = .64;
    public double MaxDistance { get; init; } = .62;
    public double RetryDistance { get; init; } = .54;
    public int ConfirmFrames { get; init; } = 2;
    public int ConfirmWindowMs { get; init; } = 950;
    public int LateralMs { get; init; } = 340;
    public int ForwardMs { get; init; } = 380;
    public int FarForwardMs { get; init; } = 500;
    public int AimRetryMs { get; init; } = 420;
}

public sealed record FishingReelConfig
{
    public int WheelMaxWhitePx1080p { get; init; } = 9500;
    public int WaitAwayStartMs { get; init; } = 8500;
    public double WaitAwayDistance { get; init; } = .145;
    public int WaitAwaySamples { get; init; } = 4;
    public double WaitApproachDelta { get; init; } = .01;
}

public sealed record FishingWatchdogConfig
{
    public int SpotFailureLimit { get; init; } = 2;
    public int ConsecutiveSkipLimit { get; init; } = 5;
    public int RegionalNoPathLimit { get; init; } = 3;
    public double NoPathRadiusCells { get; init; } = 8;
    public int StuckRecoveryLimit { get; init; } = 5;
    public double StuckRadiusCells { get; init; } = 6;
    public double AlignedWaterEdgeY { get; init; } = 0.36;
    public int MissingWaterFrames { get; init; } = 2;
    public double MissingCoastEdgeY { get; init; } = .04;
    public double MissingTopOceanFraction { get; init; } = .04;
    public double MinimumWaterFraction { get; init; } = 0.025;
    public int WaterColorContrast { get; init; } = 12;
    public int ShallowGreenContrast { get; init; } = 56;
    public int DuskGreenContrast { get; init; } = 28;
    public int DuskGreenMax { get; init; } = 110;
    public double ShallowBlueRatio { get; init; } = .54;
    public double WaterSampleNear { get; init; } = 0.08;
    public double WaterSampleFar { get; init; } = 0.32;
    public double WaterSampleHalfWidth { get; init; } = 0.13;
}

public sealed class NavigationConfig
{
    public int ObstacleConfirmationCount { get; set; } = 2;
    public double AnchorDistanceInlandM { get; set; } = 45;
    public double AnchorDistanceCoastM { get; set; } = 80;
    public int CameraSettleMaxMs { get; set; } = 500;
    public int CameraSampleIntervalMs { get; set; } = 33;
    public double CameraStableMeanDifference { get; set; } = 2.0;
    public int CameraStableFrames { get; set; } = 2;
}
